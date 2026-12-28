using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

namespace MRHUMedLIS.App;

public sealed partial class LabEntryWindow : Window
{
    private readonly int _userId;
    private readonly User _user;
    private readonly Dictionary<string, ObservableCollection<LabTestRow>> _drafts = new();
    private readonly Dictionary<string, CheckBox> _labChecks = new();
    private readonly Dictionary<string, Guid> _submissionIds = new();
    private readonly Dictionary<string, string> _specimens = new();
    private readonly IdleSignOutMonitor _idleMonitor;
    private readonly OverdueWatch _overdue;
    private bool _draftOffered;
    private bool _isRestoringDraft = true;
    private bool _idleSignOutPending;
    private string _emptyDraftPayload = string.Empty;
    private LaboratoryCategory? _selected;
    private bool _reopeningLogin;
    private bool _isSubmitting;
    private bool _isNavigating;
    private bool _isLoadingEntries;
    private bool _isClosed;
    private bool _updatingLabChoices;
    private bool _updatingSpecimen;
    private bool _isFormattingPatientText;
    private int _previewRevision;
    // The head this workstation puts in front of a Patient ID, which the vendor chooses on its own tab. Kept from the
    // last preview so the shape printed before the database answers is the shape the request will be issued with.
    private string _patientPrefix = PatientIdentifier.OrganizationPrefix;
    private DateTimeOffset? _seededReceivedDate;
    private TimeSpan _seededReceivedTime;
    private ReceivedDetailsWindow? _receivedDetailsWindow;
    private bool IsBusy => _isSubmitting || _isNavigating || _isLoadingEntries || _isRestoringDraft;
    private bool IsLocked => IsBusy || _idleSignOutPending || LaboratoryEntriesSection.HasOpenReport;
    private EntrySection _section = EntrySection.Dashboard;
    /// <summary>The three pages this window switches between; only one is painted at a time.</summary>
    private enum EntrySection { Request, Entries, Dashboard }
    private string FullName => string.Join(' ', new[] { _user.FirstName, _user.MiddleName, _user.LastName }.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part!.Trim()));

    public LabEntryWindow(User user)
    {
        InitializeComponent();
        WindowBranding.ApplyEntry(this);
        _user = user;
        _userId = user.Id;
        AdministrationButton.Visibility = user.RoleName == AccountRoles.Superuser ? Visibility.Visible : Visibility.Collapsed;
        EnteredByText.Text = $"Encoded by: {FullName}";
        // The request card holds the width the page is drawn for whatever it currently shows, so ticking a laboratory
        // type cannot shove the form wider, and a small window narrows it instead of cutting both edges off.
        FormScrollViewer.SizeChanged += (_, e) => FitFormCard(e.NewSize.Width);
       
        LaboratoryEntriesSection.ActorId = user.Id;
        LaboratoryEntriesSection.Run = RunEntriesAsync;
        LaboratoryEntriesSection.ReportStateChanged += (_, _) => UpdateBusyState();
        // The dashboard counts the same records this account may list, so its figures navigate the entries tab beside it.
        DashboardSection.ActorId = user.Id;
        DashboardSection.Run = RunEntriesAsync;
        DashboardSection.EntriesRequested += async (_, request) =>
        {
            var filter = request.Filter;
            var label = request.Label;
            await RunEntriesAsync(async () =>
            {
                ShowSection(EntrySection.Entries);
                await LaboratoryEntriesSection.ApplyFilterAsync(filter, label);
            });
        };
        DateOfBirthInput.MaxDate = DateTimeOffset.Now;
        ApplyPatientTextFormatting();
        BuildGeography();
        BuildLaboratoryChoices();
        ResetEntry();
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(
            AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.IsMinimizable = true;
            presenter.IsMaximizable = true;
            presenter.PreferredMinimumWidth = Math.Min(880, area.WorkArea.Width);
            presenter.PreferredMinimumHeight = Math.Min(640, area.WorkArea.Height);
            // The signed-in page opens filling the screen, and the caption keeps its minimize and restore buttons.
            presenter.Maximize();
        }
        _idleMonitor = new IdleSignOutMonitor(this, IdleSignOutMonitor.DefaultTimeout, () =>
        {
            _idleSignOutPending = true;
            SessionDialogs.Expire(this);
            LaboratoryEntriesSection.ExpireSession();
            UpdateBusyState();
        }, () => !_isClosed && !IsBusy && !LaboratoryEntriesSection.HasOpenReport, () => SignOutAsync(idle: true));
        _overdue = OverdueWatch.Start();
        _overdue.Monitor(user.Id);
        _overdue.Present(this, LaboratoryEntriesSection, ShowEntriesTabAsync,
            // Closing the window stops the idle clock, so the restore has to arm it again — the same way the
            // administration window does — or a session brought back from the tray never signs itself out.
            () => { if (_isClosed) return; if (!_isNavigating) _idleMonitor.Start(); UpdateBusyState(); });
        AppWindow.Closing += async (_, args) =>
        {
            if (_reopeningLogin) { args.Cancel = IsLocked; return; }
            args.Cancel = true;
            if (IsLocked) return;
            CloseReceivedDetailsWindow();
            // Closing the window keeps overdue monitoring alive; the tray menu is the way out.
            if (_overdue.HideToTray(this)) _idleMonitor.Stop();
            else await SignOutAsync(idle: false);
        };
        Closed += LabEntryWindow_Closed;
        LetterheadImages.Changed += OnLetterheadChanged;
        UpdateBusyState();
        _idleMonitor.Start();
        ((FrameworkElement)Content).Loaded += async (_, _) =>
        {
            await ApplyRequestFieldWordingAsync();
            await OfferDraftRestoreAsync();
            // The page opens on the dashboard, so only a resumed draft may keep the request form in front.
            if (!_isClosed && _section != EntrySection.Request) await ShowTabAsync(EntrySection.Dashboard);
        };
    }

    private List<LaboratoryCategory> SelectedLabs =>
        LaboratoryCategory.EntryOptions.Where(category => _labChecks[category.Code].IsChecked == true).ToList();

    private ObservableCollection<LabTestRow> RowsFor(LaboratoryCategory category)
    {
        if (!_drafts.TryGetValue(category.Code, out var rows))
        {
            _drafts[category.Code] = rows = category.CreateRows();
            var sex = SelectedSex;
            foreach (var row in rows) row.ApplySex(sex);
            if (HematologyDifferential.AppliesTo(category.Code)) HematologyDifferential.Track(rows);
        }
        return rows;
    }

    private string SelectedSex => (SexInput.SelectedItem as ComboBoxItem)?.Content as string ?? string.Empty;

    private const string NotPregnantStatus = "Not pregnant";
    private const int PregnancyMinimumAge = 10;

    private int? AgeYears
    {
        get
        {
            if (DateOfBirthInput.Date is not { } birthday) return null;
            var today = DateTime.Today;
            var age = today.Year - birthday.Date.Year;
            if (birthday.Date > today.AddYears(-age)) age--;
            return age;
        }
    }

    private bool IsPregnancyBelowAgeLimit => AgeYears is { } age && age < PregnancyMinimumAge;

    private int? AgeMonths
    {
        get
        {
            if (DateOfBirthInput.Date is not { } birthday) return null;
            var today = DateTime.Today;
            var months = (today.Year - birthday.Date.Year) * 12 + today.Month - birthday.Date.Month;
            if (today.Day < birthday.Date.Day) months--;
            return months < 0 ? 0 : months;
        }
    }

    // A patient under one year old is recorded in months instead of a zero-year age.
    private string AgeText
    {
        get
        {
            if (AgeMonths is not { } months) return "—";
            return months < 12
                ? $"{months} month{(months == 1 ? string.Empty : "s")} old"
                : (months / 12).ToString();
        }
    }

    // The entry opens with the clock reading as the received date and time; leaving it untouched means
    // the operator never confirmed when the sample was actually collected.
    private bool ReceivedDateTimeUnmodified =>
        ReceivedDateInput.Date?.Date == _seededReceivedDate?.Date && ReceivedTimeInput.Time == _seededReceivedTime;

    private void SeedReceivedDateTime()
    {
        _seededReceivedDate = ReceivedDateInput.Date;
        _seededReceivedTime = ReceivedTimeInput.Time;
    }

    // Females below PregnancyMinimumAge get no choice; their record is stored as Not pregnant.
    private string PregnancyStatusValue => SelectedSex switch
    {
        "Female" when IsPregnancyBelowAgeLimit => NotPregnantStatus,
        "Female" => (PregnancyStatusInput.SelectedItem as ComboBoxItem)?.Content as string ?? string.Empty,
        _ => string.Empty
    };

    private void UpdatePregnancyVisibility()
    {
        if (PregnancyStatusInput is null) return;
        var showChoice = SelectedSex == "Female" && !IsPregnancyBelowAgeLimit;
        PregnancyStatusInput.Visibility = showChoice ? Visibility.Visible : Visibility.Collapsed;
        if (!showChoice) PregnancyStatusInput.SelectedIndex = -1;
    }

    private void SexInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdatePregnancyVisibility();
        var sex = SelectedSex;
        foreach (var row in _drafts.Values.SelectMany(rows => rows)) row.ApplySex(sex);
    }

    private Guid SubmissionIdFor(string code)
    {
        if (!_submissionIds.TryGetValue(code, out var id)) _submissionIds[code] = id = Guid.NewGuid();
        return id;
    }

    private void BuildLaboratoryChoices()
    {
        for (var index = 0; index < LaboratoryCategory.EntryOptions.Count; index++)
        {
            var category = LaboratoryCategory.EntryOptions[index];
            if (index % 2 == 0) LaboratoryCodeInput.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var box = new CheckBox { Content = new TextBlock { Text = category.Name, TextWrapping = TextWrapping.Wrap }, Tag = category };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, category.Name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(box, $"LaboratoryCode_{category.Code}");
            Grid.SetRow(box, index / 2);
            Grid.SetColumn(box, index % 2);
            box.Checked += LaboratoryChoice_Changed;
            box.Unchecked += LaboratoryChoice_Changed;
            LaboratoryCodeInput.Children.Add(box);
            _labChecks[category.Code] = box;
        }
    }

    private void LaboratoryChoice_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingLabChoices) return;
        var box = (CheckBox)sender;
        var labs = SelectedLabs;
        if (box.IsChecked == true) _selected = (LaboratoryCategory)box.Tag;
        else if (_selected is null || !labs.Contains(_selected)) _selected = labs.FirstOrDefault();
        ShowSelectedLabs();
        _ = RefreshPatientIdAsync();
        if (box.IsChecked == true) QueueCollectedDateTimeReminder();
    }

    /// <summary>The width the request page is laid out for, and the narrowest a small window may squeeze it to.</summary>
    private const double FormCardWidth = 1400;
    private const double MinimumFormCardWidth = 760;
    /// <summary>The always-visible vertical scrollbar, which the card cannot be drawn under.</summary>
    private const double FormScrollGutter = 17;

    /// <summary>
    /// Keeps the request card at its designed width, shrinking it only when the window cannot hold that width plus the
    /// card's own margins. Measuring the card by its content instead would widen the whole page sideways the moment the
    /// test rows are revealed, and cut both of its edges off in a small window.
    /// </summary>
    private void FitFormCard(double pageWidth)
    {
        if (_isClosed || pageWidth <= 0) return;
        var width = pageWidth - FormCard.Margin.Left - FormCard.Margin.Right - FormScrollGutter;
        if (width > FormCardWidth) width = FormCardWidth;
        if (width < MinimumFormCardWidth) width = MinimumFormCardWidth;
        // Width is Auto, hence NaN, until it is set for the first time, and every comparison against NaN is false.
        if (double.IsNaN(FormCard.Width) || Math.Abs(FormCard.Width - width) > 1) FormCard.Width = width;
    }

    private void ShowSelectedLabs()
    {
        var labs = SelectedLabs;
        _updatingLabChoices = true;
        EditLabInput.ItemsSource = labs.Select(category => category.Name).ToList();
        EditLabInput.SelectedIndex = _selected is null ? -1 : labs.IndexOf(_selected);
        _updatingLabChoices = false;
        var any = _selected is not null;
        NoLaboratoryText.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        LaboratorySectionHeader.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        ResultsToggle.IsOn = true;
        ResultsSection.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        if (any) ShowSelectedSection();
    }

    private void EditLabInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingLabChoices || EditLabInput.SelectedIndex < 0) return;
        var labs = SelectedLabs;
        if (EditLabInput.SelectedIndex >= labs.Count) return;
        _selected = labs[EditLabInput.SelectedIndex];
        ResultsToggle.IsOn = true;
        ShowSelectedSection();
        QueueCollectedDateTimeReminder();
    }

    private void SelectLab(int index)
    {
        _selected = SelectedLabs[index];
        _updatingLabChoices = true;
        EditLabInput.SelectedIndex = index;
        _updatingLabChoices = false;
        ResultsToggle.IsOn = true;
        ShowSelectedSection();
    }

    private void AskSpecimenIfMissing()
    {
        if (_selected is not { } lab || _specimens.ContainsKey(lab.Code)) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed || _selected?.Code != lab.Code || _specimens.ContainsKey(lab.Code)) return;
            SpecimenTypeInput.StartBringIntoView();
            SpecimenTypeInput.Focus(FocusState.Programmatic);
            SpecimenTypeInput.IsDropDownOpen = true;
        });
    }

    private void SpecimenTypeInput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingSpecimen || _selected is null || SpecimenTypeInput.SelectedItem is not string specimen) return;
        _specimens[_selected.Code] = specimen;
    }

    private void ShowSelectedSection()
    {
        var selected = _selected!;
        var rows = RowsFor(selected);
        LaboratorySectionTitle.Text = $"{selected.Name} • {selected.Code}";
        SelectedLaboratoryTypeText.Text = $"Laboratory Type: {selected.Name}";
        _updatingSpecimen = true;
        SpecimenTypeInput.SelectedItem = _specimens.GetValueOrDefault(selected.Code);
        _updatingSpecimen = false;
        TemplateSourceText.Text = $"Source: {selected.TemplateFile}. Every checked laboratory is submitted with its own Specimen Type, test rows and Patient ID; use \"Edit test rows for\" to switch between them.";
        ResultColumnHeader.Text = selected.Code == "LABASSS" ? "BACTERIOLOGICAL INDEX" : RequestWording("column.result");
        SectionLayoutText.Text = selected.Code switch
        {
            "LABASSS" => "Edit site names under TEST and choose a site description and AFB FIELD directly below. The final RESULT is POSITIVE FOR ACID FAST BACILLI or NEGATIVE FOR ACID FAST BACILLI. Add or remove sites as needed; ONGOING TREATMENT and RESULT remain fixed.",
            "LABIMSER" => "Enter the immunoserology tests in the displayed order. Choose NONREACTIVE or REACTIVE, or enter a custom finding.",
            _ => "Enter results in the workbook test order. Dropdown suggestions come from REFERENCE DATA; custom findings remain available."
        };
        ResultsTable.ItemsSource = selected.HasTwoColumns ? rows.Where(row => row.TemplateColumn == 0).ToList() : rows;
        SecondaryResultsTable.ItemsSource = selected.HasTwoColumns ? rows.Where(row => row.TemplateColumn == 1).ToList() : null;
        SecondaryResultsPanel.Visibility = selected.HasTwoColumns ? Visibility.Visible : Visibility.Collapsed;
        ResultsColumns.ColumnDefinitions[1].Width = selected.HasTwoColumns ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        AddFecalSmearButton.Visibility = selected.Code == "LABSTOE" ? Visibility.Visible : Visibility.Collapsed;
        AddFecalSmearButton.IsEnabled = rows.Count < 100;
        AddSkinSlitSmearButton.Visibility = selected.Code == "LABASSS" ? Visibility.Visible : Visibility.Collapsed;
        AddSkinSlitSmearButton.IsEnabled = rows.Count < 100;
    }

    private void AddFecalSmearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || IsLocked || _selected?.Code != "LABSTOE") return;
        var rows = RowsFor(_selected);
        if (rows.Count >= 100) return;
        rows.Insert(rows.Count - 1, LaboratoryCategory.CreateAdditionalFecalSmearRow());
        AddFecalSmearButton.IsEnabled = rows.Count < 100;
    }

    private void RemoveFecalSmearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || IsLocked || _selected?.Code != "LABSTOE"
            || ((FrameworkElement)sender).DataContext is not LabTestRow { IsRemovableFecalSmear: true } row) return;
        var rows = RowsFor(_selected);
        if (!rows.Remove(row)) return;
        AddFecalSmearButton.IsEnabled = rows.Count < 100;
    }

    private void AddSkinSlitSmearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || IsLocked || _selected?.Code != "LABASSS") return;
        var rows = RowsFor(_selected);
        if (rows.Count >= 100) return;
        rows.Insert(rows.Count - 1, LaboratoryCategory.CreateAdditionalSkinSlitSmearRow());
        AddSkinSlitSmearButton.IsEnabled = rows.Count < 100;
    }

    private void RemoveSkinSlitSmearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || IsLocked || _selected?.Code != "LABASSS"
            || ((FrameworkElement)sender).DataContext is not LabTestRow { IsSkinSlitSmearSite: true, IsTestEditable: true } row) return;
        var rows = RowsFor(_selected);
        if (!rows.Remove(row)) return;
        AddSkinSlitSmearButton.IsEnabled = rows.Count < 100;
    }

    private void TestInput_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: LabTestRow { IsTestEditable: true, Test.Length: 0 } } input)
        {
            input.Focus(FocusState.Programmatic);
            input.StartBringIntoView();
        }
    }

    private static string FormatPatientIdList(IReadOnlyList<string> patientIds) => string.Join("\r", patientIds);

    private void ApplyPatientTextFormatting()
    {
        foreach (var box in new[] { PatientFirstNameInput, PatientLastNameInput, PatientMiddleNameInput, PatientSuffixInput, PatientAddressInput })
        {
            box.TextChanged += (_, _) => FormatPatientText(box, typing: true);
            box.LostFocus += (_, _) => FormatPatientText(box, typing: false);
        }
        // An editable ComboBox exposes typed text through its Text property, so edits need no template lookup to be noticed.
        foreach (var combo in new[] { BarangayInput, MunicipalityInput })
        {
            combo.RegisterPropertyChangedCallback(ComboBox.TextProperty, (_, _) => FormatPatientText(combo, typing: true));
            combo.LostFocus += (_, _) => FormatPatientText(combo, typing: false);
        }
    }

    private void FormatPatientText(Control input, bool typing)
    {
        if (_isFormattingPatientText) return;
        string text;
        int caret;
        Action<string, int> write;
        switch (input)
        {
            case TextBox box:
                (text, caret, write) = (box.Text, box.SelectionStart,
                    (value, position) => { box.Text = value; box.Select(position, 0); });
                break;
            case ComboBox combo:
                var editing = EditableTextPart(combo);
                (text, caret, write) = (combo.Text, editing?.SelectionStart ?? 0,
                    (value, position) =>
                    {
                        if (editing is not null) { editing.Text = value; editing.Select(position, 0); }
                        else combo.Text = value;
                    });
                break;
            default:
                return;
        }
        var isSuffix = input == PatientSuffixInput;
        var formatted = typing ? PatientTextField.ProperCaseForTyping(text, isSuffix) : PatientTextField.ProperCase(text, isSuffix);
        if (formatted == text) return;
        _isFormattingPatientText = true;
        try
        {
            // Typed characters shift by whatever the formatting added or removed, so the caret stays in place.
            write(formatted, Math.Clamp(caret + formatted.Length - text.Length, 0, formatted.Length));
        }
        finally { _isFormattingPatientText = false; }
    }

    private static TextBox? EditableTextPart(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is TextBox box) return box;
            if (EditableTextPart(child) is { } nested) return nested;
        }
        return null;
    }

    private static string ComboText(ComboBox box) =>
        (string.IsNullOrWhiteSpace(box.Text) ? box.SelectedItem as string ?? string.Empty : box.Text).Trim();

    private async Task RefreshPatientIdAsync()
    {
        var revision = ++_previewRevision;
        var labs = SelectedLabs;
        if (labs.Count == 0)
        {
            PatientIdInput.Text = string.Empty;
            PatientIdHint.Text = "Select at least one laboratory request to preview its Patient ID.";
            return;
        }
        PatientIdInput.Text = FormatPatientIdList(labs.Select(category => $"{_patientPrefix}-{category.Code}-…").ToList());
        PatientIdHint.Text = labs.Count == 1
            ? "Tentative Number; the Final Unique ID is assigned on Submit Entry."
            : "Tentative Numbers, one per laboratory request; the Final Unique IDs are assigned on Submit Entry.";
        try
        {
            var laboratoryCodes = labs.Select(category => category.Code).ToList();
            var userId = _userId;
            var head = await Task.Run(RequestFieldSettingsService.ReadPatientPrefixAsync);
            var previews = await Task.Run(() => LabRequestService.GetNextPatientIdsAsync(laboratoryCodes, userId));
            _patientPrefix = head;
            if (!_isClosed && revision == _previewRevision) PatientIdInput.Text = FormatPatientIdList(previews);
        }
        catch
        {
            if (_isClosed || revision != _previewRevision) return;
            PatientIdHint.Text = "Number preview unavailable. Submit Entry will assign the IDs when the database is available.";
        }
    }

    private void ResultsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (ResultsSection is not null)
            ResultsSection.Visibility = ResultsToggle.IsOn && _selected is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResetEntry()
    {
        _submissionIds.Clear();
        PatientFirstNameInput.Text = string.Empty;
        PatientMiddleNameInput.Text = string.Empty;
        PatientLastNameInput.Text = string.Empty;
        PatientSuffixInput.Text = string.Empty;
        PatientAddressInput.Text = string.Empty;
        ResetGeography();
        DateOfBirthInput.Date = null;
        AgeInput.Text = "—";
        SexInput.SelectedIndex = -1;
        PregnancyStatusInput.SelectedIndex = -1;
        PregnancyStatusInput.Visibility = Visibility.Collapsed;
        CivilStatusInput.SelectedIndex = -1;
        PhysicianIdInput.SelectedIndex = -1;
        PhysicianIdInput.Text = string.Empty;
        _specimens.Clear();
        var now = DateTimeOffset.Now;
        ReceivedDateInput.Date = now;
        ReceivedTimeInput.Time = new TimeSpan(now.Hour, now.Minute, 0);
        SeedReceivedDateTime();
        _drafts.Clear();
        _updatingLabChoices = true;
        foreach (var box in _labChecks.Values) box.IsChecked = false;
        _updatingLabChoices = false;
        _selected = null;
        ShowSelectedLabs();
        _ = RefreshPatientIdAsync();
        EntryStatusText.Text = "Ready for a New Laboratory Request";
        FormScrollViewer.ChangeView(null, 0, null);
        _emptyDraftPayload = JsonSerializer.Serialize(CaptureDraft());
    }

    private void DateOfBirthInput_DateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        AgeInput.Text = AgeText;
        UpdatePregnancyVisibility();
    }

    private async void ClearEntryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || IsLocked) return;
        _isNavigating = true;
        UpdateBusyState();
        try
        {
            await DiscardDraftAsync();
            ResetEntry();
        }
        catch (Exception ex) { await ShowMessageAsync("Entry not cleared", ex.Message); }
        finally { _isNavigating = false; UpdateBusyState(); }
    }

    private async void SubmitEntryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || IsBusy) return;
        var labs = SelectedLabs;
        // Complete a town the caret is still on, but never let the barangay move it, so a known barangay paired with a
        // town that does not own it is still reported by the check below rather than quietly corrected away.
        TownChosen(ComboText(MunicipalityInput));
        var barangay = ComboText(BarangayInput);
        var municipality = ComboText(MunicipalityInput);
        var address = string.Join(", ", new[] { PatientAddressInput.Text.Trim(), barangay, municipality }.Where(part => part.Length > 0));
        var requests = labs.Select(category => new LabRequest
        {
            SubmissionId = SubmissionIdFor(category.Code),
            LaboratoryCode = category.Code,
            FirstName = PatientFirstNameInput.Text.Trim(),
            MiddleName = PatientMiddleNameInput.Text.Trim(),
            LastName = PatientLastNameInput.Text.Trim(),
            Suffix = PatientSuffixInput.Text.Trim(),
            PatientAddress = address,
            DateOfBirth = DateOfBirthInput.Date?.Date ?? default,
            Sex = SelectedSex,
            PregnancyStatus = PregnancyStatusValue,
            CivilStatus = (CivilStatusInput.SelectedItem as ComboBoxItem)?.Content.ToString() ?? string.Empty,
            PhysicianId = ComboText(PhysicianIdInput),
            DateTimeReceived = ReceivedDateInput.Date?.Date.Add(ReceivedTimeInput.Time) ?? default,
            Specimen = _specimens.GetValueOrDefault(category.Code) ?? string.Empty,
            CreatedByUserId = _userId,
            Results = RowsFor(category).Select(row => new LabTestRow
            {
                Section = row.Section, Test = row.Test, Result = row.Result, Unit = row.Unit,
                ReferenceRange = row.ReferenceRange, LowerLimit = row.LowerLimit, UpperLimit = row.UpperLimit,
                Description = row.Description, AfbField = row.AfbField
            }).ToList()
        }).ToList();
        _isSubmitting = true;
        UpdateBusyState();
        try
        {
            if (requests.Count == 0)
            {
                await ShowMessageAsync("Check Entry", "Select at least one Patient Laboratory Request.");
                return;
            }
            if (barangay.Length == 0)
            {
                await ShowMessageAsync("Check Entry", "Select or type the patient's Barangay.");
                return;
            }
            if (municipality.Length == 0)
            {
                await ShowMessageAsync("Check Entry", "Select or type the patient's Municipality.");
                return;
            }
            if (GeographyProblem(barangay, municipality) is string geographyProblem)
            {
                await ShowMessageAsync("Check Entry", geographyProblem);
                return;
            }
            if (labs.FindIndex(category => !_specimens.ContainsKey(category.Code)) is var missing and >= 0)
            {
                SelectLab(missing);
                await ShowMessageAsync("Check Entry", $"Select the Specimen Type for {labs[missing].Name}.");
                AskSpecimenIfMissing();
                return;
            }
            for (var index = 0; index < requests.Count; index++)
            {
                if (requests[index].Validate() is not { } error) continue;
                await ShowMessageAsync("Check Entry", requests.Count == 1 ? error : $"{labs[index].Name}: {error}");
                return;
            }
            var missingResults = LabResultCompleteness.FindMissing(
                labs.Select(category => (category.Name, (IEnumerable<LabTestRow>)RowsFor(category))));
            if (missingResults.Count > 0 && !await ConfirmMissingResultsAsync(missingResults)) return;
            ++_previewRevision;
            EntryStatusText.Text = requests.Count == 1 ? "Saving Laboratory Request…" : $"Saving {requests.Count} Laboratory Requests…";
            IReadOnlyList<SavedLabRequest> saved;
            try
            {
                saved = await Task.Run(() => LabRequestService.CreateManyAsync(requests));
            }
            catch (Exception ex)
            {
                if (_isClosed) return;
                EntryStatusText.Text = "Save not confirmed • Retry the unchanged entry to verify";
                await ShowMessageAsync("Save not confirmed", $"The save could not be confirmed. Retry this unchanged entry to verify without creating a duplicate.\n\n{ex.Message}");
                return;
            }
            if (_isClosed) return;
            var savedIds = saved.Select(item => item.PatientId).ToList();
            PatientIdInput.Text = FormatPatientIdList(savedIds);
            PatientIdHint.Text = savedIds.Count == 1 ? "Saved ID" : "Saved IDs";
            EntryStatusText.Text = $"Saved {string.Join(", ", savedIds)}";
            var details = string.Join("\n\n", labs.Select((category, index) =>
                $"{category.Name}\nLaboratory Request Number: {LabRequestService.FormatRequestNumber(saved[index].EntryId)}\nPatient ID: {saved[index].PatientId}"));
            await ShowMessageAsync("Entry Submitted", $"Patient: {requests[0].PatientName}\n\n{details}\n\nEntered by: {FullName}\n\n{(saved.Count == 1 ? "The laboratory request was" : "All laboratory requests were")} saved successfully.");
            if (_isClosed) return;
            ResetEntry();
            // ResetEntry clears the previewed IDs; restore the confirmed ones for the operator.
            PatientIdInput.Text = FormatPatientIdList(savedIds);
            PatientIdHint.Text = savedIds.Count == 1 ? "Saved ID" : "Saved IDs";
            EntryStatusText.Text = $"Saved {string.Join(", ", savedIds)} • Ready for a New Entry";
        }
        finally
        {
            _isSubmitting = false;
            UpdateBusyState();
        }
    }

    private void UpdateBusyState()
    {
        if (_isClosed) return;
        // The request details window asks for the stamp, so the page waits for it rather than being edited beside it.
        var enabled = !IsLocked && _receivedDetailsWindow is null;
        SubmitEntryButton.IsEnabled = ClearEntryButton.IsEnabled = enabled;
        SignOutButton.IsEnabled = AdministrationButton.IsEnabled = enabled;
        RequestEntryTab.IsEnabled = LaboratoryEntriesTab.IsEnabled = DashboardTab.IsEnabled = enabled;
        FormScrollViewer.IsEnabled = LaboratoryEntriesSection.IsEnabled = DashboardSection.IsEnabled = enabled;
    }

    private async Task RunEntriesAsync(Func<Task> action)
    {
        if (_isClosed || IsLocked) return;
        _isLoadingEntries = true;
        UpdateBusyState();
        EntriesStatusText.Text = "Working…";
        var status = "Ready";
        try { await action(); }
        catch (Exception ex) { status = ex.Message; }
        _isLoadingEntries = false;
        if (_isClosed) return;
        UpdateBusyState();
        // Technologists and smoke scripts wait on this line, so it may only appear once the page accepts input again.
        EntriesStatusText.Text = status;
    }

    private async void Tab_Click(object sender, RoutedEventArgs e)
    {
        var section = (string)((FrameworkElement)sender).Tag switch
        {
            "Entries" => EntrySection.Entries,
            "Dashboard" => EntrySection.Dashboard,
            _ => EntrySection.Request,
        };
        if (_isClosed || IsLocked)
        {
            // A load owns the page, so the pressed tab snaps back to the section actually on screen.
            ShowSection(_section);
            return;
        }
        await ShowTabAsync(section);
    }

    private void ShowSection(EntrySection section)
    {
        _section = section;
        RequestEntryTab.IsChecked = section == EntrySection.Request;
        LaboratoryEntriesTab.IsChecked = section == EntrySection.Entries;
        DashboardTab.IsChecked = section == EntrySection.Dashboard;
        FormScrollViewer.Visibility = section == EntrySection.Request ? Visibility.Visible : Visibility.Collapsed;
        LaboratoryEntriesSection.Visibility = section == EntrySection.Entries ? Visibility.Visible : Visibility.Collapsed;
        DashboardSection.Visibility = section == EntrySection.Dashboard ? Visibility.Visible : Visibility.Collapsed;
        EntryStatusText.Visibility = ClearEntryButton.Visibility = SubmitEntryButton.Visibility =
            section == EntrySection.Request ? Visibility.Visible : Visibility.Collapsed;
        // The list and the dashboard share the status line at the foot of their page.
        EntriesStatusText.Visibility = section == EntrySection.Request ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task ShowTabAsync(EntrySection section)
    {
        ShowSection(section);
        if (section == EntrySection.Entries) await RunEntriesAsync(LaboratoryEntriesSection.LoadAsync);
        else if (section == EntrySection.Dashboard) await RunEntriesAsync(DashboardSection.LoadAsync);
    }

    // A tray alert has to land on the list, so the entries tab opens before its row is selected.
    private Task ShowEntriesTabAsync() =>
        _section == EntrySection.Entries || IsLocked ? Task.CompletedTask : ShowTabAsync(EntrySection.Entries);

    private async void SignOutButton_Click(object sender, RoutedEventArgs e) => await SignOutAsync(idle: false);

    private async Task SignOutAsync(bool idle)
    {
        if (_isClosed || IsBusy || LaboratoryEntriesSection.HasOpenReport) return;
        SignOutButton.Focus(FocusState.Programmatic);
        if (idle)
        {
            _idleSignOutPending = true;
            FormScrollViewer.Visibility = LaboratoryEntriesSection.Visibility = DashboardSection.Visibility = Visibility.Collapsed;
            EntryStatusText.Visibility = Visibility.Visible;
            EntriesStatusText.Visibility = Visibility.Collapsed;
            EntryStatusText.Text = "Session expired. Saving your entry before sign-out…";
        }
        _isNavigating = true;
        UpdateBusyState();
        try
        {
            await SaveDraftAsync();
            if (_isClosed) return;
            var userId = _userId;
            await Task.Run(async () =>
            {
                using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
                if (_isClosed) return;
                await AuditService.RecordAsync(connection, null, userId, "Logout",
                    details: idle ? IdleSignOutMonitor.IdleLogoutDetail : "");
            });
            if (_isClosed) return;
            MainWindow.ShowLogin();
            _reopeningLogin = true;
            _isNavigating = false;
            _idleSignOutPending = false;
            Close();
        }
        catch (Exception ex)
        {
            if (_isClosed) return;
            if (idle) EntryStatusText.Text = "Session locked. Waiting for the database to save your entry and finish sign-out. Keep this window open.";
            else await ShowMessageAsync("Sign out postponed", $"Your entry has not been discarded. Please retry sign-out.\n\n{ex.Message}");
        }
        finally { _isNavigating = false; UpdateBusyState(); }
    }

    private async void AdministrationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed || IsBusy) return;
        _isNavigating = true;
        UpdateBusyState();
        try
        {
            var confirmation = new ContentDialog
            {
                Title = "Switch to Administration?", Content = "Your unfinished laboratory entry will be saved to your account.",
                PrimaryButtonText = "Switch", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot
            };
            var result = await SessionDialogs.ShowAsync(confirmation);
            if (_isClosed || result != ContentDialogResult.Primary) return;
            var userId = _userId;
            var role = await Task.Run(async () =>
            {
                using var connection = await SqliteDatabase.OpenConnectionAsync(AppConfig.ConnectionString);
                if (_isClosed) return null;
                return await AuditService.AuthorizeAdministratorAsync(connection, null, userId);
            });
            if (_isClosed) return;
            if (role != AccountRoles.Superuser)
                throw new UnauthorizedAccessException("Only Superuser can switch to administration from this page.");
            await SaveDraftAsync();
            if (_isClosed || _idleSignOutPending) return;
            new AdministratorWindow(_user).Activate();
            _reopeningLogin = true;
            _isNavigating = false;
            Close();
        }
        catch (Exception ex) { await ShowMessageAsync("Administration", ex.Message); }
        finally { _isNavigating = false; UpdateBusyState(); }
    }

    private void LabEntryWindow_Closed(object sender, WindowEventArgs args)
    {
        _overdue.Retire(this);
        _idleMonitor.Stop();
        _isClosed = true;
        CloseReceivedDetailsWindow();
        LetterheadImages.Changed -= OnLetterheadChanged;
        ++_previewRevision;
        if (_reopeningLogin) return;
        _reopeningLogin = true;
        MainWindow.ShowLogin();
    }

    private EntryDraft CaptureDraft() => new()
    {
        FirstName = PatientFirstNameInput.Text,
        MiddleName = PatientMiddleNameInput.Text,
        LastName = PatientLastNameInput.Text,
        Suffix = PatientSuffixInput.Text,
        Address = PatientAddressInput.Text,
        Barangay = ComboText(BarangayInput),
        Municipality = ComboText(MunicipalityInput),
        DateOfBirth = DateOfBirthInput.Date,
        Sex = SelectedSex,
        PregnancyStatus = PregnancyStatusValue,
        CivilStatus = (CivilStatusInput.SelectedItem as ComboBoxItem)?.Content.ToString() ?? string.Empty,
        PhysicianId = ComboText(PhysicianIdInput),
        ReceivedDate = ReceivedDateInput.Date,
        ReceivedTime = ReceivedTimeInput.Time,
        ReceivedDateTimeModified = !ReceivedDateTimeUnmodified,
        SelectedCode = _selected?.Code,
        ResultsVisible = ResultsToggle.IsOn,
        Labs = LaboratoryCategory.EntryOptions
            .Where(category => _labChecks[category.Code].IsChecked == true || _drafts.ContainsKey(category.Code))
            .Select(category => new EntryDraftLab
            {
                Code = category.Code,
                IsSelected = _labChecks[category.Code].IsChecked == true,
                SubmissionId = _submissionIds.TryGetValue(category.Code, out var id) ? id : null,
                Specimen = _specimens.GetValueOrDefault(category.Code),
                Rows = RowsFor(category).Select(EntryDraftRow.Capture).ToList()
            }).ToList()
    };

    private Task SaveDraftAsync()
    {
        var payload = JsonSerializer.Serialize(CaptureDraft());
        var session = AccountSession.Current ?? throw new InvalidOperationException("This account session has ended.");
        return Task.Run(() => EntryDraftService.SaveOnSignOutAsync(session, payload == _emptyDraftPayload ? null : payload));
    }

    /// <summary>Keeps the unsubmitted entry resumable when the tray exits the process instead of signing out.</summary>
    public async Task SaveDraftForExitAsync()
    {
        if (_isClosed || AccountSession.Current is null) return;
        // A locked database must not strand the operator on a tray Exit that never finishes.
        try { await SaveDraftAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Exit draft save failed: {0}", ex); }
    }

    private Task DiscardDraftAsync() => Task.Run(() => EntryDraftService.DeleteAsync(_userId));

    private async Task OfferDraftRestoreAsync()
    {
        if (_draftOffered || _isClosed) return;
        _draftOffered = true;
        try
        {
            var payload = await Task.Run(() => EntryDraftService.LoadAsync(_userId));
            if (_isClosed || payload is null) return;
            var draft = JsonSerializer.Deserialize<EntryDraft>(payload)
                ?? throw new InvalidOperationException("The saved entry could not be read.");
            var dialog = new ContentDialog
            {
                Title = "Resume saved entry?",
                Content = "This account has an unfinished laboratory entry. Resume it, or discard it and start a new entry.",
                PrimaryButtonText = "Resume entry",
                SecondaryButtonText = "Start new entry",
                CloseButtonText = "Sign out",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot
            };
            var result = await SessionDialogs.ShowAsync(dialog);
            if (_isClosed) return;
            if (result == ContentDialogResult.Primary) RestoreDraft(draft);
            else if (result == ContentDialogResult.Secondary) await DiscardDraftAsync();
            else ReturnToLogin();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Saved entry unavailable", $"Your saved entry has not been discarded. Please sign in again to retry.\n\n{ex.Message}");
            ReturnToLogin();
        }
        finally { _isRestoringDraft = false; UpdateBusyState(); }
    }

    private void ReturnToLogin()
    {
        MainWindow.ShowLogin();
        _reopeningLogin = true;
        _isRestoringDraft = false;
        _idleSignOutPending = false;
        Close();
    }

    private void RestoreDraft(EntryDraft draft)
    {
        var restoredRows = draft.Labs.ToDictionary(lab => lab.Code, lab => lab.RestoreRows(draft.Sex));
        PatientFirstNameInput.Text = draft.FirstName;
        PatientMiddleNameInput.Text = draft.MiddleName;
        PatientLastNameInput.Text = draft.LastName;
        PatientSuffixInput.Text = draft.Suffix;
        PatientAddressInput.Text = draft.Address;
        RestoreEditableCombo(BarangayInput, draft.Barangay);
        RestoreEditableCombo(MunicipalityInput, draft.Municipality);
        PairGeography();
        DateOfBirthInput.Date = draft.DateOfBirth;
        SelectComboByContent(SexInput, draft.Sex);
        if (!IsPregnancyBelowAgeLimit) SelectComboByContent(PregnancyStatusInput, draft.PregnancyStatus);
        SelectComboByContent(CivilStatusInput, draft.CivilStatus);
        RestoreEditableCombo(PhysicianIdInput, draft.PhysicianId);
        ReceivedDateInput.Date = draft.ReceivedDate;
        ReceivedTimeInput.Time = draft.ReceivedTime;
        if (draft.ReceivedDateTimeModified) _seededReceivedDate = null;
        else SeedReceivedDateTime();
        _updatingLabChoices = true;
        foreach (var lab in draft.Labs)
        {
            _labChecks[lab.Code].IsChecked = lab.IsSelected;
            if (lab.Specimen is not null) _specimens[lab.Code] = lab.Specimen;
            if (lab.SubmissionId is { } id) _submissionIds[lab.Code] = id;
            _drafts[lab.Code] = restoredRows[lab.Code];
        }
        _updatingLabChoices = false;
        _selected = SelectedLabs.FirstOrDefault(category => category.Code == draft.SelectedCode) ?? SelectedLabs.FirstOrDefault();
        ShowSelectedLabs();
        ResultsToggle.IsOn = draft.ResultsVisible;
        _ = RefreshPatientIdAsync();
        EntryStatusText.Text = "Resumed the entry saved at the last sign-out";
        ShowSection(EntrySection.Request);
        FormScrollViewer.ChangeView(null, 0, null, true);
    }

    private static void RestoreEditableCombo(ComboBox box, string text)
    {
        box.SelectedIndex = -1;
        box.Text = text;
    }

    private static void SelectComboByContent(ComboBox box, string content)
    {
        if (content.Length == 0)
        {
            box.SelectedIndex = -1;
            return;
        }
        for (var index = 0; index < box.Items.Count; index++)
            if ((box.Items[index] as ComboBoxItem)?.Content as string == content)
            {
                box.SelectedIndex = index;
                return;
            }
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        if (_isClosed) return;
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "OK",
            XamlRoot = Content.XamlRoot
        };
        await SessionDialogs.ShowAsync(dialog);
    }

    // The date and time received belongs to the request rather than to a laboratory type, so the reminder travels with
    // the laboratory type selection and asks for the stamp in a window of its own.
    // The window is raised on the next dispatcher turn, because opening one while the selection is still reshaping the
    // page takes the XAML island down with it.
    private void QueueCollectedDateTimeReminder()
    {
        if (_isClosed || !ReceivedDateTimeUnmodified) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isClosed || !ReceivedDateTimeUnmodified) return;
            DispatcherQueue.TryEnqueue(() => OpenReceivedDetails());
        });
    }

    // The reminder opens the request details, where the received date and time are edited, and the page waits for it.
    private void OpenReceivedDetails()
    {
        if (_isClosed || _receivedDetailsWindow is not null || !ReceivedDateTimeUnmodified) return;
        var window = new ReceivedDetailsWindow(this,
            RequestWording("band.requestDetails"),
            RequestWording("field.received"),
            RequestWording("note.received"),
            ReceivedDateInput.Date,
            ReceivedTimeInput.Time);
        window.Confirmed += ApplyReceivedDateTime;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_receivedDetailsWindow, window)) _receivedDetailsWindow = null;
            if (!_isClosed) UpdateBusyState();
        };
        _receivedDetailsWindow = window;
        UpdateBusyState();
        window.Activate();
    }

    // The stamp the operator confirmed in the request details window belongs to the request page.
    private void ApplyReceivedDateTime(DateTimeOffset? date, TimeSpan time)
    {
        if (_isClosed) return;
        ReceivedDateInput.Date = date;
        ReceivedTimeInput.Time = time;
    }

    // The request details window goes with the page it belongs to, so it never outlives the request behind it.
    private void CloseReceivedDetailsWindow()
    {
        var window = _receivedDetailsWindow;
        _receivedDetailsWindow = null;
        window?.Close();
    }

    // Review returns to the form; Proceed submits the entry with the listed results still blank.
    private async Task<bool> ConfirmMissingResultsAsync(IReadOnlyList<MissingLaboratoryResults> missing)
    {
        if (_isClosed) return false;
        var dialog = new ContentDialog
        {
            Title = "Missing Laboratory Results",
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
                Content = new TextBlock { Text = LabResultCompleteness.FormatMessage(missing), TextWrapping = TextWrapping.Wrap }
            },
            PrimaryButtonText = "Proceed",
            CloseButtonText = "Review",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot
        };
        return await SessionDialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }
}
