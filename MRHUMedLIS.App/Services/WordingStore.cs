using Microsoft.Data.Sqlite;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

/// <summary>
/// The storage every renameable wording shares: one row per renamed wording in the settings table under the prefix of
/// its own set, so a rename never touches a laboratory record, and a removed row makes the wording print what the
/// application was built with. Reads are open to anyone who may use the workstation, because a wording is only a
/// display name; writes belong to the vendor super.admin account alone, because they change what every operator of
/// this workstation reads.
/// </summary>
public static class WordingStore
{
    // A window takes its title before anything can be awaited, so the workstation's own overrides and typography are
    // read once and kept: the fifth window of a session costs no more database work than the first. This class is the
    // only writer of those rows, and every write drops the set it touched, so a rename reaches the next window built.
    private static readonly Dictionary<string, Dictionary<string, string>> WordingCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Dictionary<string, ReportFieldStyle>> StyleCache = new(StringComparer.Ordinal);
    private static readonly object CacheGate = new();

    /// <summary>
    /// Reads the overrides and the typography of one set before the first window is built, so the thread that paints the
    /// login page never waits on the database. The application start calls this away from the UI thread.
    /// </summary>
    public static void PrepareWorkstation(WordingSet set)
    {
        ReadWorkstation(set);
        if (set.CarriesStyles) ReadStylesWorkstation(set);
    }

    /// <summary>Drops what one set has cached, which is what lets a stored rename reach the windows built after it.</summary>
    private static void Forget(WordingSet set)
    {
        lock (CacheGate)
        {
            WordingCache.Remove(set.Prefix);
            StyleCache.Remove(set.Prefix);
        }
    }

    /// <summary>
    /// Drops every cached set. The application never needs this, because it stores wordings through the writers above,
    /// which each drop their own set. A tool that writes the settings rows behind this class' back calls it so the next
    /// window reads what the database actually holds.
    /// </summary>
    internal static void ForgetWorkstation()
    {
        lock (CacheGate)
        {
            WordingCache.Clear();
            StyleCache.Clear();
        }
    }

    /// <summary>The overrides one set carries for this workstation, keyed by wording. A wording that was never renamed is absent.</summary>
    public static async Task<Dictionary<string, string>> ReadAsync(WordingSet set, int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        var stored = await ReadStoredAsync(connection, transaction, set);
        await transaction.CommitAsync();
        return stored;
    }

