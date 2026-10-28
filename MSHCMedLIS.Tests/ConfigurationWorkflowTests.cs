using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

public static class ConfigurationWorkflowTests
{
    public static async Task<int> RunAsync()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Protected database keys require Windows.");
        var directory = Path.Combine(Path.GetTempPath(), "MSHCConfig_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(directory, Path.GetRelativePath(AppContext.BaseDirectory, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
            var data = Path.Combine(directory, "Data");
            Directory.CreateDirectory(data);
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var bytes = Encoding.UTF8.GetBytes(password);
            try { File.WriteAllBytes(Path.Combine(data, "database-key.bin"), ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser)); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            await File.WriteAllTextAsync(Path.Combine(directory, "appsettings.json"), JsonSerializer.Serialize(new
            {
                ConnectionStrings = new { Default = "Data Source=shared.db", LaboratoryEntry = "Data Source=shared.db" },
                Database = new { Directory = "ignored-by-environment", KeyFile = "database-key.bin" }
            }));
            Process StartChild(string mode)
            {
                var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"))
                {
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                start.Environment["MSHCMEDLIS_DATA_DIRECTORY"] = data;
                start.ArgumentList.Add(Path.Combine(directory, Path.GetFileName(Assembly.GetExecutingAssembly().Location)));
                start.ArgumentList.Add(mode);
                return Process.Start(start)!;
            }
            using var process = StartChild("--read-configuration");
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new TestFailure("Encrypted database configuration did not load: " + await errors);
            var values = (await output).Trim().Split('|');
            if (values.Length != 2) throw new TestFailure("Missing logical connection settings.");
            foreach (var value in values)
            {
                var settings = new SqliteConnectionStringBuilder(value);
                if (settings.DataSource != Path.Combine(data, "shared.db") || settings.ForeignKeys != true || settings.Password.Length != 0)
                    throw new TestFailure("Configuration must resolve the shared database, enable foreign keys, and redact the encryption password.");
            }
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "shared.db"), Password = password, Pooling = false }.ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Users WHERE Username='mshc_db';";
            if (Convert.ToInt32(command.ExecuteScalar()) != 1) throw new TestFailure("Configuration startup did not initialize the database.");
            Console.WriteLine("PASS database-only configuration resolves and initializes the shared encrypted database without exposing the key.");
            using (var sql = StartChild("--sql"))
            {
                var literal = "literal'; DROP TABLE Users; --";
                await sql.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    Sql = "CREATE TABLE SmokeValue (Value TEXT); INSERT INTO SmokeValue VALUES (@value); SELECT 1; SELECT Value FROM SmokeValue;",
                    Parameters = new Dictionary<string, object?> { ["@value"] = literal }
                }));
                sql.StandardInput.Close();
                var result = sql.StandardOutput.ReadToEndAsync();
                var error = sql.StandardError.ReadToEndAsync();
                await sql.WaitForExitAsync();
                if (sql.ExitCode != 0 || JsonSerializer.Deserialize<string>(await result) != literal)
                    throw new TestFailure("SQLite command mode must bind literal parameters and return the last scalar: " + await error);
            }
            using (var invalid = StartChild("--sql"))
            {
                await invalid.StandardInput.WriteLineAsync("{\"Sql\":\"SELECT MissingColumn FROM Users;\"}");
                invalid.StandardInput.Close();
                var error = invalid.StandardError.ReadToEndAsync();
                await invalid.WaitForExitAsync();
                var message = await error;
                if (invalid.ExitCode != 1 || !message.Contains("MissingColumn") || message.Contains(password))
                    throw new TestFailure("Invalid SQL must fail without exposing the database key.");
            }
            using (var holder = StartChild("--hold-write-lock"))
            {
                try
                {
                    var ready = await holder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    if (ready != "READY") throw new TestFailure("SQLite lock holder did not signal readiness.");
                    using (var startup = StartChild("--read-configuration"))
                    {
                        var error = startup.StandardError.ReadToEndAsync();
                        await startup.WaitForExitAsync();
                        if (startup.ExitCode != 0)
                            throw new TestFailure("Existing database startup must not reserve the writer: " + await error);
                    }
                    using var blocked = new SqliteConnection(new SqliteConnectionStringBuilder(connection.ConnectionString) { DefaultTimeout = 1 }.ConnectionString);
                    blocked.Open();
                    try
                    {
                        using var transaction = blocked.BeginTransaction(deferred: false);
                        throw new TestFailure("Lock holder did not reserve the SQLite writer.");
                    }
                    catch (SqliteException error) when (error.SqliteErrorCode == 5) { }
                }
                finally
                {
                    if (!holder.HasExited) await holder.StandardInput.WriteLineAsync();
                    await holder.WaitForExitAsync();
                }
                if (holder.ExitCode != 0) throw new TestFailure("SQLite lock holder did not release cleanly.");
            }
            using (var released = connection.BeginTransaction(deferred: false)) released.Rollback();
            Console.WriteLine("PASS SQLite smoke commands bind parameters, report safe errors, and acquire/release a real writer lock.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FAIL " + error.Message); return 1; }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(directory, recursive: true); }
    }
}
