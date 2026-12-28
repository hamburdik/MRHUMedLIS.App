using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

public static class LabRequestService
{
    public static async Task<string> GetNextPatientIdAsync(string laboratoryCode, int userId) =>
        (await GetNextPatientIdsAsync((string[])[laboratoryCode], userId))[0];

    // One series per laboratory form, shared by every staff member. The counter table keeps the highest serial ever
    // issued, so deleting the newest entry cannot hand its Patient ID to a later patient.
    private const string AllocatedSerialSql = """
        SELECT MAX(COALESCE((SELECT MAX(SerialNumber) FROM laboratoryrequest WHERE LaboratoryCode = @code), 0),
                   COALESCE((SELECT MAX(LastSerial) FROM LaboratoryRequestSerial WHERE LaboratoryCode = @code), 0)) + 1;
        """;

    private const string RecordSerialSql = """
        INSERT INTO LaboratoryRequestSerial (LaboratoryCode, CreatedByUserId, LastSerial)
        VALUES (@code, @userId, @serial)
        ON CONFLICT (LaboratoryCode, CreatedByUserId) DO UPDATE SET LastSerial = excluded.LastSerial
            WHERE LaboratoryRequestSerial.LastSerial < excluded.LastSerial;
        """;

    // Each laboratory form keeps its own serial, so previewing one form never depends on the others in the batch.
    public static async Task<IReadOnlyList<string>> GetNextPatientIdsAsync(IReadOnlyList<string> laboratoryCodes, int userId)
    {
        if (laboratoryCodes.Count == 0 || laboratoryCodes.Distinct().Count() != laboratoryCodes.Count ||
            laboratoryCodes.Any(code => !LaboratoryCategory.All.Any(category => category.Code == code)) || userId <= 0)
            throw new ArgumentException("Distinct supported laboratory codes and a positive creating account ID are required.");
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        using (var authorize = new SqliteCommand("""
            SELECT 1
            FROM Users AS u
            INNER JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE u.Id = @userId AND u.AccountStatus = 'Active'
                AND r.RoleName IN ('Medical Laboratory Scientist(MLS)/Medical Technologist(MT)', 'Superuser');
            """, connection, transaction))
        {
            authorize.Parameters.Add("@userId", SqliteType.Integer).Value = userId;
            if (await authorize.ExecuteScalarAsync() is null or DBNull)
                throw new InvalidOperationException("The creating account must be an active Medical Laboratory Scientist(MLS)/Medical Technologist(MT) or Superuser account.");
        }
        using var nextSerial = new SqliteCommand(AllocatedSerialSql, connection, transaction);
        nextSerial.Parameters.Add("@code", SqliteType.Text);
        using var collision = new SqliteCommand("SELECT COUNT(*) FROM laboratoryrequest WHERE PatientId = @patientId;", connection, transaction);
        collision.Parameters.Add("@patientId", SqliteType.Text);
        var prefix = await RequestFieldSettingsService.ReadPatientPrefixAsync(connection, transaction);
        var previews = new List<string>(laboratoryCodes.Count);
        foreach (var code in laboratoryCodes)
        {
            nextSerial.Parameters["@code"].Value = code;
            var serial = Convert.ToInt64(await nextSerial.ExecuteScalarAsync());
            while (true)
            {
                var candidate = PatientIdentifier.Format(prefix, code, serial, AppConfig.PatientIdKey);
                collision.Parameters["@patientId"].Value = candidate;
                if (Convert.ToInt32(await collision.ExecuteScalarAsync()) == 0)
                {
                    previews.Add(candidate);
                    break;
                }
                serial = checked(serial + 1);
            }
        }
        await transaction.CommitAsync();
        return previews;
    }

    public static async Task<SavedLabRequest> CreateAsync(LabRequest request) =>
        (await CreateManyAsync((LabRequest[])[request]))[0];