    /// <summary>
    /// The overrides one set carries, read without an account. The login page and every window title must print the
    /// name of this clinic before anybody has signed in, and a wording row holds no patient data, so this read is
    /// deliberately open on the workstation that owns the settings table.
    /// </summary>
    public static async Task<Dictionary<string, string>> ReadWorkstationAsync(WordingSet set)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        var stored = await ReadStoredAsync(connection, transaction, set);
        await transaction.CommitAsync();
        return stored;
    }

    /// <summary>
    /// The same read for a window that is being built and cannot await, served from the rows this workstation last
    /// stored. A database that cannot be reached leaves the wordings designed into the application standing, or the ones
    /// last read, because a window always has to open; a failure is never cached, so the next window tries again.
    /// </summary>
    public static Dictionary<string, string> ReadWorkstation(WordingSet set)
    {
        lock (CacheGate) { if (WordingCache.TryGetValue(set.Prefix, out var known)) return new(known, StringComparer.Ordinal); }
        try
        {
            using var connection = SqliteDatabase.OpenConnection(AppConfig.ConnectionString);
            using var command = SelectCommand(connection, null, set);
            using var reader = command.ExecuteReader();
            var wordings = new Dictionary<string, string>(StringComparer.Ordinal);
            while (reader.Read())
            {
                var key = reader.GetString(0)[set.PrefixLength..];
                if (set.Find(key) is null) continue;
                wordings[key] = reader.GetString(1);
            }
            lock (CacheGate) WordingCache[set.Prefix] = new(wordings, StringComparer.Ordinal);
            return wordings;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Workstation wordings could not be read: {ex.Message}");
            lock (CacheGate)
            {
                return WordingCache.TryGetValue(set.Prefix, out var last)
                    ? new(last, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);
            }
        }
    }

    /// <summary>
    /// Stores the wordings a manager staged. A blank wording removes the row so the wording prints as designed, and a
    /// wording that already stands is left alone, so saving the same names twice writes and audits nothing.
    /// </summary>
    public static async Task<int> SaveAsync(WordingSet set, int actorId, IReadOnlyDictionary<string, string?> wordings,
        string operation, string action)
    {
        ArgumentNullException.ThrowIfNull(wordings);
        var staged = new List<(string Key, string Wording)>();
        foreach (var (key, value) in wordings)
        {
            var error = set.Validate(key, value);
            if (error is not null) throw new InvalidOperationException(error);
            staged.Add((key, WordingSet.Normalize(value)));
        }
        var changed = await AccountAdminService.WithAdministratorAsync(actorId, async (connection, transaction, _) =>
        {
            await AuditService.AuthorizeSuperAdminAsync(connection, transaction, actorId, operation);
            var stored = await ReadStoredAsync(connection, transaction, set);
            var applied = new List<string>();
            foreach (var (key, wording) in staged)
            {
                var had = stored.TryGetValue(key, out var previous);
                // A wording typed back into its designed text is a rename the operator took back, not a rename to store.
                var asDesigned = wording.Length == 0 || string.Equals(wording, set.Designed(key), StringComparison.Ordinal);
                if (asDesigned)
                {
                    if (!had) continue;
                    await WriteAsync(connection, transaction, set, key, string.Empty);
                    applied.Add(Describe(set, key, previous, string.Empty));
                    continue;
                }
                if (had && string.Equals(previous, wording, StringComparison.Ordinal)) continue;
                await WriteAsync(connection, transaction, set, key, wording);
                applied.Add(Describe(set, key, had ? previous : set.Designed(key), wording));
            }
            if (applied.Count == 0) return 0;
            await AuditService.RecordAsync(connection, transaction, actorId, action, details: Summarize(applied));
            return applied.Count;
        });
        Forget(set);
        return changed;
    }

    /// <summary>Removes the override of one wording, so it prints the wording the application was built with again.</summary>
    public static async Task<bool> ResetAsync(WordingSet set, int actorId, string key, string operation, string action)
    {
        if (set.Find(key) is null) throw new InvalidOperationException($"Unknown {set.Noun}.");
        var removed = await AccountAdminService.WithAdministratorAsync(actorId, async (connection, transaction, _) =>
        {
            await AuditService.AuthorizeSuperAdminAsync(connection, transaction, actorId, operation);
            using var command = new SqliteCommand("DELETE FROM ApplicationSettings WHERE SettingKey = @key;", connection, transaction);
            command.Parameters.Add("@key", SqliteType.Text).Value = set.SettingKey(key);
            var deleted = await command.ExecuteNonQueryAsync() > 0;
            if (deleted) await AuditService.RecordAsync(connection, transaction, actorId, action,
                details: set.Row(key) + " prints its designed wording again.");
            return deleted;
        });
        Forget(set);
        return removed;
    }

    /// <summary>
    /// Removes every override of one set, including a row an older build left behind. Returns how many wordings went
    /// back to their designed wording.
    /// </summary>
    public static Task<int> ResetAllAsync(WordingSet set, int actorId, string operation, string action) =>
        ResetStoredAsync(set, actorId, null, operation, action);

    /// <summary>
    /// Removes the overrides of the wordings one group names and leaves every other wording of that set standing, so a
    /// manager that files its wordings in sections resets the section an operator is looking at. The section is read
    /// from the catalog rather than from a key prefix, because a wording is not bound to the section it is filed under.
    /// </summary>
    public static Task<int> ResetGroupAsync(WordingSet set, int actorId, string group, string operation, string action)
    {
        if (!set.Groups.Any(entry => string.Equals(entry.Key, group, StringComparison.Ordinal)))
            throw new InvalidOperationException($"Unknown section of {set.Noun}.");
        return ResetStoredAsync(set, actorId, set.InGroup(group).Select(field => field.Key).ToList(), operation, action);
    }

    /// <summary>
    /// Removes the stored wordings of one set, or only the named ones, audited as one change. A stored row that the
    /// named list does not mention keeps printing, because the page reads it rather than this card.
    /// </summary>
    private static async Task<int> ResetStoredAsync(WordingSet set, int actorId, IReadOnlyList<string>? keys,
        string operation, string action)
    {
        var removed = await AccountAdminService.WithAdministratorAsync(actorId, async (connection, transaction, _) =>
        {
            await AuditService.AuthorizeSuperAdminAsync(connection, transaction, actorId, operation);
            var stored = await ReadStoredAsync(connection, transaction, set);
            var scoped = keys is null
                ? stored.Keys.ToList()
                : stored.Keys.Where(key => keys.Contains(key, StringComparer.Ordinal)).ToList();
            if (scoped.Count == 0) return 0;
            using var command = new SqliteCommand("DELETE FROM ApplicationSettings WHERE SettingKey = @key;", connection, transaction);
            var keyParameter = command.Parameters.Add("@key", SqliteType.Text);
            foreach (var key in scoped)
            {
                keyParameter.Value = set.SettingKey(key);
                await command.ExecuteNonQueryAsync();
            }
            await AuditService.RecordAsync(connection, transaction, actorId, action,
                details: Summarize(scoped.Select(set.Row).Select(row => row + " reset").ToList()));
            return scoped.Count;
        });
        Forget(set);
        return removed;
    }

    /// <summary>The typography this workstation chose for one set of wordings. A wording printed as designed is absent.</summary>
    public static async Task<Dictionary<string, ReportFieldStyle>> ReadStylesAsync(WordingSet set, int actorId)
    {
        using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
        using var transaction = connection.BeginTransaction(deferred: true);
        await AuditService.AuthorizeLaboratoryStaffAsync(connection, transaction, actorId);
        var styles = await ReadStylesStoredAsync(connection, transaction, set);
        await transaction.CommitAsync();
        return styles;
    }

    /// <summary>
    /// The same read for a window that is being built and cannot await, served from the typography this workstation last
    /// stored. A database that cannot be reached leaves the typography designed into the application standing, because a
    /// window always has to open; a failure is never cached, so the next window tries again.
    /// </summary>
    public static Dictionary<string, ReportFieldStyle> ReadStylesWorkstation(WordingSet set)
    {
        lock (CacheGate) { if (StyleCache.TryGetValue(set.Prefix, out var known)) return new(known, StringComparer.Ordinal); }
        try
        {
            using var connection = SqliteDatabase.OpenConnection(AppConfig.ConnectionString);
            using var command = StyleSelectCommand(connection, null, set);
            using var reader = command.ExecuteReader();
            var styles = ReadStyles(reader, set);
            lock (CacheGate) StyleCache[set.Prefix] = new(styles, StringComparer.Ordinal);
            return styles;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"Workstation typography could not be read: {ex.Message}");
            lock (CacheGate)
            {
                return StyleCache.TryGetValue(set.Prefix, out var last)
                    ? new(last, StringComparer.Ordinal)
                    : new Dictionary<string, ReportFieldStyle>(StringComparer.Ordinal);
            }
        }
    }

    /// <summary>
    /// Stores the typography of one wording. An empty style removes the row so the wording prints as the application
    /// designed it, and a choice that already stands is left alone, so applying the same style twice audits nothing.
    /// </summary>
    public static async Task<bool> SaveStyleAsync(WordingSet set, int actorId, string key, ReportFieldStyle style,
        string operation, string action)
    {
        ArgumentNullException.ThrowIfNull(style);
        var keyError = set.ValidateStyleKey(key);
        if (keyError is not null) throw new InvalidOperationException(keyError);
        var error = style.Validate();
        if (error is not null) throw new InvalidOperationException(error);
        var stored = WordingStyle.Encode(style);
        var applied = await AccountAdminService.WithAdministratorAsync(actorId, async (connection, transaction, _) =>
        {
            await AuditService.AuthorizeSuperAdminAsync(connection, transaction, actorId, operation);
            var previous = await ReadStyleAsync(connection, transaction, set, key);
            if (string.Equals(previous ?? string.Empty, stored, StringComparison.Ordinal)) return false;
            using var command = new SqliteCommand(
                stored.Length == 0 ? "DELETE FROM ApplicationSettings WHERE SettingKey = @key;"
                    : """
                    INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @style)
                    ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
                    """, connection, transaction);
            command.Parameters.Add("@key", SqliteType.Text).Value = set.StyleSettingKey(key);
            if (stored.Length > 0) command.Parameters.Add("@style", SqliteType.Text).Value = stored;
            await command.ExecuteNonQueryAsync();
            await AuditService.RecordAsync(connection, transaction, actorId, action, details:
                set.Row(key) + ": " + (stored.Length == 0 ? "the typography the application was built with" : WordingStyle.Describe(style)) +
                " (was " + (WordingStyle.Decode(previous) is { } before ? WordingStyle.Describe(before) : "the typography the application was built with") + ")");
            return true;
        });
        Forget(set);
        return applied;
    }

    private static async Task<Dictionary<string, ReportFieldStyle>> ReadStylesStoredAsync(
        SqliteConnection connection, SqliteTransaction transaction, WordingSet set)
    {
        using var command = StyleSelectCommand(connection, transaction, set);
        using var reader = await command.ExecuteReaderAsync();
        return ReadStyles(reader, set);
    }

    private static async Task<string?> ReadStyleAsync(
        SqliteConnection connection, SqliteTransaction transaction, WordingSet set, string key)
    {
        using var command = new SqliteCommand("SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = @key;",
            connection, transaction);
        command.Parameters.Add("@key", SqliteType.Text).Value = set.StyleSettingKey(key);
        var found = await command.ExecuteScalarAsync();
        return found as string;
    }

    private static Dictionary<string, ReportFieldStyle> ReadStyles(SqliteDataReader reader, WordingSet set)
    {
        var styles = new Dictionary<string, ReportFieldStyle>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var key = reader.GetString(0)[set.StylePrefixLength..];
            // A style left behind for text the application no longer prints or cannot restyle, or one that cannot be
            // read back whole, is dropped instead of guessed at, so the wording keeps the typography it ships with.
            if (set.IsStyleable(key) is false || WordingStyle.Decode(reader.GetString(1)) is not { } style) continue;
            styles[key] = style;
        }
        return styles;
    }

    private static SqliteCommand StyleSelectCommand(SqliteConnection connection, SqliteTransaction? transaction, WordingSet set)
    {
        var command = new SqliteCommand(
            "SELECT SettingKey, SettingValue FROM ApplicationSettings WHERE substr(SettingKey, 1, @length) = @prefix;",
            connection, transaction);
        command.Parameters.Add("@length", SqliteType.Integer).Value = set.StylePrefixLength;
        command.Parameters.Add("@prefix", SqliteType.Text).Value = set.StylePrefix;
        return command;
    }

    private static async Task<Dictionary<string, string>> ReadStoredAsync(
        SqliteConnection connection, SqliteTransaction transaction, WordingSet set)
    {
        var wordings = new Dictionary<string, string>(StringComparer.Ordinal);
        using var command = SelectCommand(connection, transaction, set);
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var key = reader.GetString(0)[set.PrefixLength..];
            // A wording stored by an older build for text the application no longer prints is dropped instead of applied.
            if (set.Find(key) is null) continue;
            wordings[key] = reader.GetString(1);
        }
        return wordings;
    }

    private static SqliteCommand SelectCommand(SqliteConnection connection, SqliteTransaction? transaction, WordingSet set)
    {
        var command = new SqliteCommand(
            "SELECT SettingKey, SettingValue FROM ApplicationSettings WHERE substr(SettingKey, 1, @length) = @prefix;",
            connection, transaction);
        command.Parameters.Add("@length", SqliteType.Integer).Value = set.PrefixLength;
        command.Parameters.Add("@prefix", SqliteType.Text).Value = set.Prefix;
        return command;
    }

    private static async Task WriteAsync(
        SqliteConnection connection, SqliteTransaction transaction, WordingSet set, string key, string wording)
    {
        if (wording.Length == 0)
        {
            using var remove = new SqliteCommand("DELETE FROM ApplicationSettings WHERE SettingKey = @key;", connection, transaction);
            remove.Parameters.Add("@key", SqliteType.Text).Value = set.SettingKey(key);
            await remove.ExecuteNonQueryAsync();
            return;
        }
        using var store = new SqliteCommand("""
            INSERT INTO ApplicationSettings (SettingKey, SettingValue) VALUES (@key, @wording)
            ON CONFLICT (SettingKey) DO UPDATE SET SettingValue = excluded.SettingValue;
            """, connection, transaction);
        store.Parameters.Add("@key", SqliteType.Text).Value = set.SettingKey(key);
        store.Parameters.Add("@wording", SqliteType.Text).Value = wording;
        await store.ExecuteNonQueryAsync();
    }

    /// <summary>What one wording read before and after, which is what an operator needs to see in the activity log.</summary>
    private static string Describe(WordingSet set, string key, string? before, string after) =>
        set.Row(key) + ": " + (after.Length == 0 ? "designed wording" : "\"" + after + "\"") +
        " (was " + (string.IsNullOrEmpty(before) ? "designed wording" : "\"" + before + "\"") + ")";

    /// <summary>Keeps an audit line inside the activity log column, naming the rest as a count.</summary>
    private static string Summarize(IReadOnlyList<string> parts)
    {
        if (parts.Count == 0) return string.Empty;
        var details = string.Join("; ", parts);
        if (details.Length <= 1000) return details;
        var kept = new List<string>();
        var length = 0;
        foreach (var part in parts)
        {
            if (length + part.Length > 900) break;
            kept.Add(part);
            length += part.Length + 2;
        }
        return string.Join("; ", kept) + "; " + (parts.Count - kept.Count) + " more";
    }
}
