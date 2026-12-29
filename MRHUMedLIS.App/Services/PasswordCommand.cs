using System.Runtime.InteropServices;
using System.Text;

namespace MRHUMedLIS.App.Services;

// Console entry point for the deployed app: MRHUMedLIS.App.exe --set-password <username>
public static class PasswordCommand
{
    private const uint AttachParentProcess = 0xffffffff;
    private const uint MbIconError = 0x10;
    private const string Usage = "Usage: MRHUMedLIS.App.exe --set-password <username>";

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    public static bool IsRequested(string[] args) =>
        args.Length >= 1 && string.Equals(args[0], "--set-password", StringComparison.OrdinalIgnoreCase);

    public static int Run(string[] args)
    {
        // A WinExe has no console of its own, so borrow the one that launched it.
        if (!AttachConsole(AttachParentProcess))
        {
            MessageBoxW(IntPtr.Zero,
                "This command needs a terminal window.\r\n\r\n" + Usage, "MRHUMedLIS", MbIconError);
            return 2;
        }

        Console.WriteLine();
        Console.WriteLine("MRHUMedLIS password command");
        if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]))
        {
            Console.WriteLine(Usage);
            return 2;
        }

        var username = args[1].Trim();
        try
        {
            var password = ReadSecret($"New password for {username} (at least 8 characters): ");
            if (password is null) return Cancelled();
            var confirmation = ReadSecret("Confirm new password: ");
            if (confirmation is null) return Cancelled();
            if (password != confirmation)
            {
                Console.WriteLine("The two entries do not match.");
                return 1;
            }

            var wasSeedPassword = DatabaseService.SetUserPasswordByOperatorAsync(username, password)
                .GetAwaiter().GetResult();
            Console.WriteLine($"Password updated for {username}.");
            Console.WriteLine(wasSeedPassword
                ? "The initial-password prompt will no longer appear for this account."
                : "This account was not using a seeded default password.");
            // The command is usually run on a desktop that is about to have its folder carried elsewhere, so the
            // change is written back into the database file before the process ends.
            SqliteDatabase.Checkpoint();
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine(AppConfig.Explain(ex));
            return 1;
        }
    }

    private static int Cancelled()
    {
        Console.WriteLine("Cancelled. No password was changed.");
        return 1;
    }

    private static string? ReadSecret(string prompt)
    {
        Console.Write(prompt);
        try
        {
            var typed = new StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                switch (key.Key)
                {
                    case ConsoleKey.Enter:
                        Console.WriteLine();
                        return typed.ToString();
                    case ConsoleKey.Backspace:
                        if (typed.Length > 0) typed.Remove(typed.Length - 1, 1);
                        continue;
                    case ConsoleKey.Escape:
                        Console.WriteLine();
                        return null;
                }
                if (char.IsControl(key.KeyChar)) continue;
                typed.Append(key.KeyChar);
                Console.Write('*');
            }
        }
        catch (InvalidOperationException)
        {
            return Console.ReadLine();
        }
    }
}
