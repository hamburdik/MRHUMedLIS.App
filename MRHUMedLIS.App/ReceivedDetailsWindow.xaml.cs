using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MRHUMedLIS.App.Services;

namespace MRHUMedLIS.App;

/// <summary>
/// The request details a laboratory type selection asks for: the date and time the sample was received. The window
/// stands on its own, so the operator answers the stamp without losing the request behind it, and one OK button hands
/// the values back to the request page.
/// </summary>
public sealed partial class ReceivedDetailsWindow : Window
{
    private const int GwlpHwndParent = -8;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

    /// <summary>Raised when the operator confirms the stamp, carrying the date and time the request page keeps.</summary>
    public event Action<DateTimeOffset?, TimeSpan>? Confirmed;

    public ReceivedDetailsWindow(Window owner, string bandText, string fieldHeader, string noteText,
        DateTimeOffset? date, TimeSpan time)
    {
        InitializeComponent();
        WindowBranding.Apply(this, "Date and Time Collected");
        ReceivedDetailsBandText.Text = bandText;
        ReceivedDetailsDateInput.Header = fieldHeader;
        ReceivedDetailsNoteText.Text = noteText;
        ReceivedDetailsDateInput.Date = date;
        ReceivedDetailsTimeInput.Time = time;
        AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = 560, Height = 460 });
        // The window answers one question, so it carries no minimize or maximize of its own.
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
            presenter.IsResizable = false;
        }
        CenterOnScreen();
        // The window belongs to the request page, so it stays above it instead of slipping behind the maximized page.
        SetWindowLongPtr(WinRT.Interop.WindowNative.GetWindowHandle(this), GwlpHwndParent,
            WinRT.Interop.WindowNative.GetWindowHandle(owner));
    }

    private void CenterOnScreen()
    {
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
            AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
        var x = area.WorkArea.X + (area.WorkArea.Width - AppWindow.Size.Width) / 2;
        var y = area.WorkArea.Y + (area.WorkArea.Height - AppWindow.Size.Height) / 2;
        AppWindow.Move(new Windows.Graphics.PointInt32 { X = x, Y = y });
    }

    private void ReceivedDetailsOkButton_Click(object sender, RoutedEventArgs e)
    {
        // The values travel before the window closes, so the request page never sees the stamp as unset.
        Confirmed?.Invoke(ReceivedDetailsDateInput.Date, ReceivedDetailsTimeInput.Time);
        Close();
    }
}
