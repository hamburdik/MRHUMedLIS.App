using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Data.Sqlite;

namespace MRHUMedLIS.App.Services;

/// <summary>Vendor-only data exports, not database/key restoration backups.</summary>
public static class BackupService
{
    private const int ExcelRows = 1_048_576;
    private const int ExcelCellCharacters = 32_767;
    private const int SignatureChunkBytes = 22_500; // A multiple of three: exactly 30,000 Base64 characters.
    private const string ActivitySql = """
        SELECT Id, ActorUserId, ActorUsername, Action, TargetUserId, EntryId, Details, CreatedAt
        FROM ActivityLog
        """;

    private sealed record ExportSheet(string Name, string CountSql, string Sql);

    // Explicit allowlists: never SELECT * from an account or recovery table.
    private static readonly ExportSheet[] UserSheets =
    [
        new("Users", "SELECT COUNT(*) FROM Users;", """
            SELECT u.Id, u.Username, u.FirstName, u.MiddleName, u.LastName, u.EmailAddress,
                u.RoleId, r.RoleName, u.AccountStatus, u.CreatedAt, u.UpdatedAt, u.PrcLicenseNumber
            FROM Users AS u LEFT JOIN Roles AS r ON r.RoleId = u.RoleId ORDER BY u.Id;
            """),
        new("Roles", "SELECT COUNT(*) FROM Roles;", "SELECT RoleId, RoleName FROM Roles ORDER BY RoleId;"),
        new("ActivityLog", "SELECT COUNT(*) FROM ActivityLog;", ActivitySql + " ORDER BY Id;"),
        new("DeletedUserAttribution", "SELECT COUNT(*) FROM DeletedUserAttribution;", """
            SELECT UserId, FullName, PrcLicenseNumber, RoleName FROM DeletedUserAttribution ORDER BY UserId;
            """)
    ];

    private static readonly ExportSheet[] LaboratorySheets =
    [
        new("LaboratoryRequests", "SELECT COUNT(*) FROM laboratoryrequest;", """
            SELECT r.EntryId, r.PatientId, r.PatientName, r.PatientAddress, r.DateOfBirth,
                r.Sex, r.PregnancyStatus, r.CivilStatus, r.PhysicianId, r.DateTimeReceived, r.DateTimeReleased,
                r.Specimen, r.CreatedByUserId, r.CreatedAt, r.FirstName, r.MiddleName, r.LastName,
                r.Suffix, r.LaboratoryCode, r.SerialNumber, r.SubmissionId, r.PayloadHash,
                CASE WHEN u.Id IS NULL THEN COALESCE(d.FullName, '') ELSE
                    trim(u.FirstName || ' ' || COALESCE(NULLIF(trim(u.MiddleName), '') || ' ', '') || u.LastName)
                END AS CreatedByName,
                COALESCE(u.PrcLicenseNumber, d.PrcLicenseNumber, '') AS CreatedByPrcLicenseNumber
            FROM laboratoryrequest AS r
            LEFT JOIN Users AS u ON u.Id = r.CreatedByUserId
            LEFT JOIN DeletedUserAttribution AS d ON d.UserId = r.CreatedByUserId
            ORDER BY r.EntryId;
            """),
        new("LaboratoryResults", "SELECT COUNT(*) FROM LaboratoryRequestResult;", """
            SELECT EntryId, RowNumber, Section, Test, Result, Unit, ReferenceRange,
                LowerLimit, UpperLimit, Description, AfbField
            FROM LaboratoryRequestResult ORDER BY EntryId, RowNumber;
            """),
        new("Signatories", "SELECT COUNT(*) FROM LaboratoryRequestSignatory;", """
            SELECT s.EntryId, s.Role, s.Name, s.UserId,
                COALESCE(u.PrcLicenseNumber, d.PrcLicenseNumber, '') AS PrcLicenseNumber,
                s.UpdatedByUserId, s.UpdatedAt,
                CASE WHEN s.Signature IS NULL THEN 1 ELSE 0 END AS SignatureIsNull,
                length(s.Signature) AS SignatureByteLength,
                CASE WHEN s.Signature IS NULL THEN 0 ELSE (length(s.Signature) + 22499) / 22500 END AS SignatureChunkCount,
                CASE WHEN u.Id IS NULL THEN COALESCE(d.FullName, '') ELSE
                    trim(u.FirstName || ' ' || COALESCE(NULLIF(trim(u.MiddleName), '') || ' ', '') || u.LastName)
                END AS LinkedUserName
            FROM LaboratoryRequestSignatory AS s
            LEFT JOIN Users AS u ON u.Id = s.UserId
            LEFT JOIN DeletedUserAttribution AS d ON d.UserId = s.UserId
            ORDER BY s.EntryId, s.Role;
            """),
        new("SignatureData", """
            SELECT COALESCE(SUM((length(Signature) + 22499) / 22500), 0) FROM LaboratoryRequestSignatory;
            """, """
            SELECT EntryId, Role, Signature FROM LaboratoryRequestSignatory
            WHERE Signature IS NOT NULL AND length(Signature) > 0 ORDER BY EntryId, Role;
            """),
        new("LaboratoryRequestSerial", "SELECT COUNT(*) FROM LaboratoryRequestSerial;", """
            SELECT LaboratoryCode, CreatedByUserId, LastSerial
            FROM LaboratoryRequestSerial ORDER BY LaboratoryCode, CreatedByUserId;
            """),
        new("LaboratoryActivity", "SELECT COUNT(*) FROM ActivityLog WHERE EntryId IS NOT NULL;",
            ActivitySql + " WHERE EntryId IS NOT NULL ORDER BY Id;")
    ];

