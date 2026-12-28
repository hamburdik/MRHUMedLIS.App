using System.Text.Json;
using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// Keeps the editable report documents. The custom field definitions of a report type are stored for the
/// template, so every later report of that type starts with them, while the edits of one request are stored
/// with that request, so its printed and exported reports stay reproducible. The saved laboratory rows are
/// never rewritten: a document only records what a user changed on top of them.
/// Reading a document is open to laboratory staff, so a printed report carries the stored edits for everyone;
/// only the active super.admin account may write one.
/// </summary>
public static class ReportDocumentService
{
    private const string TemplateKeyPrefix = "ReportTemplate:";
    private const string DocumentKeyPrefix = "ReportDocument:";
    private const string ReportEditingOperation = "edit the fields of a laboratory report";

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public static string Serialize(ReportDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return JsonSerializer.Serialize(document, Options);
    }

    public static ReportDocument? Deserialize(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try { return JsonSerializer.Deserialize<ReportDocument>(payload, Options); }
        catch (JsonException) { return null; }
    }

    public static string SerializeTemplate(IEnumerable<CustomFieldDef> definitions) =>
        JsonSerializer.Serialize(definitions.ToList(), Options);

    public static List<CustomFieldDef> DeserializeTemplate(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return [];
        try { return JsonSerializer.Deserialize<List<CustomFieldDef>>(payload, Options) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>
    /// The document of one laboratory request: the saved values first, then the stored edits on top of them.
    /// A request without a stored document gets the saved values alone. The header lines start from the letterhead
    /// this workstation renamed, so a report prints the same header the request page shows.
    /// </summary>
    public static async Task<ReportDocument> LoadAsync(int actorId, LabEntryRecord entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var document = ReportFieldCatalog.CreateBase(entry, await RequestFieldSettingsService.ReadLetterheadAsync());
        var payload = await ReadAsync(actorId, DocumentKeyPrefix + entry.EntryId);
        var stored = Deserialize(payload);
        if (stored is null)
        {
            var template = await LoadTemplateAsync(actorId, entry.LaboratoryCode);
            document.CustomFieldDefs = template;
            return document;
        }
        document.BuiltInOverrides = new Dictionary<string, string>(stored.BuiltInOverrides, StringComparer.Ordinal);
        document.CustomFieldValues = new Dictionary<string, string>(stored.CustomFieldValues, StringComparer.Ordinal);
        document.CustomFieldDefs = stored.CustomFieldDefs.Count > 0
            ? stored.CustomFieldDefs
            : await LoadTemplateAsync(actorId, entry.LaboratoryCode);
        if (stored.TableRows.Count > 0) document.TableRows = stored.TableRows;
        document.Signatories.Overrides = new Dictionary<string, string>(stored.Signatories.Overrides, StringComparer.Ordinal);
        document.AutoFlagging = stored.AutoFlagging;
        document.FieldStyles = new Dictionary<string, ReportFieldStyle>(stored.FieldStyles, StringComparer.Ordinal);
        document.CaptionTexts = new Dictionary<string, string>(stored.CaptionTexts, StringComparer.Ordinal);
        // The overflow marker is a measurement of the printed sheet, so an unrecognisable one is simply remeasured.
        document.HalfSheetFrom = stored.HalfSheetFrom.Length > 60 ? string.Empty : stored.HalfSheetFrom;
        return document;
    }

    /// <summary>Stores the edits of one laboratory request. The saved result rows stay untouched.</summary>
    public static async Task SaveAsync(int actorId, ReportDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var error = Validate(document);
        if (error is not null) throw new ArgumentException(error, nameof(document));
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeSuperAdminAsync(connection, transaction, actorId, ReportEditingOperation);
        await WriteAsync(connection, transaction, DocumentKeyPrefix + document.RecordId, Serialize(document));
        await AuditService.RecordAsync(connection, transaction, actorId, "LaboratoryReportDocumentUpdated",
            entryId: document.RecordId,
            details: $"Report document saved for {document.TemplateId}: {document.OverrideCount} edited field(s), " +
                $"{document.StyledFieldCount} restyled field(s), {document.CaptionEditCount} reworded caption(s), " +
                $"{document.CustomFieldDefs.Count} custom field(s), {document.TableRows.Count} table row(s).");
        await transaction.CommitAsync();
    }

    /// <summary>The custom field definitions stored for one report type.</summary>
    public static async Task<List<CustomFieldDef>> LoadTemplateAsync(int actorId, string templateId)
    {
        var payload = await ReadAsync(actorId, TemplateKeyPrefix + (templateId ?? string.Empty));
        return DeserializeTemplate(payload);
    }

    /// <summary>Stores the custom field definitions of one report type, so later reports start with them.</summary>
    public static async Task SaveTemplateAsync(int actorId, string templateId, IReadOnlyList<CustomFieldDef> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        if (string.IsNullOrWhiteSpace(templateId)) throw new ArgumentException("Choose a report type.", nameof(templateId));
        var error = ValidateDefinitions(definitions);
        if (error is not null) throw new ArgumentException(error, nameof(definitions));
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeSuperAdminAsync(connection, transaction, actorId, ReportEditingOperation);
        await WriteAsync(connection, transaction, TemplateKeyPrefix + templateId, SerializeTemplate(definitions));
        await AuditService.RecordAsync(connection, transaction, actorId, "LaboratoryReportTemplateUpdated",
            details: $"Custom fields for {templateId}: {string.Join(", ", definitions.Select(definition => definition.Label))}");
        await transaction.CommitAsync();
    }

    /// <summary>Removes the stored document of a deleted laboratory request.</summary>
    public static async Task DeleteAsync(int actorId, int entryId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        await DeleteAsync(connection, transaction, entryId);
        await transaction.CommitAsync();
    }

    /// <summary>Removes the stored document inside the caller's transaction, so it leaves no orphan behind.</summary>
    internal static async Task DeleteAsync(SqliteConnection connection, SqliteTransaction transaction, int entryId)
    {
        using var command = new SqliteCommand("DELETE FROM ApplicationSettings WHERE SettingKey = @key;", connection, transaction);
        command.Parameters.Add("@key", SqliteType.Text).Value = DocumentKeyPrefix + entryId;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>The reason a document cannot be stored, or null when it is valid.</summary>
    public static string? Validate(ReportDocument document)
    {
        var error = ValidateDefinitions(document.CustomFieldDefs);
        if (error is not null) return error;
        foreach (var definition in document.CustomFieldDefs)
        {
            var value = document.CustomValue(definition);
            if (value.Length > CustomFieldDef.MaxValueLength)
                return $"The value of {definition.Label} may contain up to {CustomFieldDef.MaxValueLength} characters.";
            if (definition.Required && string.IsNullOrWhiteSpace(value))
                return $"{definition.Label} is required.";
            if (definition.Type == CustomFieldTypes.Select && value.Length > 0
                && !definition.Options.Contains(value, StringComparer.Ordinal))
                return $"{definition.Label} must be one of its listed choices.";
        }
        foreach (var (key, value) in document.BuiltInOverrides)
            if (value.Length > CustomFieldDef.MaxValueLength)
                return $"The value of {key} may contain up to {CustomFieldDef.MaxValueLength} characters.";
        foreach (var row in document.TableRows)
        {
            if (row.Test.Length > 200 || row.Result.Length > 200 || row.ReferenceRange.Length > 1000)
                return "A test row exceeds its field length limit.";
            if (row.Flag.Length > 10) return "A flag may contain up to 10 characters.";
        }
        // A style is the one part of a document whose value ends up in the sheet's own declarations, so only the
        // fonts, sizes and colours the drawer offers may be stored.
        foreach (var (key, style) in document.FieldStyles)
        {
            if (key.Length > 120) return "A styled field is named too long to store.";
            var styleError = style.Validate();
            if (styleError is not null) return $"The text style of {key} cannot print: {styleError}";
        }
        if (document.HalfSheetFrom.Length > 60) return "The half-sheet marker of the report is not usable.";
        // A caption is the sheet's own wording, so only a caption the sheet prints may be reworded, and only as far
        // as the room the sheet lays out for a label.
        foreach (var (key, text) in document.CaptionTexts)
        {
            if (!ReportLabelStyles.IsLabel(key) || key.Length > 120) return "A reworded caption is not one the sheet prints.";
            if (text.Length > ReportDocument.MaxCaptionLength)
                return $"The wording of {key} may contain up to {ReportDocument.MaxCaptionLength} characters.";
        }
        return null;
    }

    /// <summary>The reason a set of custom field definitions cannot be used, or null when it is valid.</summary>
    public static string? ValidateDefinitions(IReadOnlyList<CustomFieldDef> definitions)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
        {
            var error = definition.Validate();
            if (error is not null) return error;
            if (!keys.Add(definition.Key)) return $"Two custom fields use the key {definition.Key}.";
        }
        return null;
    }

    private static async Task<string?> ReadAsync(int actorId, string key)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        using var command = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;", connection, transaction);
        command.Parameters.Add("@key", SqliteType.Text).Value = key;
        var value = await command.ExecuteScalarAsync() as string;
        await transaction.CommitAsync();
        return value;
    }

    private static async Task WriteAsync(SqliteConnection connection, SqliteTransaction transaction, string key, string value)
    {
        using var command = new SqliteCommand("""
            INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @value)
            ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
            """, connection, transaction);
        command.Parameters.Add("@key", SqliteType.Text).Value = key;
        command.Parameters.Add("@value", SqliteType.Text).Value = value;
        await command.ExecuteNonQueryAsync();
    }
}
