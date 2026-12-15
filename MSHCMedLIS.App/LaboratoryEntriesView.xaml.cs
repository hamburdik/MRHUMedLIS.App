using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using MSHCMedLIS.App.Models;
using MSHCMedLIS.App.Services;

namespace MSHCMedLIS.App;

public sealed partial class LaboratoryEntriesView : UserControl
{
    private LabEntryRecord? _selectedEntry;
    private ReportWindow? _reportWindow;
    private bool _sessionExpired;
    private int? _previewAfterSaveEntryId;
    private LaboratoryEntryFilter? _filter;
    private string _filterLabel = string.Empty;
    private readonly MonitoringColumnsState _monitoringColumns;
    private readonly DispatcherTimer _monitoringTimer;
    private bool _monitoringPreferenceLoaded;
    private bool _applyingMonitoringPreference;

    public LaboratoryEntriesView()
    {
        InitializeComponent();
        _monitoringColumns = (MonitoringColumnsState)Resources["MonitoringColumns"];
        _monitoringTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _monitoringTimer.Tick += (_, _) => RefreshMonitoring();
        Loaded += (_, _) => { if (LaboratoryEntriesList.ItemsSource is not null) _monitoringTimer.Start(); };
        Unloaded += (_, _) => _monitoringTimer.Stop();
    }

    public int ActorId { get; set; }

    // Hosts supply their busy/status wrapper so errors and progress appear in the host window.
    public Func<Func<Task>, Task> Run { get; set; } = action => action();

    public bool HasOpenReport => _reportWindow is not null;

    public event EventHandler? ReportStateChanged;

    public void ExpireSession()
    {
        _sessionExpired = true;
        _monitoringTimer.Stop();
        _reportWindow?.ExpireSession();
    }

