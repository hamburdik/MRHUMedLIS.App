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
        var lease = AcquireLease(userId);
        try
        {
            using var connection = new SqliteConnection(AppConfig.ConnectionString);
            await connection.OpenAsync();
            await AuditService.AuthorizeLaboratoryStaffAsync(connection, null, userId);
            Current = new AccountSession(userId, lease);
        }
        catch { lease.Dispose(); throw; }
    }

    internal static FileStream AcquireLease(int userId)
    {
        if (userId <= 0) throw new ArgumentException("A positive account ID is required.", nameof(userId));
        var databasePath = new SqliteConnectionStringBuilder(AppConfig.ConnectionString).DataSource;
        var path = Path.Combine(Path.GetDirectoryName(databasePath)!, $"account-session-{userId}.lock");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex)
        {
            throw new InvalidOperationException("This account is already signed in to another app window, or its session file is unavailable. Sign out of the other window before retrying.", ex);
        }
    }

    internal void VerifyCurrent()
    {
        if (!ReferenceEquals(Current, this)) throw new InvalidOperationException("This account session has ended.");
    }

    public static void End()
    {
        Current?._lease.Dispose();
        Current = null;
    }
}
