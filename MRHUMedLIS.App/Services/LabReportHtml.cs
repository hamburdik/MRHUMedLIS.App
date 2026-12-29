using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using MRHUMedLIS.App.Models;

namespace MRHUMedLIS.App.Services;

public static class LabReportHtml
{
    private static readonly ConcurrentDictionary<string, string> LogoTags = new();

    // The width the sheet's own .logo rule draws both letterhead seals at, repeated here so a replacement is measured
    // against the room the header already holds rather than against its own shape.
    private const double LogoBoxMm = 25;

    public static string Build(LabEntryRecord entry) => Build(entry, includeVerifier: true);

    public static string Build(LabEntryRecord entry, bool includeVerifier)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Results is null) throw new ArgumentException("Saved result rows are required.", nameof(entry));
        var document = ReportFieldCatalog.CreateBase(entry);
        document.Signatories.IncludeValidator = includeVerifier;
        return Build(document, entry, editable: false);
    }

    /// <summary>
    /// Renders one report document. The preview, the saved PDF and the printed sheet all come from this one
    /// document, so the exported sheet always shows exactly what the preview showed. In edit mode every value
    /// carries its field key and can be changed in place; the export renders the same document without that chrome.
    /// </summary>
    public static string Build(ReportDocument document, LabEntryRecord entry, bool editable) =>
        Build(document, entry, editable, out _);

    /// <summary>
    /// Renders one report document and reports the value of every editable field it wrote, so the caller can
    /// tell a value the operator typed in the preview from one that is still on screen from an earlier render.
    /// </summary>
    public static string Build(ReportDocument document, LabEntryRecord entry, bool editable,
        out Dictionary<string, string> renderedValues)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(entry);
        var context = new RenderContext(document, entry, editable);
        var html = new StringBuilder(Styles);
        if (LayoutFor(entry.LaboratoryCode).Columns > 1) html.Append(TwoColumnStyles);
        html.Append("</head><body").Append(editable ? " class=\"editing\"" : "").Append(">");
        // The cut line only prints once something actually falls past it, so a report that fits shows no marker.
        if (document.HalfSheetFrom.Length > 0) html.Append("<div class=\"half-mark\"></div>");
        html.Append("<header").Append(context.UnitAttrs("header")).Append("><div class=\"version\">")
            .Append(PrintedValue(context, ReportFieldCatalog.VersionKey, context.Value(ReportFieldCatalog.VersionKey)))
            .Append("</div>");
        AppendLogo(html, ReportLetterhead.MunicipalitySlot, "Municipality of Malungon");
        html.Append("<div class=\"letterhead\">");
        AppendText(html, context, "header.municipality", "p");
        AppendText(html, context, "header.office", "p");
        AppendText(html, context, "header.clinic", "h1");
        AppendText(html, context, "header.address", "p");
        AppendText(html, context, "header.email", "p");
        AppendText(html, context, "header.accreditation", "p", "accredited");
        html.Append("</div>");
        AppendLogo(html, ReportLetterhead.OfficeSlot, "Malungon RHU Clinical Laboratory");
        html.Append("</header>");
        AppendCustomBlock(html, context, CustomFieldSections.Header);
        html.Append("<div class=\"title\"").Append(context.UnitAttrs("title")).Append("><h2>");
        AppendEditable(html, context, ReportFieldCatalog.MainTitleKey, context.Value(ReportFieldCatalog.MainTitleKey));
        html.Append("</h2><h3>");
        AppendEditable(html, context, ReportFieldCatalog.SubtitleKey, context.Value(ReportFieldCatalog.SubtitleKey));
        html.Append("</h3></div>");
        AppendPatientTable(html, context);
        html.Append("<div class=\"result-divider\" role=\"separator\"></div><div class=\"results\">");
        var rows = context.Document.TableRows.Where(row => row.HasEntry).ToList();
        if (rows.Count == 0) html.Append("<p class=\"empty-results\"").Append(context.UnitAttrs("results")).Append(">No test results entered.</p>");
        else AppendFindings(html, context, rows);

        AppendCustomBlock(html, context, CustomFieldSections.ResultsTable);
        html.Append("</div>");
        AppendSignatories(html, context);
        html.Append("</body></html>");
        renderedValues = context.RenderedValues;
        return html.ToString();
    }

    /// <summary>Everything one rendered page needs: the document, the saved request and the editing mode.</summary>
    private sealed class RenderContext
    {
        public RenderContext(ReportDocument document, LabEntryRecord entry, bool editable)
        {
            Document = document;
            Entry = entry;
            Editable = editable;
        }

        public ReportDocument Document { get; }
        public LabEntryRecord Entry { get; }
        public bool Editable { get; }

        /// <summary>The value of every editable field on the rendered page.</summary>
        public Dictionary<string, string> RenderedValues { get; } = new(StringComparer.Ordinal);

        /// <summary>How many units of each kind have been printed so far, so each one gets its own name.</summary>
        private readonly Dictionary<string, int> _unitCounts = new(StringComparer.Ordinal);
        private bool _pastHalf;

        public bool IncludeVerifier => Document.Signatories.IncludeValidator;

        public string Value(string key) => Document.Value(key);

        /// <summary>The declarations one field prints with, empty when the field keeps the sheet's own design.</summary>
        public string StyleAttr(string key)
        {
            var css = Document.ResolveStyle(key)?.ToCss();
            return string.IsNullOrEmpty(css) ? string.Empty : " style=\"" + css + "\"";
        }

        /// <summary>The wording of one caption the sheet names itself, chosen by the operator or as designed.</summary>
        public string Caption(string key) => Document.CaptionText(key, ReportLabelStyles.DefaultText(key)
            ?? throw new InvalidOperationException($"The sheet does not word the caption {key}."));

        /// <summary>The wording of one caption the report words itself, such as the title of a section band.</summary>
        public string Caption(string key, string wording) => Document.CaptionText(key, wording);

        /// <summary>
        /// Names the element opened just after the call as one printed unit and says whether it falls beyond the
        /// half of the long bond sheet. The preview measures the units and stores the first one past the cut line,
        /// and because the renderer emits them in printed order, the marker stays on from there to the foot.
        /// </summary>
        public string UnitAttrs(string prefix)
        {
            if (prefix.Length == 0) return string.Empty;
            var count = (_unitCounts.TryGetValue(prefix, out var used) ? used : 0) + 1;
            _unitCounts[prefix] = count;
            var name = prefix + "." + count.ToString(CultureInfo.InvariantCulture);
            if (!_pastHalf && string.Equals(name, Document.HalfSheetFrom, StringComparison.Ordinal)) _pastHalf = true;
            return " data-unit=\"" + name + "\"" + (_pastHalf ? " data-past=\"1\"" : string.Empty);
        }

        /// <summary>The visible custom fields of one section, in the order they print.</summary>
        public IReadOnlyList<CustomFieldDef> CustomFields(string section) => Document.CustomFieldDefs
            .Where(definition => definition.Visible && definition.Section == section)
            .OrderBy(definition => definition.Order)
            .ThenBy(definition => definition.Id, StringComparer.Ordinal)
            .ToList();

        /// <summary>The index of a row inside the document, so an inline edit knows which row it changes.</summary>
        public int RowIndex(ReportTableRow row) => Document.TableRows.IndexOf(row);
    }

    private const string Styles = """
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Laboratory Test Report</title>
        <style>
        /* Portrait 8.5 x 13 in long bond with identical margins for every laboratory; each report keeps to the
           top 6.5 in half of the sheet, so the sheet can be cut or printed twice per page. */
        @page { size: 8.5in 13in; margin: 0.3mm 8mm 6mm; }
        * { box-sizing: border-box; }
        body { margin: 0; color: #111; background: #fff; font: 9pt "Segoe UI", Arial, sans-serif; line-height: 1.15; display: flex; flex-direction: column; }
        header { display: flex; align-items: center; justify-content: space-between; gap: 6mm; padding-top: 3mm; margin: 0 4mm 1mm; position: relative; }
        .version { position: absolute; top: 0; right: 0; font-size: 7pt; font-weight: bold; color: #4A5361; letter-spacing: 0.3pt; }
        header div { flex: 1; min-width: 0; text-align: center; }
        .letterhead { align-self: flex-start; }
        .letterhead p { margin: 0; font-size: 8pt; line-height: 1.15; }
        .letterhead .accredited { font-weight: bold; margin-top: 0.5mm; }
        .logo { width: 25mm; height: 25mm; object-fit: contain; flex-shrink: 0; }
        h1 { font-size: 12pt; margin: 0.8mm 0; letter-spacing: 0.3pt; }
        .title { text-align: center; border-top: 1.5px solid #111; padding-top: 1mm; margin-bottom: 1.4mm; }
        h2 { font-size: 10pt; margin: 0; display: inline; letter-spacing: 0.7pt; text-transform: uppercase; }
        h3 { font-size: 10pt; margin: 0; display: block; font-weight: normal; color: #4A5361; letter-spacing: 0.5pt; text-transform: uppercase; }
        table { border-collapse: collapse; table-layout: fixed; width: 100%; }
        th, td { border: none; padding: 0.35mm 1.2mm; text-align: left; vertical-align: top; overflow-wrap: anywhere; word-wrap: break-word; }
        .patient { margin-bottom: 0; border: 0.5pt solid #BFC7D1; line-height: 1.1; }
        .patient td { padding: 0.25mm 1.5mm; border-bottom: 0.5pt solid #E7EBF0; }
        .patient tr:last-child td { border-bottom: none; }
        .label { font-size: 8pt; font-weight: bold; color: #4A5361; letter-spacing: 0.2pt; margin-right: 1mm; }
        .label::after { content: ":"; }
        .value { white-space: pre-wrap; overflow-wrap: anywhere; font-variant-numeric: tabular-nums; }
        .result-divider { border-top: 1.5px solid #111; margin: 2mm 0 1.5mm; }
        .results { line-height: 1.5; }
        .clinical { border: 0.5pt solid #BFC7D1; border-left: 2px solid #493D85; padding: 0.7mm 1.5mm; margin-bottom: 1.6mm; font-size: 9pt; }
        .findings { line-height: 1.3; margin-bottom: 1.6mm; }
        .findings thead { display: table-header-group; }
        .findings thead th { font-size: 9pt; font-weight: bold; color: #4A5361; text-transform: uppercase; letter-spacing: 0.25pt;
            border-bottom: 0.75pt solid #9AA5B1; padding: 0.3mm 1.2mm; }
        .findings th.finding-head, .findings th.flag-head { text-align: center; }
        .findings th.flag-head { white-space: nowrap; }
        .findings td { border-bottom: 0.5pt solid #EAEEF2; padding: 0.35mm 1.2mm; }
        .findings tbody tr:last-child td { border-bottom: 0.5pt solid #C9D1D9; }
        .band td { background: #EEF1F5; border-top: 0.5pt solid #C9D1D9; border-bottom: 0.5pt solid #C9D1D9;
            border-left: 2px solid #493D85; font-size: 9pt; font-weight: bold; text-transform: uppercase;
            letter-spacing: 0.4pt; color: #1F2A37; padding: 0.4mm 1.2mm; }
        .findings .test { font-weight: normal; }
        .findings .finding { text-align: center; font-weight: bold; overflow-wrap: break-word; }
        .findings .unit { font-size: 9pt; color: #4A5361; }
        .unit-inline { font-size: 8.5pt; font-weight: normal; color: #4A5361; }
        .findings .reference { font-size: 9pt; color: #333; }
        .findings .flag { text-align: center; font-weight: bold; font-size: 9pt; }
        .flag-high { color: #D11A1A; }
        .flag-low { color: #004ED6; }
        .reference-text { display: block; white-space: normal; overflow-wrap: anywhere; }
        .test .reference-text { font-size: 8.5pt; color: #4A5361; }
        .detail td { border-bottom: 0.5pt solid #EAEEF2; padding: 0 1.2mm 0.5mm 4mm; font-size: 9pt; color: #333; }
        .detail .detail-label { font-size: 9pt; font-weight: bold; color: #4A5361; margin-right: 0.8mm; }
        .detail .detail-label::after { content: ":"; }
        .below { color: #004ED6; }
        .above { color: #D11A1A; }
        .remarks-value { font-weight: bold; }
        .notes { border: 0.5pt solid #BFC7D1; margin-top: 0.4mm; }
        .note { padding: 0.6mm 1.5mm; border-bottom: 0.5pt solid #E7EBF0; font-size: 9pt; }
        .note:last-child { border-bottom: none; }
        .note-label { font-size: 9pt; font-weight: bold; color: #4A5361; text-transform: uppercase; letter-spacing: 0.25pt; margin-right: 1.2mm; }
        .note-label::after { content: ":"; }
        .legend { font-size: 9pt; color: #4A5361; margin: 0.4mm 0 0; }
        .legend span { font-weight: bold; }
        .empty-results { margin: 1mm; }
        /* Sits two table-cell heights below the last test entry instead of the foot of the sheet. */
        .signatures { display: flex; justify-content: space-between; margin-top: 3mm; padding-top: 1mm; break-inside: avoid; }
        .signatory { flex: 0 0 30%; min-width: 0; text-align: center; }
        .signature { height: 8mm; display: flex; align-items: flex-end; justify-content: center; }
        /* Enlarged over the name block without affecting its layout; the negative margin only grazes the top of the name so the letters stay readable. */
        .signature img { display: block; height: auto; max-height: 20mm; max-width: 100%; object-fit: contain; position: relative; z-index: 2; margin-bottom: -6mm; }
        .signatory .name { position: relative; z-index: 1; border-top: 1px solid #111; padding-top: 0.3mm; min-height: 3.5mm; font-weight: bold; overflow-wrap: anywhere; text-shadow: 0 0 1.5px #fff, 0 0 1.5px #fff; }
        .signatory .role { font-size: 8pt; font-weight: bold; }
        .signatory .license { font-size: 8pt; margin-top: 0.3mm; }
        /* A custom field prints in its own table so a long value wraps inside the page instead of stretching it. */
        .custom-block { margin: 0.5mm 4mm 0; }
        .custom-fields { border-collapse: collapse; table-layout: fixed; width: 100%; line-height: 1.1; }
        .custom-fields td { border: none; padding: 0.15mm 1.5mm; text-align: left; vertical-align: top; overflow-wrap: anywhere; word-wrap: break-word; }
        .custom-fields .value { white-space: pre-wrap; overflow-wrap: anywhere; }
        .findings .custom-cell { font-size: 9pt; overflow-wrap: anywhere; }
        /* The edit chrome belongs to the preview only: the exported sheet never shows a frame around a field. */
        .editable { outline: 1px dashed #493D85; outline-offset: 1px; border-radius: 2px; cursor: text; }
        .editable:hover { background: #F1EEFA; }
        .editable:focus { outline: 2px solid #493D85; background: #FFFFFF; }
        .editable.edited { border-bottom: 2px solid #D11A1A; }
        /* The long bond sheet is cut in half, so a report that grows past 6.5 in says so on the printed page: a
           dashed rule lands on the cut line and every printed unit beyond it turns red, since that part of the
           sheet does not belong to this report's half. */
        body { position: relative; }
        .half-mark { position: absolute; left: 0; right: 0; top: 165.1mm; border-top: 0.35mm dashed #C42B1C; z-index: 6; pointer-events: none; }
        [data-past="1"], [data-past="1"] td, [data-past="1"] th, [data-past="1"] p, [data-past="1"] h1, [data-past="1"] h2,
            [data-past="1"] h3, [data-past="1"] strong, [data-past="1"] .label, [data-past="1"] .value, [data-past="1"] .test,
            [data-past="1"] .finding, [data-past="1"] .unit, [data-past="1"] .unit-inline, [data-past="1"] .reference,
            [data-past="1"] .reference-text, [data-past="1"] .detail-label, [data-past="1"] .note-label,
            [data-past="1"] .flag, [data-past="1"] .flag-low, [data-past="1"] .flag-high { color: #C42B1C; }
        /* Finding the cut line needs the printed metrics rather than the enlarged preview ones, so the preview can
           lay the sheet out exactly as it prints for one measuring pass. Keep this in step with @media print below. */
        @media screen {
            body.measure { font-size: 9pt; }
            body.measure .letterhead p, body.measure .label, body.measure .signatory .role,
                body.measure .signatory .license { font-size: 8pt; }
            body.measure .note-label, body.measure .band td, body.measure .note, body.measure .findings .unit,
                body.measure .findings .reference, body.measure .findings .flag, body.measure .findings thead th,
                body.measure .detail, body.measure .detail .detail-label, body.measure .legend { font-size: 9pt; }
            body.measure .title { margin-bottom: 1mm; }
            body.measure .result-divider { margin: 1.5mm 0 1mm; }
            body.measure .results { line-height: 1.2; }
            body.measure .clinical { padding: 0.5mm 1.2mm; margin-bottom: 1.2mm; }
            body.measure .findings { line-height: 1.08; margin-bottom: 1.1mm; }
            body.measure .findings td, body.measure .findings th { font-size: 9pt; padding: 0.05mm 0.7mm; line-height: 1.08; }
            body.measure .band td { padding: 0.2mm 0.7mm; letter-spacing: 0.3pt; }
            body.measure .reference-text, body.measure .test .reference-text, body.measure .unit-inline { font-size: 8.5pt; }
            body.measure .test .reference-text, body.measure .unit-inline { line-height: 1.1; }
            body.measure .detail td { padding: 0 0.7mm 0.2mm 2.6mm; }
            body.measure .notes { margin-top: 0.2mm; }
            body.measure .note { padding: 0.4mm 1.2mm; }
            body.measure .patient { line-height: 1.06; }
            body.measure .patient td { padding: 0.15mm 1.2mm; }
            body.measure .custom-block { margin: 0.3mm 4mm 0; }
            body.measure .custom-fields { line-height: 1.06; }
            body.measure .custom-fields td { padding: 0.1mm 1.2mm; }
        }
        @media screen {
            body { width: 8.5in; min-height: 6.5in; padding: 0.3mm 8mm 6mm; margin: auto; font-size: 10.5pt; }
            .letterhead p, .label, .band td, .note, .note-label, .findings .unit, .findings .reference, .findings .flag,
                .findings thead th, .detail, .detail .detail-label, .legend, .signatory .role, .signatory .license { font-size: 9pt; }
            /* Match the app's always-visible purple scrollbar; screen only so print output is untouched.
               Hover keeps the idle colors, same as the XAML scrollbar. */
            ::-webkit-scrollbar { width: 20px; height: 20px; }
            ::-webkit-scrollbar-track { background: #EEEBF6; }
            ::-webkit-scrollbar-thumb { background: #493D85; border-radius: 4px; }
            ::-webkit-scrollbar-thumb:hover { background: #493D85; }
            ::-webkit-scrollbar-corner { background: #EEEBF6; }
        }
        /* The slip must fit the top 6.5 in half of the long bond sheet so a second report can share the sheet.
           The findings area and the patient block shrink their line spacing, because the patient block is the part an
           operator grows: every custom field adds a row there, and the sheet has to pay for it in the same half. The
           printed ladder is 9 pt on 1.08 leading for test names, results, bands, units, the reference column, flags,
           headings, notes, detail lines, legend and clinical impression, 8.5 pt for reference ranges and inline units,
           and 8 pt for the letterhead, patient labels and signatory role/license lines. Never shrink the page box:
           Chromium centres a smaller
           @page box vertically on long bond paper, which destroys the 0.3 mm top margin. */
        @media print {
            h1, h2, h3 { break-after: avoid; }
            .patient { line-height: 1.06; }
            .patient td { padding: 0.15mm 1.2mm; }
            .custom-block { margin: 0.3mm 4mm 0; }
            .custom-fields { line-height: 1.06; }
            .custom-fields td { padding: 0.1mm 1.2mm; }
            .title { margin-bottom: 1mm; }
            .result-divider { margin: 1.5mm 0 1mm; }
            .results { line-height: 1.2; }
            .clinical { padding: 0.5mm 1.2mm; margin-bottom: 1.2mm; font-size: 9pt; }
            .findings { line-height: 1.08; margin-bottom: 1.1mm; }
            .findings td, .findings th { font-size: 9pt; padding: 0.05mm 0.7mm; line-height: 1.08; }
            .findings .unit, .findings .reference, .findings .flag, .findings thead th { font-size: 9pt; }
            .band td { font-size: 9pt; padding: 0.2mm 0.7mm; letter-spacing: 0.3pt; }
            .reference-text { font-size: 8.5pt; }
            .test .reference-text, .unit-inline { font-size: 8.5pt; line-height: 1.1; }
            .detail, .detail .detail-label, .legend { font-size: 9pt; }
            .detail td { padding: 0 0.7mm 0.2mm 2.6mm; }
            .notes { margin-top: 0.2mm; }
            .note { padding: 0.4mm 1.2mm; font-size: 9pt; }
            .editable { outline: none !important; background: none !important; border-bottom: none !important; }
        }
        </style>
        """;

    private const string TwoColumnStyles = """
        <style>
        .columns { display: grid; align-items: start; }
        .columns-2 { grid-template-columns: 1fr 1fr; column-gap: 5mm; }
        .columns-3 { grid-template-columns: 1fr 1fr 1fr; column-gap: 3.5mm; }
        .column { min-width: 0; }
        </style>
        """;

    // Per-laboratory presentation of the saved rows: the band for rows the panel leaves unsectioned, the
    // band and tests that lead a composite panel, the printed column count, whether reference ranges sit
    // under the test name instead of a column, and the clinical reading order of the section bands.
    private sealed record ReportLayout(string DefaultGroup, string LeadGroup, string[] LeadTests, int Columns,
        bool InlineReference, string[] MergeSections, string[] GroupOrder);

    private static ReportLayout LayoutFor(string laboratoryCode) => laboratoryCode switch
    {
        "LABURIA" => new("Microscopic Examination", string.Empty, [], 2, false, [],
            ["Physical Examination", "Chemical Reaction", "Microscopic Examination", "Cast", "Crystals", "Others"]),
        // The maternal composite borrows rows from four panels and saves only haemoglobin, the three screening
        // assays and glucose without a section, so those lead the slip. Casts, crystals and other findings are
        // microscopy, and the composite has no room to band them separately.
        "LABMAHP" => new("Microscopic Examination", "General Findings",
            ["Hemoglobin", "HBsAg (Hepatitis B Surface Antigen)", "Blood Type", "Rapid Syphilis Test", "Random Blood Glucose"],
            3, true, ["Cast", "Crystals", "Others"],
            ["General Findings", "Physical Examination", "Chemical Reaction", "Microscopic Examination"]),
        "LABHEMA" or "LABHGB" => new("Blood Count", string.Empty, [], 2, false, [], ["Blood Count", "Leukocyte differential"]),
        "LABSTOE" => new("Microscopic Examination", string.Empty, [], 1, false, [], ["Physical Examination", "Microscopic Examination"]),
        _ => new(string.Empty, string.Empty, [], 1, false, [], [])
    };

    private static void AppendFindings(StringBuilder html, RenderContext context, IReadOnlyList<ReportTableRow> rows)
    {
        var layout = LayoutFor(context.Entry.LaboratoryCode);
        var (treatment, panels, notes) = SplitRows(rows);
        if (treatment is not null)
        {
            html.Append("<div class=\"clinical\"").Append(context.UnitAttrs("clinical"))
                .Append("><span class=\"label\"").Append(context.StyleAttr(ReportLabelStyles.Clinical)).Append('>')
                .Append(Encode(context.Caption(ReportLabelStyles.Clinical))).Append("</span><span class=\"value\">");
            AppendEditable(html, context, RowField(context, treatment, "result"), treatment.Result);
            html.Append("</span></div>");
        }
        // Pregnancy is a separate assay rather than a microscopy finding, and remarks is a free-text note;
        // both read better as labelled statements below the panels.
        var groups = GroupRows(panels, layout);
        var columns = SplitColumns(groups, layout);
        // Every printed column shows the same set of value columns so the halves stay aligned as one table.
        var flags = new ColumnFlags(panels.Any(row => !string.IsNullOrWhiteSpace(row.Unit)),
            panels.Any(row => !string.IsNullOrWhiteSpace(row.ReferenceRange)) && !layout.InlineReference,
            panels.Any(row => !string.IsNullOrWhiteSpace(row.Flag))
                || (context.Document.AutoFlagging && panels.Any(row => row.ComputedRangePosition() != 0)));
        var multi = columns.Count > 1;
        if (multi) html.Append("<div class=\"columns columns-").Append(columns.Count).Append("\">");
        foreach (var column in columns)
        {
            // Columns sit side by side, so a printed column is the unit that crosses the cut line, not a row.
            if (multi) html.Append("<div class=\"column\"").Append(context.UnitAttrs("column")).Append(">");
            AppendResults(html, context, column, layout, flags, tagRows: !multi);
            if (multi) html.Append("</div>");
        }
        if (multi) html.Append("</div>");
        AppendNotes(html, context, notes, context.Entry.LaboratoryCode, flags.HasFlag);
    }

    /// <summary>The saved rows as the sheet prints them: the treatment line, the panel rows and the notes below them.</summary>
    private static (ReportTableRow? Treatment, List<ReportTableRow> Panels, List<ReportTableRow> Notes) SplitRows(
        IReadOnlyList<ReportTableRow> rows)
    {
        var treatment = rows.FirstOrDefault(row => Is(row.Test, "ONGOING TREATMENT"));
        var notes = new List<ReportTableRow>();
        var panels = new List<ReportTableRow>();
        foreach (var row in rows)
        {
            if (row == treatment) continue;
            if (LaboratoryCategory.IsRemarks(row.Test) || Is(row.Test, "PREGNANCY TEST")) notes.Add(row);
            else panels.Add(row);
        }
        return (treatment, panels, notes);
    }

    /// <summary>
    /// The section bands a document prints, in the order they appear. The drawer asks for them so it can offer a
    /// style for each band by the name the operator reads on the sheet.
    /// </summary>
    public static IReadOnlyList<string> PrintedSections(ReportDocument document, LabEntryRecord entry)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(entry);
        var (_, panels, _) = SplitRows(document.TableRows);
        return GroupRows(panels, LayoutFor(entry.LaboratoryCode)).Select(group => group.Title)
            .Where(title => title.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The captions of the notes a document prints below the panels, such as REMARKS.</summary>
    public static IReadOnlyList<string> PrintedNotes(ReportDocument document, LabEntryRecord entry)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(entry);
        var (_, _, notes) = SplitRows(document.TableRows);
        return notes.Select(row => row.Test.Trim()).Where(test => test.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private sealed record ColumnFlags(bool HasUnit, bool HasReference, bool HasFlag);

    // Fills each printed column with an equal share of the rendered lines, continuing a section band into
    // the next column when it runs out of room. Reading order is kept, and the tallest column decides how
    // much of the half sheet the findings need.
    private static List<List<RowGroup>> SplitColumns(List<RowGroup> groups, ReportLayout layout)
    {
        if (layout.Columns <= 1) return [groups];
        var lines = groups.SelectMany(group => group.Rows.Select(row => (group.Title, Row: row))).ToArray();
        if (lines.Length < layout.Columns * 4) return [groups];
        var prefix = new double[lines.Length + 1];
        for (var index = 0; index < lines.Length; index++)
            prefix[index + 1] = prefix[index] + LineCost(lines[index].Row, layout)
                + (BandCost(lines, index) ? 1 : 0);
        var bounds = new List<int> { 0 };
        for (int column = 1, start = 0; column < layout.Columns; column++)
        {
            var want = prefix[lines.Length] * column / layout.Columns;
            var best = start + 1; var bestGap = double.MaxValue;
            for (var index = start + 1; index <= lines.Length - (layout.Columns - column); index++)
            {
                // Prefer a cut that opens a fresh band, so a section is only repeated when that costs balance.
                var gap = Math.Abs(prefix[index] - want) +
                    (lines[index].Title.Length > 0 && lines[index].Title != lines[index - 1].Title ? 0 : 0.5);
                if (gap >= bestGap) continue;
                bestGap = gap; best = index;
            }
            bounds.Add(best); start = best;
        }
        bounds.Add(lines.Length);
        return bounds.Take(bounds.Count - 1).Select((from, column) => ToGroups(lines[from..bounds[column + 1]])).ToList();
    }

    private static bool BandCost((string Title, ReportTableRow Row)[] lines, int index) => index > 0
        && lines[index].Title.Length > 0 && lines[index].Title != lines[index - 1].Title;

    private static List<RowGroup> ToGroups((string Title, ReportTableRow Row)[] slice)
    {
        var groups = new List<RowGroup>();
        foreach (var (title, row) in slice)
        {
            if (groups.Count > 0 && groups[^1].Title == title) groups[^1].Rows.Add(row);
            else groups.Add(new RowGroup(title, [row]));
        }
        return groups;
    }

    // Long test names and an inline reference each take a second printed line, and a saved description or
    // AFB field adds its own sub-line, so a plain row count would leave the columns visibly uneven.
    private static double LineCost(ReportTableRow row, ReportLayout layout) => 1
        + (row.Test.Trim().Length > 20 ? 0.7 : 0)
        + (layout.InlineReference && !string.IsNullOrWhiteSpace(row.ReferenceRange) ? 0.8 : 0)
        + (!string.IsNullOrEmpty(row.Description) || !string.IsNullOrEmpty(row.AfbField) ? 1 : 0);

    private sealed record RowGroup(string Title, List<ReportTableRow> Rows);

    private static List<RowGroup> GroupRows(IReadOnlyList<ReportTableRow> rows, ReportLayout layout)
    {
        var ordered = new List<RowGroup>();
        var byTitle = new Dictionary<string, RowGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var title = row.Section.Trim();
            if (title.Length == 0)
                title = layout.LeadTests.Any(test => Is(row.Test, test)) && layout.LeadGroup.Length > 0
                    ? layout.LeadGroup : layout.DefaultGroup;
            else if (layout.MergeSections.Any(section => Is(title, section))) title = layout.DefaultGroup;
            if (!byTitle.TryGetValue(title, out var group))
            {
                group = new RowGroup(title, []);
                byTitle[title] = group;
                ordered.Add(group);
            }
            group.Rows.Add(row);
        }
        if (layout.GroupOrder.Length == 0) return ordered;
        // Declared bands lead, saved sections follow in their recorded order, and unknown ones never disappear.
        return ordered
            .Select((group, index) => (group, index))
            .OrderBy(item => Rank(item.group.Title, layout.GroupOrder)).ThenBy(item => item.index)
            .Select(item => item.group).ToList();
    }

    private static int Rank(string title, string[] order)
    {
        var index = Array.FindIndex(order, candidate => candidate.Equals(title, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? order.Length : index;
    }

    // One table per printed column: a shared header row and a band row for each saved section. A composite
    // panel writes its unit and reference under the test name instead of in separate columns, which is what
    // keeps the maternal slip inside the half-sheet budget.
    private static void AppendResults(StringBuilder html, RenderContext context, IReadOnlyList<RowGroup> groups,
        ReportLayout layout, ColumnFlags flags, bool tagRows)
    {
        var unit = tagRows ? "result.row" : string.Empty;
        var inline = layout.InlineReference;
        var hasUnit = flags.HasUnit && !inline;
        var referenceColumn = flags.HasReference && !inline;
        // A narrow column cannot hold a "FLAG" heading, so the letter rides beside the finding instead.
        var hasFlag = flags.HasFlag && !inline;
        var customColumns = context.CustomFields(CustomFieldSections.ResultsTable)
            .Where(definition => definition.Placement == CustomFieldPlacements.RowAppend)
            .ToList();
        var span = 2 + (hasUnit ? 1 : 0) + (referenceColumn ? 1 : 0) + (hasFlag ? 1 : 0) + customColumns.Count;
        html.Append("<table class=\"findings\" aria-label=\"Saved laboratory results\"><colgroup>");
        AppendWidths(html, hasUnit, referenceColumn, hasFlag, inline, customColumns.Count);
        html.Append("</colgroup><thead><tr>");
        void Head(string column, string classes) => html
            .Append("<th scope=\"col\"" + (classes.Length > 0 ? " class=\"" + classes + "\"" : string.Empty)
            + context.StyleAttr(ReportLabelStyles.Head(column)) + ">"
            + Encode(context.Caption(ReportLabelStyles.Head(column))) + "</th>");
        Head("test", string.Empty);
        Head("result", "finding-head");
        if (hasUnit) Head("unit", string.Empty);
        if (referenceColumn) Head("reference", string.Empty);
        if (hasFlag) Head("flag", "flag-head");
        foreach (var definition in customColumns)
            html.Append("<th scope=\"col\" class=\"custom-head\"")
                .Append(context.StyleAttr(ReportLabelStyles.Custom(definition.Key))).Append('>')
                .Append(Encode(context.Caption(ReportLabelStyles.Custom(definition.Key), definition.Label))).Append("</th>");
        html.Append("</tr></thead><tbody>");
        foreach (var group in groups)
        {
            if (group.Title.Length > 0)
                html.Append("<tr class=\"band\"").Append(context.UnitAttrs(unit)).Append("><td colspan=\"").Append(span).Append('"')
                    .Append(context.StyleAttr(ReportLabelStyles.Band(group.Title))).Append('>')
                    .Append(Encode(context.Caption(ReportLabelStyles.Band(group.Title), group.Title))).Append("</td></tr>");
            foreach (var row in group.Rows)
            {
                html.Append("<tr").Append(context.UnitAttrs(unit)).Append("><td class=\"test\" data-test=\"")
                    .Append(Encode(row.Test)).Append("\">");
                AppendEditable(html, context, RowField(context, row, "test"), row.Test);
                if (inline)
                {
                    var reference = ReferenceFor(row, context.Entry.Sex);
                    if (reference.Length > 0)
                        html.Append("<span class=\"reference-text\">").Append(Encode(reference)).Append("</span>");
                }
                html.Append("</td>");
                var flag = EffectiveFlag(context, row);
                var low = flag.Equals("L", StringComparison.OrdinalIgnoreCase);
                var high = flag.Equals("H", StringComparison.OrdinalIgnoreCase);
                html.Append("<td class=\"finding value");
                if (low) html.Append(" below");
                else if (high) html.Append(" above");
                if (BoldRemarksValue(context.Entry.LaboratoryCode, row.Test)) html.Append(" remarks-value");
                html.Append("\">");
                AppendEditable(html, context, RowField(context, row, "result"), row.Result);
                if (inline)
                {
                    if (flag.Length > 0)
                        html.Append(" <span class=\"").Append(low ? "flag-low" : high ? "flag-high" : string.Empty).Append("\">")
                            .Append(Encode(flag)).Append("</span>");
                    if (!string.IsNullOrWhiteSpace(row.Unit))
                        html.Append(" <span class=\"unit-inline\">").Append(Encode(row.Unit)).Append("</span>");
                }
                html.Append("</td>");
                if (hasUnit) html.Append("<td class=\"unit value\">").Append(Encode(row.Unit)).Append("</td>");
                if (referenceColumn)
                    html.Append("<td class=\"reference\"><span class=\"reference-text\">")
                        .Append(ReferenceRangeHtml(row.ReferenceRange)).Append("</span></td>");
                if (hasFlag) AppendFlag(html, context, row, flag);
                foreach (var definition in customColumns)
                {
                    html.Append("<td class=\"custom-cell\">");
                    AppendCustomValue(html, context, definition, context.RowIndex(row));
                    html.Append("</td>");
                }
                html.Append("</tr>");
                AppendDetail(html, context, row, span, context.UnitAttrs(unit));
            }
        }
        html.Append("</tbody></table>");
    }

    private static void AppendWidths(StringBuilder html, bool hasUnit, bool hasReference, bool hasFlag, bool inlineReference,
        int customColumns)
    {
        var weights = new List<(string Name, double Weight)>
        {
            ("test", inlineReference ? 55 : hasReference || hasUnit ? 32 : 46),
            ("finding", inlineReference ? 45 : 16)
        };
        if (hasUnit) weights.Add(("unit", 9));
        if (hasReference) weights.Add(("reference", 24));
        if (hasFlag) weights.Add(("flag", 8));
        for (var index = 0; index < customColumns; index++) weights.Add(("custom", 14));
        var total = weights.Sum(weight => weight.Weight);
        foreach (var (name, weight) in weights)
            html.Append("<col class=\"col-").Append(name).Append("\" style=\"width:")
                .Append((100 * weight / total).ToString("0.######", CultureInfo.InvariantCulture)).Append("%\">");
    }

    private static void AppendFlag(StringBuilder html, RenderContext context, ReportTableRow row, string flag)
    {
        if (flag.Length == 0)
        {
            html.Append("<td class=\"flag\"></td>");
            return;
        }
        var low = flag.Equals("L", StringComparison.OrdinalIgnoreCase);
        var high = flag.Equals("H", StringComparison.OrdinalIgnoreCase);
        html.Append("<td class=\"flag");
        if (low) html.Append(" flag-low");
        else if (high) html.Append(" flag-high");
        html.Append("\" aria-label=\"")
            .Append(low ? "Below reference range" : high ? "Above reference range" : "Manual flag").Append("\">");
        AppendEditable(html, context, RowField(context, row, "flag"), flag);
        html.Append("</td>");
    }

    /// <summary>The flag that prints: a hand-set one wins, otherwise the automatic flag from the saved limits.</summary>
    private static string EffectiveFlag(RenderContext context, ReportTableRow row)
    {
        if (!string.IsNullOrWhiteSpace(row.Flag)) return row.Flag.Trim();
        if (!context.Document.AutoFlagging) return string.Empty;
        return row.ComputedRangePosition() switch { < 0 => "L", > 0 => "H", _ => string.Empty };
    }

    private static void AppendDetail(StringBuilder html, RenderContext context, ReportTableRow row, int span, string unit)
    {
        if (string.IsNullOrEmpty(row.Description) && string.IsNullOrEmpty(row.AfbField)) return;
        html.Append("<tr class=\"detail\"").Append(unit).Append("><td colspan=\"").Append(span).Append("\">");
        var first = true;
        foreach (var (label, value) in new[] { ("Description", row.Description), ("AFB Field", row.AfbField) })
        {
            if (value.Length == 0) continue;
            if (!first) html.Append(" &nbsp;&middot;&nbsp; ");
            first = false;
            html.Append("<span class=\"detail-label\"").Append(context.StyleAttr(ReportLabelStyles.Detail(label)))
                .Append('>').Append(Encode(context.Caption(ReportLabelStyles.Detail(label)))).Append("</span>")
                .Append("<span class=\"value\">").Append(Encode(value)).Append("</span>");
        }
        html.Append("</td></tr>");
    }

    private static void AppendNotes(StringBuilder html, RenderContext context, IReadOnlyList<ReportTableRow> notes,
        string laboratoryCode, bool legend)
    {
        var customRemarks = context.CustomFields(CustomFieldSections.Remarks);
        if (notes.Count == 0 && customRemarks.Count == 0)
        {
            AppendLegend(html, context, legend);
            return;
        }
        html.Append("<section class=\"notes\" aria-label=\"Saved laboratory notes\">");
        // The flag key rides inside the same bordered block so a dense composite panel does not spend a
        // separate line on it.
        if (legend) html.Append("<div class=\"note legend\"").Append(context.UnitAttrs("legend")).Append(">")
            .Append(LegendHtml(context)).Append("</div>");
        foreach (var row in notes)
        {
            var pregnancy = Is(row.Test, "PREGNANCY TEST");
            var remarks = LaboratoryCategory.IsRemarks(row.Test);
            var value = remarks && context.Document.HasOverride(ReportFieldCatalog.RemarksKey)
                ? context.Value(ReportFieldCatalog.RemarksKey)
                : row.Result;
            html.Append("<div class=\"note\"").Append(context.UnitAttrs("note"))
                .Append("><span class=\"note-label\"").Append(context.StyleAttr(ReportLabelStyles.Note(row.Test)))
                .Append('>')
                .Append(Encode(context.Caption(ReportLabelStyles.Note(row.Test), row.Test))).Append("</span>")
                .Append("<span class=\"value");
            if (BoldRemarksValue(laboratoryCode, row.Test)) html.Append(" remarks-value");
            html.Append('"');
            if (pregnancy) html.Append(" data-pregnancy=\"true\"><strong>");
            else html.Append('>');
            if (remarks) AppendEditable(html, context, ReportFieldCatalog.RemarksKey, value);
            else html.Append(Encode(value));
            if (pregnancy) html.Append("</strong>");
            html.Append("</span></div>");
        }
        foreach (var definition in customRemarks)
        {
            html.Append("<div class=\"note\"").Append(context.UnitAttrs("note"))
                .Append("><span class=\"note-label\"")
                .Append(context.StyleAttr(ReportLabelStyles.Custom(definition.Key))).Append('>')
                .Append(Encode(context.Caption(ReportLabelStyles.Custom(definition.Key), definition.Label))).Append("</span>")
                .Append("<span class=\"value\">");
            AppendCustomValue(html, context, definition);
            html.Append("</span></div>");
        }
        html.Append("</section>");
    }

    private static string LegendHtml(RenderContext context)
    {
        var low = context.Editable
            ? EditableSpan(context, ReportFieldCatalog.LegendLowKey, context.Value(ReportFieldCatalog.LegendLowKey),
                context.StyleAttr(ReportFieldCatalog.LegendLowKey))
            : PrintedValue(context, ReportFieldCatalog.LegendLowKey, context.Value(ReportFieldCatalog.LegendLowKey));
        var high = context.Editable
            ? EditableSpan(context, ReportFieldCatalog.LegendHighKey, context.Value(ReportFieldCatalog.LegendHighKey),
                context.StyleAttr(ReportFieldCatalog.LegendHighKey))
            : PrintedValue(context, ReportFieldCatalog.LegendHighKey, context.Value(ReportFieldCatalog.LegendHighKey));
        return "<span class=\"flag-low\">" + low + "</span> below reference range &nbsp; " +
            "<span class=\"flag-high\">" + high + "</span> above reference range";
    }

    private static void AppendLegend(StringBuilder html, RenderContext context, bool legend)
    {
        if (legend) html.Append("<p class=\"legend\"").Append(context.UnitAttrs("legend")).Append(">")
            .Append(LegendHtml(context)).Append("</p>");
    }

    private static bool Is(string test, string name) => test.Trim().Equals(name, StringComparison.OrdinalIgnoreCase);

    // Clinical chemistry and gram stain print the remarks box like the paper form: the label is bold, the typed finding is not.
    private static bool BoldRemarksValue(string laboratoryCode, string test) =>
        LaboratoryCategory.HasBoldRemarks(laboratoryCode, test) && laboratoryCode is not ("LABGRAM" or "LABCLCH");

    private static string[] ReferenceParts(string value) =>
        System.Text.RegularExpressions.Regex.Split(value, @"\r\n|\r|\n|[ \t]{2,}(?=[A-Za-z][A-Za-z -]*:)")
            .Select(part => part.Trim()).Where(part => part.Length > 0).ToArray();

    private static string ReferenceRangeHtml(string value) => Encode(string.Join(" | ", ReferenceParts(value)));

    // A composite slip has no room for the whole printed pair, so it shows the range that applies to this
    // patient; a saved line with no sex prefix is kept in full.
    private static string ReferenceFor(ReportTableRow row, string sex)
    {
        var parts = ReferenceParts(row.ReferenceRange);
        return sex.Trim().Length > 0
            ? parts.FirstOrDefault(part => part.StartsWith(sex.Trim(), StringComparison.OrdinalIgnoreCase)) ?? string.Join(" | ", parts)
            : string.Join(" | ", parts);
    }

    private static void AppendPatientTable(StringBuilder html, RenderContext context)
    {
        html.Append("<table class=\"patient\" aria-label=\"Saved patient details\"><tbody>");
        AppendFieldRow(html, context, ("patient.id", 6, false), ("patient.ageSex", 6, false));
        AppendFieldRow(html, context, ("patient.name", 6, false), ("patient.civilStatus", 6, false));
        AppendFieldRow(html, context, ("patient.birthdate", 6, false), ("patient.collected", 6, false));
        AppendFieldRow(html, context, ("patient.address", 6, false), ("patient.released", 6, false));
        AppendFieldRow(html, context, ("patient.physician", 6, false), ("patient.specimen", 6, true));
        AppendCustomPatientFields(html, context);
        html.Append("</tbody></table>");
    }

    private static void AppendFieldRow(StringBuilder html, RenderContext context,
        params (string Key, int Span, bool Bold)[] fields)
    {
        // Twelve logical columns allow single, two-, three- and four-field rows without uneven table columns.
        html.Append("<tr").Append(context.UnitAttrs("patient.row")).Append(">");
        foreach (var (key, span, bold) in fields)
        {
            html.Append("<td colspan=\"").Append(span).Append("\"><span class=\"label\"")
                .Append(context.StyleAttr(ReportLabelStyles.Of(key))).Append('>')
                .Append(Encode(context.Caption(ReportLabelStyles.Of(key)))).Append("</span><span class=\"value\">");
            if (bold) html.Append("<strong>");
            AppendEditable(html, context, key, context.Value(key));
            if (bold) html.Append("</strong>");
            html.Append("</span></td>");
        }
        html.Append("</tr>");
    }

    /// <summary>
    /// Places the custom fields of the patient grid by their placement: a left column field waits for its
    /// partner on the right, a full width field takes a row of its own.
    /// </summary>
    private static void AppendCustomPatientFields(StringBuilder html, RenderContext context)
    {
        var definitions = context.CustomFields(CustomFieldSections.PatientMeta);
        if (definitions.Count == 0) return;
        CustomFieldDef? pending = null;
        foreach (var definition in definitions)
        {
            if (definition.Placement == CustomFieldPlacements.FullWidth)
            {
                if (pending is not null) { AppendCustomRow(html, context, pending, null); pending = null; }
                html.Append("<tr").Append(context.UnitAttrs("patient.row"))
                    .Append("><td colspan=\"12\"><span class=\"label\"")
                    .Append(context.StyleAttr(ReportLabelStyles.Custom(definition.Key))).Append('>')
                    .Append(Encode(context.Caption(ReportLabelStyles.Custom(definition.Key), definition.Label))).Append("</span><span class=\"value\">");
                AppendCustomValue(html, context, definition);
                html.Append("</span></td></tr>");
                continue;
            }
            if (definition.Placement == CustomFieldPlacements.RightColumn)
            {
                if (pending is not null) { AppendCustomRow(html, context, pending, definition); pending = null; }
                else AppendCustomRow(html, context, null, definition);
                continue;
            }
            if (pending is not null) AppendCustomRow(html, context, pending, null);
            pending = definition;
        }
        if (pending is not null) AppendCustomRow(html, context, pending, null);
    }

    private static void AppendCustomRow(StringBuilder html, RenderContext context, CustomFieldDef? left, CustomFieldDef? right)
    {
        html.Append("<tr").Append(context.UnitAttrs("patient.row")).Append(">");
        AppendCustomCell(html, context, left);
        AppendCustomCell(html, context, right);
        html.Append("</tr>");
    }

    private static void AppendCustomCell(StringBuilder html, RenderContext context, CustomFieldDef? definition)
    {
        html.Append("<td colspan=\"6\">");
        if (definition is not null)
        {
            html.Append("<span class=\"label\"").Append(context.StyleAttr(ReportLabelStyles.Custom(definition.Key)))
                .Append('>').Append(Encode(context.Caption(ReportLabelStyles.Custom(definition.Key), definition.Label))).Append("</span><span class=\"value\">");
            AppendCustomValue(html, context, definition);
            html.Append("</span>");
        }
        html.Append("</td>");
    }

    /// <summary>Prints the custom fields of one section that have no column of their own.</summary>
    private static void AppendCustomBlock(StringBuilder html, RenderContext context, string section)
    {
        var definitions = context.CustomFields(section)
            .Where(definition => definition.Placement != CustomFieldPlacements.RowAppend)
            .ToList();
        if (definitions.Count == 0) return;
        html.Append("<div class=\"custom-block\"").Append(context.UnitAttrs(section + ".custom"))
            .Append("><table class=\"custom-fields\"><tbody>");
        CustomFieldDef? pending = null;
        foreach (var definition in definitions)
        {
            if (definition.Placement == CustomFieldPlacements.FullWidth)
            {
                if (pending is not null) { AppendCustomBlockRow(html, context, pending, null); pending = null; }
                html.Append("<tr><td colspan=\"2\"><span class=\"label\"")
                    .Append(context.StyleAttr(ReportLabelStyles.Custom(definition.Key))).Append('>')
                    .Append(Encode(context.Caption(ReportLabelStyles.Custom(definition.Key), definition.Label))).Append("</span><span class=\"value\">");
                AppendCustomValue(html, context, definition);
                html.Append("</span></td></tr>");
                continue;
            }
            if (definition.Placement == CustomFieldPlacements.RightColumn)
            {
                if (pending is not null) { AppendCustomBlockRow(html, context, pending, definition); pending = null; }
                else AppendCustomBlockRow(html, context, null, definition);
                continue;
            }
            if (pending is not null) AppendCustomBlockRow(html, context, pending, null);
            pending = definition;
        }
        if (pending is not null) AppendCustomBlockRow(html, context, pending, null);
        html.Append("</tbody></table></div>");
    }

    private static void AppendCustomBlockRow(StringBuilder html, RenderContext context, CustomFieldDef? left, CustomFieldDef? right)
    {
        html.Append("<tr>");
        AppendCustomBlockCell(html, context, left);
        AppendCustomBlockCell(html, context, right);
        html.Append("</tr>");
    }

    private static void AppendCustomBlockCell(StringBuilder html, RenderContext context, CustomFieldDef? definition)
    {
        html.Append("<td>");
        if (definition is not null)
        {
            html.Append("<span class=\"label\"").Append(context.StyleAttr(ReportLabelStyles.Custom(definition.Key)))
                .Append('>').Append(Encode(context.Caption(ReportLabelStyles.Custom(definition.Key), definition.Label))).Append("</span><span class=\"value\">");
            AppendCustomValue(html, context, definition);
            html.Append("</span>");
        }
        html.Append("</td>");
    }

    /// <summary>The value of a custom field, with its unit beside it and its own editable field key.</summary>
    private static void AppendCustomValue(StringBuilder html, RenderContext context, CustomFieldDef definition,
        int? rowIndex = null)
    {
        var value = rowIndex is not null
            ? RowCustomValue(context, definition, rowIndex.Value)
            : context.Document.CustomValue(definition);
        // A custom field holds nothing but text an operator typed, so it carries no saved value to print verbatim.
        AppendEditable(html, context, CustomFieldKey(definition, rowIndex), CompressBlankLines(value));
        if (definition.Unit.Length > 0)
            html.Append(" <span class=\"unit-inline\">").Append(Encode(definition.Unit)).Append("</span>");
    }

    private static string RowCustomValue(RenderContext context, CustomFieldDef definition, int rowIndex)
    {
        var row = context.Document.TableRows[rowIndex];
        return row.CustomValues.TryGetValue(definition.Key, out var value) ? value : definition.DefaultValue;
    }

    private static string CustomFieldKey(CustomFieldDef definition, int? rowIndex) =>
        rowIndex is null ? "custom." + definition.Key : $"row.{rowIndex.Value}.custom.{definition.Key}";

    private static void AppendSignatories(StringBuilder html, RenderContext context)
    {
        // Every shown role keeps a blank line so an unassigned report can still be signed by hand.
        html.Append("<section class=\"signatures\"").Append(context.UnitAttrs("signatures"))
            .Append(" aria-label=\"Signatories\">");
        foreach (var role in LabSignatory.Roles.Where(role => context.IncludeVerifier || role != LabSignatory.Verifier))
        {
            var signatory = context.Entry.Signatories?.FirstOrDefault(item => item.Role == role);
            var isPathologist = role == LabSignatory.Pathologist;
            if (isPathologist && signatory?.Name != LabSignatory.PathologistName) signatory = null;
            var displayRole = LabSignatory.DisplayRoleName(role);
            var nameKey = ReportFieldCatalog.SignatoryKey(role, "name");
            var credentialsKey = ReportFieldCatalog.SignatoryKey(role, "credentials");
            var licenseKey = ReportFieldCatalog.SignatoryKey(role, "license");
            var name = context.Value(nameKey);
            var credentials = context.Value(credentialsKey);
            html.Append("<div class=\"signatory\" aria-label=\"").Append(Encode(displayRole)).Append("\"><div class=\"signature\">");
            if (LabSignatory.ImageType(signatory?.Signature) is { } type)
                html.Append("<img alt=\"").Append(Encode($"{displayRole} signature")).Append("\" src=\"data:").Append(type)
                    .Append(";base64,").Append(Convert.ToBase64String(signatory!.Signature!)).Append("\">");
            html.Append("</div><div class=\"name\">");
            AppendEditable(html, context, nameKey, name);
            if (credentials.Length > 0)
            {
                html.Append(", ");
                AppendEditable(html, context, credentialsKey, credentials);
            }
            html.Append("</div><div class=\"license\"").Append(context.StyleAttr(ReportLabelStyles.LicenseCaption))
                .Append('>').Append(Encode(context.Caption(ReportLabelStyles.LicenseCaption))).Append(' ');
            AppendEditable(html, context, licenseKey, context.Value(licenseKey));
            html.Append("</div><div class=\"role\"").Append(context.StyleAttr(ReportLabelStyles.Signatory(role)))
                .Append('>').Append(Encode(context.Caption(ReportLabelStyles.Signatory(role), displayRole))).Append("</div>");
            html.Append("</div>");
        }
        html.Append("</section>");
        AppendCustomBlock(html, context, CustomFieldSections.Footer);
    }

    private static void AppendText(StringBuilder html, RenderContext context, string key, string tag, string? className = null)
    {
        html.Append('<').Append(tag);
        if (className is not null) html.Append(" class=\"").Append(className).Append('"');
        html.Append('>');
        AppendEditable(html, context, key, context.Value(key));
        html.Append("</").Append(tag).Append('>');
    }

    /// <summary>The key of one cell of one table row, so an inline edit knows which row and column it changes.</summary>
    private static string RowField(RenderContext context, ReportTableRow row, string property) =>
        $"row.{context.RowIndex(row)}.{property}";

    /// <summary>Writes a value, wrapped in an editable field when the preview is in edit mode.</summary>
    private static void AppendEditable(StringBuilder html, RenderContext context, string key, string value)
    {
        // Text an operator typed into the preview owns its own line breaks, so the returns left around it are dropped
        // before they buy sheet depth. A value nobody edited prints exactly as the laboratory stored it.
        if (context.Document.HasOverride(key)) value = CompressBlankLines(value);
        var style = context.StyleAttr(key);
        if (!context.Editable)
        {
            // A restyled value needs an element of its own to carry its typeface, which the plain export otherwise skips.
            if (style.Length == 0) html.Append(Encode(value));
            else html.Append("<span").Append(style).Append(">").Append(Encode(value)).Append("</span>");
            return;
        }
        context.RenderedValues[key] = value;
        html.Append(EditableSpan(context, key, value, style));
    }

    /// <summary>A value printed outside the editable wrapper, kept in its chosen typeface for the export.</summary>
    private static string PrintedValue(RenderContext context, string key, string value)
    {
        var style = context.StyleAttr(key);
        return style.Length == 0 ? Encode(value) : "<span" + style + ">" + Encode(value) + "</span>";
    }

    private static string EditableSpan(RenderContext context, string key, string value, string style)
    {
        var edited = context.Document.HasOverride(key) ? " edited" : string.Empty;
        return "<span class=\"editable" + edited + "\" data-field=\"" + Encode(key) + "\"" + style +
            " contenteditable=\"true\" spellcheck=\"false\">" + Encode(value) + "</span>";
    }

    private static string Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    /// <summary>
    /// The text of an edited value is printed as it was typed, blank lines included, and a blank line is a whole line of
    /// the sheet, so a value an operator left a return after, or a document stored by an older build that kept one, grows
    /// the report without growing its content. Blank lines at either end go, and a run of them inside the value falls back
    /// to the single blank line the operator meant as a paragraph break.
    /// </summary>
    private static string CompressBlankLines(string? value)
    {
        if (string.IsNullOrEmpty(value) || value!.IndexOf('\n') < 0) return value ?? string.Empty;
        var lines = value.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var first = 0;
        var last = lines.Length - 1;
        while (first <= last && lines[first].Trim().Length == 0) first++;
        while (last >= first && lines[last].Trim().Length == 0) last--;
        var kept = new List<string>(last + 1);
        for (var i = first; i <= last; i++)
        {
            var blank = lines[i].Trim().Length == 0;
            if (blank && kept.Count > 0 && kept[^1].Trim().Length == 0) continue;
            kept.Add(lines[i]);
        }
        return string.Join('\n', kept);
    }

    private static void AppendLogo(StringBuilder html, string slot, string alt) =>
        html.Append(LogoTags.GetOrAdd(slot + "|" + ReportLetterhead.Stamp(slot), _ => LogoImage(slot, alt)));

    /// <summary>
    /// A report is rebuilt on every signatory change, print and save, so each letterhead image is read and encoded
    /// once per change instead of once per report. The key carries what the slot prints, so a logo the clinic
    /// replaced shows up on the next render without restarting the application.
    /// </summary>
    private static string LogoImage(string slot, string alt)
    {
        var asset = ReportLetterhead.Load(slot);
        if (asset is null) return string.Empty;
        return "<img class=\"logo\"" + LogoRoom() + " alt=\"" + Encode(alt) + "\" src=\"data:"
            + asset.MimeType + ";base64," + Convert.ToBase64String(asset.Bytes) + "\">";
    }

    /// <summary>
    /// The room either letterhead seal may take: as wide as the sheet's own style draws the seals and no taller than the
    /// laboratory mark, which is the height the header band already holds. Both seals are drawn in that one box so they
    /// read as the same size, and a picture of another shape is fitted inside it instead of growing the header over the
    /// version line or spending room the sheet needs for its results. A laboratory mark that cannot be measured leaves
    /// the style the sheet carries on its own.
    /// </summary>
    private static string LogoRoom()
    {
        var aspect = ReportLetterhead.ShippedAspect(ReportLetterhead.OfficeSlot);
        if (aspect is not > 0) return string.Empty;
        return " style=\"max-height:" + (LogoBoxMm / aspect.Value).ToString("0.##", CultureInfo.InvariantCulture) + "mm\"";
    }
}
