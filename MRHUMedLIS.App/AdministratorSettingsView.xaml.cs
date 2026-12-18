using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;
using Windows.ApplicationModel.DataTransfer;

namespace MRHUMedLIS.App;

public sealed partial class AdministratorSettingsView : UserControl
{
    private LabEntryRecord? _editedEntry;
    private ObservableCollection<LabTestRow> _draftResults = [];

    public AdministratorSettingsView()
    {
        InitializeComponent();
        GeneratedReportYearInput.Value = DateTime.Today.Year;
    }

    public User Actor { get; set; } = null!;
    public WindowId WindowId { get; set; }
    public Func<Func<Task>, Task> Run { get; set; } = action => action();
    public event EventHandler? AccessDenied;

    public async Task LoadAsync()
    {
        await AuthorizeSettingsAsync();
        ClearResultEditor();
        var actorId = Actor.Id;
        PdfFolderText.Text = await Task.Run(() => AdministratorSettingsService.GetPdfDirectoryAsync(actorId));
        await LoadLicenseInfoAsync();
        await LoadDeletionUsersAsync();
        await LoadDeletionEntriesAsync();
        await LoadEditEntriesAsync();
    }

    private async Task AuthorizeSettingsAsync()
    {
        try
        {
            var actorId = Actor.Id;
            await Task.Run(() => AdministratorSettingsService.AuthorizeAsync(actorId));
        }
        catch
        {
            ClearResultEditor();
            Visibility = Visibility.Collapsed;
            AccessDenied?.Invoke(this, EventArgs.Empty);
            throw;
        }
    }

    private async Task LoadDeletionUsersAsync()
    {
        var actorId = Actor.Id;
        var search = DeleteUserSearchInput.Text.Trim();
        DeleteUserInput.ItemsSource = await Task.Run(() => AccountAdminService.GetUsersAsync(actorId, search));
        DeleteUserInput.SelectedIndex = -1;
        DeleteUserButton.IsEnabled = false;
        DeleteUserDetailsText.Text = "Select a User. Current and protected accounts cannot be deleted.";
    }

    private async Task LoadDeletionEntriesAsync()
    {
        var actorId = Actor.Id;
        var search = DeleteEntrySearchInput.Text.Trim();
        DeleteEntryInput.ItemsSource = await Task.Run(() => LabAdminService.GetEntriesAsync(actorId, search));
        DeleteEntryInput.SelectedIndex = -1;
        DeleteEntryButton.IsEnabled = false;
        DeleteEntryDetailsText.Text = "Select a Laboratory Entry.";
    }

    private Task PerformAsync(Func<Task> action, bool resultEdit = false) => Run(async () =>
    {
        SettingsResultText.Text = string.Empty;
        if (resultEdit) ResultEditStatusText.Text = string.Empty;
        try
        {
            await AuthorizeSettingsAsync();
            if (SessionDialogs.IsExpired(XamlRoot)) return;
            await action();
        }
        catch (Exception ex)
        {
            SettingsResultText.Text = ex.Message;
            if (resultEdit) ResultEditStatusText.Text = ex.Message;
            throw;
        }
    });

    private async Task LoadEditEntriesAsync()
    {
        ClearResultEditor();
        var actorId = Actor.Id;
        var search = EditEntrySearchInput.Text.Trim();
        EditEntryInput.ItemsSource = await Task.Run(() => LabAdminService.GetEntriesAsync(actorId, search));
        EditEntryInput.SelectedIndex = -1;
        LoadEditEntryButton.IsEnabled = false;
        EditEntryDetailsText.Text = "Select a Laboratory Entry, then Load its Saved Results.";
    }

    private void ClearResultEditor()
    {
        _editedEntry = null;
        EditResultsList.ItemsSource = null;
        _draftResults = [];
        EditResultsPanel.Visibility = Visibility.Collapsed;
        SaveResultsButton.IsEnabled = false;
        ResultEditStatusText.Text = string.Empty;
    }

    private static string EditEntryDetails(LabEntryRecord entry) =>
        $"Entry {entry.EntryId} • {entry.PatientId} • {entry.PatientName}\n{entry.LaboratoryName} • Received {entry.DateTimeReceived:yyyy-MM-dd HH:mm} • Released: {entry.ReleasedText}";