    public static Task ExportLaboratoryAsync(int actorId, string destination) =>
        ExportAsync(actorId, destination, LaboratorySheets, "LaboratoryDataExported", "export the saved laboratory data");

    public static Task ExportUsersAsync(int actorId, string destination) =>
        ExportAsync(actorId, destination, UserSheets, "UserDataExported", "export the saved accounts and activity log");

    private static async Task ExportAsync(int actorId, string destination, ExportSheet[] sheets, string action, string operation)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        // The immediate transaction pins one snapshot and prevents privilege/data changes until audit commit.
        using var transaction = connection.BeginTransaction(deferred: false);
        await AuditService.AuthorizeSuperAdminAsync(connection, transaction, actorId, operation);
        var target = ValidateWorkbookDestination(destination);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, ".mrhu-export-" + Guid.NewGuid().ToString("N") + ".tmp");
        var ownsTemporary = false;
        var published = false;
        try
        {
            foreach (var sheet in sheets)
            {
                using var count = new SqliteCommand(sheet.CountSql, connection, transaction);
                var rows = Convert.ToInt64(await count.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
                ValidateRowCount(sheet.Name, rows);
            }
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemporary = true;
                using (var workbook = new Workbook(stream))
                {
                    foreach (var sheet in sheets)
                    {
                        using var command = new SqliteCommand(sheet.Sql, connection, transaction);
                        using var reader = await command.ExecuteReaderAsync();
                        if (sheet.Name == "SignatureData")
                            await WriteSignaturesAsync(workbook, reader);
                        else
                        {
                            using var writer = workbook.CreateSheet(sheet.Name,
                                Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray());
                            while (await reader.ReadAsync())
                            {
                                var values = new string?[reader.FieldCount];
                                for (var i = 0; i < values.Length; i++)
                                    values[i] = reader.IsDBNull(i) ? null : AsText(reader.GetValue(i));
                                writer.Row(values);
                            }
                        }
                    }
                }
                stream.Flush(flushToDisk: true);
            }
            // Same-directory rename publishes only a complete ZIP and never replaces an existing destination.
            File.Move(temporary, target, overwrite: false);
            ownsTemporary = false;
            published = true;
            // Audit AFTER publication, but before commit. A failure removes only this operation's output.
            await AuditService.RecordAsync(connection, transaction, actorId, action);
            await transaction.CommitAsync();
        }
        catch (Exception error)
        {
            try
            {
                if (published) File.Delete(target);
                if (ownsTemporary) File.Delete(temporary);
            }
            catch (Exception cleanup)
            {
                throw new AggregateException("Export failed and its newly created file could not be removed. No success was recorded.", error, cleanup);
            }
            throw;
        }
    }

    private static async Task WriteSignaturesAsync(Workbook workbook, SqliteDataReader reader)
    {
        using var writer = workbook.CreateSheet("SignatureData", ["EntryId", "Role", "ChunkNumber", "Base64"]);
        var buffer = new byte[SignatureChunkBytes];
        while (await reader.ReadAsync())
        {
            var id = AsText(reader.GetValue(0));
            var role = reader.GetString(1);
            using var blob = reader.GetStream(2);
            var chunk = 0;
            int length;
            while ((length = await blob.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false)) != 0)
                writer.Row([id, role, (++chunk).ToString(CultureInfo.InvariantCulture), Convert.ToBase64String(buffer, 0, length)]);
        }
    }

    public static async Task<string> CopySetupFilesAsync(int actorId, string destinationDirectory)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        // Raw data and the setup copy leave the whole workstation to one account, so the vendor identity alone may take them.
        await AuditService.AuthorizeSuperAdminAsync(connection, transaction, actorId, "copy the setup files of this workstation");
        var parent = ExistingDirectory(destinationDirectory);
        var scriptSource = Path.Combine(AppContext.BaseDirectory, "Database", "SetupDatabase.ps1");
        if (!File.Exists(scriptSource)) throw new FileNotFoundException("The deployed Database/SetupDatabase.ps1 was not found.", scriptSource);
        var token = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(parent, ".mrhu-setup-" + token + ".tmp");
        var target = Path.Combine(parent, "MRHUMedLIS-Setup-" + token);
        if (Directory.Exists(staging) || File.Exists(staging) || Directory.Exists(target) || File.Exists(target))
            throw new IOException("The setup export destination already exists. Please try again.");
        var folderOwned = false;
        var databaseFolderOwned = false;
        var scriptOwned = false;
        var configOwned = false;
        var published = false;
        try
        {
            Directory.CreateDirectory(staging);
            folderOwned = true;
            Directory.CreateDirectory(Path.Combine(staging, "Database"));
            databaseFolderOwned = true;
            // Only the approved deployed script is copied. Never execute it or enumerate the active data folder.
            using (var source = File.OpenRead(scriptSource))
            using (var output = new FileStream(Path.Combine(staging, "Database", "SetupDatabase.ps1"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                scriptOwned = true;
                await source.CopyToAsync(output);
                output.Flush(flushToDisk: true);
            }
            using (var output = new FileStream(Path.Combine(staging, "appsettings.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                configOwned = true;
                // Generate the portable, safe application defaults; do not copy deployment credentials or AppConfig's decrypted connection strings.
                await JsonSerializer.SerializeAsync(output, new
                {
                    ConnectionStrings = new
                    {
                        Default = "Data Source=MRHUMedLIS.db;Foreign Keys=True;Default Timeout=15;Pooling=True",
                        LaboratoryEntry = "Data Source=MRHUMedLIS.db;Foreign Keys=True;Default Timeout=15;Pooling=True"
                    },
                    Database = new { Directory = "%LOCALAPPDATA%/MRHUMedLIS", KeyFile = "database-key.bin" }
                }, new JsonSerializerOptions { WriteIndented = true });
                output.Flush(flushToDisk: true);
            }
            Directory.Move(staging, target);
            published = true;
            await AuditService.RecordAsync(connection, transaction, actorId, "SetupFilesExported");
            await transaction.CommitAsync();
            return target;
        }
        catch (Exception error)
        {
            try
            {
                var owned = published ? target : staging;
                if (scriptOwned) File.Delete(Path.Combine(owned, "Database", "SetupDatabase.ps1"));
                if (configOwned) File.Delete(Path.Combine(owned, "appsettings.json"));
                if (databaseFolderOwned) Directory.Delete(Path.Combine(owned, "Database"));
                if (folderOwned) Directory.Delete(owned); // Never recursively delete someone else's files.
            }
            catch (Exception cleanup)
            {
                throw new AggregateException("Setup export failed and its newly created files could not be removed. No success was recorded.", error, cleanup);
            }
            throw;
        }
    }

    private static string ExistingDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var fullPath = Path.GetFullPath(directory);
        if (!Directory.Exists(fullPath)) throw new DirectoryNotFoundException("The export destination directory must already exist.");
        return fullPath;
    }

    private static string ValidateWorkbookDestination(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var fullPath = Path.GetFullPath(destination);
        if (!string.Equals(Path.GetExtension(fullPath), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a file with the .xlsx extension.", nameof(destination));
        ExistingDirectory(Path.GetDirectoryName(fullPath)!);
        if (File.Exists(fullPath) || Directory.Exists(fullPath)) throw new IOException("The export destination already exists; it will not be overwritten.");
        return fullPath;
    }

    private static string AsText(object value) => value switch
    {
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        float number => number.ToString("R", CultureInfo.InvariantCulture),
        byte[] => throw new InvalidOperationException("Binary data must be exported using the SignatureData sheet."),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };

    private static void ValidateRowCount(string sheet, long dataRows)
    {
        if (dataRows >= ExcelRows)
            throw new InvalidOperationException($"Worksheet '{sheet}' exceeds Excel's {ExcelRows:N0}-row limit (including its header). Export was not published.");
    }

    private sealed class Workbook : IDisposable
    {
        internal const string Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private const string DocumentRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
        private const string ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
        private readonly ZipArchive _archive;
        private readonly List<string> _names = [];

        public Workbook(Stream stream) => _archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);

        private XmlWriter Xml(string path) => XmlWriter.Create(_archive.CreateEntry(path, CompressionLevel.Fastest).Open(),
            new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = true, CheckCharacters = true, NewLineHandling = NewLineHandling.Entitize });

        public Worksheet CreateSheet(string name, string[] headers)
        {
            _names.Add(name);
            return new Worksheet(Xml($"xl/worksheets/sheet{_names.Count}.xml"), name, headers);
        }

        public void Dispose()
        {
            try
            {
                using (var xml = Xml("xl/workbook.xml"))
                {
                    xml.WriteStartElement("workbook", Spreadsheet);
                    xml.WriteAttributeString("xmlns", "r", null, DocumentRelationships);
                    xml.WriteStartElement("bookViews", Spreadsheet);
                    xml.WriteStartElement("workbookView", Spreadsheet);
                    xml.WriteEndElement();
                    xml.WriteEndElement();
                    xml.WriteStartElement("sheets", Spreadsheet);
                    for (var i = 0; i < _names.Count; i++)
                    {
                        xml.WriteStartElement("sheet", Spreadsheet);
                        xml.WriteAttributeString("name", _names[i]);
                        xml.WriteAttributeString("sheetId", (i + 1).ToString(CultureInfo.InvariantCulture));
                        xml.WriteAttributeString("r", "id", DocumentRelationships, "rId" + (i + 1));
                        xml.WriteEndElement();
                    }
                    xml.WriteEndElement();
                    xml.WriteEndElement();
                }
                using (var xml = Xml("_rels/.rels"))
                {
                    xml.WriteStartElement("Relationships", PackageRelationships);
                    Relationship(xml, "rId1", "officeDocument", "xl/workbook.xml");
                    xml.WriteEndElement();
                }
                using (var xml = Xml("xl/_rels/workbook.xml.rels"))
                {
                    xml.WriteStartElement("Relationships", PackageRelationships);
                    for (var i = 1; i <= _names.Count; i++)
                        Relationship(xml, "rId" + i, "worksheet", $"worksheets/sheet{i}.xml");
                    xml.WriteEndElement();
                }
                using (var xml = Xml("[Content_Types].xml"))
                {
                    xml.WriteStartElement("Types", ContentTypes);
                    xml.WriteStartElement("Default", ContentTypes);
                    xml.WriteAttributeString("Extension", "rels");
                    xml.WriteAttributeString("ContentType", "application/vnd.openxmlformats-package.relationships+xml");
                    xml.WriteEndElement();
                    xml.WriteStartElement("Default", ContentTypes);
                    xml.WriteAttributeString("Extension", "xml");
                    xml.WriteAttributeString("ContentType", "application/xml");
                    xml.WriteEndElement();
                    ContentType(xml, "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
                    for (var i = 1; i <= _names.Count; i++)
                        ContentType(xml, $"/xl/worksheets/sheet{i}.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
                    xml.WriteEndElement();
                }
            }
            finally { _archive.Dispose(); }
        }

        private static void Relationship(XmlWriter xml, string id, string type, string target)
        {
            xml.WriteStartElement("Relationship", PackageRelationships);
            xml.WriteAttributeString("Id", id);
            xml.WriteAttributeString("Type", DocumentRelationships + "/" + type);
            xml.WriteAttributeString("Target", target);
            xml.WriteEndElement();
        }

        private static void ContentType(XmlWriter xml, string path, string type)
        {
            xml.WriteStartElement("Override", ContentTypes);
            xml.WriteAttributeString("PartName", path);
            xml.WriteAttributeString("ContentType", type);
            xml.WriteEndElement();
        }
    }

    private sealed class Worksheet : IDisposable
    {
        private readonly XmlWriter _xml;
        private readonly string _name;
        private readonly string[] _columns;
        private int _row;
        private static readonly Regex EscapedCharacter = new("_(?=x[0-9a-fA-F]{4}_)", RegexOptions.CultureInvariant);

        public Worksheet(XmlWriter xml, string name, string[] headers)
        {
            _xml = xml;
            _name = name;
            _columns = Enumerable.Range(1, headers.Length).Select(ColumnName).ToArray();
            xml.WriteStartElement("worksheet", Workbook.Spreadsheet);
            xml.WriteStartElement("sheetViews", Workbook.Spreadsheet);
            xml.WriteStartElement("sheetView", Workbook.Spreadsheet);
            xml.WriteAttributeString("workbookViewId", "0");
            xml.WriteStartElement("pane", Workbook.Spreadsheet);
            xml.WriteAttributeString("ySplit", "1");
            xml.WriteAttributeString("topLeftCell", "A2");
            xml.WriteAttributeString("activePane", "bottomLeft");
            xml.WriteAttributeString("state", "frozen");
            xml.WriteEndElement();
            xml.WriteEndElement();
            xml.WriteEndElement();
            xml.WriteStartElement("cols", Workbook.Spreadsheet);
            xml.WriteStartElement("col", Workbook.Spreadsheet);
            xml.WriteAttributeString("min", "1");
            xml.WriteAttributeString("max", headers.Length.ToString(CultureInfo.InvariantCulture));
            xml.WriteAttributeString("width", "24");
            xml.WriteAttributeString("customWidth", "1");
            xml.WriteEndElement();
            xml.WriteEndElement();
            xml.WriteStartElement("sheetData", Workbook.Spreadsheet);
            Row(headers);
        }

        public void Row(string?[] values)
        {
            ValidateRowCount(_name, _row);
            _row++;
            _xml.WriteStartElement("row", Workbook.Spreadsheet);
            var row = _row.ToString(CultureInfo.InvariantCulture);
            _xml.WriteAttributeString("r", row);
            for (var i = 0; i < values.Length; i++)
            {
                var text = values[i];
                if (text?.Length > ExcelCellCharacters)
                    throw new InvalidOperationException($"Worksheet '{_name}', cell {_columns[i]}{row} exceeds Excel's 32,767-character cell limit. Export was not published.");
                _xml.WriteStartElement("c", Workbook.Spreadsheet);
                _xml.WriteAttributeString("r", _columns[i] + row);
                if (text is not null)
                {
                    // Even IDs and numbers are text: no formula execution, leading-zero loss or Excel 15-digit rounding.
                    _xml.WriteAttributeString("t", "inlineStr");
                    _xml.WriteStartElement("is", Workbook.Spreadsheet);
                    _xml.WriteStartElement("t", Workbook.Spreadsheet);
                    _xml.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
                    _xml.WriteString(EncodeText(text));
                    _xml.WriteEndElement();
                    _xml.WriteEndElement();
                }
                _xml.WriteEndElement();
            }
            _xml.WriteEndElement();
        }

        private static string EncodeText(string text)
        {
            // Escape the leading underscore only: adjacent escape-like text can share a trailing underscore.
            text = EscapedCharacter.Replace(text, "_x005F_");
            var encoded = new StringBuilder(text.Length);
            foreach (var character in text)
                if ((character < ' ' && character is not ('\t' or '\n')) || character is '\uFFFE' or '\uFFFF')
                    encoded.Append("_x").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture)).Append('_');
                else encoded.Append(character);
            return encoded.ToString();
        }

        private static string ColumnName(int index)
        {
            var name = "";
            while (index > 0) { index--; name = (char)('A' + index % 26) + name; index /= 26; }
            return name;
        }

        public void Dispose()
        {
            try
            {
                // If writing failed, XmlWriter.Dispose closes the incomplete temporary document; it is never published.
                _xml.WriteEndElement();
                _xml.WriteStartElement("autoFilter", Workbook.Spreadsheet);
                _xml.WriteAttributeString("ref", $"A1:{_columns[^1]}{_row.ToString(CultureInfo.InvariantCulture)}");
                _xml.WriteEndElement();
                _xml.WriteEndElement();
            }
            finally { _xml.Dispose(); }
        }
    }
}
