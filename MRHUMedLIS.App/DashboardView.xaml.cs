using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

namespace MRHUMedLIS.App;

/// <summary>
/// The dashboard tab: counts, day series, a category column chart, a share ring and the newest requests, all folded into
/// fewer columns as the window narrows. Every number comes from the same laboratory-entry reads the entries list answers
/// to, and every number opens that list on exactly the records it counted.
/// </summary>
public sealed partial class DashboardView : UserControl
{
    private const double Gap = 14;
    private bool _loaded;
    private IReadOnlyList<string> _releasedKeys = [];
    private IReadOnlyList<string> _overdueIds = [];
    private IReadOnlyList<string> _waitingIds = [];

    public DashboardView()
    {
        InitializeComponent();
        ReceivedChart.Heading = "Requests Received per Day";
        ReceivedChart.SeriesName = "requests received";
        ReceivedChart.Kind = DashboardSeriesKind.Line;
        TypeChart.Heading = "Released Requests by Laboratory Request";
        TypeChart.SeriesName = "released requests";
        TypeChart.Kind = DashboardSeriesKind.Column;
        ReleasedChart.Heading = "Requests Released per Day";
        ReleasedChart.SeriesName = "requests released";
        ReleasedChart.Kind = DashboardSeriesKind.Area;
        TechnologistChart.Heading = "Records by Medical Technologist";
        ReceivedChart.NameSummary("ReceivedChartSummary");
        TypeChart.NameSummary("TypeChartSummary");
        ReleasedChart.NameSummary("ReleasedChartSummary");
        TechnologistChart.NameSummary("TechnologistChartSummary");
        ReceivedChart.SliceInvoked += (_, slice) => OpenEntries(LaboratoryEntryGrouping.Received, slice);
        ReleasedChart.SliceInvoked += (_, slice) => OpenEntries(LaboratoryEntryGrouping.Released, slice);
        TypeChart.SliceInvoked += (_, slice) => OpenEntries(LaboratoryEntryGrouping.ReleasedLaboratoryType, slice);
        TechnologistChart.SliceInvoked += (_, slice) => OpenEntries(LaboratoryEntryGrouping.MedicalTechnologist, slice);
        DashboardRoot.SizeChanged += (_, _) => Reflow();
        Reflow();
    }

    public int ActorId { get; set; }

    public Func<Func<Task>, Task> Run { get; set; } = action => action();

    /// <summary>Raised for any count, chart mark, ring segment or row the operator chooses.</summary>
    public event EventHandler<DashboardDrillDown>? EntriesRequested;