    private void EditEntryInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ClearResultEditor();
        var entry = EditEntryInput.SelectedItem as LabEntryRecord;
        LoadEditEntryButton.IsEnabled = entry is not null;
        EditEntryDetailsText.Text = entry is null
            ? "Select a Laboratory Entry, then Load its Saved Results."
            : EditEntryDetails(entry);
    }

    private static LabTestRow CloneResult(LabTestRow row) => new()
    {
        Test = row.Test,
        Section = row.Section,
        Unit = row.Unit,
        ReferenceRange = row.ReferenceRange,
        LowerLimit = row.LowerLimit,
        UpperLimit = row.UpperLimit,
        Result = row.Result,
        Description = row.Description,
        AfbField = row.AfbField
    };

    private async Task LoadResultEditorAsync(int entryId)
    {
        ClearResultEditor();
        var actorId = Actor.Id;
        var entry = await Task.Run(() => LabAdminService.GetEntryAsync(actorId, entryId));
        var draft = new ObservableCollection<LabTestRow>(entry.Results.Select(CloneResult));
        var hematology = HematologyDifferential.AppliesTo(entry.LaboratoryCode);
        if (hematology) HematologyDifferential.Track(draft, calculateOnLoad: false);
        _editedEntry = entry;
        _draftResults = draft;
        EditEntryDetailsText.Text = EditEntryDetails(entry);
        EditResultsList.ItemsSource = draft;
        EditHematologyHelpText.Visibility = hematology ? Visibility.Visible : Visibility.Collapsed;
        EditResultsPanel.Visibility = Visibility.Visible;
        SaveResultsButton.IsEnabled = draft.Count > 0;
        ResultEditStatusText.Text = draft.Count == 0
            ? "This entry has no saved result rows to edit."
            : "Saved results loaded. Draft edits are not saved until you confirm Save results.";
    }

    private async void FindEditEntryButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(LoadEditEntriesAsync, resultEdit: true);

    private async void LoadEditEntryButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(async () =>
    {
        if (EditEntryInput.SelectedItem is not LabEntryRecord entry) throw new InvalidOperationException("Select a Laboratory Entry to Edit.");
        await LoadResultEditorAsync(entry.EntryId);
    }, resultEdit: true);

    private async void CancelResultEditButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(() =>
    {
        ClearResultEditor();
        ResultEditStatusText.Text = "Draft Discarded. Saved Results are Unchanged.";
        return Task.CompletedTask;
    }, resultEdit: true);

    private async void SaveResultsButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(async () =>
    {
        var entry = _editedEntry ?? throw new InvalidOperationException("Load the Saved Results Before Editing.");
        var confirmed = await SessionDialogs.ShowAsync(new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = "Save Corrected Results?",
            Content = $"Entry {entry.EntryId} • {entry.PatientId} • {entry.PatientName}\n\nSaving changed results clears the released status and stored signature images. Staff names and user attribution remain. Existing PDFs are unchanged. The corrected results require review and re-release.\n\nContinue?",
            PrimaryButtonText = "Save Results",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        }) == ContentDialogResult.Primary;
        if (!confirmed)
        {
            ResultEditStatusText.Text = "Save Cancelled. Draft Retained; Saved Results are unchanged.";
            return;
        }
        var actorId = Actor.Id;
        var results = _draftResults.Select(CloneResult).ToList();
        var changed = await Task.Run(() => LabAdminService.UpdateResultsAsync(actorId, entry.EntryId, entry.ResultsRevision, results));
        var status = changed
            ? "Results saved. Released status and stored signature images were cleared; review and re-release are required. Existing PDFs are unchanged."
            : "No Result Changes. Released status and stored signature images are unchanged.";
        try
        {
            await LoadResultEditorAsync(entry.EntryId);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{status} Reload failed: {ex.Message} Use Load saved results to refresh this entry.", ex);
        }
        ResultEditStatusText.Text = $"{status} Saved Results Reloaded.";
    }, resultEdit: true);

    private async Task<string?> PickExcelPathAsync(string prefix)
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(WindowId)
        {
            SuggestedFolder = AdministratorSettingsService.EnsureDefaultSaveDirectory(),
            SuggestedFileName = $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}",
            DefaultFileExtension = ".xlsx"
        };
        picker.FileTypeChoices.Add("Excel Workbook", new List<string> { ".xlsx" });
        var picked = await picker.PickSaveFileAsync();
        return SessionDialogs.IsExpired(XamlRoot) ? null : picked?.Path;
    }

    private async void ExportGeneratedReportButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(async () =>
    {
        var value = GeneratedReportYearInput.Value;
        if (!double.IsFinite(value) || value != Math.Floor(value)) throw new InvalidOperationException("Enter a whole report year from 1900 through 9999.");
        var year = (int)value;
        var path = await PickExcelPathAsync($"GeneratedReports_{year}");
        if (path is null) { SettingsResultText.Text = "Export Cancelled; no Workbook was Created."; return; }
        var actorId = Actor.Id;
        var skipped = await Task.Run(() => GeneratedReportService.ExportAsync(actorId, year, path));
        SettingsResultText.Text = skipped.Count == 0
            ? $"Generated {year} Excel Report Saved: {path}"
            : $"Generated {year} Excel Report Saved: {path} • {skipped.Count} entries skipped for an invalid date, listed in the activity log";
    });

    private async void ExportLaboratoryButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(async () =>
    {
        var path = await PickExcelPathAsync("LaboratoryEntryDatabase");
        if (path is null) { SettingsResultText.Text = "Export Cancelled; no Workbook was Created."; return; }
        var actorId = Actor.Id;
        await Task.Run(() => BackupService.ExportLaboratoryAsync(actorId, path));
        SettingsResultText.Text = $"Laboratory Excel Export Saved: {path}";
    });

    private async void ExportUsersButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(async () =>
    {
        var path = await PickExcelPathAsync("UserDatabase_Activity");
        if (path is null) { SettingsResultText.Text = "Export Cancelled; no Workbook was Created."; return; }
        var actorId = Actor.Id;
        await Task.Run(() => BackupService.ExportUsersAsync(actorId, path));
        SettingsResultText.Text = $"User and activity Excel Export Saved: {path}";
    });

    private async void CopySetupButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(async () =>
    {
        var picked = await new Microsoft.Windows.Storage.Pickers.FolderPicker(WindowId).PickSingleFolderAsync();
        if (picked is null || SessionDialogs.IsExpired(XamlRoot)) { SettingsResultText.Text = "Setup Copy Cancelled; No Files were Copied."; return; }
        var actorId = Actor.Id;
        var folder = await Task.Run(() => BackupService.CopySetupFilesAsync(actorId, picked.Path));
        SettingsResultText.Text = $"Setup Files Copied: {folder}. The Active Database and Encryption Key were not moved or copied.";
    });

    private async void BrowsePdfFolderButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(async () =>
    {
        var picked = await new Microsoft.Windows.Storage.Pickers.FolderPicker(WindowId).PickSingleFolderAsync();
        if (picked is null || SessionDialogs.IsExpired(XamlRoot)) { SettingsResultText.Text = "Folder Selection Cancelled; the PDF Folder location is unchanged."; return; }
        var actorId = Actor.Id;
        await Task.Run(() => AdministratorSettingsService.SavePdfDirectoryAsync(actorId, picked.Path));
        PdfFolderText.Text = await Task.Run(() => AdministratorSettingsService.GetPdfDirectoryAsync(actorId));
        SettingsResultText.Text = "PDF Folder save Location Updated for future saves. Existing PDF files were not moved.";
    });

    private async void ResetPdfFolderButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(async () =>
    {
        var actorId = Actor.Id;
        await Task.Run(() => AdministratorSettingsService.ResetPdfDirectoryAsync(actorId));
        PdfFolderText.Text = await Task.Run(() => AdministratorSettingsService.GetPdfDirectoryAsync(actorId));
        SettingsResultText.Text = @"Future PDF saves will start in the Documents\MRHUMedLIS month/day folders.";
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
    }

    // Mirrors failures into this section as well as the window status bar, which sits far above a long page.
    private Task PerformLicenseAsync(Func<Task> action) => PerformAsync(async () =>
    {
        LicenseResultText.Text = string.Empty;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            LicenseResultText.Text = ex.Message;
            throw;
        }
    });

    private static void CopyToClipboard(string value)
    {
        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        package.SetText(value);
        Clipboard.SetContent(package);
    }

    private async void GenerateLicenseKeyButton_Click(object sender, RoutedEventArgs e) => await PerformLicenseAsync(() =>
    {
        var deviceId = LicenseDeviceIdInput.Text.Trim().ToUpperInvariant();
        var key = LicenseService.GenerateKey(LicenseDeviceIdInput.Text, LicenseProductIdInput.Text);
        GeneratedLicenseKeyText.Text = key;
        CopyLicenseKeyButton.IsEnabled = true;
        LicenseResultText.Text = $"Key for {deviceId}: {key}. It activates that workstation only and is valid for {LicenseService.LicenseTermDays} days from activation.";
        return Task.CompletedTask;
    });

    private async void UseThisWorkstationButton_Click(object sender, RoutedEventArgs e) => await PerformLicenseAsync(() =>
    {
        LicenseDeviceIdInput.Text = LicenseService.DeviceId;
        LicenseProductIdInput.Text = LicenseService.ProductId;
        GeneratedLicenseKeyText.Text = string.Empty;
        CopyLicenseKeyButton.IsEnabled = false;
        return Task.CompletedTask;
    });

    private async void CopyLicenseKeyButton_Click(object sender, RoutedEventArgs e) => await PerformLicenseAsync(() =>
    {
        var key = GeneratedLicenseKeyText.Text.Trim();
        if (key.Length == 0) throw new InvalidOperationException("Generate a license key before copying it.");
        CopyToClipboard(key);
        LicenseResultText.Text = $"License key {key} copied.";
        return Task.CompletedTask;
    });

    private async void CopyDeviceIdButton_Click(object sender, RoutedEventArgs e) => await PerformLicenseAsync(() =>
    {
        CopyToClipboard(LicenseService.DeviceId);
        LicenseResultText.Text = $"Device ID {LicenseService.DeviceId} copied.";
        return Task.CompletedTask;
    });

    private void OpenActivationButton_Click(object sender, RoutedEventArgs e) => LicenseActivationWindow.Show();

    private async void RemoveLicenseButton_Click(object sender, RoutedEventArgs e) => await PerformLicenseAsync(async () =>
    {
        var deviceId = LicenseService.DeviceId;
        var confirmed = await ConfirmDeletionAsync("Remove Workstation License?",
            $"Remove the license seal stored for {deviceId}?\n\nThis workstation returns to the trial clock until a valid key is entered again. The key derived for this machine does not change.",
            deviceId, primaryText: "Remove License");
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

    private async void FindDeleteUserButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(LoadDeletionUsersAsync);

    private async void FindDeleteEntryButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(LoadDeletionEntriesAsync);

    private void DeleteUserInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DeleteUserInput.SelectedItem is not User user) { DeleteUserButton.IsEnabled = false; return; }
        DeleteUserDetailsText.Text = $"USER ID {user.Id} • {user.Username} • {user.RoleName} • {user.AccountStatus}";
        DeleteUserButton.IsEnabled = user.Id != Actor.Id && user.RoleName != AccountRoles.Superuser
            && !DatabaseService.IsPermanentUsername(user.Username)
            && (Actor.RoleName == AccountRoles.Superuser || user.RoleName == AccountRoles.Mls);
    }

    private void DeleteEntryInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DeleteEntryInput.SelectedItem is not LabEntryRecord entry) { DeleteEntryButton.IsEnabled = false; return; }
        DeleteEntryDetailsText.Text = $"Entry {entry.EntryId} • {entry.PatientName}\n{entry.LaboratoryName} • Received {entry.DateTimeReceived:yyyy-MM-dd HH:mm}";
        DeleteEntryButton.IsEnabled = true;
    }

    private async void DeleteUserButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(async () =>
    {
        if (DeleteUserInput.SelectedItem is not User user) throw new InvalidOperationException("Select a User to Delete.");
        if (!await ConfirmDeletionAsync("Delete User Account?",
            $"Permanently delete {user.Username} (USER ID {user.Id}) and its login credentials and password-recovery requests?\n\nSaved laboratory records, staff attribution and all activity logs will remain. This cannot be undone.", user.Username)) return;
        var actorId = Actor.Id;
        await Task.Run(() => AccountAdminService.DeleteUserAsync(actorId, user.Id, user.Username));
        await LoadDeletionUsersAsync();
        SettingsResultText.Text = $"User {user.Username} deleted. Historical laboratory attribution and all activity logs were retained.";
    });

    private async void DeleteEntryButton_Click(object sender, RoutedEventArgs e) => await PerformAsync(async () =>
    {
        if (DeleteEntryInput.SelectedItem is not LabEntryRecord entry) throw new InvalidOperationException("Select a Laboratory Entry to Delete.");
        if (!await ConfirmDeletionAsync("Delete Laboratory Entry?",
            $"Permanently delete Entry {entry.EntryId}, {entry.PatientId}, for {entry.PatientName}?\n\nThe request, results and saved signatories will be removed. All activity logs and existing PDF files will remain. This cannot be undone.", entry.EntryId.ToString(CultureInfo.InvariantCulture))) return;
        var actorId = Actor.Id;
        await Task.Run(() => LabAdminService.DeleteEntryAsync(actorId, entry.EntryId, entry.PatientId));
        if (EditEntryInput.SelectedItem is LabEntryRecord editEntry && editEntry.EntryId == entry.EntryId)
        {
            await LoadEditEntriesAsync();
            ResultEditStatusText.Text = "Entry Deleted. Its Result Draft was Discarded.";
        }
        await LoadDeletionEntriesAsync();
        SettingsResultText.Text = $"Entry {entry.EntryId} Deleted. All activity logs and existing PDF files were retained.";
    });

    private async Task<bool> ConfirmDeletionAsync(string title, string message, string confirmation,
        string primaryText = "Delete Permanently")
    {
        var input = new TextBox { Header = $"Type {confirmation} to Confirm", MaxLength = 100 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(input, "DeletionConfirmInput");
        var content = new StackPanel { Spacing = 14 };
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(input);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = title, Content = content,
            PrimaryButtonText = primaryText, CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false
        };
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = input.Text == confirmation;
        return await SessionDialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }
}
