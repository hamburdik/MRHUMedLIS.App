using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

public static class LabAdminService
{
    /// <summary>
    /// Signature images arrive with the entry in the same reader, so the revision digest records their length
    /// instead of their bytes: hashing up to 600 KB per row, three times per preview, dominated the wait before a
    /// report appeared. Re-signing still changes the digest because the signatory update timestamp moves.
    /// </summary>
    private static readonly JsonSerializerOptions RevisionOptions =
        new() { Converters = { new SignatureLengthJsonConverter() } };

    private sealed class SignatureLengthJsonConverter : JsonConverter<byte[]>
    {
        public override byte[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException("Signature images are never restored from a revision digest.");

        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value.Length);
    }

    private const string CreatorName = """
        CASE WHEN creator.Id IS NULL THEN COALESCE(deletedCreator.FullName, '') ELSE
            trim(COALESCE(NULLIF(trim(creator.FirstName), '') || ' ', '') ||
                COALESCE(NULLIF(trim(creator.MiddleName), '') || ' ', '') ||
                COALESCE(trim(creator.LastName), '')) END
        """;
    private const string EntryColumns = """
        r.EntryId, r.PatientId, r.PatientName, r.FirstName, r.MiddleName, r.LastName, r.Suffix,
        r.LaboratoryCode, r.PatientAddress, r.DateOfBirth, r.Sex, r.CivilStatus, r.PhysicianId,
        r.DateTimeReceived, r.DateTimeReleased, r.Specimen, r.CreatedByUserId,
        """ + CreatorName + """
         AS EnteredByName,
        COALESCE(creator.PrcLicenseNumber, deletedCreator.PrcLicenseNumber, '') AS EnteredByPrcLicenseNumber,
        creator.Id IS NULL AND deletedCreator.UserId IS NOT NULL AS IsCreatorDeleted,
        r.PregnancyStatus, COALESCE(creatorRole.RoleName, deletedCreator.RoleName, '') AS EnteredByRoleName
        """;
    private const string CreatorJoin = """
        LEFT JOIN Users AS creator ON creator.Id = r.CreatedByUserId
        LEFT JOIN Roles AS creatorRole ON creatorRole.RoleId = creator.RoleId
        LEFT JOIN DeletedUserAttribution AS deletedCreator ON deletedCreator.UserId = r.CreatedByUserId
        """;

    /// <summary>Returns at most the latest 200 matching requests, ordered by immutable EntryId.</summary>
    public static Task<List<LabEntryRecord>> GetEntriesAsync(int actorId, string search = "") =>
        GetEntriesAsync(actorId, search, null);

