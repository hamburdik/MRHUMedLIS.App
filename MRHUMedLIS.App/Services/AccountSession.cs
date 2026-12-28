using Microsoft.Data.Sqlite;

namespace MRHUMedLIS.App.Services;

public sealed class AccountSession
{
    private readonly FileStream _lease;
    public int UserId { get; }
    public static AccountSession? Current { get; private set; }

    private AccountSession(int userId, FileStream lease)
    {
        UserId = userId;
        _lease = lease;
    }

    public static async Task StartAsync(int userId)
    {
        if (Current is not null) throw new InvalidOperationException("An account is already signed in.");
        SweepAbandonedLeases();
        var lease = AcquireLease(userId);
        try
        {
            using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
            await AuditService.AuthorizeLaboratoryStaffAsync(connection, null, userId);
            Current = new AccountSession(userId, lease);
        }
        catch { lease.Dispose(); throw; }
    }

    internal static FileStream AcquireLease(int userId)
    {
        if (userId <= 0) throw new ArgumentException("A positive account ID is required.", nameof(userId));
        var path = Path.Combine(LeaseDirectory(), $"account-session-{userId}.lock");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex)
        {
            throw new InvalidOperationException("This account is already signed in to another app window, or its session file is unavailable. Sign out of the other window before retrying.", ex);
        }
    }

    private static string LeaseDirectory() =>
        Path.GetDirectoryName(new SqliteConnectionStringBuilder(AppConfig.ConnectionString).DataSource)!;

    /// <summary>
    /// Clears the lease files no session holds. A running instance keeps its file open without sharing and Windows
    /// refuses to delete an open file, so what goes is only the litter a crash, an upgrade or a deleted account left.
    /// </summary>
    private static void SweepAbandonedLeases()
    {
        var directory = LeaseDirectory();
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "account-session-*.lock"))
        {
            try { File.Delete(path); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Session lease {Path.GetFileName(path)} is still held: {ex.Message}"); }
        }
    }

    internal void VerifyCurrent()
    {
        if (!ReferenceEquals(Current, this)) throw new InvalidOperationException("This account session has ended.");
    }

    public static void End()
    {
        if (Current is not { } session) return;
        Current = null;
        var path = session._lease.Name;
        session._lease.Dispose();
        // The file exists only to hold the account out of a second window, so an ended session leaves nothing behind.
        try { File.Delete(path); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Session lease {Path.GetFileName(path)} could not be removed: {ex.Message}"); }
    }
}
