using System.Text.Json;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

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
            _document.CustomFieldValues, rows, _document.AutoFlagging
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
        if (_editing) BuildFieldDrawer();
        var entry = await ResolveEntryAsync();
        await RenderPreviewAsync(entry, _editing);
        UpdateEditedBadge();
        ReportStatusText.Text = _editing
            ? "Edit Fields is on. Change any value in the preview or in the Custom & Editable Fields panel, then Save Changes."
            : "Edit Fields is off. The preview shows the report as it prints.";
    });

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
        var count = _document.OverrideCount + _document.CustomFieldValues.Count + ChangedRowCount();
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
            DrawerContent.Children.Add(BuildAutoFlagging());
            DrawerContent.Children.Add(BuildBuiltInFields());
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
            foreach (var key in _document.CustomFieldValues.Keys.ToList()) _document.ResetCustomValue(key);
            BuildFieldDrawer();
            // The preview is rendered again, so the values typed into it go away with the other hand edits.
            await RenderWithoutInlineEditsAsync();
            ReportStatusText.Text = "Every hand edit was reset. The saved values print again.";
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

    private FrameworkElement BuildAutoFlagging()
    {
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
        var reset = new Button { Content = "Reset", IsEnabled = _document.HasOverride(field.Key), MinWidth = 66 };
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
        Grid.SetColumn(input, 0);
        Grid.SetColumn(reset, 1);
        grid.Children.Add(input);
        grid.Children.Add(reset);
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(new TextBlock { Text = field.Label, Style = DrawerStyle("DrawerFieldLabelStyle") });
        panel.Children.Add(grid);
        return panel;
    }

    private FrameworkElement BuildTestRows()
    {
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
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(row.Test) ? "Untitled row" : row.Test,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(title, 0);
        var up = RowButton("↑", "MoveRowUp" + index, () => MoveRow(index, -1));
        var down = RowButton("↓", "MoveRowDown" + index, () => MoveRow(index, 1));
        var remove = RowButton("Remove", "RemoveRow" + index, () => RemoveRow(index));
        Grid.SetColumn(up, 1);
        Grid.SetColumn(down, 2);
        Grid.SetColumn(remove, 3);
        header.Children.Add(title);
        header.Children.Add(up);
        header.Children.Add(down);
        header.Children.Add(remove);

        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(header);
        panel.Children.Add(RowInput("Test", row.Test, "RowTest" + index, text =>
        {
            row.Test = text;
            title.Text = string.IsNullOrWhiteSpace(text) ? "Untitled row" : text;
        }));
        panel.Children.Add(RowInput("Result", row.Result, "RowResult" + index, text =>
        {
            if (LaboratoryCategory.IsRemarks(row.Test)) SetRemarksText(text);
            else row.Result = text;
        }));
        panel.Children.Add(RowInput("Reference Range", row.ReferenceRange, "RowReference" + index, text => row.ReferenceRange = text));
        panel.Children.Add(RowInput("Unit", row.Unit, "RowUnit" + index, text => row.Unit = text));
        panel.Children.Add(RowInput("Flag (L, H or blank)", row.Flag, "RowFlag" + index, text => row.Flag = text));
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

    private static FrameworkElement RowInput(string header, string value, string id, Action<string> apply)
    {
        var input = new TextBox { Header = header, Text = value, IsSpellCheckEnabled = false };
        AutomationProperties.SetAutomationId(input, id);
        input.TextChanged += (_, _) => apply(input.Text);
        return input;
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
        panel.Children.Add(value);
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