    /// <summary>
    /// Requests still awaiting release, oldest first, for the overdue monitor. Empty release text counts as
    /// unreleased because the dashboard counts it as awaiting release.
    /// </summary>
    public static async Task<List<LabEntryRecord>> GetUnreleasedEntriesAsync(int actorId, int limit = 500)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        using var command = new SqliteCommand($"""
            SELECT {EntryColumns}
            FROM laboratoryrequest AS r
            {CreatorJoin}
            WHERE r.DateTimeReleased IS NULL OR trim(r.DateTimeReleased) = ''
            ORDER BY r.EntryId ASC
            LIMIT @limit;
            """, connection, transaction);
        command.Parameters.Add("@limit", SqliteType.Integer).Value = limit;
        var entries = new List<LabEntryRecord>();
        using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) entries.Add(ReadEntry(reader));
        await transaction.CommitAsync();
        return entries;
    }

    public static async Task<List<LabEntryRecord>> GetEntriesAsync(int actorId, string search, LaboratoryEntryFilter? filter)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);

        // Category names come from the same catalogue used for display, not duplicated SQL literals.
        var categoryValues = string.Join(", ", LaboratoryCategory.All.Select((_, index) => $"(@code{index}, @name{index})"));
        // A chart mark for one calendar day, or for a tail folded into "Other", stands for several keys at once,
        // so it narrows the list with a key set while a single slice keeps its plain equality match. An empty set is
        // deliberately no records at all rather than the unfiltered list.
        var grouped = filter is null ? null : $"({GroupingExpression(filter.Grouping)}) COLLATE BINARY";
        var keys = filter?.Values;
        var predicate = filter is null ? "1 = 1"
            : keys is { Count: 0 } ? "0 = 1"
                : keys is { Count: > 0 }
                    ? $"{grouped} IN ({string.Join(", ", keys.Select((_, index) => $"@filter{index}"))})"
                    : $"{grouped} = @filter";
        using var command = new SqliteCommand($"""
            WITH category(Code, Name) AS (VALUES {categoryValues})
            SELECT {EntryColumns}
            FROM laboratoryrequest AS r
            {CreatorJoin}
            LEFT JOIN category ON category.Code = r.LaboratoryCode
            WHERE (@all = 1
               OR r.PatientId LIKE @search ESCAPE '\'
               OR r.PatientName LIKE @search ESCAPE '\'
               OR r.FirstName LIKE @search ESCAPE '\'
               OR r.MiddleName LIKE @search ESCAPE '\'
               OR r.LastName LIKE @search ESCAPE '\'
               OR r.Suffix LIKE @search ESCAPE '\'
               OR r.LaboratoryCode LIKE @search ESCAPE '\'
               OR COALESCE(category.Name, 'Legacy laboratory request') LIKE @search ESCAPE '\')
                AND ({predicate})
            ORDER BY r.EntryId DESC
            LIMIT @limit;
            """, connection, transaction);
        search = search?.Trim() ?? string.Empty;
        command.Parameters.Add("@all", SqliteType.Integer).Value = search.Length == 0;
        command.Parameters.Add("@search", SqliteType.Text).Value = "%" + EscapeLike(search) + "%";
        // A chart slice represents the full dataset, so its drill-down must not truncate at 200.
        command.Parameters.Add("@limit", SqliteType.Integer).Value = filter is null ? 200 : -1;
        if (filter is not null && keys is not { Count: 0 })
        {
            if (keys is { Count: > 0 } set)
                for (var index = 0; index < set.Count; index++)
                    command.Parameters.Add($"@filter{index}", SqliteType.Text).Value = set[index];
            else command.Parameters.Add("@filter", SqliteType.Text).Value = (object?)filter.Value ?? DBNull.Value;
        }
        for (var index = 0; index < LaboratoryCategory.All.Count; index++)
        {
            command.Parameters.Add($"@code{index}", SqliteType.Text).Value = LaboratoryCategory.All[index].Code;
            command.Parameters.Add($"@name{index}", SqliteType.Text).Value = LaboratoryCategory.All[index].Name;
        }
        var entries = new List<LabEntryRecord>();
        using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) entries.Add(ReadEntry(reader));
        await transaction.CommitAsync();
        return entries;
    }

    /// <summary>
    /// The dashboard aggregates every record this account may already list on the Laboratory Entries tab, so the read
    /// carries the same gate as that list: an active laboratory staff account, whether technologist or administrator.
    /// A pending, inactive or missing account is refused before any row is counted.
    /// </summary>
    public static async Task<List<LaboratoryStatusSlice>> GetStatusAsync(int actorId, LaboratoryEntryGrouping grouping)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        var expression = GroupingExpression(grouping);
        using var command = new SqliteCommand($"""
            SELECT ({expression}) COLLATE BINARY AS SliceKey, COUNT(*), MAX({CreatorName}) AS CreatorName
            FROM laboratoryrequest AS r
            {CreatorJoin}
            GROUP BY ({expression}) COLLATE BINARY
            ORDER BY SliceKey;
            """, connection, transaction);
        var slices = new List<LaboratoryStatusSlice>();
        using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                if (reader.IsDBNull(0)) continue;
                var key = Text(reader, 0);
                var label = grouping switch
                {
                    LaboratoryEntryGrouping.MedicalTechnologist =>
                        Text(reader, 2) is { Length: > 0 } name ? name : "Unknown user",
                    LaboratoryEntryGrouping.LaboratoryRequest or LaboratoryEntryGrouping.ReleasedLaboratoryType =>
                        LaboratoryCategory.All.FirstOrDefault(category => category.Code == key)?.Name ?? "Legacy Laboratory Request",
                    LaboratoryEntryGrouping.Received => TimestampLabel(key),
                    LaboratoryEntryGrouping.Released => key.Length == 0 ? "Not yet released" : TimestampLabel(key),
                    LaboratoryEntryGrouping.DonePrint => key == "1" ? "Done Print — PDF generated" : "PDF not generated",
                    LaboratoryEntryGrouping.All => "Every saved request",
                    LaboratoryEntryGrouping.EntryId => $"Entry {key}",
                    _ => key
                };
                slices.Add(new LaboratoryStatusSlice(key, label, reader.GetInt64(1)));
            }
        if (grouping == LaboratoryEntryGrouping.MedicalTechnologist)
        {
            // Two technologists can share a complete name, and the legend beside the donut is the only place an
            // operator reads them, so the account number returns for exactly those repeated names and stays off
            // every slice whose name already stands alone.
            var shared = slices.GroupBy(slice => slice.Label, StringComparer.Ordinal)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            for (var index = 0; index < slices.Count; index++)
                if (shared.Contains(slices[index].Label))
                    slices[index] = slices[index] with { Label = $"{slices[index].Label} (USER ID {slices[index].Key})" };
        }
        if (grouping is LaboratoryEntryGrouping.LaboratoryRequest or LaboratoryEntryGrouping.ReleasedLaboratoryType)
        {
            var breakdown = await ReadSpecimenCountsAsync(connection, transaction, expression);
            for (var index = 0; index < slices.Count; index++)
                if (breakdown.TryGetValue(slices[index].Key, out var specimens))
                    slices[index] = slices[index] with { Specimens = specimens };
        }
        await transaction.CommitAsync();
        return slices;
    }

    // Laboratory-type slices also report which specimens produced them, largest count first.
    private static async Task<Dictionary<string, List<LaboratoryStatusSlice>>> ReadSpecimenCountsAsync(
        SqliteConnection connection, SqliteTransaction transaction, string groupingExpression)
    {
        using var command = new SqliteCommand($"""
            SELECT ({groupingExpression}) COLLATE BINARY AS SliceKey,
                   CASE WHEN TRIM(COALESCE(r.Specimen, '')) = '' THEN 'Unspecified' ELSE TRIM(r.Specimen) END AS Specimen,
                   COUNT(*) AS Records
            FROM laboratoryrequest AS r
            GROUP BY SliceKey, Specimen
            ORDER BY SliceKey, Records DESC, Specimen;
            """, connection, transaction);
        var breakdown = new Dictionary<string, List<LaboratoryStatusSlice>>(StringComparer.Ordinal);
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (reader.IsDBNull(0)) continue;
            var key = Text(reader, 0);
            var name = Text(reader, 1);
            if (!breakdown.TryGetValue(key, out var specimens)) breakdown[key] = specimens = [];
            specimens.Add(new LaboratoryStatusSlice(name, name, reader.GetInt64(2)));
        }
        return breakdown;
    }

    private static string GroupingExpression(LaboratoryEntryGrouping grouping) => grouping switch
    {
        LaboratoryEntryGrouping.MedicalTechnologist => "CAST(r.CreatedByUserId AS TEXT)",
        LaboratoryEntryGrouping.LaboratoryRequest => "COALESCE(r.LaboratoryCode, '')",
        LaboratoryEntryGrouping.Received => "r.DateTimeReceived",
        LaboratoryEntryGrouping.Released => "COALESCE(r.DateTimeReleased, '')",
        LaboratoryEntryGrouping.DonePrint => """
            CASE WHEN EXISTS (SELECT 1 FROM ActivityLog AS pdf
                WHERE pdf.EntryId = r.EntryId AND pdf.Action = 'LaboratoryPdfReprinted') THEN '1' ELSE '0' END
            """,
        // Every record matches its own sentinel, so the card counting all of them opens the whole list without a
        // separate unfiltered query path.
        LaboratoryEntryGrouping.All => "'1'",
        LaboratoryEntryGrouping.PatientName => "r.PatientName",
        LaboratoryEntryGrouping.EntryId => "CAST(r.EntryId AS TEXT)",
        LaboratoryEntryGrouping.ReleasedLaboratoryType =>
            "CASE WHEN r.DateTimeReleased IS NOT NULL THEN COALESCE(r.LaboratoryCode, '') END",
        _ => throw new ArgumentOutOfRangeException(nameof(grouping))
    };

    private static string TimestampLabel(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp)
            ? timestamp.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)
            : value;

    public static async Task<LabEntryRecord> GetEntryAsync(int actorId, int entryId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        var (entry, _) = await ReadSavedEntryAsync(connection, transaction, entryId);
        await transaction.CommitAsync();
        return entry;
    }

    private static async Task<(LabEntryRecord Entry, List<int> RowNumbers)> ReadSavedEntryAsync(
        SqliteConnection connection, SqliteTransaction transaction, int entryId)
    {
        using var command = new SqliteCommand($"""
            SELECT {EntryColumns} FROM laboratoryrequest AS r {CreatorJoin} WHERE r.EntryId = @entryId;
            SELECT Section, Test, Result, Unit, ReferenceRange, LowerLimit, UpperLimit, Description, AfbField, RowNumber
            FROM LaboratoryRequestResult WHERE EntryId = @entryId ORDER BY RowNumber;
            SELECT s.Role, s.Name, s.Signature, s.UserId, COALESCE(u.PrcLicenseNumber, d.PrcLicenseNumber, ''),
                u.Id IS NULL AND d.UserId IS NOT NULL, COALESCE(userRole.RoleName, d.RoleName, ''),
                s.UpdatedAt, s.UpdatedByUserId
            FROM LaboratoryRequestSignatory AS s LEFT JOIN Users AS u ON u.Id = s.UserId
            LEFT JOIN Roles AS userRole ON userRole.RoleId = u.RoleId
            LEFT JOIN DeletedUserAttribution AS d ON d.UserId = s.UserId
            WHERE s.EntryId = @entryId ORDER BY s.Role;
            """, connection, transaction);
        command.Parameters.Add("@entryId", SqliteType.Integer).Value = entryId;
        LabEntryRecord entry;
        var rowNumbers = new List<int>();
        var signatoryUpdates = new List<(string UpdatedAt, int UpdatedBy)>();
        using (var reader = await command.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync()) throw new InvalidOperationException("The laboratory entry no longer exists.");
            entry = ReadEntry(reader);
            await reader.NextResultAsync();
            while (await reader.ReadAsync())
            {
                rowNumbers.Add(reader.GetInt32(9));
                entry.Results.Add(new LabTestRow
                {
                    Section = Text(reader, 0), Test = Text(reader, 1), Result = Text(reader, 2),
                    Unit = Text(reader, 3), ReferenceRange = Text(reader, 4), LowerLimit = Text(reader, 5),
                    UpperLimit = Text(reader, 6), Description = Text(reader, 7), AfbField = Text(reader, 8)
                });
            }
            await reader.NextResultAsync();
            while (await reader.ReadAsync())
            {
                entry.Signatories.Add(ReadSignatory(reader));
                signatoryUpdates.Add((Text(reader, 7), reader.GetInt32(8)));
            }
        }
        entry.ResultsRevision = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Entry = entry,
            RowNumbers = rowNumbers,
            SignatoryUpdates = signatoryUpdates.Select(update => new { update.UpdatedAt, update.UpdatedBy })
        }, RevisionOptions)));
        return (entry, rowNumbers);
    }

    public static async Task<bool> UpdateResultsAsync(int actorId, int entryId, string expectedRevision, IReadOnlyList<LabTestRow> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        var edits = results.Select(row => row is null ? throw new ArgumentException("A result row is missing.", nameof(results)) : new LabTestRow
        {
            Section = row.Section, Test = row.Test, Result = row.Result, Unit = row.Unit,
            ReferenceRange = row.ReferenceRange, LowerLimit = row.LowerLimit, UpperLimit = row.UpperLimit,
            Description = row.Description, AfbField = row.AfbField
        }).ToArray();
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeSettingsAsync(connection, transaction, actorId);
        var (entry, rowNumbers) = await ReadSavedEntryAsync(connection, transaction, entryId);
        if (!string.Equals(expectedRevision, entry.ResultsRevision, StringComparison.Ordinal))
            throw new InvalidOperationException("This entry changed after it was loaded. Load it again and review the latest results before saving.");
        if (edits.Length != entry.Results.Count)
            throw new ArgumentException("Saved test rows cannot be added or removed during result correction.", nameof(results));
        var changes = new List<(int RowNumber, string Test, string Field, string Before, string After)>();
        for (var i = 0; i < edits.Length; i++)
        {
            var saved = entry.Results[i];
            var edited = edits[i];
            if (saved.Section != edited.Section || saved.Test != edited.Test || saved.Unit != edited.Unit
                || saved.ReferenceRange != edited.ReferenceRange || saved.LowerLimit != edited.LowerLimit || saved.UpperLimit != edited.UpperLimit)
                throw new ArgumentException("Saved test names, order, sections, units and reference ranges cannot be changed.", nameof(results));
            if (edited.Result.Length > 200 || edited.Description.Length > 500 || edited.AfbField.Length > 200)
                throw new ArgumentException("A result row exceeds its field length limit.", nameof(results));
            foreach (var field in new[]
            {
                (Name: "Result", Before: saved.Result, After: edited.Result),
                (Name: "Description", Before: saved.Description, After: edited.Description),
                (Name: "AfbField", Before: saved.AfbField, After: edited.AfbField)
            })
                if (field.Before != field.After)
                    changes.Add((rowNumbers[i], saved.Test, field.Name, field.Before, field.After));
        }
        if (changes.Count == 0)
        {
            await transaction.CommitAsync();
            return false;
        }
        if (HematologyDifferential.AppliesTo(entry.LaboratoryCode)
            && changes.Any(change => change.Field == "Result"
                && change.Test.Trim().ToUpperInvariant() is "SEGMENTERS" or "LYMPHOCYTES" or "MONOCYTES")
            && HematologyDifferential.Validate(edits) is { } differentialError)
            throw new ArgumentException(differentialError, nameof(results));
        using (var update = new SqliteCommand("""
            UPDATE LaboratoryRequestResult SET Result = @result, Description = @description, AfbField = @afb
            WHERE EntryId = @entryId AND RowNumber = @rowNumber;
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("@entryId", entryId);
            update.Parameters.Add("@rowNumber", SqliteType.Integer);
            update.Parameters.Add("@result", SqliteType.Text);
            update.Parameters.Add("@description", SqliteType.Text);
            update.Parameters.Add("@afb", SqliteType.Text);
            for (var i = 0; i < edits.Length; i++)
            {
                update.Parameters["@rowNumber"].Value = rowNumbers[i];
                update.Parameters["@result"].Value = edits[i].Result;
                update.Parameters["@description"].Value = edits[i].Description;
                update.Parameters["@afb"].Value = edits[i].AfbField;
                await update.ExecuteNonQueryAsync();
            }
        }
        using (var invalidate = new SqliteCommand("""
            UPDATE laboratoryrequest SET DateTimeReleased = NULL WHERE EntryId = @entryId;
            UPDATE LaboratoryRequestSignatory
            SET Signature = NULL, UpdatedByUserId = @actorId, UpdatedAt = strftime('%Y-%m-%d %H:%M:%f', 'now')
            WHERE EntryId = @entryId;
            """, connection, transaction))
        {
            invalidate.Parameters.AddWithValue("@entryId", entryId);
            invalidate.Parameters.AddWithValue("@actorId", actorId);
            await invalidate.ExecuteNonQueryAsync();
        }
        foreach (var change in changes)
        {
            foreach (var (action, value) in new[] { ("LaboratoryResultBefore", change.Before), ("LaboratoryResultAfter", change.After) })
            {
                var detail = JsonSerializer.Serialize(new { change.RowNumber, change.Test, change.Field, Value = value });
                var parts = (detail.Length + 899) / 900;
                for (var part = 0; part < parts; part++)
                {
                    var chunk = detail.Substring(part * 900, Math.Min(900, detail.Length - part * 900));
                    await AuditService.RecordAsync(connection, transaction, actorId, action, entryId: entryId,
                        details: parts == 1 ? chunk : $"Row {change.RowNumber} {change.Field} part {part + 1}/{parts}: {chunk}");
                }
            }
        }
        await AuditService.RecordAsync(connection, transaction, actorId, "LaboratoryResultsUpdated", entryId: entryId,
            details: $"{changes.Count} result fields corrected. Previous release: {entry.ReleasedText}. Release and signature images cleared; review and release again. Existing PDFs are unchanged.");
        await transaction.CommitAsync();
        return true;
    }

    /// <summary>
    /// Names previously used for each role, without their signature images. A clinic accumulates hundreds of
    /// signatures of up to 200 KB each, so the report window loads the image only for the name actually chosen
    /// through <see cref="GetSignatorySignatureAsync"/>. The grouping columns are covered by
    /// IX_LaboratoryRequestSignatoryChoices, and no term may reference Signature: that would pull every stored
    /// image through the sorter and stall the preview for seconds.
    /// </summary>
    public static async Task<List<LabSignatory>> GetSignatoryChoicesAsync(int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        using var command = new SqliteCommand("""
            SELECT latest.Role, latest.Name, CAST(NULL AS BLOB) AS Signature, latest.UserId, COALESCE(u.PrcLicenseNumber, d.PrcLicenseNumber, ''),
                u.Id IS NULL AND d.UserId IS NOT NULL, COALESCE(userRole.RoleName, d.RoleName, '') FROM
            (
                SELECT Role, trim(Name) AS Name, UserId,
                    ROW_NUMBER() OVER (PARTITION BY Role, UserId, trim(Name)
                        ORDER BY UpdatedAt DESC, EntryId DESC) AS Position
                FROM LaboratoryRequestSignatory
            ) AS latest
            LEFT JOIN Users AS u ON u.Id = latest.UserId
            LEFT JOIN Roles AS userRole ON userRole.RoleId = u.RoleId
            LEFT JOIN DeletedUserAttribution AS d ON d.UserId = latest.UserId
            WHERE Position = 1
            ORDER BY latest.Role, latest.Name
            LIMIT 300;
            """, connection, transaction);
        var choices = new List<LabSignatory>();
        using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) choices.Add(ReadSignatory(reader));
        await transaction.CommitAsync();
        return choices;
    }

    /// <summary>Most recently saved signature image for one name and role, or null when that name was never signed.</summary>
    public static async Task<byte[]?> GetSignatorySignatureAsync(int actorId, string role, string name, int? userId)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        using var command = new SqliteCommand("""
            SELECT Signature FROM LaboratoryRequestSignatory
            WHERE Role = @role AND trim(Name) = @name AND UserId IS @userId AND Signature IS NOT NULL
            ORDER BY UpdatedAt DESC, EntryId DESC
            LIMIT 1;
            """, connection, transaction);
        command.Parameters.Add("@role", SqliteType.Text).Value = role;
        command.Parameters.Add("@name", SqliteType.Text).Value = name.Trim();
        command.Parameters.Add("@userId", SqliteType.Integer).Value = (object?)userId ?? DBNull.Value;
        var signature = await command.ExecuteScalarAsync();
        await transaction.CommitAsync();
        return signature is byte[] bytes ? bytes : null;
    }

    /// <summary>Active Medical Laboratory Scientist(MLS)/Medical Technologist(MT) accounts with their complete names.</summary>
    public static async Task<List<LabSignatoryUser>> GetMlsStaffAsync(int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        using var command = new SqliteCommand("""
            SELECT u.Id, trim(COALESCE(NULLIF(trim(u.FirstName), '') || ' ', '') ||
                COALESCE(NULLIF(trim(u.MiddleName), '') || ' ', '') || COALESCE(trim(u.LastName), '')) AS Name,
                u.PrcLicenseNumber
            FROM Users AS u
            INNER JOIN Roles AS r ON r.RoleId = u.RoleId
            WHERE u.AccountStatus = 'Active' AND r.RoleName = @role
            ORDER BY Name;
            """, connection, transaction);
        command.Parameters.Add("@role", SqliteType.Text).Value = AccountRoles.Mls;
        var staff = new List<LabSignatoryUser>();
        using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                if (Text(reader, 1) is { Length: > 0 } name)
                    staff.Add(new LabSignatoryUser(Convert.ToInt32(reader.GetInt64(0)), name, Text(reader, 2)) { UserRoleName = AccountRoles.Mls });
        await transaction.CommitAsync();
        return staff;
    }

    /// <summary>Replaces every signatory of one request; roles left out are cleared.</summary>
    public static async Task<string> UpdateSignatoriesAsync(int actorId, int entryId, IReadOnlyList<LabSignatory> signatories, string expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(signatories);
        foreach (var signatory in signatories)
        {
            if (signatory is null) throw new ArgumentException("A signatory is missing.", nameof(signatories));
            if (signatory.Validate() is { } error) throw new ArgumentException(error, nameof(signatories));
        }
        if (signatories.Select(signatory => signatory.Role).Distinct().Count() != signatories.Count)
            throw new ArgumentException("Each signatory role may appear only once.", nameof(signatories));
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        var (currentEntry, _) = await ReadSavedEntryAsync(connection, transaction, entryId);
        if (!string.Equals(expectedRevision, currentEntry.ResultsRevision, StringComparison.Ordinal))
            throw new InvalidOperationException("This laboratory entry changed. Close the report and reopen it to review the latest results and signatories.");
        var creatorId = currentEntry.CreatedByUserId;
        var retainedRoles = new HashSet<string>();
        foreach (var signatory in signatories)
        {
            if (signatory.Role == LabSignatory.Pathologist)
            {
                if (signatory.Name.Trim() != LabSignatory.PathologistName || signatory.UserId is not null)
                    throw new ArgumentException($"The pathologist must be {LabSignatory.PathologistName}.", nameof(signatories));
                continue;
            }
            if (signatory.UserId is not { } userId || userId <= 0)
                throw new ArgumentException($"Select an account for the {(signatory.Role == LabSignatory.Verifier ? "validator" : "examiner")}.", nameof(signatories));
            if (signatory.Role == LabSignatory.Examiner && userId != creatorId)
                throw new ArgumentException("The examiner must be the account that created this laboratory request.", nameof(signatories));
            if (signatory.Role == LabSignatory.Verifier && (userId == creatorId || userId == actorId))
                throw new ArgumentException("The validator must be another MLS/MT account.", nameof(signatories));
            using var account = new SqliteCommand("""
                SELECT trim(COALESCE(NULLIF(trim(u.FirstName), '') || ' ', '') ||
                    COALESCE(NULLIF(trim(u.MiddleName), '') || ' ', '') || COALESCE(trim(u.LastName), '')),
                    u.PrcLicenseNumber, u.AccountStatus, r.RoleName
                FROM Users AS u JOIN Roles AS r ON r.RoleId = u.RoleId WHERE u.Id = @id;
                """, connection, transaction);
            account.Parameters.Add("@id", SqliteType.Integer).Value = userId;
            using var reader = await account.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                reader.Close();
                if (!await RetainDeletedSignatoryAsync(connection, transaction, entryId, signatory))
                    throw new ArgumentException("A deleted signatory may only be retained exactly as saved on this laboratory entry.", nameof(signatories));
                retainedRoles.Add(signatory.Role);
                continue;
            }
            if (signatory.Role == LabSignatory.Verifier && (Text(reader, 2) != "Active" || Text(reader, 3) != AccountRoles.Mls))
                throw new ArgumentException("Select an active MLS/MT account for the validator.", nameof(signatories));
            signatory.Name = Text(reader, 0);
            signatory.PrcLicenseNumber = Text(reader, 1);
            signatory.UserRoleName = Text(reader, 3);
        }
        using (var replace = new SqliteCommand("DELETE FROM LaboratoryRequestSignatory WHERE EntryId = @entryId AND Role = @role;", connection, transaction))
        {
            replace.Parameters.Add("@entryId", SqliteType.Integer).Value = entryId;
            replace.Parameters.Add("@role", SqliteType.Text);
            foreach (var role in LabSignatory.Roles.Where(role => !retainedRoles.Contains(role)))
            {
                replace.Parameters["@role"].Value = role;
                await replace.ExecuteNonQueryAsync();
            }
        }
        using (var insert = new SqliteCommand("""
            INSERT INTO LaboratoryRequestSignatory (EntryId, Role, Name, Signature, UpdatedByUserId, UserId)
            VALUES (@entryId, @role, @name, @signature, @actorId, @userId);
            """, connection, transaction))
        {
            insert.Parameters.Add("@entryId", SqliteType.Integer).Value = entryId;
            insert.Parameters.Add("@role", SqliteType.Text);
            insert.Parameters.Add("@name", SqliteType.Text);
            insert.Parameters.Add("@signature", SqliteType.Blob);
            insert.Parameters.Add("@userId", SqliteType.Integer);
            insert.Parameters.Add("@actorId", SqliteType.Integer).Value = actorId;
            foreach (var signatory in signatories)
            {
                if (retainedRoles.Contains(signatory.Role)) continue;
                insert.Parameters["@role"].Value = signatory.Role;
                insert.Parameters["@name"].Value = signatory.Name.Trim();
                insert.Parameters["@signature"].Value = (object?)signatory.Signature ?? DBNull.Value;
                insert.Parameters["@userId"].Value = (object?)signatory.UserId ?? DBNull.Value;
                await insert.ExecuteNonQueryAsync();
            }
        }
        var details = string.Join("; ", LabSignatory.Roles.Select(role =>
        {
            var signatory = signatories.FirstOrDefault(item => item.Role == role);
            return signatory is null ? $"{role}: none" : $"{role}: {signatory.Name.Trim()}{(signatory.Signature is null ? "" : " (signature attached)")}";
        }));
        await AuditService.RecordAsync(connection, transaction, actorId, "LaboratorySignatoriesUpdated", entryId: entryId, details: details);
        var (updatedEntry, _) = await ReadSavedEntryAsync(connection, transaction, entryId);
        await transaction.CommitAsync();
        return updatedEntry.ResultsRevision;
    }

    private static async Task<bool> RetainDeletedSignatoryAsync(SqliteConnection connection, SqliteTransaction transaction,
        int entryId, LabSignatory signatory)
    {
        using var command = new SqliteCommand("""
            SELECT d.PrcLicenseNumber, d.RoleName FROM LaboratoryRequestSignatory AS s
            JOIN DeletedUserAttribution AS d ON d.UserId = s.UserId
            WHERE s.EntryId = @entryId AND s.Role COLLATE BINARY = @role AND s.UserId = @userId
                AND s.Name COLLATE BINARY = @name AND s.Signature IS @signature;
            """, connection, transaction);
        command.Parameters.Add("@entryId", SqliteType.Integer).Value = entryId;
        command.Parameters.Add("@role", SqliteType.Text).Value = signatory.Role;
        command.Parameters.Add("@userId", SqliteType.Integer).Value = signatory.UserId;
        command.Parameters.Add("@name", SqliteType.Text).Value = signatory.Name;
        command.Parameters.Add("@signature", SqliteType.Blob).Value = (object?)signatory.Signature ?? DBNull.Value;
        using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return false;
        // Leave the saved row (including its original updater and timestamp) untouched, not re-signed.
        signatory.PrcLicenseNumber = Text(reader, 0);
        signatory.UserRoleName = Text(reader, 1);
        return true;
    }

    public static async Task DeleteEntryAsync(int actorId, int entryId, string expectedPatientId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizePermanentSuperuserAsync(connection, transaction, actorId, "delete a laboratory entry");
        string patientId;
        string patientName;
        using (var current = new SqliteCommand("SELECT PatientId, PatientName FROM laboratoryrequest WHERE EntryId = @entryId;", connection, transaction))
        {
            current.Parameters.Add("@entryId", SqliteType.Integer).Value = entryId;
            using var reader = await current.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) throw new InvalidOperationException("The laboratory entry no longer exists.");
            patientId = reader.GetString(0);
            patientName = reader.GetString(1);
        }
        if (!string.Equals(patientId, expectedPatientId, StringComparison.Ordinal))
            throw new InvalidOperationException("The laboratory entry changed. Reload and confirm the exact patient ID before deleting.");
        using (var delete = new SqliteCommand("DELETE FROM laboratoryrequest WHERE EntryId = @entryId AND PatientId COLLATE BINARY = @patientId;", connection, transaction))
        {
            delete.Parameters.Add("@entryId", SqliteType.Integer).Value = entryId;
            delete.Parameters.Add("@patientId", SqliteType.Text).Value = patientId;
            if (await delete.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("The laboratory entry changed. Reload before deleting.");
        }
        await AuditService.RecordAsync(connection, transaction, actorId, "LaboratoryEntryDeleted", entryId: entryId,
            details: $"Patient ID: {patientId}; Patient name: {patientName}");
        // The stored report edits belong to the deleted request, so they go with it.
        await ReportDocumentService.DeleteAsync(connection, transaction, entryId);
        await transaction.CommitAsync();
    }

    public static async Task UpdateReleasedAsync(int actorId, int entryId, DateTime? expectedReleased, DateTime newReleased, string expectedRevision)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        var (entry, _) = await ReadSavedEntryAsync(connection, transaction, entryId);
        if (!string.Equals(expectedRevision, entry.ResultsRevision, StringComparison.Ordinal))
            throw new InvalidOperationException("The laboratory entry changed. Reload and review the latest results before releasing it.");
        var received = entry.DateTimeReceived;
        var currentReleased = entry.DateTimeReleased;
        if (currentReleased != expectedReleased)
            throw new InvalidOperationException("The released date and time changed. Reload the entry before saving again.");
        if (newReleased == default || newReleased < received)
            throw new ArgumentException("Released date and time must be selected and must not be earlier than the received date and time.", nameof(newReleased));
        if (newReleased == currentReleased)
        {
            await transaction.CommitAsync();
            return;
        }

        using (var update = new SqliteCommand("""
            UPDATE laboratoryrequest SET DateTimeReleased = @released
            WHERE EntryId = @entryId AND @released >= DateTimeReceived
                AND ((@expected IS NULL AND DateTimeReleased IS NULL) OR DateTimeReleased = @expected);
            """, connection, transaction))
        {
            update.Parameters.Add("@entryId", SqliteType.Integer).Value = entryId;
            AddTimestamp(update, "@expected", expectedReleased);
            AddTimestamp(update, "@released", newReleased);
            if (await update.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("The laboratory entry changed. Reload the entry before saving again.");
        }
        await AuditService.RecordAsync(connection, transaction, actorId, "LaboratoryReleasedUpdated", entryId: entryId,
            details: "DateTimeReleased: before=" + (currentReleased?.ToString("O", CultureInfo.InvariantCulture) ?? "Not yet released")
                + "; after=" + newReleased.ToString("O", CultureInfo.InvariantCulture));
        await transaction.CommitAsync();
    }

    /// <summary>Call only after the local PDF was successfully generated.</summary>
    public static async Task RecordPdfAsync(int actorId, int entryId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.LaboratoryEntryConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        using (var exists = new SqliteCommand("SELECT EntryId FROM laboratoryrequest WHERE EntryId = @entryId;", connection, transaction))
        {
            exists.Parameters.Add("@entryId", SqliteType.Integer).Value = entryId;
            var existingId = await exists.ExecuteScalarAsync();
            if (existingId is null or DBNull || Convert.ToInt32(existingId) != entryId)
                throw new InvalidOperationException("The laboratory entry no longer exists.");
        }
        await AuditService.RecordAsync(connection, transaction, actorId, "LaboratoryPdfReprinted", entryId: entryId);
        await transaction.CommitAsync();
    }

    private static LabEntryRecord ReadEntry(SqliteDataReader reader) => new()
    {
        EntryId = Convert.ToInt32(reader.GetInt64(0)), PatientId = Text(reader, 1), PatientName = Text(reader, 2),
        FirstName = Text(reader, 3), MiddleName = Text(reader, 4), LastName = Text(reader, 5), Suffix = Text(reader, 6),
        LaboratoryCode = Text(reader, 7), PatientAddress = Text(reader, 8), DateOfBirth = reader.GetDateTime(9),
        Sex = Text(reader, 10), CivilStatus = Text(reader, 11), PhysicianId = Text(reader, 12),
        DateTimeReceived = reader.GetDateTime(13), DateTimeReleased = reader.IsDBNull(14) ? null : reader.GetDateTime(14),
        Specimen = Text(reader, 15), CreatedByUserId = Convert.ToInt32(reader.GetInt64(16)), EnteredByName = Text(reader, 17),
        EnteredByPrcLicenseNumber = Text(reader, 18), IsCreatorDeleted = reader.GetBoolean(19),
        PregnancyStatus = Text(reader, 20), EnteredByRoleName = Text(reader, 21)
    };

    private static LabSignatory ReadSignatory(SqliteDataReader reader) => new()
    {
        Role = Text(reader, 0), Name = Text(reader, 1), Signature = reader.IsDBNull(2) ? null : (byte[])reader.GetValue(2),
        UserId = reader.IsDBNull(3) ? null : reader.GetInt32(3), PrcLicenseNumber = Text(reader, 4),
        IsUserDeleted = reader.GetBoolean(5), UserRoleName = Text(reader, 6)
    };

    private static string Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? string.Empty : reader.GetString(ordinal);
    private static string EscapeLike(string search) => search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static void AddTimestamp(SqliteCommand command, string name, DateTime? value)
    {
        var parameter = command.Parameters.Add(name, SqliteType.Text);
        parameter.Value = (object?)value ?? DBNull.Value;
    }
}
