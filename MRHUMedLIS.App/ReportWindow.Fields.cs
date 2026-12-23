using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;
using Windows.Storage.Pickers;

namespace MRHUMedLIS.App;

/// <summary>
/// The editable side of the report preview: the drawer with the built-in field editors, the test row editor
/// and the custom field manager. Every change lands in the report document, never in the saved laboratory
/// rows, so the database keeps the original results while the printed sheet shows the operator's edits.
/// </summary>
public sealed partial class ReportWindow
{
    private const string CollectEditsScript = """
        (function () {
          var values = {};
          var nodes = document.querySelectorAll('[data-field]');
          for (var i = 0; i < nodes.length; i++) {
            // The text is read without the printed capitalisation, so a heading that only looks changed
            // because the sheet prints it in upper case is not mistaken for an edit.
            values[nodes[i].getAttribute('data-field')] = (nodes[i].textContent || '').replace(/\r/g, '');
          }
          return JSON.stringify(values);
        })()
        """;

    /// <summary>
    /// Finds where the printed half of the long bond sheet falls. The page is laid out with the printed metrics
    /// for the measuring pass, because the preview enlarges the sheet: without them a report that the print shrinks
    /// back under the cut line would be flagged anyway.
    /// </summary>
    private const string HalfSheetScript = """
        (function () {
          var body = document.body;
          if (!body) return '';
          var half = 6.5 * 96;
          var original = body.className;
          var unit = '';
          var depth = 0;
          body.className = original + ' measure';
          try {
            var top = body.getBoundingClientRect().top;
            var nodes = document.querySelectorAll('[data-unit]');
            for (var i = 0; i < nodes.length; i++) {
              var rect = nodes[i].getBoundingClientRect();
              var bottom = (rect.bottom - top) * 25.4 / 96;
              if (bottom > depth) depth = bottom;
              if (rect.height === 0 || unit !== '') continue;
              if (rect.bottom - top > half) unit = nodes[i].getAttribute('data-unit') || '';
            }
          } finally { body.className = original; }
          return JSON.stringify({ unit: unit, mm: Math.round(depth) });
        })()
        """;

    /// <summary>
    /// Moves the dashed rule of the edit preview down to the first unit that prints red. The cut line is measured
    /// with the printed metrics, so on the enlarged preview it can fall inside content that still prints black,
    /// while the exported sheet keeps the rule on the physical half of the paper.
    /// </summary>
    private const string HalfSheetRuleScript = """
        (function () {
          var body = document.body;
          var mark = body ? body.querySelector('.half-mark') : null;
          if (!mark) return '';
          var past = body.querySelector('[data-past="1"]');
          if (!past) { mark.style.top = ''; return ''; }
          var top = Math.round(past.getBoundingClientRect().top - body.getBoundingClientRect().top);
          mark.style.top = (top > 0 ? top : 0) + 'px';
          return String(top);
        })()
        """;

    /// <summary>What one measuring pass reported: the first unit past the cut line and how deep the sheet prints.</summary>
    private sealed record HalfSheetMeasurement
    {
        [JsonPropertyName("unit")]
        public string? Unit { get; init; }

        [JsonPropertyName("mm")]
        public int Millimetres { get; init; }
    }

    /// <summary>The label a style choice uses for the sheet's own design.</summary>
    private const string AsPrinted = "(as printed)";

    private const int HalfSheetMm = 165;

    private TextBlock? _halfSheetNotice;
    /// <summary>How deep the last measuring pass found the printed sheet, in millimetres from its top edge.</summary>
    private int _halfSheetDepth;
    private Dictionary<string, bool> _logoStates = new(StringComparer.Ordinal);

    private bool _updatingDrawer;
    /// <summary>Which drawer sections the operator left open, so a rebuilt drawer does not fold them away.</summary>
    private readonly Dictionary<string, bool> _sectionStates = new(StringComparer.Ordinal);
    /// <summary>The saved rows of the request, so the badge can tell an edited row from an untouched one.</summary>
    private readonly List<ReportTableRow> _savedRows = new();

    // ---- document lifecycle -------------------------------------------------------------------

    private async Task LoadDocumentAsync()
    {
        var actorId = _actorId;
        var entry = _loadedEntry ?? await Task.Run(() => LabAdminService.GetEntryAsync(actorId, _entryId));
        _loadedEntry = entry;
        _document = await Task.Run(() => ReportDocumentService.LoadAsync(actorId, entry));
        _editState = EditState();
        UpdateEditedBadge();
    }

    /// <summary>The part of the document the operator can change, used to spot unsaved work.</summary>
    private string EditState()
    {
        var rows = _document.TableRows.Select(row => JsonSerializer.Serialize(new
        {
            row.Section, row.Test, row.Result, row.Unit, row.ReferenceRange, row.LowerLimit, row.UpperLimit,
            row.Description, row.AfbField, row.Flag, row.CustomValues
        })).ToList();
        return JsonSerializer.Serialize(new
        {
            _document.BuiltInOverrides, _document.Signatories.Overrides, _document.CustomFieldDefs,
            _document.CustomFieldValues, rows, _document.AutoFlagging, _document.FieldStyles, _document.CaptionTexts
        });
    }

    private bool IsDirty => EditState() != _editState;

    private async Task SaveDocumentAsync()
    {
        var actorId = _actorId;
        await CollectInlineEditsAsync();
        await Task.Run(() => ReportDocumentService.SaveAsync(actorId, _document));
        _editState = EditState();
        UpdateEditedBadge();
    }

    /// <summary>Keeps the saved document in step with the exported sheet, so a reprint reproduces it.</summary>
    private async Task EnsureDocumentSavedAsync()
    {
        if (!IsDirty) return;
        await SaveDocumentAsync();
    }

    /// <summary>Asks what to do with unsaved report edits. Returns false when the window must stay open.</summary>
    private async Task<bool> SaveOrDiscardDocumentAsync()
    {
        // Values typed straight into the preview live in the browser until they are read back.
        await CollectInlineEditsAsync();
        if (!IsDirty) return true;
        var result = await SessionDialogs.ShowAsync(new ContentDialog
        {
            Title = "Save the report changes?",
            Content = "This report has edited fields that are not saved yet.\n\n" +
                "Save them with this laboratory request before closing?",
            PrimaryButtonText = "Yes", SecondaryButtonText = "No", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = Content.XamlRoot
        });
        if (result == ContentDialogResult.Primary)
        {
            await SaveDocumentAsync();
            return true;
        }
        return result == ContentDialogResult.Secondary;
    }

    // ---- preview ------------------------------------------------------------------------------