    // Saves every request for one patient atomically, in the order given.
    public static async Task<IReadOnlyList<SavedLabRequest>> CreateManyAsync(IReadOnlyList<LabRequest> requests)
    {
        if (requests.Count == 0) throw new ArgumentException("Select at least one laboratory request.", nameof(requests));
        foreach (var request in requests)
            if (request.Validate() is { } error) throw new ArgumentException(error, nameof(requests));
        if (requests.Select(request => request.LaboratoryCode).Distinct().Count() != requests.Count ||
            requests.Select(request => request.SubmissionId).Distinct().Count() != requests.Count ||
            requests.Any(request => request.CreatedByUserId != requests[0].CreatedByUserId))
            throw new ArgumentException("Each laboratory request needs its own form and submission ID, entered by one account.", nameof(requests));
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        // Reserve the writer before authorization, submission checks, or series allocation.
        using var transaction = connection.BeginTransaction(deferred: false);
        using (var authorize = new SqliteCommand("""
            SELECT u.Id
            FROM Users AS u
            INNER JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE u.Id = @userId AND u.AccountStatus = 'Active'
                AND r.RoleName IN ('Medical Laboratory Scientist(MLS)/Medical Technologist(MT)', 'Superuser');
            """, connection, transaction))
        {
            authorize.Parameters.Add("@userId", SqliteType.Integer).Value = requests[0].CreatedByUserId;
            var authorizedId = await authorize.ExecuteScalarAsync();
            if (authorizedId is null or DBNull || Convert.ToInt32(authorizedId) != requests[0].CreatedByUserId)
                throw new InvalidOperationException("The creating account must be an active Medical Laboratory Scientist(MLS)/Medical Technologist(MT) or Superuser account.");
        }
        var saved = new List<SavedLabRequest>(requests.Count);
        // The head of an identifier belongs to the clinic, so it is read under the same write that issues the identifier.
        var prefix = await RequestFieldSettingsService.ReadPatientPrefixAsync(connection, transaction);
        // Preserve catalog-order numbering while the immediate transaction serializes writers.
        var order = LaboratoryCategory.All.Select(category => category.Code).ToList();
        var byCatalogOrder = requests.OrderBy(request => order.IndexOf(request.LaboratoryCode)).ToList();
        var results = new Dictionary<LabRequest, SavedLabRequest>();
        foreach (var request in byCatalogOrder)
            results[request] = await CreateInTransactionAsync(connection, transaction, request, prefix);
        using (var clearDraft = new SqliteCommand("DELETE FROM AccountEntryDraft WHERE UserId = @userId;", connection, transaction))
        {
            clearDraft.Parameters.AddWithValue("@userId", requests[0].CreatedByUserId);
            await clearDraft.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        foreach (var request in requests) saved.Add(results[request]);
        return saved;
    }

    private static async Task<SavedLabRequest> CreateInTransactionAsync(SqliteConnection connection, SqliteTransaction transaction,
        LabRequest request, string prefix)
    {
        var payloadHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
        SavedLabRequest? existing = null;
        using (var submission = new SqliteCommand("""
            SELECT EntryId, PatientId, SerialNumber, CreatedByUserId, PayloadHash
            FROM laboratoryrequest WHERE SubmissionId = @submissionId;
            """, connection, transaction))
        {
            submission.Parameters.Add("@submissionId", SqliteType.Text).Value = request.SubmissionId;
            using var reader = await submission.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                if (Convert.ToInt32(reader.GetInt64(3)) != request.CreatedByUserId)
                    throw new InvalidOperationException("The submission identifier belongs to a different request.");
                if (reader.GetString(4) != payloadHash)
                    throw new InvalidOperationException($"This submission was already saved as {reader.GetString(1)} with different data. The edited fields have not been saved.");
                existing = new SavedLabRequest(Convert.ToInt32(reader.GetInt64(0)), reader.GetString(1), reader.GetInt64(2));
            }
        }
        if (existing is not null) return existing;

        long serial;
        using (var number = new SqliteCommand(AllocatedSerialSql, connection, transaction))
        {
            number.Parameters.Add("@code", SqliteType.Text).Value = request.LaboratoryCode;
            serial = Convert.ToInt64(await number.ExecuteScalarAsync());
        }
        // The identifier is only the encoded serial, so it is settled before the row exists and never needs a placeholder.
        string patientId;
        using (var collision = new SqliteCommand("""
            SELECT COUNT(*) FROM laboratoryrequest WHERE PatientId = @patientId;
            """, connection, transaction))
        {
            collision.Parameters.Add("@patientId", SqliteType.Text);
            while (true)
            {
                patientId = PatientIdentifier.Format(prefix, request.LaboratoryCode, serial, AppConfig.PatientIdKey);
                collision.Parameters["@patientId"].Value = patientId;
                if (Convert.ToInt32(await collision.ExecuteScalarAsync()) == 0) break;
                serial = checked(serial + 1);
            }
        }
        int entryId;
        using (var command = new SqliteCommand("""
            INSERT INTO laboratoryrequest
                (PatientId, PatientName, FirstName, MiddleName, LastName, Suffix, LaboratoryCode, SerialNumber,
                 PatientAddress, DateOfBirth, Sex, PregnancyStatus, CivilStatus, PhysicianId, DateTimeReceived,
                 DateTimeReleased, Specimen, CreatedByUserId, SubmissionId, PayloadHash)
            VALUES (@patientId, @patientName, @first, @middle, @last, @suffix, @code, @serial,
                    @address, @dob, @sex, @pregnancyStatus, @civilStatus, @physicianId, @received, NULL, @specimen, @userId, @submissionId, @payloadHash)
            RETURNING EntryId;
            """, connection, transaction))
        {
            command.Parameters.Add("@patientId", SqliteType.Text).Value = patientId;
            command.Parameters.Add("@patientName", SqliteType.Text).Value = request.PatientName;
            command.Parameters.Add("@first", SqliteType.Text).Value = request.FirstName.Trim();
            command.Parameters.Add("@middle", SqliteType.Text).Value = request.MiddleName?.Trim() ?? string.Empty;
            command.Parameters.Add("@last", SqliteType.Text).Value = request.LastName.Trim();
            command.Parameters.Add("@suffix", SqliteType.Text).Value = request.Suffix?.Trim() ?? string.Empty;
            command.Parameters.Add("@code", SqliteType.Text).Value = request.LaboratoryCode;
            command.Parameters.Add("@serial", SqliteType.Integer).Value = serial;
            command.Parameters.Add("@address", SqliteType.Text).Value = request.PatientAddress;
            command.Parameters.Add("@dob", SqliteType.Text).Value = request.DateOfBirth.Date;
            command.Parameters.Add("@sex", SqliteType.Text).Value = request.Sex;
            command.Parameters.Add("@pregnancyStatus", SqliteType.Text).Value = request.PregnancyStatus;
            command.Parameters.Add("@civilStatus", SqliteType.Text).Value = request.CivilStatus;
            command.Parameters.Add("@physicianId", SqliteType.Text).Value = request.PhysicianId;
            command.Parameters.Add("@received", SqliteType.Text).Value = request.DateTimeReceived;
            command.Parameters.Add("@specimen", SqliteType.Text).Value = request.Specimen;
            command.Parameters.Add("@userId", SqliteType.Integer).Value = request.CreatedByUserId;
            command.Parameters.Add("@submissionId", SqliteType.Text).Value = request.SubmissionId;
            command.Parameters.Add("@payloadHash", SqliteType.Text).Value = payloadHash;
            entryId = Convert.ToInt32(await command.ExecuteScalarAsync());
        }
        using (var record = new SqliteCommand(RecordSerialSql, connection, transaction))
        {
            record.Parameters.Add("@code", SqliteType.Text).Value = request.LaboratoryCode;
            record.Parameters.Add("@userId", SqliteType.Integer).Value = request.CreatedByUserId;
            record.Parameters.Add("@serial", SqliteType.Integer).Value = serial;
            await record.ExecuteNonQueryAsync();
        }
        using (var result = new SqliteCommand("""
            INSERT INTO LaboratoryRequestResult
                (EntryId, RowNumber, Section, Test, Result, Unit, ReferenceRange, LowerLimit, UpperLimit, Description, AfbField)
            VALUES (@entryId, @row, @section, @test, @result, @unit, @reference, @lower, @upper, @description, @afb);
            """, connection, transaction))
        {
            result.Parameters.Add("@entryId", SqliteType.Integer).Value = entryId;
            result.Parameters.Add("@row", SqliteType.Integer);
            result.Parameters.Add("@section", SqliteType.Text);
            result.Parameters.Add("@test", SqliteType.Text);
            result.Parameters.Add("@result", SqliteType.Text);
            result.Parameters.Add("@unit", SqliteType.Text);
            result.Parameters.Add("@reference", SqliteType.Text);
            result.Parameters.Add("@lower", SqliteType.Text);
            result.Parameters.Add("@upper", SqliteType.Text);
            result.Parameters.Add("@description", SqliteType.Text);
            result.Parameters.Add("@afb", SqliteType.Text);
            for (var index = 0; index < request.Results.Count; index++)
            {
                var row = request.Results[index];
                result.Parameters["@row"].Value = index + 1;
                result.Parameters["@section"].Value = row.Section;
                result.Parameters["@test"].Value = row.Test;
                result.Parameters["@result"].Value = row.Result;
                result.Parameters["@unit"].Value = row.Unit;
                result.Parameters["@reference"].Value = row.ReferenceRange;
                result.Parameters["@lower"].Value = row.LowerLimit;
                result.Parameters["@upper"].Value = row.UpperLimit;
                result.Parameters["@description"].Value = row.Description;
                result.Parameters["@afb"].Value = row.AfbField;
                await result.ExecuteNonQueryAsync();
            }
        }
        var laboratoryName = LaboratoryCategory.All.Single(category => category.Code == request.LaboratoryCode).Name;
        await AuditService.RecordAsync(connection, transaction, request.CreatedByUserId, "Laboratory entry created", entryId: entryId,
            details: $"{request.PatientName} • {laboratoryName} • {request.Specimen}");
        return new SavedLabRequest(entryId, patientId, serial);
    }

    public static string FormatRequestNumber(int entryId) => entryId.ToString("D5", CultureInfo.InvariantCulture);
}