    // Checked and Unchecked rather than Click so keyboard, mouse and UI Automation all reach the same path.
    // The markup's initial IsChecked raises Checked inside InitializeComponent, before a host has assigned
    // ActorId, and an unhandled exception from an async void handler there fails the window out natively.
    private async void MonitoringColumnsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_applyingMonitoringPreference || _sessionExpired || ActorId == 0) return;
        await Run(async () =>
        {
            var visible = MonitoringColumnsToggle.IsChecked == true;
            _monitoringColumns.MonitoringVisible = visible;
            var actorId = ActorId;
            await Task.Run(() => AdministratorSettingsService.SaveMonitoringColumnsAsync(actorId, visible));
        });
    }

    // One shared state object hides the monitoring column in every realized row, and the choice survives
    // the next sign-in because it is stored with the other laboratory preferences.
    private void ApplyMonitoringPreference(bool visible)
    {
        _applyingMonitoringPreference = true;
        _monitoringColumns.MonitoringVisible = visible;
        MonitoringColumnsToggle.IsChecked = visible;
        _applyingMonitoringPreference = false;
    }

    // Elapsed time for an unreleased request is measured against the clock, so the rows re-evaluate each minute.
    private void RefreshMonitoring()
    {
        if (LaboratoryEntriesList.ItemsSource is IEnumerable<LabEntryRecord> entries)
            foreach (var entry in entries) entry.RefreshMonitoring();
        if (_selectedEntry is { } selected) ReleaseInfoText.Text = ReleaseInfo(selected);
    }

    private static string ReleaseInfo(LabEntryRecord entry) => string.Join("\n",
        $"Received: {entry.DateTimeReceived:yyyy-MM-dd HH:mm}",
        $"Released: {entry.ReleasedText}",
        $"Elapsed Time: {entry.ElapsedText}",
        $"Remarks: {entry.MonitoringStatus}",
        $"Encoded By: {entry.EnteredByName}");

    public async Task ApplyFilterAsync(LaboratoryEntryFilter filter, string label)
    {
        _filter = filter;
        _filterLabel = label;
        LabSearchInput.Text = string.Empty;
        await LoadAsync();
    }

    public async Task LoadAsync()
    {
        var actorId = ActorId;
        var search = LabSearchInput.Text.Trim();
        var filter = _filter;
        var entries = await Task.Run(() => LabAdminService.GetEntriesAsync(actorId, search, filter));
        LaboratoryEntriesList.ItemsSource = entries;
        _monitoringTimer.Start();
        LabFilterText.Text = filter is null
            ? "Latest 200 matches • select an entry for full details, released date/time editing and PDF preview/print"
            : $"{_filterLabel} • {entries.Count:N0} matching entries • newest first";
        ClearLabFilterButton.Visibility = filter is null ? Visibility.Collapsed : Visibility.Visible;
        _selectedEntry = null;
        LabDetailsText.Text = "Select a Patient Laboratory Entry.";
        PatientDetailsText.Text = string.Empty;
        PatientDetailsText.Visibility = Visibility.Collapsed;
        ReleaseInfoText.Text = string.Empty;
        ReleaseInfoPanel.Visibility = Visibility.Collapsed;
        ReleaseDateInput.Date = null;
        ReleaseTimeInput.SelectedTime = null;
        SaveReleasedButton.IsEnabled = ReprintPdfButton.IsEnabled = false;
        if (_monitoringPreferenceLoaded) return;
        _monitoringPreferenceLoaded = true;
        ApplyMonitoringPreference(await Task.Run(() => AdministratorSettingsService.GetMonitoringColumnsAsync(actorId)));
    }

    private static readonly SolidColorBrush RowHoverBrush = new(Microsoft.UI.Colors.DodgerBlue);
    private static readonly SolidColorBrush RowIdleBrush = new(Microsoft.UI.Colors.Transparent);

    private void EntriesList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem container) return;
        container.PointerEntered -= Row_PointerEntered;
        container.PointerExited -= Row_PointerExited;
        container.PointerEntered += Row_PointerEntered;
        container.PointerExited += Row_PointerExited;
        if (args.Phase == 0) SetRowBorderBrush(container, RowIdleBrush);
    }

    private void Row_PointerEntered(object sender, PointerRoutedEventArgs e) => SetRowBorderBrush((ListViewItem)sender, RowHoverBrush);

    private void Row_PointerExited(object sender, PointerRoutedEventArgs e) => SetRowBorderBrush((ListViewItem)sender, RowIdleBrush);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DependencyObject, Border> RowBorders = new();

    private static void SetRowBorderBrush(DependencyObject root, Brush brush)
    {
        // The pointer events repeat for every row crossed, so a container searches for its border once only.
        if (!RowBorders.TryGetValue(root, out var border))
        {
            var pending = new Queue<DependencyObject>();
            pending.Enqueue(root);
            while (pending.Count > 0)
            {
                var node = pending.Dequeue();
                if (node is Border { Name: "RowHoverBorder" } found)
                {
                    border = found;
                    RowBorders.Add(root, found);
                    break;
                }
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                    pending.Enqueue(VisualTreeHelper.GetChild(node, i));
            }
            if (border is null) return;
        }
        border.BorderBrush = brush;
    }

    private async void LaboratoryEntriesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = LaboratoryEntriesList.SelectedItem as LabEntryRecord;
        _selectedEntry = null;
        if (selected?.EntryId != _previewAfterSaveEntryId)
        {
            _previewAfterSaveEntryId = null;
            ReleaseHintText.Text = string.Empty;
        }
        SaveReleasedButton.IsEnabled = ReprintPdfButton.IsEnabled = false;
        ReleaseInfoText.Text = string.Empty;
        ReleaseInfoPanel.Visibility = Visibility.Collapsed;
        LabDetailsText.Text = selected is null ? "Select a PatientLaboratory Entry." : "Loading saved entry…";
        PatientDetailsText.Text = string.Empty;
        PatientDetailsText.Visibility = Visibility.Collapsed;
        if (selected is null) return;
        LabEntryRecord entry;
        try
        {
            var actorId = ActorId;
            entry = await Task.Run(() => LabAdminService.GetEntryAsync(actorId, selected.EntryId));
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(LaboratoryEntriesList.SelectedItem, selected)) ReleaseHintText.Text = ex.Message;
            return;
        }
        if (!ReferenceEquals(LaboratoryEntriesList.SelectedItem, selected)) return;
        _selectedEntry = entry;
        SaveReleasedButton.IsEnabled = ReprintPdfButton.IsEnabled = true;
        if (entry.DateTimeReleased is not null) ReportWindow.WarmUpBrowser();
        LabDetailsText.Text = string.Join("\n",
            $"Patient ID: {entry.PatientId}",
            $"Patient Laboratory Request Type: {entry.LaboratoryName}",
            $"Specimen Type: {entry.Specimen}");
        PatientDetailsText.Text = string.Join("\n",
            $"Last Name: {entry.LastName}",
            $"First Name: {entry.FirstName}",
            $"Middle Name: {entry.MiddleName}",
            $"Suffix: {entry.Suffix}",
            $"Gender: {entry.Sex}");
        PatientDetailsText.Visibility = Visibility.Visible;
        ReleaseInfoText.Text = ReleaseInfo(entry);
        ReleaseInfoPanel.Visibility = Visibility.Visible;
        ReleaseDateInput.Date = entry.DateTimeReleased is { } released ? new DateTimeOffset(released.Date) : null;
        ReleaseTimeInput.SelectedTime = entry.DateTimeReleased?.TimeOfDay;
    }

    private async void RefreshEntriesButton_Click(object sender, RoutedEventArgs e) => await Run(LoadAsync);

    private async void ClearLabFilterButton_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        _filter = null;
        _filterLabel = string.Empty;
        LabSearchInput.Text = string.Empty;
        await LoadAsync();
    });

    private async void SaveReleasedButton_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (_selectedEntry is not { } entry) throw new ArgumentException("Select a Patient Laboratory Entry.");
        if (ReleaseDateInput.Date is not { } date || ReleaseTimeInput.SelectedTime is not { } time)
            throw new ArgumentException("Select the Release Date and Release Time.");
        var actorId = ActorId;
        var entryId = entry.EntryId;
        var previousReleased = entry.DateTimeReleased;
        var released = date.Date.Add(time);
        var previewAfterSave = _previewAfterSaveEntryId == entryId;
        await Task.Run(() => LabAdminService.UpdateReleasedAsync(actorId, entryId, previousReleased, released, entry.ResultsRevision));
        await ReloadAndSelectAsync(entryId);
        if (previewAfterSave) await OpenReportAsync(entryId);
    });

    private async void ReprintPdfButton_Click(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (_selectedEntry is not { } entry) return;
        if (entry.DateTimeReleased is not null)
        {
            await OpenReportAsync(entry.EntryId);
            return;
        }
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Not Yet Released?",
            Content = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = $"{entry.PatientId} has No Date and Time Released.\n\n"
                    + "If Yes: copy the current date and time, then click the Preview/Print PDF.\n\n"
                    + "If No: Enter the release date and time, then click the Save Edit Released Date/Time button."
            },
            PrimaryButtonText = "Yes",
            SecondaryButtonText = "No",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        switch (await SessionDialogs.ShowAsync(dialog))
        {
            case ContentDialogResult.Primary:
                var actorId = ActorId;
                var entryId = entry.EntryId;
                await EnsureReportableAsync(entryId);
                var now = DateTime.Now;
                var released = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, now.Kind);
                await Task.Run(() => LabAdminService.UpdateReleasedAsync(actorId, entryId, null, released, entry.ResultsRevision));
                await ReloadAndSelectAsync(entryId);
                await OpenReportAsync(entryId);
                break;
            case ContentDialogResult.Secondary:
                _previewAfterSaveEntryId = entry.EntryId;
                ReleaseHintText.Text = "Enter the Release Date and Release Time, then select Save Edit Released Date/Time to save and open the PDF preview.";
                ReleaseDateInput.Focus(FocusState.Programmatic);
                break;
        }
    });

    private async Task ReloadAndSelectAsync(int entryId)
    {
        await LoadAsync();
        if (LaboratoryEntriesList.ItemsSource is IEnumerable<LabEntryRecord> entries
            && entries.FirstOrDefault(item => item.EntryId == entryId) is { } match)
        {
            LaboratoryEntriesList.SelectedItem = match;
            LaboratoryEntriesList.ScrollIntoView(match);
        }
    }

    private async Task OpenReportAsync(int entryId)
    {
        _previewAfterSaveEntryId = null;
        ReleaseHintText.Text = string.Empty;
        var actorId = ActorId;
        var entry = await EnsureReportableAsync(entryId);
        if (_sessionExpired) return;
        if (entry.DateTimeReleased is null)
            throw new InvalidOperationException("This entry is not released. Refresh the list, review the corrected results and release it before opening the report.");
        _reportWindow = new ReportWindow(actorId, entryId);
        _reportWindow.Closed += (_, _) => { _reportWindow = null; ReportStateChanged?.Invoke(this, EventArgs.Empty); };
        _reportWindow.Activate();
        ReportStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<LabEntryRecord> EnsureReportableAsync(int entryId)
    {
        var actorId = ActorId;
        var entry = await Task.Run(() => LabAdminService.GetEntryAsync(actorId, entryId));
        if (HematologyDifferential.AppliesTo(entry.LaboratoryCode ?? string.Empty)
            && HematologyDifferential.Validate(entry.Results) is { } error)
            throw new InvalidOperationException($"{entry.PatientId} cannot be displayed: {error}");
        return entry;
    }
}
