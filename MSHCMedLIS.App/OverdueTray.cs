using System.Runtime.InteropServices;
using MSHCMedLIS.App.Services;

namespace MSHCMedLIS.App;

/// <summary>
/// Notification-area icon that keeps MSHCMedLIS reachable after the window is closed, and raises overdue
/// alerts as balloon toasts near the clock. Built on Shell_NotifyIcon directly: the Windows App SDK
/// notification API reports DisabledForUser for unpackaged apps, and enabling WinForms breaks the WinUI
/// markup compiler.
/// </summary>
/// <remarks>Create and dispose this on the UI thread; its hidden window relies on the WinUI message pump.</remarks>
public sealed class OverdueTray : IDisposable
{
    public static OverdueTray? Current { get; private set; }

    public event Action? OpenRequested;
    public event Action? ExitRequested;
    public event Action<int>? EntryRequested;

    private const int NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4, NifInfo = 0x10, NifShowTip = 0x80;
    private const int NimAdd = 0x0, NimModify = 0x1, NimDelete = 0x2, NimSetVersion = 0x4;
    private const int NotifyIconVersion4 = 4;
    private const int NiifWarning = 0x2;
    private const int WmUser = 0x400, WmLButtonUp = 0x202, WmRButtonUp = 0x205, WmDestroy = 0x2;
    private const int NinBalloonShow = WmUser + 2, NinBalloonHide = WmUser + 3, NinBalloonTimeout = WmUser + 4, NinBalloonUserClick = WmUser + 5;
    private const int LrLoadFromFile = 0x10, ImageIcon = 1;
    private const int TpmRightButton = 0x2, TpmReturnCmd = 0x100;
    private const int MenuOpen = 1, MenuExit = 2;
    private const string ClassName = "MSHCMedLISOverdueTray";
    // The notification area labels an icon with the tip registered at NIM_ADD and appends the live tip to it,
    // so the brand belongs to the identity and the live tip carries only the current state.
    private const string Identity = "MSHCMedLIS";

    private readonly Native.WndProc _procedure;
    private Native.NotifyIconData _icon;
    private readonly IntPtr _handle;
    private readonly Queue<OverdueAlert> _queued = new();
    private OverdueAlert? _showing;
    private int _overdueCount;
    private string? _status;
    private bool _disposed;

