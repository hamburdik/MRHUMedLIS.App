using Microsoft.Windows.AppNotifications;
using MRHUMedLIS.App.Services;

namespace MRHUMedLIS.App;

/// <summary>
/// Raises overdue alerts through the Windows notification API. The legacy Shell_NotifyIcon balloon is
/// accepted by the shell but never rendered on this platform, while a registered AppUserModelID toast is.
/// </summary>
public static class OverdueToasts
{
    public const string Aumid = "MRHUMedLIS.Overdue";
    public const string EntryIdArgument = "entryId";

    public static event Action<int>? EntryRequested;

    private static bool _registered;

    public static void EnsureRegistered()
    {
        if (_registered) return;
        RegisterAumid();
        var manager = AppNotificationManager.Default;
        manager.NotificationInvoked += OnNotificationInvoked;
        manager.Register();
        _registered = true;
    }

    public static void Show(IReadOnlyList<OverdueAlert> alerts)
    {
        if (!_registered) EnsureRegistered();
        var manager = AppNotificationManager.Default;
        var remark = RemarkImage;
        foreach (var alert in alerts)
        {
            var lines = string.Join("", alert.Body.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.StartsWith("Remarks:", StringComparison.Ordinal) && remark is not null
                    // Windows toasts cannot colour text, so the overdue remark is drawn as a red image.
                    ? $"      <image placement=\"inline\" src=\"{remark}\" alt=\"{Escape(line)}\"/>\n"
                    : $"      <text>{Escape(line)}</text>\n"));
            var xml = new Windows.Data.Xml.Dom.XmlDocument();
            xml.LoadXml($"""
                <toast launch="{EntryIdArgument}={alert.EntryId}">
                  <visual>
                    <binding template="ToastGeneric">
                      <text>{Escape(alert.Title)}</text>
                {lines}                    </binding>
                  </visual>
                </toast>
                """);
            manager.Show(new AppNotification(xml.GetXml()));
        }
    }

    private static string? RemarkImage
    {
        get
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "OverdueRemark.png");
            return File.Exists(path) ? new Uri(path).AbsoluteUri : null;
        }
    }

    private static string Escape(string value) => System.Security.SecurityElement.Escape(value);

    public static void Unregister()
    {
        if (!_registered) return;
        _registered = false;
        var manager = AppNotificationManager.Default;
        manager.NotificationInvoked -= OnNotificationInvoked;
        manager.Unregister();
    }

    private static void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        var value = args.Argument.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair.Length == 2 && pair[0] == EntryIdArgument)
            .Select(pair => pair[1])
            .FirstOrDefault();
        if (value is not null && int.TryParse(value, out var entryId)) EntryRequested?.Invoke(entryId);
    }

    // Unpackaged apps must publish their notification identity before Windows will render their toasts.
    private static void RegisterAumid()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{Aumid}");
        key.SetValue("DisplayName", "MRHUMedLIS");
        key.SetValue("ShowInSettings", 1, Microsoft.Win32.RegistryValueKind.DWord);
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "MALUNGON.ico");
        if (File.Exists(icon)) key.SetValue("IconUri", icon);
    }
}
