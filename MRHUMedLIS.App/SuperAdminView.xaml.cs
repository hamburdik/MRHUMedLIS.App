using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

namespace MRHUMedLIS.App;

/// <summary>
/// The vendor's wording desk: what this workstation reads on its own face and on the Patient Laboratory Request page,
/// plus the two letterhead images every report embeds. Both cards are built from their catalogs, so a wording gains a
/// rename by adding one catalog line. Licensing this workstation stands on its own tab.
/// </summary>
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

    #region Workstation Wordings
    /// <summary>
    /// One renameable set as the manager sees it: its catalog, the panel it is painted into, the rows it currently
    /// holds, and the words it uses when it speaks. Both cards are built the same way, so a wording gains a rename by
    /// adding one catalog line rather than by adding markup nobody can reach after the page loses its text. A card that
    /// files its wordings in sections is built with a save and a reset under each heading, held in GroupSaves by group,
    /// and then has no whole-card button at all, because those headings already reach every wording the card prints.
    /// </summary>
    private sealed record WordingCard(
        WordingSet Set,
        StackPanel Host,
        Dictionary<string, string> Stored,
        Dictionary<string, TextBox> Inputs,
        Dictionary<string, ReportFieldStyle> Styles,
        string IdPrefix,
        string ScopeName,
        string ResetScope,
        string Noun,
        string NothingTarget,
        string OpenedTarget,
        Button? SaveButton,
        TextBlock ResultText,
        Dictionary<string, Button> GroupSaves);

    /// <summary>A set that is renamed but never restyled reads its typography from here, which stays empty.</summary>
    private static readonly Dictionary<string, ReportFieldStyle> NoStyles = new(StringComparer.Ordinal);

    /// <summary>A card without section actions never fills this, so it shares one empty dictionary.</summary>
    private static readonly Dictionary<string, Button> NoGroupSaves = new(StringComparer.Ordinal);

    private Dictionary<string, string> _requestStored = new(StringComparer.Ordinal);
    private Dictionary<string, bool> _requestLogos = new(StringComparer.Ordinal);
    private string _patientPrefix = PatientIdentifier.OrganizationPrefix;
    private readonly Dictionary<string, TextBox> _requestInputs = new(StringComparer.Ordinal);
    private Dictionary<string, string> _appStored = new(StringComparer.Ordinal);
    private Dictionary<string, ReportFieldStyle> _appStyles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> _appInputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _appGroupSaves = new(StringComparer.Ordinal);
    private bool _loadingWordings;

    private WordingCard RequestCard => new(
        RequestFieldCatalog.Set, RequestFieldGroups, _requestStored, _requestInputs, NoStyles, "RequestField",
        "the Patient Laboratory Request page", "the letterhead lines of the page", "page", "The page",
        "A Patient Laboratory Request page that opens after this", SaveRequestFieldsButton, RequestFieldsResultText,
        NoGroupSaves);

    /// <summary>
    /// The workstation wordings, offered under their own headings only. A save or a reset of the whole card would sit
    /// directly under the last heading and read as that heading's own pair, and it would undo a section the vendor is
    /// not looking at, so each heading carries the only pair printed beside it.
    /// </summary>
    private WordingCard AppCard => new(
        AppWordingCatalog.Set, AppWordingGroups, _appStored, _appInputs, _appStyles, "AppWording",
        "this workstation", "this workstation", "application", "The application",
        "A window that opens after this", null, AppWordingsResultText, _appGroupSaves);

    private async Task LoadRequestFieldsAsync()
    {
        var actorId = Actor.Id;
        // The stored letterhead lines, the Patient ID start and the replaced logo files feed one card and none waits on
        // another, so the tab reads them together instead of one after the other.
        var storedRead = Task.Run(() => RequestFieldSettingsService.ReadAsync(actorId));
        var prefixRead = Task.Run(RequestFieldSettingsService.ReadPatientPrefixAsync);
        var logoRead = Task.Run(() => ReportLetterhead.Slots
            .ToDictionary(slot => slot, ReportLetterhead.IsReplaced, StringComparer.Ordinal));
        _requestStored = await storedRead;
        _patientPrefix = await prefixRead;
        _requestLogos = await logoRead;
        BuildRequestFields();
        PaintPatientPrefix(_patientPrefix);
    }

    private async Task LoadAppWordingsAsync()
    {
        var actorId = Actor.Id;
        var storedRead = Task.Run(() => AppWordingSettingsService.ReadAsync(actorId));
        var styleRead = Task.Run(() => AppWordingSettingsService.ReadStylesAsync(actorId));
        _appStored = await storedRead;
        _appStyles = await styleRead;
        BuildWordingGroups(AppCard, key => ResetAppWordingAsync(key),
            group => SaveAppWordingGroupAsync(group), group => ResetAppWordingGroupAsync(group));
        UpdateWordingActions(AppCard);
    }

    /// <summary>
    /// The card is built from the catalog rather than written in XAML, so a field gains a rename by adding one
    /// catalog line, and a field the page loses cannot keep a stored wording nobody can reach.
    /// </summary>
    private void BuildRequestFields()
    {
        _loadingWordings = true;
        // Only the letterhead lines of the request page are offered any more. The rest of the page prints its designed
        // wording, and a rename stored before this group was withdrawn still shows, because the page reads the stored
        // wording rather than this card.
        BuildWordingGroups(RequestCard, key => ResetRequestFieldAsync(key), null, null,
            RequestFieldCatalog.LetterheadGroup);
        RequestLogoRows.Children.Clear();
        foreach (var slot in ReportLetterhead.Slots) RequestLogoRows.Children.Add(BuildLogoRow(slot));
        _loadingWordings = false;
        UpdateRequestFieldActions();
    }

    private void BuildWordingGroups(WordingCard card, Func<string, Task> reset,
        Func<string, Task>? saveGroup = null, Func<string, Task>? resetGroup = null, params string[] onlyGroups)
    {
        _loadingWordings = true;
        card.Host.Children.Clear();
        card.Inputs.Clear();
        card.GroupSaves.Clear();
        foreach (var (key, title) in card.Set.Groups)
        {
            if (onlyGroups.Length > 0 && !onlyGroups.Contains(key, StringComparer.Ordinal)) continue;
            var fields = card.Set.InGroup(key).ToList();
            if (fields.Count == 0) continue;
            var group = new StackPanel { Spacing = 10 };
            group.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            if (card.Set.CarriesStyles && fields.Any(field => !field.Styleable))
            {
                var note = new TextBlock
                {
                    Text = "A wording that prints where Windows draws the text — a title bar or the "
                        + "notification area — keeps the typeface the application was built with, so it is "
                        + "renamed here but never restyled.",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x5A, 0x5A, 0x5A))
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(note, card.IdPrefix + "StyleNote_" + key);
                group.Children.Add(note);
            }
            foreach (var field in fields) group.Children.Add(BuildWordingRow(card, field, reset));
            if (saveGroup is not null && resetGroup is not null) group.Children.Add(BuildGroupActions(card, key, title, saveGroup, resetGroup));
            card.Host.Children.Add(group);
        }
        _loadingWordings = false;
    }

    /// <summary>
    /// The save and the reset of one section, held under the rows they act on, so renaming the login page cannot save or
    /// undo a wording of the windows beside it. The reset of a section is offered whether or not it carries a rename,
    /// because the notice says what it found either way.
    /// </summary>
    private StackPanel BuildGroupActions(WordingCard card, string group, string title,
        Func<string, Task> saveGroup, Func<string, Task> resetGroup)
    {
        var save = new Button { Content = "Save Wording", MinWidth = 118, IsEnabled = false };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(save, card.IdPrefix + "GroupSave_" + group);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(save, "Save the wordings of " + title);
        var reset = new Button { Content = "Reset All", MinWidth = 96 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(reset, card.IdPrefix + "GroupReset_" + group);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(reset, "Reset the wordings of " + title);
        save.Click += async (_, _) => await RunWordingsAsync(card.ResultText, () => saveGroup(group));
        reset.Click += async (_, _) => await RunWordingsAsync(card.ResultText, () => resetGroup(group));
        card.GroupSaves[group] = save;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        actions.Children.Add(save);
        actions.Children.Add(reset);
        return actions;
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
            UpdateWordingActions(card);
        };
        resetButton.Click += async (_, _) => await RunWordingsAsync(card.ResultText, () => reset(field.Key));
        // A wording that prints on text this application owns may also be given the sheet's own typography.
        var styleButton = card.Set.CarriesStyles && field.Styleable ? BuildStyleButton(card, field, suffix) : null;
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(input, 0);
        if (styleButton is not null)
        {
            Grid.SetColumn(styleButton, 1);
            Grid.SetColumn(resetButton, 2);
            grid.Children.Add(styleButton);
        }
        else
        {
            // The room a style button would take, so the reset buttons of the rows line up in one column.
            var placeholder = new Border { Width = StyleButtonWidth };
            Grid.SetColumn(placeholder, 1);
            grid.Children.Add(placeholder);
            Grid.SetColumn(resetButton, 2);
        }
        grid.Children.Add(input);
        grid.Children.Add(resetButton);
        var row = new StackPanel { Spacing = 2 };
        row.Children.Add(caption);
        row.Children.Add(grid);
        return row;
    }

    private const double StyleButtonWidth = 56;

    private Button BuildStyleButton(WordingCard card, WordingDescriptor field, string suffix)
    {
        var styled = card.Styles.ContainsKey(field.Key);
        var button = new Button
        {
            Content = styled ? "Aa \u2713" : "Aa",
            MinWidth = StyleButtonWidth,
            Padding = new Thickness(8, 2, 8, 2)
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, card.IdPrefix + "Style" + suffix);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "Text style of " + field.Row + " of " + card.ScopeName);
        var key = field.Key;
        button.Click += async (_, _) => await RunWordingsAsync(card.ResultText, () => StyleWordingAsync(card, key));
        return button;
    }

    /// <summary>
    /// Offers the typography of one wording and stores what was chosen. A style is kept apart from the wording, so
    /// clearing it leaves a rename standing and resetting a rename leaves the chosen typeface behind.
    /// </summary>
    private async Task StyleWordingAsync(WordingCard card, string key)
    {
        var actorId = Actor.Id;
        var field = AppWordingCatalog.Find(key)!;
        var current = card.Styles.TryGetValue(key, out var stored) ? stored.Copy() : new ReportFieldStyle();
        var sample = AppWordingCatalog.Effective(key, card.Stored);
        var chosen = await WordingStyleDialog.ShowAsync(XamlRoot, field.Row, sample, current);
        if (chosen is null) return;
        var applied = await Task.Run(() => AppWordingSettingsService.SaveStyleAsync(actorId, key, chosen.Style));
        await LoadAppWordingsAsync();
        card.ResultText.Text = chosen.Cleared
            ? $"{field.Row} prints with the typography the application was built with."
            : applied
                ? $"{field.Row} prints in its chosen typography. {card.OpenedTarget} shows it."
                : $"{field.Row} already prints in that typography.";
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
        OverdueWatch.AnnounceIdentityChange();
        AppWordingsResultText.Text = ResetNotice(card, wording.Row, removed);
    }

    /// <summary>
    /// Stores the wordings of one section that the vendor staged. A wording of another section keeps what is typed in
    /// its box without committing it, so saving the login page cannot publish a half-typed name of a window.
    /// </summary>
    private async Task SaveAppWordingGroupAsync(string group)
    {
        var actorId = Actor.Id;
        var card = AppCard;
        var staged = card.Set.InGroup(group).ToDictionary(
            field => field.Key, field => (string?)card.Inputs[field.Key].Text, StringComparer.Ordinal);
        var changed = await Task.Run(() => AppWordingSettingsService.SaveAsync(actorId, staged));
        await LoadAppWordingsAsync();
        // The name of the icon is the one wording that prints on a surface already standing, so it is handed to the
        // shell again rather than left for the next launch.
        OverdueWatch.AnnounceIdentityChange();
        AppWordingsResultText.Text = SavedNotice(card, changed, card.Set.GroupTitle(group));
    }

    /// <summary>
    /// Puts the wordings of one section back and leaves every other section as the vendor set it, so undoing the login
    /// page does not take the name of the windows with it.
    /// </summary>
    private async Task ResetAppWordingGroupAsync(string group)
    {
        var actorId = Actor.Id;
        var card = AppCard;
        foreach (var field in card.Set.InGroup(group)) card.Inputs[field.Key].Text = field.Designed;
        var removed = await Task.Run(() => AppWordingSettingsService.ResetGroupAsync(actorId, group));
        await LoadAppWordingsAsync();
        OverdueWatch.AnnounceIdentityChange();
        AppWordingsResultText.Text = ResetAllNotice(card, removed, card.Set.GroupTitle(group));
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
        LetterheadImages.AnnounceChange();
        await LoadRequestFieldsAsync();
        RequestFieldsResultText.Text = $"{ReportLetterhead.DisplayName(slot)} now shows on every page and in every report of this workstation.";
    }

    private async Task ResetLogoAsync(string slot)
    {
        await Task.Run(() => ReportLetterhead.Reset(slot));
        LetterheadImages.AnnounceChange();
        await LoadRequestFieldsAsync();
        RequestFieldsResultText.Text =
            $"{ReportLetterhead.DisplayName(slot)} shows {ReportLetterhead.ShippedFileName(slot)} again on every page and in every report.";
    }

    private void UpdateRequestFieldActions() => UpdateWordingActions(RequestCard);

    private void UpdateWordingActions(WordingCard card)
    {
        if (_loadingWordings) return;
        if (card.SaveButton is { } save)
            save.IsEnabled = card.Inputs.Any(entry => StandsForChange(card, entry.Key, entry.Value));
        foreach (var entry in card.GroupSaves)
            entry.Value.IsEnabled = card.Set.InGroup(entry.Key).Any(field =>
                card.Inputs.TryGetValue(field.Key, out var box) && StandsForChange(card, field.Key, box));
    }

    /// <summary>Whether the text of one wording box differs from the wording it prints now.</summary>
    private static bool StandsForChange(WordingCard card, string key, TextBox box) =>
        !string.Equals(WordingSet.Normalize(box.Text), card.Set.Effective(key, card.Stored), StringComparison.Ordinal);

    /// <summary>
    /// What a save did, said the way both cards say it: the wording shows in a window that opens after this. A save of
    /// one section names the section, because the wordings it left alone are the ones the vendor did not commit.
    /// </summary>
    private static string SavedNotice(WordingCard card, int changed, string? group = null) => (group is null ? "" : group + ": ") + changed switch
    {
        0 => $"Nothing was saved. {card.NothingTarget} already prints these wordings.",
        1 => $"One wording was saved. {card.OpenedTarget} shows it.",
        _ => $"{changed} wordings were saved. {card.OpenedTarget} shows them."
    };

    /// <summary>What a reset did, counting the wordings that went back to their designed text.</summary>
    private static string ResetAllNotice(WordingCard card, int removed, string? group = null) => removed == 0
        ? group is null
            ? $"Nothing was reset. No wording of {card.ResetScope} carries a rename, so every wording prints its designed text."
            : $"{group}: nothing was reset. No wording of this section carries a rename, so every wording prints its designed text."
        : (group is null ? "" : group + ": ")
            + removed + (removed == 1 ? " wording prints" : " wordings print")
            + $" the wording the {card.Noun} was built with again.";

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
        var removed = await Task.Run(() => RequestFieldSettingsService.ResetLetterheadAsync(actorId));
        await LoadRequestFieldsAsync();
        RequestFieldsResultText.Text = ResetAllNotice(card, removed);
    });

    /// <summary>
    /// The head of this workstation's Patient IDs, painted beside the wordings it shares a tab with. The box holds only
    /// the head: the laboratory form and the issued number behind it belong to the request and are never typed here.
    /// </summary>
    private void PaintPatientPrefix(string standing)
    {
        _loadingWordings = true;
        PatientPrefixInput.Text = standing;
        _loadingWordings = false;
        UpdatePatientPrefix(standing);
    }

    private void UpdatePatientPrefix(string standing)
    {
        var typed = PatientIdentifier.NormalizePrefix(PatientPrefixInput.Text);
        var error = PatientIdentifier.ValidatePrefix(typed);
        if (error is not null)
        {
            PatientPrefixState.Text = error;
            SavePatientPrefixButton.IsEnabled = false;
            return;
        }
        var moved = typed != standing;
        PatientPrefixState.Text = moved
            ? $"An identifier reads {typed}-LABURIA-… The form and the number behind the start stay as issued. Saving re-heads every Patient ID already stored."
            : $"An identifier reads {typed}-LABURIA-…, where the start is the clinic, LABURIA is its laboratory form and the last part is the number issued for that request. Only the start is chosen here.";
        SavePatientPrefixButton.IsEnabled = moved;
        ResetPatientPrefixButton.IsEnabled = typed != PatientIdentifier.OrganizationPrefix;
    }

    private void PatientPrefixInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingWordings) return;
        UpdatePatientPrefix(_patientPrefix);
    }

    private async void SavePatientPrefixButton_Click(object sender, RoutedEventArgs e) => await RunFieldsAsync(async () =>
    {
        var actorId = Actor.Id;
        var typed = PatientPrefixInput.Text;
        var moved = await Task.Run(() => RequestFieldSettingsService.SavePatientPrefixAsync(actorId, typed));
        await LoadRequestFieldsAsync();
        var head = PatientIdentifier.NormalizePrefix(typed);
        RequestFieldsResultText.Text = moved == 0
            ? $"{head} now heads every Patient ID of this workstation. No stored identifier carried the older start."
            : $"{head} now heads every Patient ID of this workstation, and {moved} saved identifier(s) were re-headed to it.";
    });

    private async void ResetPatientPrefixButton_Click(object sender, RoutedEventArgs e) => await RunFieldsAsync(async () =>
    {
        var actorId = Actor.Id;
        var moved = await Task.Run(() => RequestFieldSettingsService.ResetPatientPrefixAsync(actorId));
        await LoadRequestFieldsAsync();
        RequestFieldsResultText.Text = moved == 0
            ? $"{PatientIdentifier.OrganizationPrefix} heads every Patient ID again."
            : $"{PatientIdentifier.OrganizationPrefix} heads every Patient ID again, and {moved} saved identifier(s) were moved back.";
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
