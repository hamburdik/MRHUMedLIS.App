using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;
using Windows.ApplicationModel.DataTransfer;

namespace MRHUMedLIS.App;

/// <summary>
/// The vendor's own licensing desk: what this workstation is, which machine and product a key is bound to, and the
/// generator that prints that key. The recipe is written out here because this page belongs to the active super.admin
/// account alone; an operator who activates the same computer sees only the two identifiers and the key input, in the
/// license window. A denial hides the tab rather than leaving a half-loaded page standing, so the page never shows
/// another account its own machine identifiers.
/// </summary>
public sealed partial class WorkstationLicenseView : UserControl
{
    public WorkstationLicenseView() => InitializeComponent();

    public User Actor { get; set; } = null!;
    public Func<Func<Task>, Task> Run { get; set; } = action => action();
    public event EventHandler? AccessDenied;

    public async Task LoadAsync()
    {
        await AuthorizeAsync();
        await LoadLicenseInfoAsync();
    }

    private async Task AuthorizeAsync()
    {
        try
        {
            var actorId = Actor.Id;
            await Task.Run(() => AdministratorSettingsService.AuthorizeSuperAdminAsync(actorId));
        }
        catch
        {
            Visibility = Visibility.Collapsed;
            AccessDenied?.Invoke(this, EventArgs.Empty);
            throw;
        }
    }

    private Task PerformAsync(Func<Task> action) => Run(async () =>
    {
        LicenseResultText.Text = string.Empty;
        try
        {
            await AuthorizeAsync();
            if (SessionDialogs.IsExpired(XamlRoot)) return;
            await action();
        }
        catch (Exception ex)
        {
            LicenseResultText.Text = ex.Message;
            throw;
        }
    });

    private async Task LoadLicenseInfoAsync()
    {
        AboutVersionText.Text = GetType().Assembly.GetName().Version?.ToString(4) ?? "—";
        AboutComputerNameText.Text = LicenseService.ComputerName;
        AboutProductIdText.Text = LicenseService.ProductId;
        AboutDeviceIdText.Text = LicenseService.DeviceId;
        var license = await Task.Run(LicenseService.ReadAsync);
        AboutLicenseStatusText.Text = license.Status switch
        {
            LicenseStatus.Active => "Active",
            LicenseStatus.Trial => "Trial Period",
            LicenseStatus.Expired => "Expired",
            _ => "Invalid License",
        };
        AboutRemainingDaysText.Text = license.Status == LicenseStatus.Invalid
            ? "—" : $"{license.RemainingDays} {(license.RemainingDays == 1 ? "day" : "days")}";
        AboutLicenseTermText.Text = license.IssuedAt is { } issued && license.ExpiresAt is { } expires
            ? $"{issued:yyyy-MM-dd} → {expires:yyyy-MM-dd}"
            : $"Trial ends {DemoLicense.ExpiryDate:yyyy-MM-dd}";
        if (string.IsNullOrWhiteSpace(LicenseDeviceIdInput.Text)) LicenseDeviceIdInput.Text = LicenseService.DeviceId;
        if (string.IsNullOrWhiteSpace(LicenseProductIdInput.Text)) LicenseProductIdInput.Text = LicenseService.ProductId;
        if (string.IsNullOrWhiteSpace(LicenseDaysInput.Text)) LicenseDaysInput.Text = LicenseService.LicenseTermDays.ToString();
        RefreshLicenseHashText();
    }

    private static void CopyToClipboard(string value)
    {
        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        package.SetText(value);
        Clipboard.SetContent(package);
    }

    private async void GenerateLicenseKeyButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(() =>
    {
        var days = ReadLicenseDays();
        var deviceId = LicenseDeviceIdInput.Text.Trim().ToUpperInvariant();
        var key = LicenseService.GenerateKey(LicenseDeviceIdInput.Text, LicenseProductIdInput.Text, days);
        GeneratedLicenseKeyText.Text = key;
        CopyLicenseKeyButton.IsEnabled = true;
        LicenseResultText.Text = $"Key for {deviceId}: {key}. It activates that workstation only, for {days} days from activation.";
        return Task.CompletedTask;
    });

    // The in-app generator mirrors the website so the two cannot drift apart on the same identifiers.
    private void LicenseDaysInput_TextChanged(object sender, TextChangedEventArgs e) => RefreshLicenseHashText();

    private int ReadLicenseDays() =>
        int.TryParse(LicenseDaysInput.Text.Trim(), out var days) ? days : LicenseService.LicenseTermDays;

    private void RefreshLicenseHashText()
    {
        try
        {
            LicenseHashTextPreview.Text = LicenseService.HashText(LicenseDeviceIdInput.Text, LicenseProductIdInput.Text, ReadLicenseDays());
        }
        catch (ArgumentException error) { LicenseHashTextPreview.Text = error.Message; }
    }

    private async void UseThisWorkstationButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(() =>
    {
        LicenseDeviceIdInput.Text = LicenseService.DeviceId;
        LicenseProductIdInput.Text = LicenseService.ProductId;
        GeneratedLicenseKeyText.Text = string.Empty;
        CopyLicenseKeyButton.IsEnabled = false;
        RefreshLicenseHashText();
        return Task.CompletedTask;
    });

    private async void CopyLicenseKeyButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(() =>
    {
        var key = GeneratedLicenseKeyText.Text.Trim();
        if (key.Length == 0) throw new InvalidOperationException("Generate a license key before copying it.");
        CopyToClipboard(key);
        LicenseResultText.Text = $"License key {key} copied.";
        return Task.CompletedTask;
    });

    private async void CopyDeviceIdButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(() =>
    {
        CopyToClipboard(LicenseService.DeviceId);
        LicenseResultText.Text = $"Device ID {LicenseService.DeviceId} copied.";
        return Task.CompletedTask;
    });

    private void OpenActivationButton_Click(object sender, RoutedEventArgs e) => LicenseActivationWindow.Show();

    private async void RemoveLicenseButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(async () =>
    {
        var deviceId = LicenseService.DeviceId;
        var confirmed = await ConfirmRemovalAsync(deviceId);
        if (!confirmed)
        {
            LicenseResultText.Text = "Removal Cancelled. The stored license is unchanged.";
            return;
        }
        var actorId = Actor.Id;
        await Task.Run(() => LicenseService.DeactivateAsync(actorId));
        await LoadLicenseInfoAsync();
        LicenseResultText.Text = "License removed. This workstation is back on the trial period.";
    });

    private async Task<bool> ConfirmRemovalAsync(string deviceId)
    {
        var input = new TextBox { Header = $"Type {deviceId} to Confirm", MaxLength = 100 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(input, "DeletionConfirmInput");
        var content = new StackPanel { Spacing = 14 };
        content.Children.Add(new TextBlock
        {
            Text = $"Remove the license seal stored for {deviceId}?\n\nThis workstation returns to the trial clock until a valid key is entered again. The key for this Device ID, Product ID and validity does not change.",
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(input);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "Remove Workstation License?", Content = content,
            PrimaryButtonText = "Remove License", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false
        };
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = input.Text == deviceId;
        return await SessionDialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }
}