    private async void EditFieldsToggle_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await CollectInlineEditsAsync();
        _editing = EditFieldsToggle.IsChecked == true;
        ReportBrowser.CoreWebView2.Settings.IsScriptEnabled = _editing;
        FieldDrawer.Visibility = _editing ? Visibility.Visible : Visibility.Collapsed;
        if (_editing)
        {
            MaximizeForEditing();
            await RefreshLogoStatesAsync();
            BuildFieldDrawer();
        }
        var entry = await ResolveEntryAsync();
        await RenderPreviewAsync(entry, _editing);
        UpdateEditedBadge();
        ReportStatusText.Text = _editing
            ? "Edit Fields is on. Change any value in the preview or in the Custom & Editable Fields panel, then Save Changes."
            : "Edit Fields is off. The preview shows the report as it prints.";
    });

    /// <summary>
    /// Fills the screen while the panel is open, because the preview and the editors share the width.
    /// Turning editing off leaves the window as the operator left it: only they decide when to restore it.
    /// </summary>
    private void MaximizeForEditing()
    {
        if (AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter presenter) return;
        if (presenter.State != Microsoft.UI.Windowing.OverlappedPresenterState.Maximized) presenter.Maximize();
    }

    /// <summary>
    /// Widens or narrows the panel from the slider pinned under it. The printed sheet has its own width,
    /// so the change moves the preview aside without disturbing anything the report prints.
    /// </summary>
    private void SetDrawerWidth(double value)
    {
        var width = Math.Round(value);
        FieldDrawer.Width = width;
        DrawerWidthText.Text = $"{width:0} px";
    }

    private void ScheduleRender()
    {
        UpdateEditedBadge();
        if (_renderTimer is null || _closed) return;
        _renderPending = true;
        _renderTimer.Stop();
        _renderTimer.Start();
    }

    private async Task RefreshPreviewAsync()
    {
        if (!_renderPending || _closed || _sessionExpired) return;
        _renderPending = false;
        await CollectInlineEditsAsync();
        var entry = await ResolveEntryAsync();
        await RenderPreviewAsync(entry, _editing);
        UpdateEditedBadge();
    }

    /// <summary>Renders the preview again, so the values typed into it are dropped.</summary>
    private async Task RenderWithoutInlineEditsAsync()
    {
        var entry = await ResolveEntryAsync();
        await RenderPreviewAsync(entry, _editing);
        UpdateEditedBadge();
    }

    private async Task RestoreEditPreviewAsync()
    {
        if (!_editing || _closed || _sessionExpired) return;
        var entry = await ResolveEntryAsync();
        await RenderPreviewAsync(entry, editable: true);
    }

    /// <summary>
    /// Measures where the printed sheet's half falls and renders again so the overflow is marked. Only the red
    /// units and the dashed rule change between the two passes, so the line cannot move itself into a loop.
    /// </summary>
    private async Task MeasureHalfSheetAsync(LabEntryRecord entry)
    {
        if (!_editing || _closed || ReportBrowser.CoreWebView2 is null) return;
        string raw;
        try { raw = await ReportBrowser.CoreWebView2.ExecuteScriptAsync(HalfSheetScript); }
        catch (Exception) { return; }
        string? json;
        try { json = JsonSerializer.Deserialize<string>(raw); }
        catch (JsonException) { return; }
        if (string.IsNullOrEmpty(json)) return;
        HalfSheetMeasurement? measured;
        try { measured = JsonSerializer.Deserialize<HalfSheetMeasurement>(json); }
        catch (JsonException) { return; }
        if (measured is null) return;
        var unit = measured.Unit ?? string.Empty;
        // Only a name the renderer could have written is worth storing; the document keeps it for the export.
        if (unit.Length > 0 && !unit.Contains('.', StringComparison.Ordinal)) return;
        _halfSheetDepth = measured.Millimetres;
        if (!string.Equals(unit, _document.HalfSheetFrom, StringComparison.Ordinal))
        {
            _document.HalfSheetFrom = unit;
            await RenderPreviewAsync(entry, editable: true, remeasure: false);
        }
        UpdateHalfSheetNotice();
    }

    /// <summary>Puts the dashed cut rule of the preview at the top of the part of the sheet that prints red.</summary>
    private async Task PositionHalfSheetRuleAsync()
    {
        if (_document.HalfSheetFrom.Length == 0 || ReportBrowser.CoreWebView2 is null) return;
        try { await ReportBrowser.CoreWebView2.ExecuteScriptAsync(HalfSheetRuleScript); }
        catch (Exception) { /* The rule only guides the eye, so a failed pass must not lose an edit. */ }
    }

    /// <summary>Says how deep the report prints into the long bond sheet, and what prints red when it overflows.</summary>
    private void UpdateHalfSheetNotice()
    {
        if (_halfSheetNotice is null) return;
        if (_halfSheetDepth <= 0) return;
        var overflowing = _document.HalfSheetFrom.Length > 0;
        _halfSheetNotice.Foreground = overflowing
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 196, 43, 28))
            : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x10, 0x7C, 0x41));
        _halfSheetNotice.Text = overflowing
            ? $"The report prints to about {_halfSheetDepth} mm of the {HalfSheetMm} mm half sheet: " +
                $"{HalfSheetPlace(_document.HalfSheetFrom)} and everything after it fall past the cut line and print in red."
            : $"The report fits the top half of the long bond sheet: {_halfSheetDepth} mm of {HalfSheetMm} mm.";
    }

    /// <summary>The name an operator knows the overflowing part of the sheet by.</summary>
    private static string HalfSheetPlace(string unit)
    {
        var dot = unit.LastIndexOf('.');
        var name = dot < 0 ? unit : unit[..dot];
        if (name.EndsWith(".custom", StringComparison.Ordinal)) return "the custom fields";
        return name switch
        {
            "header" => "the letterhead",
            "title" => "the report title",
            "patient.row" => "the patient details",
            "clinical" => "the clinical reading",
            "result.row" => "the results table",
            "column" => "a results column",
            "results" => "the results table",
            "note" => "the notes",
            "legend" => "the L / H legend",
            "signatures" => "the signatory block",
            _ => "the report"
        };
    }

    private async Task CollectInlineEditsAsync()
    {
        if (!_editing || _closed || ReportBrowser.CoreWebView2 is null) return;
        string raw;
        try { raw = await ReportBrowser.CoreWebView2.ExecuteScriptAsync(CollectEditsScript); }
        catch (Exception) { return; }
        string? json;
        try { json = JsonSerializer.Deserialize<string>(raw); }
        catch (JsonException) { return; }
        if (string.IsNullOrEmpty(json)) return;
        Dictionary<string, string>? values;
        try { values = JsonSerializer.Deserialize<Dictionary<string, string>>(json); }
        catch (JsonException) { return; }
        if (values is null) return;
        ApplyInlineValues(values);
    }

    /// <summary>Puts the values the operator typed into the preview back into the report document.</summary>
    private void ApplyInlineValues(IReadOnlyDictionary<string, string> values)
    {
        foreach (var (key, raw) in values)
        {
            var text = raw ?? string.Empty;
            // A value that still matches the last render was not changed in the preview, so the document keeps its own.
            if (_renderedValues.TryGetValue(key, out var rendered) && string.Equals(rendered, text, StringComparison.Ordinal)) continue;
            if (key.StartsWith("row.", StringComparison.Ordinal))
            {
                ApplyInlineRowValue(key, text);
                continue;
            }
            if (key.StartsWith("custom.", StringComparison.Ordinal))
            {
                var customKey = key["custom.".Length..];
                // A field that was deleted in the meantime has nowhere to print its value.
                if (_document.CustomFieldDefs.Any(definition => definition.Key == customKey))
                    _document.SetCustomValue(customKey, text);
                continue;
            }
            if (key == ReportFieldCatalog.RemarksKey)
            {
                SetRemarksText(text);
                continue;
            }
            SetFieldOverride(key, text);
        }
    }

    private void ApplyInlineRowValue(string key, string text)
    {
        var parts = key.Split('.');
        if (parts.Length < 3 || !int.TryParse(parts[1], out var index)) return;
        if (index < 0 || index >= _document.TableRows.Count) return;
        var row = _document.TableRows[index];
        switch (parts[2])
        {
            case "test":
                row.Test = text;
                return;
            case "result":
                if (LaboratoryCategory.IsRemarks(row.Test)) SetRemarksText(text);
                else row.Result = text;
                return;
            case "reference":
                row.ReferenceRange = text;
                return;
            case "unit":
                row.Unit = text;
                return;
            case "flag":
                row.Flag = text;
                return;
            case "custom":
                if (parts.Length >= 4) row.CustomValues[string.Join('.', parts[3..])] = text;
                return;
        }
    }

    /// <summary>Records a hand edit; a value equal to the saved one is no edit at all.</summary>
    private void SetFieldOverride(string key, string value)
    {
        if (value == _document.BaseValue(key)) _document.ResetOverride(key);
        else _document.SetOverride(key, value);
    }

    /// <summary>The remarks box has one place to live, so the printed note and the stored row never drift apart.</summary>
    private void SetRemarksText(string text)
    {
        _document.SetOverride(ReportFieldCatalog.RemarksKey, text);
        foreach (var row in _document.TableRows)
        {
            if (!LaboratoryCategory.IsRemarks(row.Test)) continue;
            row.Result = text;
            break;
        }
    }

    private void UpdateEditedBadge()
    {
        var count = _document.OverrideCount + _document.CustomFieldValues.Count + ChangedRowCount()
            + _document.StyledFieldCount + _document.CaptionEditCount;
        EditedBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (count == 0) return;
        var unsaved = IsDirty ? " • unsaved" : string.Empty;
        EditedBadgeText.Text = $"{count} edited field{(count == 1 ? string.Empty : "s")}{unsaved}";
    }

    /// <summary>How many printed rows differ from the saved laboratory rows.</summary>
    private int ChangedRowCount()
    {
        var saved = _savedRows;
        if (saved.Count == 0) return _document.TableRows.Count(row => !string.IsNullOrWhiteSpace(row.Flag));
        var changed = 0;
        var shared = Math.Min(saved.Count, _document.TableRows.Count);
        for (var index = 0; index < shared; index++)
        {
            var original = saved[index];
            var row = _document.TableRows[index];
            if (original.Test != row.Test || original.Result != row.Result || original.ReferenceRange != row.ReferenceRange
                || original.Unit != row.Unit || !string.IsNullOrWhiteSpace(row.Flag)) changed++;
        }
        return changed + Math.Abs(saved.Count - _document.TableRows.Count);
    }

    // ---- drawer --------------------------------------------------------------------------------

    private void BuildFieldDrawer()
    {
        _updatingDrawer = true;
        try
        {
            DrawerContent.Children.Clear();
            DrawerContent.Children.Add(new TextBlock
            {
                Text = "Custom & Editable Fields",
                Style = DrawerStyle("DrawerSectionHeaderStyle"),
                FontSize = 17
            });
            DrawerContent.Children.Add(new TextBlock
            {
                Text = "Every change is kept in this report document. The saved laboratory rows are never rewritten.",
                Style = DrawerStyle("DrawerFieldLabelStyle"),
                TextWrapping = TextWrapping.Wrap
            });
            DrawerContent.Children.Add(BuildDrawerActions());
            DrawerContent.Children.Add(BuildHalfSheetNotice());
            DrawerContent.Children.Add(BuildLetterhead());
            DrawerContent.Children.Add(BuildAutoFlagging());
            DrawerContent.Children.Add(BuildBuiltInFields());
            DrawerContent.Children.Add(BuildLabelStyles());
            DrawerContent.Children.Add(BuildTestRows());
            DrawerContent.Children.Add(BuildCustomFields());
            DrawerContent.Children.Add(BuildTemplateActions());
        }
        finally { _updatingDrawer = false; }
    }

    private Style DrawerStyle(string key) => (Style)((FrameworkElement)Content).Resources[key];

    private FrameworkElement BuildDrawerActions()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var reset = new Button { Content = "Reset Overrides" };
        AutomationProperties.SetAutomationId(reset, "ResetOverridesButton");
        reset.Click += async (_, _) => await RunAsync(async () =>
        {
            // The values typed into the preview are read first, so only the reset field loses its edit.
            await CollectInlineEditsAsync();
            _document.ResetAllOverrides();
            _document.ResetAllStyles();
            _document.ResetAllCaptionTexts();
            _document.ResetHalfSheet();
            foreach (var key in _document.CustomFieldValues.Keys.ToList()) _document.ResetCustomValue(key);
            BuildFieldDrawer();
            // The preview is rendered again, so the values typed into it go away with the other hand edits.
            await RenderWithoutInlineEditsAsync();
            ReportStatusText.Text = "Every hand edit was reset. The saved values and the wording the sheet was built with print again.";
        });
        var save = new Button { Content = "Save Changes" };
        AutomationProperties.SetAutomationId(save, "SaveReportChangesButton");
        save.Click += async (_, _) => await RunAsync(async () =>
        {
            await SaveDocumentAsync();
            ReportStatusText.Text = "The report edits were saved with this laboratory request.";
        });
        panel.Children.Add(reset);
        panel.Children.Add(save);
        return panel;
    }

    /// <summary>The running word on how far this report reaches into the long bond sheet.</summary>
    private FrameworkElement BuildHalfSheetNotice()
    {
        var notice = new TextBlock
        {
            Text = "Checking how deep this report prints into the sheet…",
            Style = DrawerStyle("DrawerFieldLabelStyle"),
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetAutomationId(notice, "HalfSheetNotice");
        _halfSheetNotice = notice;
        UpdateHalfSheetNotice();
        return notice;
    }

    private FrameworkElement BuildLetterhead()
    {
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = "A chosen logo is copied into the clinic data folder on this workstation, so every report printed " +
                "here embeds it. Reset prints the image shipped with the application again.",
            Style = DrawerStyle("DrawerFieldLabelStyle"),
            TextWrapping = TextWrapping.Wrap
        });
        foreach (var slot in ReportLetterhead.Slots) body.Children.Add(BuildLogoRow(slot));
        return DrawerSection("Letterhead Logos", body, expanded: false, "DrawerSection_Letterhead");
    }

    /// <summary>
    /// The width every reset button of the panel keeps. A row without a reset of its own leaves the same room,
    /// so the buttons of the rows line up in one column instead of crowding the edge the scroll bar is drawn on.
    /// </summary>
    private const double DrawerResetWidth = 66;

    private FrameworkElement BuildLogoRow(string slot)
    {
        var replaced = _logoStates.TryGetValue(slot, out var stored) && stored;
        var pick = new Button { Content = "Pick Image", MinWidth = 96 };
        AutomationProperties.SetAutomationId(pick, "PickLogo_" + slot);
        pick.Click += async (_, _) => await RunAsync(async () => await PickLogoAsync(slot));
        var reset = new Button { Content = "Reset", MinWidth = DrawerResetWidth, IsEnabled = replaced };
        AutomationProperties.SetAutomationId(reset, "ResetLogo_" + slot);
        reset.Click += async (_, _) => await RunAsync(async () => await ResetLogoAsync(slot));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(pick);
        buttons.Children.Add(reset);
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock { Text = ReportLetterhead.DisplayName(slot), Style = DrawerStyle("DrawerFieldLabelStyle") });
        panel.Children.Add(new TextBlock
        {
            Text = replaced ? "Prints the chosen image on this workstation."
                : $"Prints {ReportLetterhead.ShippedFileName(slot)}, the image shipped with the application.",
            Style = DrawerStyle("DrawerFieldLabelStyle"),
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(buttons);
        return panel;
    }

    /// <summary>Which slots carry a stored logo, read off the data folder away from the window's thread.</summary>
    private async Task RefreshLogoStatesAsync()
    {
        var states = await Task.Run(() => ReportLetterhead.Slots
            .ToDictionary(slot => slot, ReportLetterhead.IsReplaced, StringComparer.Ordinal));
        _logoStates = states;
    }

    private async Task PickLogoAsync(string slot)
    {
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            ViewMode = PickerViewMode.Thumbnail
        };
        foreach (var extension in new[] { ".png", ".jpg", ".jpeg" }) picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file is null || _sessionExpired || _closed) return;
        var path = file.Path;
        // The copy is validated and written under the slot's own name, so nothing the operator picked is read again.
        await Task.Run(() => ReportLetterhead.Apply(slot, path));
        LetterheadImages.AnnounceChange();
        await RefreshLogoStatesAsync();
        BuildFieldDrawer();
        await RenderWithoutInlineEditsAsync();
        ReportStatusText.Text = $"{ReportLetterhead.DisplayName(slot)} now prints the chosen image on this workstation.";
    }

    private async Task ResetLogoAsync(string slot)
    {
        await Task.Run(() => ReportLetterhead.Reset(slot));
        LetterheadImages.AnnounceChange();
        await RefreshLogoStatesAsync();
        BuildFieldDrawer();
        await RenderWithoutInlineEditsAsync();
        ReportStatusText.Text = $"{ReportLetterhead.DisplayName(slot)} prints {ReportLetterhead.ShippedFileName(slot)} again.";
    }

    private FrameworkElement BuildAutoFlagging()    {
        var toggle = new ToggleSwitch
        {
            Header = "Automatic L / H flags",
            IsOn = _document.AutoFlagging,
            OnContent = "On",
            OffContent = "Off"
        };
        AutomationProperties.SetAutomationId(toggle, "AutoFlaggingSwitch");
        toggle.Toggled += (_, _) =>
        {
            if (_updatingDrawer) return;
            _document.AutoFlagging = toggle.IsOn;
            ScheduleRender();
        };
        return toggle;
    }

    private FrameworkElement BuildBuiltInFields()
    {
        var body = new StackPanel { Spacing = 8 };
        var sections = new (string Title, string Section)[]
        {
            ("Header / Facility", ReportFieldCatalog.HeaderSection),
            ("Report Title", ReportFieldCatalog.TitleSection),
            ("Patient & Encounter", ReportFieldCatalog.PatientSection),
            ("Legend & Remarks", ReportFieldCatalog.RemarksSection),
            ("Signatories Footer", ReportFieldCatalog.FooterSection)
        };
        foreach (var (title, section) in sections)
        {
            var fields = ReportFieldCatalog.InSection(section).ToList();
            if (fields.Count == 0) continue;
            body.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 13 });
            foreach (var field in fields) body.Children.Add(BuildFieldEditor(field));
        }
        return DrawerSection("Built-In Fields", body, expanded: true, "DrawerSection_BuiltInFields");
    }

    private FrameworkElement BuildFieldEditor(ReportFieldDescriptor field)
    {
        var input = new TextBox { Text = _document.Value(field.Key), IsSpellCheckEnabled = false };
        AutomationProperties.SetAutomationId(input, "Field_" + field.Key.Replace('.', '_'));
        var reset = new Button { Content = "Reset", IsEnabled = _document.HasOverride(field.Key), MinWidth = DrawerResetWidth };
        AutomationProperties.SetAutomationId(reset, "Reset_" + field.Key.Replace('.', '_'));
        input.TextChanged += (_, _) =>
        {
            if (_updatingDrawer) return;
            SetFieldOverride(field.Key, input.Text);
            reset.IsEnabled = _document.HasOverride(field.Key);
            ScheduleRender();
        };
        reset.Click += async (_, _) => await RunAsync(async () =>
        {
            // The values typed into the preview are read first, so only the reset field loses its edit.
            await CollectInlineEditsAsync();
            _document.ResetOverride(field.Key);
            input.Text = _document.Value(field.Key);
            reset.IsEnabled = false;
            // The preview is rendered again, so the value typed into it goes away with the saved one.
            await RenderWithoutInlineEditsAsync();
            ReportStatusText.Text = $"{field.Label} prints the saved value again.";
        });
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var styling = StyleButton(field.Key, field.Label);
        Grid.SetColumn(input, 0);
        Grid.SetColumn(styling, 1);
        Grid.SetColumn(reset, 2);
        grid.Children.Add(input);
        grid.Children.Add(styling);
        grid.Children.Add(reset);
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock { Text = field.Label, Style = DrawerStyle("DrawerFieldLabelStyle") });
        panel.Children.Add(grid);
        return panel;
    }

    /// <summary>
    /// The captions the sheet prints around its values. Each one can be reworded and given its own typeface, and
    /// every group can be styled once for all of its members, so a clinic that renames a column heading or wants
    /// small grey headings changes the report instead of the laboratory record.
    /// </summary>
    private FrameworkElement BuildLabelStyles()
    {
        var body = new StackPanel { Spacing = 8 };
        var entry = _loadedEntry;
        body.Children.Add(new TextBlock
        {
            Text = "Type a caption to reword it where it prints. The colon the sheet adds after a label is not typed here, "
                + "and wording a caption as the sheet does prints it as designed. A caption left blank prints its designed wording.",
            Style = DrawerStyle("DrawerFieldLabelStyle"),
            TextWrapping = TextWrapping.Wrap
        });
        void Group(string groupKey, string groupCaption, string allCaption,
            IEnumerable<(string Key, string Header, string? Text)> members)
        {
            body.Children.Add(new TextBlock { Text = groupCaption, FontWeight = FontWeights.SemiBold, FontSize = 13 });
            body.Children.Add(LabelStyleRow(groupKey, allCaption));
            foreach (var (key, header, text) in members)
            {
                if (text is null) body.Children.Add(LabelStyleRow(key, header));
                else body.Children.Add(CaptionRow(key, header, text));
            }
        }
        Group(ReportLabelStyles.PatientGroup, "Patient captions", "Every patient caption", ReportFieldCatalog
            .InSection(ReportFieldCatalog.PatientSection)
            .Select(field => (ReportLabelStyles.Of(field.Key), field.Label, (string?) field.Label)));
        Group(ReportLabelStyles.Headings, "Table headings", "Every table heading", new (string Column, string Header, string Caption)[]
        {
            ("test", "Test column", "TEST"), ("result", "Result column", "RESULT"), ("unit", "Unit column", "UNIT"),
            ("reference", "Reference column", "REFERENCE RANGE"), ("flag", "Flag column", "FLAG")
        }.Select(head => (ReportLabelStyles.Head(head.Column), head.Header, (string?) head.Caption)));
        Group(ReportLabelStyles.Bands, "Section bands", "Every section band", entry is null
            ? Enumerable.Empty<(string, string, string?)>()
            : LabReportHtml.PrintedSections(_document, entry)
                .Select(title => (ReportLabelStyles.Band(title), title, (string?) title)));
        Group(ReportLabelStyles.Notes, "Note captions", "Every note caption", entry is null
            ? Enumerable.Empty<(string, string, string?)>()
            : LabReportHtml.PrintedNotes(_document, entry)
                .Select(caption => (ReportLabelStyles.Note(caption), caption, (string?) caption)));
        Group(ReportLabelStyles.Details, "Row detail captions", "Every row detail caption",
            new[] { "Description", "AFB Field" }
            .Select(caption => (ReportLabelStyles.Detail(caption), caption, (string?) caption)));
        Group(ReportLabelStyles.Signatories, "Signatory captions", "Every signatory caption", LabSignatory.Roles
            .Where(role => _includeVerifier || role != LabSignatory.Verifier)
            .Select(role => (ReportLabelStyles.Signatory(role), LabSignatory.DisplayRoleName(role),
                (string?) LabSignatory.DisplayRoleName(role)))
            .Append((ReportLabelStyles.LicenseCaption, "Signature licence line", (string?) "PRC License No.")));
        Group(ReportLabelStyles.CustomFields, "Custom field captions", "Every custom field caption", _document.CustomFieldDefs
            .Select(definition => (ReportLabelStyles.Custom(definition.Key), definition.Label, (string?) null)));
        body.Children.Add(new TextBlock { Text = "Other captions", FontWeight = FontWeights.SemiBold, FontSize = 13 });
        body.Children.Add(CaptionRow(ReportLabelStyles.Clinical, "Ongoing Treatment", "Ongoing Treatment"));
        return DrawerSection("Captions & Headings", body, expanded: false, "DrawerSection_LabelStyles");
    }

    /// <summary>
    /// One printed caption the operator may reword. The wording, its typeface and a reset sit on one line, and the
    /// edit stays on the document: the laboratory record keeps the name the request was filed with.
    /// </summary>
    private FrameworkElement CaptionRow(string key, string header, string defaultText)
    {
        var input = new TextBox
        {
            Header = header,
            Text = _document.CaptionText(key, defaultText),
            MaxLength = ReportDocument.MaxCaptionLength,
            IsSpellCheckEnabled = false
        };
        AutomationProperties.SetAutomationId(input, "Caption_" + key.Replace('.', '_'));
        var reset = new Button
        {
            Content = "Reset",
            MinWidth = DrawerResetWidth,
            IsEnabled = _document.CaptionTexts.ContainsKey(key),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        AutomationProperties.SetAutomationId(reset, "CaptionReset_" + key.Replace('.', '_'));
        AutomationProperties.SetName(reset, "Print the designed wording of " + header);
        input.TextChanged += (_, _) =>
        {
            if (_updatingDrawer) return;
            _document.SetCaptionText(key, input.Text, defaultText);
            reset.IsEnabled = _document.CaptionTexts.ContainsKey(key);
            ScheduleRender();
        };
        reset.Click += (_, _) =>
        {
            _document.ResetCaptionText(key);
            input.Text = defaultText;
            reset.IsEnabled = false;
            ReportStatusText.Text = $"{header} prints the wording the sheet was built with.";
            ScheduleRender();
        };
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var styling = StyleButton(key, header);
        styling.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(input, 0);
        Grid.SetColumn(styling, 1);
        Grid.SetColumn(reset, 2);
        grid.Children.Add(input);
        grid.Children.Add(styling);
        grid.Children.Add(reset);
        return grid;
    }

    private FrameworkElement LabelStyleRow(string key, string caption)
    {
        // Three columns, as in a row that can also be reworded, so the style button of a whole group lines up
        // with the buttons of the captions under it instead of standing against the edge of the panel.
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new TextBlock
        {
            Text = caption,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Style = DrawerStyle("DrawerFieldLabelStyle")
        };
        var styling = StyleButton(key, caption);
        // The room a reset would take, so the style button of a group ends where the others do.
        var room = new Border { Width = DrawerResetWidth, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 0);
        Grid.SetColumn(styling, 1);
        Grid.SetColumn(room, 2);
        grid.Children.Add(text);
        grid.Children.Add(styling);
        grid.Children.Add(room);
        return grid;
    }

    /// <summary>Opens the typography of one printed field, and shows which fields already carry a chosen style.</summary>
    private Button StyleButton(string key, string label)
    {
        var button = new Button
        {
            Content = _document.FieldStyles.ContainsKey(key) ? "Aa ✓" : "Aa",
            Padding = new Thickness(8, 2, 8, 2),
            MinWidth = 0
        };
        AutomationProperties.SetAutomationId(button, "Style_" + key.Replace('.', '_'));
        AutomationProperties.SetName(button, "Text style of " + label);
        button.Click += async (_, _) => await RunAsync(async () => await ShowFieldStyleDialogAsync(key, label));
        return button;
    }

    private static string SizeLabel(double points) => points.ToString("0.#", CultureInfo.InvariantCulture);

    private static string ColourLabelOf(string? hex) => hex is null ? AsPrinted
        : ReportFieldStyle.Colors.FirstOrDefault(colour => colour.Hex.Equals(hex, StringComparison.OrdinalIgnoreCase)).Label
            ?? AsPrinted;

    private static string? ColourHexOf(string? label) => label is null or AsPrinted ? null
        : ReportFieldStyle.Colors.FirstOrDefault(colour => colour.Label == label).Hex;

    /// <summary>A palette colour as a brush colour. Only the listed values reach here, so no parsing guard is needed.</summary>
    private static Windows.UI.Color HexColor(string hex) => Windows.UI.Color.FromArgb(255,
        Convert.ToByte(hex.Substring(1, 2), 16), Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16));

    /// <summary>
    /// The typography of one printed field. Whatever is left on "(as printed)" keeps the sheet's own design, so a
    /// report only departs from the form it was built on where an operator chose to.
    /// </summary>
    private async Task ShowFieldStyleDialogAsync(string key, string label)
    {
        var current = _document.FieldStyles.TryGetValue(key, out var stored) ? stored.Copy() : new ReportFieldStyle();
        var fonts = new List<string> { AsPrinted };
        fonts.AddRange(ReportFieldStyle.FontFamilies);
        var font = new ComboBox { Header = "Font", ItemsSource = fonts, SelectedItem = current.FontFamily ?? AsPrinted };
        AutomationProperties.SetAutomationId(font, "StyleFontCombo");
        var sizes = new List<string> { AsPrinted };
        sizes.AddRange(ReportFieldStyle.FontSizesPt.Select(SizeLabel));
        var size = new ComboBox
        {
            Header = "Size (pt)",
            ItemsSource = sizes,
            SelectedItem = current.FontSizePt is { } storedSize ? SizeLabel(storedSize) : AsPrinted
        };
        AutomationProperties.SetAutomationId(size, "StyleSizeCombo");
        var bold = new CheckBox { Content = "Bold", IsThreeState = true, IsChecked = current.Bold };
        AutomationProperties.SetAutomationId(bold, "StyleBoldCheck");
        var italic = new CheckBox { Content = "Italic", IsThreeState = true, IsChecked = current.Italic };
        AutomationProperties.SetAutomationId(italic, "StyleItalicCheck");
        var colourNames = new List<string> { AsPrinted };
        colourNames.AddRange(ReportFieldStyle.Colors.Select(colour => colour.Label));
        var colour = new ComboBox
        {
            Header = "Colour",
            ItemsSource = colourNames,
            SelectedItem = ColourLabelOf(current.ColorHex)
        };
        AutomationProperties.SetAutomationId(colour, "StyleColourCombo");
        var hint = new TextBlock
        {
            Text = "Click Bold or Italic twice to force the plain printing, three times to leave it as the sheet designs it.",
            Style = DrawerStyle("DrawerFieldLabelStyle"),
            TextWrapping = TextWrapping.Wrap
        };
        var preview = new TextBlock
        {
            Text = label + " 0123456789",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Padding = new Thickness(8, 6, 8, 6)
        };
        ReportFieldStyle ReadStyle() => new()
        {
            FontFamily = font.SelectedItem as string is { } family && family != AsPrinted ? family : null,
            FontSizePt = size.SelectedItem as string is { } sizeText && sizeText != AsPrinted
                ? double.Parse(sizeText, CultureInfo.InvariantCulture)
                : null,
            Bold = bold.IsChecked,
            Italic = italic.IsChecked,
            ColorHex = ColourHexOf(colour.SelectedItem as string)
        };
        void ShowStyle()
        {
            var style = ReadStyle();
            preview.FontFamily = new FontFamily(style.FontFamily ?? "Segoe UI");
            preview.FontSize = style.FontSizePt is { } points ? points * 96 / 72 : 12;
            preview.FontWeight = style.Bold == true ? FontWeights.Bold : FontWeights.Normal;
            preview.FontStyle = style.Italic == true
                ? Windows.UI.Text.FontStyle.Italic
                : Windows.UI.Text.FontStyle.Normal;
            preview.Foreground = new SolidColorBrush(style.ColorHex is { } hex
                ? HexColor(hex)
                : Windows.UI.Color.FromArgb(255, 0x11, 0x11, 0x11));
        }
        font.SelectionChanged += (_, _) => ShowStyle();
        size.SelectionChanged += (_, _) => ShowStyle();
        bold.Click += (_, _) => ShowStyle();
        italic.Click += (_, _) => ShowStyle();
        colour.SelectionChanged += (_, _) => ShowStyle();
        ShowStyle();

        var form = new StackPanel { Spacing = 8, Width = 340 };
        form.Children.Add(font);
        form.Children.Add(size);
        form.Children.Add(bold);
        form.Children.Add(italic);
        form.Children.Add(colour);
        form.Children.Add(hint);
        form.Children.Add(new Border
        {
            Child = preview,
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(60, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Microsoft.UI.Colors.White)
        });
        var result = await SessionDialogs.ShowAsync(new ContentDialog
        {
            Title = "Text style of " + label,
            Content = new ScrollViewer { Content = form, MaxHeight = 480 },
            PrimaryButtonText = "Apply", SecondaryButtonText = "Clear style", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = Content.XamlRoot
        });
        if (result is not (ContentDialogResult.Primary or ContentDialogResult.Secondary)) return;
        var chosen = result == ContentDialogResult.Secondary ? new ReportFieldStyle() : ReadStyle();
        var error = chosen.Validate();
        if (error is not null)
        {
            await SessionDialogs.ShowAsync(new ContentDialog
            {
                Title = "That style cannot print", Content = error, CloseButtonText = "OK",
                DefaultButton = ContentDialogButton.Close, XamlRoot = Content.XamlRoot
            });
            return;
        }
        _document.SetStyle(key, chosen);
        // Restyled text is taller or shorter, so the depth of the sheet has to be measured again.
        _document.ResetHalfSheet();
        BuildFieldDrawer();
        ScheduleRender();
        ReportStatusText.Text = chosen.IsEmpty
            ? $"{label} prints with the sheet's own design again."
            : $"{label} prints in its chosen style.";
    }

    private FrameworkElement BuildTestRows()    {
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = "The printed rows can be edited here. A flag of L or H replaces the automatic flag.",
            Style = DrawerStyle("DrawerFieldLabelStyle"),
            TextWrapping = TextWrapping.Wrap
        });
        var index = 0;
        foreach (var row in _document.TableRows)
        {
            body.Children.Add(BuildRowEditor(row, index));
            index++;
        }
        var add = new Button { Content = "+ Add Test Row" };
        AutomationProperties.SetAutomationId(add, "AddTestRowButton");
        add.Click += async (_, _) => await RunAsync(async () =>
        {
            _document.TableRows.Add(new ReportTableRow { Section = string.Empty, Test = "New test" });
            BuildFieldDrawer();
            ScheduleRender();
        });
        body.Children.Add(add);
        return DrawerSection("Test Rows", body, expanded: false, "DrawerSection_TestRows");
    }

    private FrameworkElement BuildRowEditor(ReportTableRow row, int index)
    {
        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var slot = 0; slot < 4; slot++)
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(row.Test) ? "Untitled row" : row.Test,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(title, 0);
        var style = StyleButton($"row.{index}", $"Test row {index + 1}");
        var up = RowButton("↑", "MoveRowUp" + index, () => MoveRow(index, -1));
        var down = RowButton("↓", "MoveRowDown" + index, () => MoveRow(index, 1));
        var remove = RowButton("Remove", "RemoveRow" + index, () => RemoveRow(index));
        Grid.SetColumn(style, 1);
        Grid.SetColumn(up, 2);
        Grid.SetColumn(down, 3);
        Grid.SetColumn(remove, 4);
        header.Children.Add(title);
        header.Children.Add(style);
        header.Children.Add(up);
        header.Children.Add(down);
        header.Children.Add(remove);

        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(header);
        panel.Children.Add(RowInput("Test", row.Test, "RowTest" + index, $"row.{index}.test", text =>
        {
            row.Test = text;
            title.Text = string.IsNullOrWhiteSpace(text) ? "Untitled row" : text;
        }));
        panel.Children.Add(RowInput("Result", row.Result, "RowResult" + index, $"row.{index}.result", text =>
        {
            if (LaboratoryCategory.IsRemarks(row.Test)) SetRemarksText(text);
            else row.Result = text;
        }));
        panel.Children.Add(RowInput("Reference Range", row.ReferenceRange, "RowReference" + index, $"row.{index}.reference",
            text => row.ReferenceRange = text));
        panel.Children.Add(RowInput("Unit", row.Unit, "RowUnit" + index, $"row.{index}.unit", text => row.Unit = text));
        panel.Children.Add(RowInput("Flag (L, H or blank)", row.Flag, "RowFlag" + index, $"row.{index}.flag", text => row.Flag = text));
        return new Border
        {
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Child = panel
        };
    }

    private static Button RowButton(string text, string id, Action action)
    {
        var button = new Button { Content = text, Padding = new Thickness(8, 2, 8, 2), MinWidth = 0 };
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => action();
        return button;
    }

    private FrameworkElement RowInput(string header, string value, string id, string styleKey, Action<string> apply)
    {
        var input = new TextBox { Header = header, Text = value, IsSpellCheckEnabled = false };
        AutomationProperties.SetAutomationId(input, id);
        input.TextChanged += (_, _) => apply(input.Text);
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var style = StyleButton(styleKey, header);
        style.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(input, 0);
        Grid.SetColumn(style, 1);
        grid.Children.Add(input);
        grid.Children.Add(style);
        return grid;
    }

    private void MoveRow(int index, int offset)
    {
        var target = index + offset;
        if (target < 0 || target >= _document.TableRows.Count) return;
        (_document.TableRows[index], _document.TableRows[target]) = (_document.TableRows[target], _document.TableRows[index]);
        BuildFieldDrawer();
        ScheduleRender();
    }

    private void RemoveRow(int index)
    {
        if (index < 0 || index >= _document.TableRows.Count) return;
        _document.TableRows.RemoveAt(index);
        BuildFieldDrawer();
        ScheduleRender();
    }

    /// <summary>Moves a custom field one place up or down in the printed order.</summary>
    private void MoveCustomField(CustomFieldDef definition, int offset)
    {
        var ordered = _document.CustomFieldDefs
            .OrderBy(item => item.Order)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToList();
        var index = ordered.IndexOf(definition);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= ordered.Count) return;
        (ordered[index], ordered[target]) = (ordered[target], ordered[index]);
        for (var position = 0; position < ordered.Count; position++) ordered[position].Order = position;
        BuildFieldDrawer();
        ScheduleRender();
    }

    private FrameworkElement BuildCustomFields()
    {
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = "Custom fields print with the report of this laboratory type. Save the template to use them on later requests.",
            Style = DrawerStyle("DrawerFieldLabelStyle"),
            TextWrapping = TextWrapping.Wrap
        });
        var definitions = _document.CustomFieldDefs
            .OrderBy(definition => definition.Order)
            .ThenBy(definition => definition.Id, StringComparer.Ordinal)
            .ToList();
        var index = 0;
        foreach (var definition in definitions)
        {
            body.Children.Add(BuildCustomFieldRow(definition, index));
            index++;
        }
        var add = new Button { Content = "+ Add Custom Field" };
        AutomationProperties.SetAutomationId(add, "AddCustomFieldButton");
        add.Click += async (_, _) => await RunAsync(async () => await AddCustomFieldAsync());
        body.Children.Add(add);
        return DrawerSection("Custom Fields", body, expanded: false, "DrawerSection_CustomFields");
    }

    private FrameworkElement BuildCustomFieldRow(CustomFieldDef definition, int index)
    {
        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock
        {
            Text = definition.Label + (definition.Visible ? string.Empty : " (hidden)"),
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(title, 0);
        var up = RowButton("↑", "MoveCustomFieldUp" + index, () => MoveCustomField(definition, -1));
        var down = RowButton("↓", "MoveCustomFieldDown" + index, () => MoveCustomField(definition, 1));
        var edit = RowButton("Edit", "EditCustomField" + index, () => _ = RunAsync(async () => await EditCustomFieldAsync(definition)));
        var duplicate = RowButton("Duplicate", "DuplicateCustomField" + index, () => _ = RunAsync(async () => await DuplicateCustomFieldAsync(definition)));
        var visibility = RowButton(definition.Visible ? "Hide" : "Show", "ToggleCustomField" + index, () =>
        {
            definition.Visible = !definition.Visible;
            BuildFieldDrawer();
            ScheduleRender();
        });
        var remove = RowButton("Delete", "DeleteCustomField" + index, () => _ = RunAsync(async () => await DeleteCustomFieldAsync(definition)));
        Grid.SetColumn(up, 1);
        Grid.SetColumn(down, 2);
        Grid.SetColumn(edit, 3);
        Grid.SetColumn(duplicate, 4);
        Grid.SetColumn(visibility, 5);
        Grid.SetColumn(remove, 6);
        header.Children.Add(title);
        header.Children.Add(up);
        header.Children.Add(down);
        header.Children.Add(edit);
        header.Children.Add(duplicate);
        header.Children.Add(visibility);
        header.Children.Add(remove);

        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(header);
        panel.Children.Add(new TextBlock
        {
            Text = $"{definition.Key} • {definition.Type} • {definition.Section} • {definition.Placement}",
            Style = DrawerStyle("DrawerFieldLabelStyle")
        });
        var value = new TextBox
        {
            Header = definition.Required ? "Value (required)" : "Value",
            Text = _document.CustomValue(definition),
            IsSpellCheckEnabled = false
        };
        AutomationProperties.SetAutomationId(value, "CustomValue_" + definition.Key);
        value.TextChanged += (_, _) =>
        {
            if (_updatingDrawer) return;
            _document.SetCustomValue(definition.Key, value.Text);
            ScheduleRender();
        };
        var valueRow = new Grid { ColumnSpacing = 6 };
        valueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        valueRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var valueStyle = StyleButton("custom." + definition.Key, definition.Label);
        valueStyle.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(value, 0);
        Grid.SetColumn(valueStyle, 1);
        valueRow.Children.Add(value);
        valueRow.Children.Add(valueStyle);
        panel.Children.Add(valueRow);
        return new Border
        {
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8),
            Child = panel
        };
    }

    private FrameworkElement BuildTemplateActions()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var save = new Button { Content = "Save Template" };
        AutomationProperties.SetAutomationId(save, "SaveTemplateButton");
        save.Click += async (_, _) => await RunAsync(async () =>
        {
            var actorId = _actorId;
            var templateId = _document.TemplateId;
            var definitions = _document.CustomFieldDefs.ToList();
            await Task.Run(() => ReportDocumentService.SaveTemplateAsync(actorId, templateId, definitions));
            ReportStatusText.Text = $"The custom fields of {templateId} are stored for later reports of this laboratory type.";
        });
        var load = new Button { Content = "Load Template" };
        AutomationProperties.SetAutomationId(load, "LoadTemplateButton");
        load.Click += async (_, _) => await RunAsync(async () =>
        {
            var actorId = _actorId;
            var templateId = _document.TemplateId;
            var definitions = await Task.Run(() => ReportDocumentService.LoadTemplateAsync(actorId, templateId));
            _document.CustomFieldDefs = definitions;
            BuildFieldDrawer();
            ScheduleRender();
            ReportStatusText.Text = definitions.Count == 0
                ? "No custom fields are stored for this laboratory type yet."
                : $"The stored custom fields of {templateId} were loaded into this report.";
        });
        panel.Children.Add(save);
        panel.Children.Add(load);
        return panel;
    }

    private Border DrawerSection(string title, StackPanel body, bool expanded, string automationId)
    {
        // The drawer is rebuilt after every change, so the sections keep the state the operator left them in.
        var open = _sectionStates.TryGetValue(automationId, out var chosen) ? chosen : expanded;
        body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        var header = new ToggleButton
        {
            Content = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 15 },
            IsChecked = open,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 4, 0, 0)
        };
        AutomationProperties.SetAutomationId(header, automationId);
        header.Click += (_, _) =>
        {
            var openNow = header.IsChecked == true;
            _sectionStates[automationId] = openNow;
            body.Visibility = openNow ? Visibility.Visible : Visibility.Collapsed;
        };
        var panel = new StackPanel();
        panel.Children.Add(header);
        panel.Children.Add(body);
        return new Border
        {
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(30, 0, 0, 0)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 0, 0, 10),
            Child = panel
        };
    }

    // ---- custom field manager -------------------------------------------------------------------

    private async Task AddCustomFieldAsync()
    {
        var definition = await ShowCustomFieldDialogAsync(null);
        if (definition is null) return;
        definition.Order = _document.CustomFieldDefs.Count == 0
            ? 0
            : _document.CustomFieldDefs.Max(existing => existing.Order) + 1;
        _document.CustomFieldDefs.Add(definition);
        BuildFieldDrawer();
        ScheduleRender();
        ReportStatusText.Text = $"The custom field {definition.Label} was added to this report.";
    }

    private async Task EditCustomFieldAsync(CustomFieldDef definition)
    {
        var edited = await ShowCustomFieldDialogAsync(definition);
        if (edited is null) return;
        var index = _document.CustomFieldDefs.IndexOf(definition);
        if (index < 0) return;
        edited.Order = definition.Order;
        edited.Id = definition.Id;
        _document.CustomFieldDefs[index] = edited;
        BuildFieldDrawer();
        ScheduleRender();
        ReportStatusText.Text = $"The custom field {edited.Label} was updated.";
    }

    private async Task DuplicateCustomFieldAsync(CustomFieldDef definition)
    {
        var copy = definition.Copy();
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Label = definition.Label + " (copy)";
        copy.Key = CustomFieldDef.SlugFrom(copy.Label);
        copy.Order = _document.CustomFieldDefs.Max(existing => existing.Order) + 1;
        _document.CustomFieldDefs.Add(copy);
        BuildFieldDrawer();
        ScheduleRender();
        ReportStatusText.Text = $"The custom field {definition.Label} was duplicated.";
    }

    private async Task DeleteCustomFieldAsync(CustomFieldDef definition)
    {
        var confirmed = await SessionDialogs.ShowAsync(new ContentDialog
        {
            Title = "Delete the custom field?",
            Content = $"The custom field {definition.Label} is removed from this report and from the template.",
            PrimaryButtonText = "Delete", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot
        });
        if (confirmed != ContentDialogResult.Primary) return;
        _document.CustomFieldDefs.Remove(definition);
        _document.CustomFieldValues.Remove(definition.Key);
        BuildFieldDrawer();
        ScheduleRender();
        ReportStatusText.Text = $"The custom field {definition.Label} was deleted.";
    }

    /// <summary>The placements that make sense for a section: only the results table gains extra columns.</summary>
    private static IReadOnlyList<string> PlacementsFor(string section) =>
        section == CustomFieldSections.ResultsTable
            ? CustomFieldPlacements.All
            : CustomFieldPlacements.All.Where(placement => placement != CustomFieldPlacements.RowAppend).ToList();

    /// <summary>The form for one custom field: what it is called, how it is typed and where it prints.</summary>
    private async Task<CustomFieldDef?> ShowCustomFieldDialogAsync(CustomFieldDef? existing)
    {
        var label = new TextBox { Header = "Label", Text = existing?.Label ?? string.Empty };
        AutomationProperties.SetAutomationId(label, "CustomFieldLabelInput");
        var key = new TextBox { Header = "Key", Text = existing?.Key ?? string.Empty };
        AutomationProperties.SetAutomationId(key, "CustomFieldKeyInput");
        var type = new ComboBox
        {
            Header = "Type",
            ItemsSource = CustomFieldTypes.All,
            SelectedItem = existing?.Type ?? CustomFieldTypes.Text
        };
        AutomationProperties.SetAutomationId(type, "CustomFieldTypeCombo");
        var placement = new ComboBox
        {
            Header = "Placement",
            ItemsSource = PlacementsFor(existing?.Section ?? CustomFieldSections.PatientMeta),
            SelectedItem = existing?.Placement ?? CustomFieldPlacements.LeftColumn
        };
        AutomationProperties.SetAutomationId(placement, "CustomFieldPlacementCombo");
        var section = new ComboBox
        {
            Header = "Section",
            ItemsSource = CustomFieldSections.All,
            SelectedItem = existing?.Section ?? CustomFieldSections.PatientMeta
        };
        AutomationProperties.SetAutomationId(section, "CustomFieldSectionCombo");
        var defaultValue = new TextBox { Header = "Default value", Text = existing?.DefaultValue ?? string.Empty };
        AutomationProperties.SetAutomationId(defaultValue, "CustomFieldDefaultInput");
        var unit = new TextBox { Header = "Unit", Text = existing?.Unit ?? string.Empty };
        AutomationProperties.SetAutomationId(unit, "CustomFieldUnitInput");
        var options = new TextBox
        {
            Header = "Choices (one per line)",
            Text = string.Join("\n", existing?.Options ?? []),
            AcceptsReturn = true,
            MinHeight = 70
        };
        var required = new CheckBox { Content = "Required", IsChecked = existing?.Required ?? false };
        AutomationProperties.SetAutomationId(required, "CustomFieldRequiredCheck");
        var visible = new CheckBox { Content = "Visible", IsChecked = existing?.Visible ?? true };
        AutomationProperties.SetAutomationId(visible, "CustomFieldVisibleCheck");
        var scope = new ComboBox
        {
            Header = "Scope",
            ItemsSource = CustomFieldScopes.All,
            SelectedItem = existing?.Scope ?? CustomFieldScopes.Template
        };
        AutomationProperties.SetAutomationId(scope, "CustomFieldScopeCombo");
        var keyEdited = existing is not null;
        label.TextChanged += (_, _) =>
        {
            if (keyEdited) return;
            key.Text = CustomFieldDef.SlugFrom(label.Text);
        };
        key.TextChanged += (_, _) => keyEdited = true;
        section.SelectionChanged += (_, _) =>
        {
            var chosen = section.SelectedItem as string ?? CustomFieldSections.PatientMeta;
            var allowed = PlacementsFor(chosen);
            var current = placement.SelectedItem as string;
            placement.ItemsSource = allowed;
            placement.SelectedItem = allowed.Contains(current) ? current : CustomFieldPlacements.LeftColumn;
        };
        type.SelectionChanged += (_, _) =>
        {
            options.IsEnabled = type.SelectedItem as string == CustomFieldTypes.Select;
        };
        options.IsEnabled = type.SelectedItem as string == CustomFieldTypes.Select;

        var form = new StackPanel { Spacing = 8, Width = 380 };
        form.Children.Add(label);
        form.Children.Add(key);
        form.Children.Add(type);
        form.Children.Add(section);
        form.Children.Add(placement);
        form.Children.Add(defaultValue);
        form.Children.Add(unit);
        form.Children.Add(options);
        form.Children.Add(required);
        form.Children.Add(visible);
        form.Children.Add(scope);
        var dialog = new ContentDialog
        {
            Title = existing is null ? "Add a custom field" : "Edit the custom field",
            Content = new ScrollViewer { Content = form, MaxHeight = 460 },
            PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot
        };
        if (await SessionDialogs.ShowAsync(dialog) != ContentDialogResult.Primary) return null;
        var definition = new CustomFieldDef
        {
            Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
            Label = label.Text.Trim(),
            Key = key.Text.Trim(),
            Type = type.SelectedItem as string ?? CustomFieldTypes.Text,
            Section = section.SelectedItem as string ?? CustomFieldSections.PatientMeta,
            Placement = placement.SelectedItem as string ?? CustomFieldPlacements.LeftColumn,
            DefaultValue = defaultValue.Text,
            Unit = unit.Text.Trim(),
            Required = required.IsChecked == true,
            Visible = visible.IsChecked == true,
            Scope = scope.SelectedItem as string ?? CustomFieldScopes.Template,
            Order = existing?.Order ?? 0,
            Options = options.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(option => option.Trim()).Where(option => option.Length > 0).ToList()
        };
        var error = definition.Validate();
        if (error is null && _document.CustomFieldDefs.Any(existing => existing.Key == definition.Key
            && !string.Equals(existing.Id, definition.Id, StringComparison.Ordinal)))
            error = $"Two custom fields use the key {definition.Key}.";
        if (error is not null)
        {
            await SessionDialogs.ShowAsync(new ContentDialog
            {
                Title = "The custom field cannot be used",
                Content = error,
                CloseButtonText = "OK", DefaultButton = ContentDialogButton.Close, XamlRoot = Content.XamlRoot
            });
            return null;
        }
        return definition;
    }
}
