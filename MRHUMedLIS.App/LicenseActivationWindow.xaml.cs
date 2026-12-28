using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using MRHUMedLIS.App.Services;
using Windows.System;
using Windows.UI;

namespace MRHUMedLIS.App;

public sealed partial class LicenseActivationWindow : Window
{
    private static LicenseActivationWindow? _open;
    private bool _busy;

    public LicenseActivationWindow()
    {
        InitializeComponent();
        WindowBranding.Apply(this, "License Activation");
        ContactEmailRun.Text = DemoLicense.ContactEmail;
        ComputerNameText.Text = LicenseService.ComputerName;
        ProductIdText.Text = LicenseService.ProductId;
        DeviceIdText.Text = LicenseService.DeviceId;
        LicenseDaysInput.Text = LicenseService.LicenseTermDays.ToString();
        AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = 560, Height = 800 });
        CenterOnScreen();
        // The window speaks for the clinic, so it carries the seal that clinic chose rather than the shipped one.
        _ = LetterheadImages.ApplyAsync(LicenseSealImage, ReportLetterhead.MunicipalitySlot);
        LetterheadImages.Changed += OnLetterheadChanged;
        Closed += (_, _) => { if (ReferenceEquals(_open, this)) _open = null; LetterheadImages.Changed -= OnLetterheadChanged; };
        _open = this;
    }

    private void OnLetterheadChanged(object? sender, EventArgs e) =>
        _ = LetterheadImages.ApplyAsync(LicenseSealImage, ReportLetterhead.MunicipalitySlot);

    private async void LicenseScroll_Loaded(object sender, RoutedEventArgs e) => await RefreshAsync();

    /// <summary>Brings the activation window forward, opening one when the application has none.</summary>
    public static void Show()
    {
        if (_open is { } existing)
        {
            existing.AppWindow.Show();
            existing.Activate();
            return;
        }
        new LicenseActivationWindow().Activate();
    }

    private void CenterOnScreen()
    {
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
            AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
        var x = area.WorkArea.X + (area.WorkArea.Width - AppWindow.Size.Width) / 2;
        var y = area.WorkArea.Y + (area.WorkArea.Height - AppWindow.Size.Height) / 2;
        AppWindow.Move(new Windows.Graphics.PointInt32 { X = x, Y = y });
    }

    private async Task RefreshAsync()
    {
        LicenseStatusText.Text = "Checking this workstation's license…";
        var license = await ReadLicenseAsync();
        Apply(license);
    }

    // Verification runs a cost-14 BCrypt hash, so it stays off the UI thread even for a plain refresh.
    private static Task<WorkstationLicense> ReadLicenseAsync() => Task.Run(LicenseService.ReadAsync);

    private void Apply(WorkstationLicense license)
    {
        var (label, badgeText, badgeForeground, badgeBackground) = license.Status switch
        {
            LicenseStatus.Active => ("Active", "Activated", Color.FromArgb(255, 0x06, 0x76, 0x47), Color.FromArgb(255, 0xE6, 0xF4, 0xEC)),
            LicenseStatus.Trial => ("Trial Period", "Not Activated", Color.FromArgb(255, 0xB7, 0x79, 0x1F), Color.FromArgb(255, 0xFD, 0xF3, 0xE7)),
            LicenseStatus.Expired => ("Expired", "Expired", Color.FromArgb(255, 0xA4, 0x26, 0x2C), Color.FromArgb(255, 0xFB, 0xE9, 0xE9)),
            _ => ("Invalid License", "Invalid", Color.FromArgb(255, 0xA4, 0x26, 0x2C), Color.FromArgb(255, 0xFB, 0xE9, 0xE9)),
        };
        LicenseBadge.Background = new SolidColorBrush(badgeBackground);
        LicenseBadge.BorderBrush = new SolidColorBrush(badgeForeground);
        LicenseBadgeText.Text = badgeText;
        LicenseBadgeText.Foreground = new SolidColorBrush(badgeForeground);
        LicenseStatusValueText.Text = label;
        LicenseStatusValueText.Foreground = new SolidColorBrush(badgeForeground);
        RemainingDaysText.Text = license.Status == LicenseStatus.Invalid
            ? "—" : $"{license.RemainingDays} {(license.RemainingDays == 1 ? "day" : "days")}";
        LicenseTermText.Text = license.IssuedAt is { } issued && license.ExpiresAt is { } expires
            ? $"{issued:yyyy-MM-dd} → {expires:yyyy-MM-dd}"
            : $"Trial ends {DemoLicense.ExpiryDate:yyyy-MM-dd}";
        if (license.Status is LicenseStatus.Active)
            LicenseStatusText.Text = $"This workstation is licensed for {license.Days} days. Thank you.";
        else LicenseStatusText.Text = license.Detail;
    }

    private bool TryReadDays(out int days) =>
        int.TryParse(LicenseDaysInput.Text.Trim(), out days)
        && days >= LicenseService.MinTermDays && days <= LicenseService.MaxTermDays;

    private async void ActivateLicenseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        ActivateLicenseButton.IsEnabled = false;
        try
        {
            if (!TryReadDays(out var days))
                throw new InvalidOperationException(
                    $"Enter the validity your administrator issued, between {LicenseService.MinTermDays} and {LicenseService.MaxTermDays} days.");
            var key = LicenseKeyInput.Text;
            await Task.Run(() => LicenseService.ActivateAsync(key, days));
            LicenseKeyInput.Text = string.Empty;
            LicenseStatusText.Text = $"License accepted for this workstation: valid {days} days.";
            Apply(await ReadLicenseAsync());
        }
        catch (Exception ex)
        {
            LicenseStatusText.Text = ex.Message;
        }
        finally
        {
            ActivateLicenseButton.IsEnabled = true;
            _busy = false;
        }
    }

    private async void ContactLink_Click(Hyperlink sender, HyperlinkClickEventArgs args) =>
        await Launcher.LaunchUriAsync(new Uri($"mailto:{DemoLicense.ContactEmail}"));
}