    public async Task LoadAsync()
    {
        var actorId = ActorId;
        var data = await Task.Run(async () =>
        {
            // Every figure counts the same table on its own connection, so they are taken together: the page paints
            // as fast as its slowest slice instead of as fast as all of them added up.
            var creators = LabAdminService.GetStatusAsync(actorId, LaboratoryEntryGrouping.MedicalTechnologist);
            var received = LabAdminService.GetStatusAsync(actorId, LaboratoryEntryGrouping.Received);
            var released = LabAdminService.GetStatusAsync(actorId, LaboratoryEntryGrouping.Released);
            var printed = LabAdminService.GetStatusAsync(actorId, LaboratoryEntryGrouping.DonePrint);
            var types = LabAdminService.GetStatusAsync(actorId, LaboratoryEntryGrouping.ReleasedLaboratoryType);
            var unreleased = LabAdminService.GetUnreleasedEntriesAsync(actorId);
            var recent = LabAdminService.GetEntriesAsync(actorId, string.Empty);
            await Task.WhenAll(creators, received, released, printed, types, unreleased, recent);
            return (creators: creators.Result, received: received.Result, released: released.Result,
                printed: printed.Result, types: types.Result, unreleased: unreleased.Result, recent: recent.Result);
        });

        var total = data.creators.Sum(slice => slice.Count);
        // An empty release stamp is the group the entries list shows as "Not yet released".
        var pending = data.released.Where(slice => slice.Key.Length == 0).Sum(slice => slice.Count);
        var releasedTotal = Math.Max(0, total - pending);
        var printedTotal = data.printed.Where(slice => slice.Key == "1").Sum(slice => slice.Count);
        var overdue = data.unreleased.Count(entry => entry.IsOverdue);
        // Cards name the records they counted by key, so a drill-down can never widen past its own number.
        _releasedKeys = data.released.Where(slice => slice.Key.Length > 0).Select(slice => slice.Key).ToList();
        _overdueIds = Ids(data.unreleased.Where(entry => entry.IsOverdue));
        _waitingIds = Ids(data.unreleased.Where(entry => !entry.IsOverdue));

        RequestsValue.Text = total.ToString("N0", CultureInfo.InvariantCulture);
        RequestsSubValue.Text = releasedTotal.ToString("N0", CultureInfo.InvariantCulture);
        ReleasedValue.Text = releasedTotal.ToString("N0", CultureInfo.InvariantCulture);
        ReleasedSubValue.Text = pending.ToString("N0", CultureInfo.InvariantCulture);
        PrintValue.Text = printedTotal.ToString("N0", CultureInfo.InvariantCulture);
        PrintSubValue.Text = Math.Max(0, total - printedTotal).ToString("N0", CultureInfo.InvariantCulture);
        OverdueValue.Text = overdue.ToString("N0", CultureInfo.InvariantCulture);
        OverdueSubValue.Text = Math.Max(0, pending - overdue).ToString("N0", CultureInfo.InvariantCulture);

        ReceivedChart.ShowSeries(PerDay(data.received));
        ReleasedChart.ShowSeries(PerDay(data.released.Where(slice => slice.Key.Length > 0)));
        TypeChart.ShowSeries(Largest(data.types, 8, "Other laboratory requests"));
        TechnologistChart.ShowSlices(Largest(data.creators, 8, "Other technologists"));
        RecentEntriesList.ItemsSource = data.recent;
        EntriesCountText.Text = $"{data.recent.Count:N0} newest of {total:N0} records";
        DashboardSummaryText.Text =
            $"Saved Requests • {total:N0} Records • Released {releasedTotal:N0} • Awaiting Release {pending:N0} • Read {Services.TimestampFormat.Local(DateTime.Now)}";
        _loaded = true;
        Reflow();
    }

    private async void DashboardRefreshButton_Click(object sender, RoutedEventArgs e) => await Run(LoadAsync);

    private void RequestsCard_Click(object sender, RoutedEventArgs e) =>
        OpenEntries(new LaboratoryEntryFilter(LaboratoryEntryGrouping.All, "1"), LaboratoryEntryGrouping.All.Label());

    private void ReleasedCount_Click(object sender, RoutedEventArgs e) =>
        OpenEntries(new LaboratoryEntryFilter(LaboratoryEntryGrouping.Released, string.Empty, _releasedKeys), "Released laboratory requests");

    private void AwaitingRelease_Click(object sender, RoutedEventArgs e) =>
        OpenEntries(new LaboratoryEntryFilter(LaboratoryEntryGrouping.Released, string.Empty), "Awaiting release");

    private void PrintedCount_Click(object sender, RoutedEventArgs e) =>
        OpenEntries(new LaboratoryEntryFilter(LaboratoryEntryGrouping.DonePrint, "1"), LaboratoryEntryGrouping.DonePrint.Label());

    private void UnprintedCount_Click(object sender, RoutedEventArgs e) =>
        OpenEntries(new LaboratoryEntryFilter(LaboratoryEntryGrouping.DonePrint, "0"), "PDF not generated");

    private void OverdueCount_Click(object sender, RoutedEventArgs e) =>
        OpenEntries(new LaboratoryEntryFilter(LaboratoryEntryGrouping.EntryId, string.Empty, _overdueIds), "Overdue past one hour");

    private void WithinHourCount_Click(object sender, RoutedEventArgs e) =>
        OpenEntries(new LaboratoryEntryFilter(LaboratoryEntryGrouping.EntryId, string.Empty, _waitingIds), "Awaiting release within one hour");