    public OverdueTray()
    {
        Current?.Dispose();
        var instance = Native.GetModuleHandle(null);
        Native.Register(new Native.WindowClass { ClassName = ClassName, Instance = instance, Procedure = Marshal.GetFunctionPointerForDelegate(_procedure = OnMessage) });
        _handle = Native.CreateWindow(ClassName, "MSHCMedLIS overdue monitor", instance);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "MALUNGON.ico");
        if (File.Exists(iconPath)) _iconHandle = Native.LoadIcon(iconPath);
        _icon.Size = Marshal.SizeOf<Native.NotifyIconData>();
        _icon.Window = _handle;
        _icon.Id = 1;
        _icon.Flags = NifMessage | NifIcon | NifTip | NifShowTip;
        _icon.Callback = WmUser + 1;
        _icon.Icon = _iconHandle;
        _icon.Tip = Identity;
        Native.Modify(NimAdd, ref _icon);
        var version = _icon;
        version.Flags = 0;
        version.TimeoutOrVersion = NotifyIconVersion4;
        Native.Modify(NimSetVersion, ref version);
        Current = this;
    }

    private readonly IntPtr _iconHandle;

    public void SetOverdueCount(int count)
    {
        _overdueCount = Math.Max(0, count);
        Refresh();
    }

    public void SetStatus(string? status)
    {
        _status = status;
        Refresh();
    }

    public void Notify(IReadOnlyList<OverdueAlert> alerts)
    {
        foreach (var alert in alerts) _queued.Enqueue(alert);
        if (_showing is null) ShowNext();
    }

    private string Tip()
    {
        var parts = new List<string>();
        if (_overdueCount > 0) parts.Add($"{_overdueCount} overdue laboratory request{(_overdueCount == 1 ? "" : "s")}");
        if (!string.IsNullOrWhiteSpace(_status)) parts.Add(_status);
        return string.Join(" • ", parts);
    }

    private void Refresh()
    {
        if (_disposed) return;
        var data = _icon;
        // Omitting NIF_SHOWTIP on an update makes the shell drop the tip and relabel the icon with its identity.
        data.Flags = NifTip | NifShowTip;
        data.Tip = Tip();
        Native.Modify(NimModify, ref data);
    }

    // One toast at a time: the click callback carries no identifier, so the visible alert is the one opened.
    private void ShowNext()
    {
        if (_disposed || _queued.Count == 0) { _showing = null; return; }
        _showing = _queued.Dequeue();
        var data = _icon;
        // The live tip rides along: an update that omits it makes the shell relabel the icon with its identity.
        data.Flags = NifInfo | NifTip | NifShowTip;
        data.Tip = Tip();
        data.InfoTitle = _showing.Title;
        data.Info = _showing.Body;
        data.InfoFlags = NiifWarning;
        data.TimeoutOrVersion = 20000;
        if (Native.Modify(NimModify, ref data) == 0) { _queued.Clear(); _showing = null; return; }
    }

    private IntPtr OnMessage(IntPtr window, int message, IntPtr word, IntPtr long_)
    {
        if (message == WmDestroy) return IntPtr.Zero;
        if (message != WmUser + 1) return Native.DefWindowProc(window, message, word, long_);
        var low = (int)(long_.ToInt64() & 0xFFFF);
        var high = (int)((long_.ToInt64() >> 16) & 0xFFFF);
        var iconEvent = high is >= NinBalloonShow and <= NinBalloonUserClick ? high : low;
        var mouse = low is WmLButtonUp or WmRButtonUp ? low : high is WmLButtonUp or WmRButtonUp ? high : 0;
        switch (iconEvent)
        {
            case NinBalloonUserClick:
                var opened = _showing;
                _showing = null;
                if (opened is not null) EntryRequested?.Invoke(opened.EntryId);
                ShowNext();
                return IntPtr.Zero;
            case NinBalloonTimeout:
            case NinBalloonHide:
                _showing = null;
                ShowNext();
                return IntPtr.Zero;
        }
        if (mouse == WmRButtonUp) { ShowMenu(); return IntPtr.Zero; }
        if (mouse == WmLButtonUp) { OpenRequested?.Invoke(); return IntPtr.Zero; }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        var menu = Native.CreateMenu();
        try
        {
            Native.AppendItem(menu, MenuOpen, "Open MSHCMedLIS");
            Native.AppendItem(menu, 0, "-");
            Native.AppendItem(menu, MenuExit, "Exit MSHCMedLIS");
            Native.GetCursorPos(out var point);
            // A hidden window must hold the foreground or the tracked menu never dismisses on click-away.
            Native.SetForegroundWindow(_handle);
            var choice = Native.TrackMenu(menu, _handle, point.X, point.Y, TpmRightButton | TpmReturnCmd);
            Native.PostMessage(_handle, WmUser + 0, IntPtr.Zero, IntPtr.Zero);
            switch (choice)
            {
                case MenuOpen: OpenRequested?.Invoke(); break;
                case MenuExit: ExitRequested?.Invoke(); break;
            }
        }
        finally { Native.DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queued.Clear();
        _showing = null;
        Native.Modify(NimDelete, ref _icon);
        if (_iconHandle != IntPtr.Zero) Native.DestroyIcon(_iconHandle);
        Native.DestroyWindow(_handle);
        if (ReferenceEquals(Current, this)) Current = null;
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct WindowClass
        {
            public int Style;
            public IntPtr Procedure;
            public int ClassExtra, WindowExtra;
            public IntPtr Instance, Icon, Cursor, Background;
            [MarshalAs(UnmanagedType.LPWStr)] public string? MenuName;
            [MarshalAs(UnmanagedType.LPWStr)] public string ClassName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct NotifyIconData
        {
            public int Size;
            public IntPtr Window;
            public int Id;
            public int Flags;
            public int Callback;
            public IntPtr Icon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
            public int State, StateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
            public int TimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
            public int InfoFlags;
            public Guid Item;
            public IntPtr BalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }

        public delegate IntPtr WndProc(IntPtr window, int message, IntPtr word, IntPtr long_);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern int Shell_NotifyIcon(int message, ref NotifyIconData data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr LoadImage(IntPtr instance, string name, int type, int width, int height, int flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern ushort RegisterClass(ref WindowClass windowClass);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateWindowEx(int extraStyle, string className, string title, int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr arguments);
        [DllImport("user32.dll")] public static extern IntPtr DefWindowProc(IntPtr window, int message, IntPtr word, IntPtr long_);
        [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr icon);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, int message, IntPtr word, IntPtr long_);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] public static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll")] public static extern bool AppendMenu(IntPtr menu, int flags, int identifier, string text);
        [DllImport("user32.dll")] public static extern bool DestroyMenu(IntPtr menu);
        [DllImport("user32.dll")] public static extern int TrackPopupMenuEx(IntPtr menu, int flags, int x, int y, IntPtr window, IntPtr information);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string? name);

        public static int Modify(int message, ref NotifyIconData data) => Shell_NotifyIcon(message, ref data);
        public static IntPtr LoadIcon(string path) => LoadImage(IntPtr.Zero, path, ImageIcon, 0, 0, LrLoadFromFile);
        public static void Register(WindowClass windowClass)
        {
            if (RegisterClass(ref windowClass) != 0) return;
            var error = Marshal.GetLastWin32Error();
            if (error != 0 && error != 1410) throw new InvalidOperationException($"Could not register the tray window class (Win32 {error}).");
        }
        public static IntPtr CreateWindow(string className, string title, IntPtr instance)
        {
            // A zero-size unshown top-level window, not a message-only one: the context menu needs a real
            // window it can take the foreground for.
            var handle = CreateWindowEx(0, className, title, 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (handle == IntPtr.Zero) throw new InvalidOperationException($"Could not create the tray window (Win32 {Marshal.GetLastWin32Error()}).");
            return handle;
        }
        public static IntPtr CreateMenu() => CreatePopupMenu();
        public static void AppendItem(IntPtr menu, int identifier, string text) => AppendMenu(menu, identifier == 0 ? 0x400 : 0, identifier, text);
        public static int TrackMenu(IntPtr menu, IntPtr window, int x, int y, int flags) => TrackPopupMenuEx(menu, flags, x, y, window, IntPtr.Zero);
    }
}
