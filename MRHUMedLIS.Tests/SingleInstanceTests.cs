using System.Collections.Concurrent;
using System.Diagnostics;
using MRHUMedLIS.App.Services;

/// <summary>
/// Covers the lease handoff that lets a shortcut re-launch bring the hidden window forward. The running instance and
/// the refused instance must be separate processes, so the suite starts this same executable again as its fixture.
/// Nothing here reads a database or opens a window.
/// </summary>
internal static class SingleInstanceTests
{
    private static readonly BlockingCollection<string> ShowRequests = new();
    private const int WaitMilliseconds = 20_000;

    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        await runner.RunAsync("The first launch takes the workstation lease and listens for re-launches", () =>
        {
            Check(SingleInstance.TryClaim(),
                "This process must be the only laboratory instance. Close the running window from the tray icon and run --instance again.");
            SingleInstance.WatchForShowRequests(() =>
            {
                ShowRequests.Add("show");
                SingleInstance.Acknowledge();
            });
        });
        await runner.RunAsync("A re-launch is refused the lease and asks the running instance to show itself", async () =>
        {
            await LaunchAgainAsync();
            Check(ShowRequests.TryTake(out _, WaitMilliseconds), "The running instance never received the show request.");
        });
        await runner.RunAsync("Every re-launch wakes the window, not only the first one", async () =>
        {
            await LaunchAgainAsync();
            Check(ShowRequests.TryTake(out _, WaitMilliseconds), "The second show request was never delivered.");
        });
        await runner.RunAsync("One re-launch wakes the window once", () =>
            Check(!ShowRequests.TryTake(out _, 2_000), "A single show request woke the running instance more than once."));
        Console.WriteLine($"Single instance: {runner.Passed} passed, {runner.Failed} failed, {runner.Skipped} skipped.");
        return runner.Failed == 0 ? 0 : 1;
    }

    /// <summary>Runs inside the second process, which is the state produced by double-clicking the shortcut again.</summary>
    public static int RunChild()
    {
        try
        {
            if (SingleInstance.TryClaim())
            {
                Console.Write("claimed");
                return 2;
            }
            SingleInstance.SignalRunningInstance();
            Console.Write("signalled");
            return 0;
        }
        catch (Exception error)
        {
            Console.Write($"re-launch failed: {error.Message}");
            return 3;
        }
    }

    private static async Task LaunchAgainAsync()
    {
        var path = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MRHUMedLIS.Tests.exe");
        var start = new ProcessStartInfo(path, "--instance child")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var child = Process.Start(start) ?? throw new TestFailure("The re-launch process did not start.");
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        await child.WaitForExitAsync();
        var text = $"{await output}{await errors}".Trim();
        Check(child.ExitCode == 0, $"The re-launch exited {child.ExitCode} instead of handing off: {text}");
        Check(text.Contains("signalled", StringComparison.Ordinal), $"The re-launch did not hand off to the running instance: {text}");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new TestFailure(message);
    }
}