    private void RecentEntriesList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not LabEntryRecord entry) return;
        var key = entry.EntryId.ToString(CultureInfo.InvariantCulture);
        OpenEntries(new LaboratoryEntryFilter(LaboratoryEntryGrouping.EntryId, key),
            $"{LaboratoryEntryGrouping.EntryId.Label()} #{key}");
    }

    /// <summary>Opens the entries list on the records behind a chart mark, never widening past the mark itself.</summary>
    private void OpenEntries(LaboratoryEntryGrouping grouping, LaboratoryStatusSlice slice) => OpenEntries(
        new LaboratoryEntryFilter(grouping, slice.Key, slice.Keys.Count > 0 ? slice.Keys : null),
        $"{grouping.Label()}: {slice.Label}");

    private void OpenEntries(LaboratoryEntryFilter filter, string label) => EntriesRequested?.Invoke(this, new DashboardDrillDown(filter, label));

    private static IReadOnlyList<string> Ids(IEnumerable<LabEntryRecord> entries) =>
        entries.Select(entry => entry.EntryId.ToString(CultureInfo.InvariantCulture)).ToList();

    /// <summary>
    /// A row keeps as many columns as its cards can hold at their comfortable width, so a maximised dashboard shows the
    /// full four-across layout and a narrow one folds to two or one rather than squeezing the numbers.
    /// </summary>
    private void Reflow()
    {
        Place(KpiRow, new FrameworkElement[] { RequestsCard, ReleasedCard, PrintCard, OverdueCard }, 250, 4);
        Place(ChartRow, new FrameworkElement[] { ReceivedChart, TypeChart, ReleasedChart }, 380, 3);
        Place(DetailRow, new FrameworkElement[] { EntriesCard, TechnologistChart }, 560, _loaded ? 2 : 1);
    }

    private static void Place(Grid grid, IReadOnlyList<FrameworkElement> children, double minimumCell, int maximumColumns)
    {
        var width = grid.ActualWidth;
        var columns = width <= 0
            ? 1
            : Math.Max(1, Math.Min(maximumColumns, (int)Math.Floor((width + Gap) / (minimumCell + Gap))));
        var rows = (children.Count + columns - 1) / columns;
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        for (var column = 0; column < columns; column++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var row = 0; row < rows; row++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var index = 0; index < children.Count; index++)
        {
            Grid.SetRow(children[index], index / columns);
            Grid.SetColumn(children[index], index % columns);
        }
    }

    /// <summary>
    /// Timestamped slices become one point per local calendar day, oldest first, newest window kept. Each point carries
    /// the stamps behind it so its click opens those records rather than a date the entries list cannot match.
    /// </summary>
    private static List<LaboratoryStatusSlice> PerDay(IEnumerable<LaboratoryStatusSlice> slices, int mostDays = 14)
    {
        var buckets = new SortedDictionary<DateTime, long>();
        var stamps = new Dictionary<DateTime, List<string>>();
        foreach (var slice in slices)
        {
            if (!DateTime.TryParse(slice.Key, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var stamp)) continue;
            if (stamp.Kind == DateTimeKind.Utc) stamp = stamp.ToLocalTime();
            var day = stamp.Date;
            buckets[day] = buckets.GetValueOrDefault(day) + slice.Count;
            if (!stamps.TryGetValue(day, out var keys)) stamps[day] = keys = [];
            keys.Add(slice.Key);
        }
        return buckets
            .Select(pair => new LaboratoryStatusSlice(
                pair.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                pair.Key.ToString("MMM d", CultureInfo.InvariantCulture),
                pair.Value)
            { Keys = stamps[pair.Key] })
            .OrderBy(slice => slice.Key, StringComparer.Ordinal)
            .TakeLast(mostDays)
            .ToList();
    }

    /// <summary>Keeps the readable head of a grouping and folds the long tail into one honest slice.</summary>
    private static List<LaboratoryStatusSlice> Largest(IReadOnlyList<LaboratoryStatusSlice> slices, int keep, string otherLabel)
    {
        if (slices.Count <= keep) return slices.ToList();
        var ordered = slices.OrderByDescending(slice => slice.Count).ToList();
        var shown = ordered.Take(keep).ToList();
        var folded = ordered.Skip(keep).ToList();
        shown.Add(new LaboratoryStatusSlice("other", otherLabel, folded.Sum(slice => slice.Count))
        { Keys = folded.Select(slice => slice.Key).ToList() });
        return shown;
    }
}
