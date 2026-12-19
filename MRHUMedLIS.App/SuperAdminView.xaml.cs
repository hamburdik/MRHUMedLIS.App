using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;
using Windows.ApplicationModel.DataTransfer;

namespace MRHUMedLIS.App;

public sealed partial class SuperAdminView : UserControl
{
    public SuperAdminView() => InitializeComponent();

    public User Actor { get; set; } = null!;
    public WindowId WindowId { get; set; }
    public Func<Func<Task>, Task> Run { get; set; } = action => action();
    public event EventHandler? AccessDenied;

    public async Task LoadAsync()
    {
        await AuthorizeAsync();
        await LoadLicenseInfoAsync();
        await LoadAppWordingsAsync();
        await LoadRequestFieldsAsync();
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

    #region Workstation Wordings
    /// <summary>
    /// One renameable set as the manager sees it: its catalog, the panel it is painted into, the rows it currently
    /// holds, and the words it uses when it speaks. Both cards are built the same way, so a wording gains a rename by
    /// adding one catalog line rather than by adding markup nobody can reach after the page loses its text.
    /// </summary>
    private sealed record WordingCard(
        WordingSet Set,
        StackPanel Host,
        Dictionary<string, string> Stored,
        Dictionary<string, TextBox> Inputs,
        string IdPrefix,
        string ScopeName,
        string Noun,
        string NothingTarget,
        string OpenedTarget,
        Button SaveButton,
        TextBlock ResultText);

    private Dictionary<string, string> _requestStored = new(StringComparer.Ordinal);
    private Dictionary<string, bool> _requestLogos = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> _requestInputs = new(StringComparer.Ordinal);
    private Dictionary<string, string> _appStored = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> _appInputs = new(StringComparer.Ordinal);
    private bool _loadingWordings;

    private WordingCard RequestCard => new(
        RequestFieldCatalog.Set, RequestFieldGroups, _requestStored, _requestInputs, "RequestField",
        "the Patient Laboratory Request page", "page", "The page",
        "A Patient Laboratory Request page that opens after this", SaveRequestFieldsButton, RequestFieldsResultText);

    private WordingCard AppCard => new(
        AppWordingCatalog.Set, AppWordingGroups, _appStored, _appInputs, "AppWording",
        "this workstation", "application", "The application",
        "A window that opens after this", SaveAppWordingsButton, AppWordingsResultText);

    private async Task LoadRequestFieldsAsync()
    {
        var actorId = Actor.Id;
        _requestStored = await Task.Run(() => RequestFieldSettingsService.ReadAsync(actorId));
        _requestLogos = await Task.Run(() => ReportLetterhead.Slots
            .ToDictionary(slot => slot, ReportLetterhead.IsReplaced, StringComparer.Ordinal));
        BuildRequestFields();
    }

    private async Task LoadAppWordingsAsync()
    {
        var actorId = Actor.Id;
        _appStored = await Task.Run(() => AppWordingSettingsService.ReadAsync(actorId));
        BuildWordingGroups(AppCard, key => ResetAppWordingAsync(key));
        UpdateWordingActions(AppCard, SaveAppWordingsButton);
    }

    /// <summary>
    /// The card is built from the catalog rather than written in XAML, so a field gains a rename by adding one
    /// catalog line, and a field the page loses cannot keep a stored wording nobody can reach.
    /// </summary>
    private void BuildRequestFields()
    {
        _loadingWordings = true;
        BuildWordingGroups(RequestCard, key => ResetRequestFieldAsync(key));
        RequestLogoRows.Children.Clear();
        foreach (var slot in ReportLetterhead.Slots) RequestLogoRows.Children.Add(BuildLogoRow(slot));
        _loadingWordings = false;
        UpdateRequestFieldActions();
    }

    private void BuildWordingGroups(WordingCard card, Func<string, Task> reset)
    {
        _loadingWordings = true;
        card.Host.Children.Clear();
        card.Inputs.Clear();
        foreach (var (key, title) in card.Set.Groups)
        {
            var fields = card.Set.InGroup(key).ToList();
            if (fields.Count == 0) continue;
            var group = new StackPanel { Spacing = 10 };
            group.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            foreach (var field in fields) group.Children.Add(BuildWordingRow(card, field, reset));
            card.Host.Children.Add(group);
        }
        _loadingWordings = false;
    }

    private FrameworkElement BuildWordingRow(WordingCard card, WordingDescriptor field, Func<string, Task> reset)
    {
        var set = card.Set;
        var renamed = card.Stored.ContainsKey(field.Key);
        var input = new TextBox
        {
            Text = set.Effective(field.Key, card.Stored),
            MaxLength = set.MaxLength,
            IsSpellCheckEnabled = false
        };
        card.Inputs[field.Key] = input;
        var suffix = "_" + field.Key.Replace('.', '_');
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(input, card.IdPrefix + suffix);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(input, field.Row + " of " + card.ScopeName);
        var resetButton = new Button { Content = "Reset", MinWidth = 66, IsEnabled = renamed };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(resetButton, card.IdPrefix + "Reset" + suffix);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(resetButton, "Print the designed wording of " + field.Row);
        var caption = new TextBlock
        {
            Text = renamed ? $"{field.Row} — the {card.Noun} was built with \"{field.Designed}\"" : field.Row,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        input.TextChanged += (_, _) =>
        {
            if (_loadingWordings) return;
            resetButton.IsEnabled = renamed || WordingSet.Normalize(input.Text) != field.Designed;
            UpdateWordingActions(card, card.SaveButton);
        };
        resetButton.Click += async (_, _) => await RunWordingsAsync(card.ResultText, () => reset(field.Key));
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(input, 0);
        Grid.SetColumn(resetButton, 1);
        grid.Children.Add(input);
        grid.Children.Add(resetButton);
        var row = new StackPanel { Spacing = 2 };
        row.Children.Add(caption);
        row.Children.Add(grid);
        return row;
    }

    private async Task ResetRequestFieldAsync(string fieldKey)
    {
        var actorId = Actor.Id;
        var card = RequestCard;
        var field = RequestFieldCatalog.Find(fieldKey)!;
        card.Inputs[fieldKey].Text = field.Designed;
        var removed = await Task.Run(() => RequestFieldSettingsService.ResetAsync(actorId, fieldKey));
        await LoadRequestFieldsAsync();
        RequestFieldsResultText.Text = ResetNotice(card, field.Row, removed);
    }

    private async Task ResetAppWordingAsync(string key)
    {
        var actorId = Actor.Id;
        var card = AppCard;
        var wording = AppWordingCatalog.Find(key)!;
        card.Inputs[key].Text = wording.Designed;
        var removed = await Task.Run(() => AppWordingSettingsService.ResetAsync(actorId, key));
        await LoadAppWordingsAsync();
        AppWordingsResultText.Text = ResetNotice(card, wording.Row, removed);
    }

    private FrameworkElement BuildLogoRow(string slot)
    {
        var replaced = _requestLogos.TryGetValue(slot, out var stored) && stored;
        var pick = new Button { Content = "Pick Image", MinWidth = 96 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(pick, "RequestLogoPick_" + slot);
        var reset = new Button { Content = "Reset", MinWidth = 66, IsEnabled = replaced };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(reset, "RequestLogoReset_" + slot);
        pick.Click += async (_, _) => await RunFieldsAsync(() => PickLogoAsync(slot));
        reset.Click += async (_, _) => await RunFieldsAsync(() => ResetLogoAsync(slot));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(pick);
        buttons.Children.Add(reset);
        var state = new TextBlock
        {
            Text = replaced ? "Shows the chosen image on this workstation."
                : $"Shows {ReportLetterhead.ShippedFileName(slot)}, the image shipped with the application.",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(state, "RequestLogoState_" + slot);
        var row = new StackPanel { Spacing = 4 };
        row.Children.Add(new TextBlock { Text = ReportLetterhead.DisplayName(slot), FontSize = 12 });
        row.Children.Add(state);
        row.Children.Add(buttons);
        return row;
    }

    private async Task PickLogoAsync(string slot)
    {
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(WindowId)
        {
            SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.PicturesLibrary,
            ViewMode = Microsoft.Windows.Storage.Pickers.PickerViewMode.Thumbnail
        };
        foreach (var extension in new[] { ".png", ".jpg", ".jpeg" }) picker.FileTypeFilter.Add(extension);
        var file = await picker.PickSingleFileAsync();
        if (file is null || SessionDialogs.IsExpired(XamlRoot))
        {
            RequestFieldsResultText.Text = $"No image was chosen. The {ReportLetterhead.DisplayName(slot).ToLowerInvariant()} is unchanged.";
            return;
        }
        // The copy is validated and written under the slot's own name, so nothing the operator picked is read again.
        await Task.Run(() => ReportLetterhead.Apply(slot, file.Path));
        await LoadRequestFieldsAsync();
        RequestFieldsResultText.Text = $"{ReportLetterhead.DisplayName(slot)} now shows on the request page and in every report of this workstation.";
    }

    private async Task ResetLogoAsync(string slot)
    {
        await Task.Run(() => ReportLetterhead.Reset(slot));
        await LoadRequestFieldsAsync();
        RequestFieldsResultText.Text =
            $"{ReportLetterhead.DisplayName(slot)} shows {ReportLetterhead.ShippedFileName(slot)} again on the request page and in every report.";
    }

    private void UpdateRequestFieldActions() => UpdateWordingActions(RequestCard, SaveRequestFieldsButton);

    private void UpdateWordingActions(WordingCard card, Button save)
    {
        if (_loadingWordings) return;
        save.IsEnabled = card.Inputs.Any(entry =>
            !string.Equals(WordingSet.Normalize(entry.Value.Text),
                card.Set.Effective(entry.Key, card.Stored), StringComparison.Ordinal));
    }

    /// <summary>What a save did, said the way both cards say it: the wording shows in a window that opens after this.</summary>
    private static string SavedNotice(WordingCard card, int changed) => changed switch
    {
        0 => $"Nothing was saved. {card.NothingTarget} already prints these wordings.",
        1 => $"One wording was saved. {card.OpenedTarget} shows it.",
        _ => $"{changed} wordings were saved. {card.OpenedTarget} shows them."
    };

    /// <summary>What a reset of the whole set did, counting the wordings that went back to their designed text.</summary>
    private static string ResetAllNotice(WordingCard card, int removed) => removed == 0
        ? $"No wording of {card.ScopeName} was renamed on this workstation. Every wording already prints its designed text."
        : $"{removed} wording{(removed == 1 ? "" : "s")} print the wording the {card.Noun} was built with again.";

    private static string ResetNotice(WordingCard card, string row, bool removed) => removed
        ? $"{row} prints the wording the {card.Noun} was built with again."
        : $"{row} was not renamed on this workstation.";

    private async void SaveRequestFieldsButton_Click(object sender, RoutedEventArgs e) => await RunFieldsAsync(async () =>
    {
        var actorId = Actor.Id;
        var card = RequestCard;
        var staged = card.Inputs.ToDictionary(entry => entry.Key, entry => (string?)entry.Value.Text);
        var changed = await Task.Run(() => RequestFieldSettingsService.SaveAsync(actorId, staged));
        await LoadRequestFieldsAsync();
        RequestFieldsResultText.Text = SavedNotice(card, changed);
    });

    private async void ResetRequestFieldsButton_Click(object sender, RoutedEventArgs e) => await RunFieldsAsync(async () =>
    {
        var actorId = Actor.Id;
        var card = RequestCard;
        foreach (var entry in card.Inputs) entry.Value.Text = RequestFieldCatalog.Designed(entry.Key);
        var removed = await Task.Run(() => RequestFieldSettingsService.ResetAllAsync(actorId));
        await LoadRequestFieldsAsync();
        RequestFieldsResultText.Text = ResetAllNotice(card, removed);
    });

    private async void SaveAppWordingsButton_Click(object sender, RoutedEventArgs e) => await RunWordingsAsync(AppWordingsResultText, async () =>
    {
        var actorId = Actor.Id;
        var card = AppCard;
        var staged = card.Inputs.ToDictionary(entry => entry.Key, entry => (string?)entry.Value.Text);
        var changed = await Task.Run(() => AppWordingSettingsService.SaveAsync(actorId, staged));
        await LoadAppWordingsAsync();
        AppWordingsResultText.Text = SavedNotice(card, changed);
    });

    private async void ResetAppWordingsButton_Click(object sender, RoutedEventArgs e) => await RunWordingsAsync(AppWordingsResultText, async () =>
    {
        var actorId = Actor.Id;
        var card = AppCard;
        foreach (var entry in card.Inputs) entry.Value.Text = AppWordingCatalog.Designed(entry.Key);
        var removed = await Task.Run(() => AppWordingSettingsService.ResetAllAsync(actorId));
        await LoadAppWordingsAsync();
        AppWordingsResultText.Text = ResetAllNotice(card, removed);
    });

    private Task RunFieldsAsync(Func<Task> action) => RunWordingsAsync(RequestFieldsResultText, action);

    private Task RunWordingsAsync(TextBlock result, Func<Task> action) => Run(async () =>
    {
        result.Text = string.Empty;
        try
        {
            await AuthorizeAsync();
            if (SessionDialogs.IsExpired(XamlRoot)) return;
            await action();
        }
        catch (Exception ex)
        {
            result.Text = ex.Message;
            throw;
        }
    });
    #endregion
}
