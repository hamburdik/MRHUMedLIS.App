using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

public static class PdfExportTests
{
    public static void FileNames()
    {
        var cases = new (string Last, string First, string Middle, string Code, string Expected)[]
        {
            ("Ehidio", "Edwin", "Perez", "LABASSS", "Ehidio,Edwin,P._ACID-FAST STAINING FOR SKIN SLIT SMEAR"),
            ("Ehidio", "Edwin", "", "LABASSS", "Ehidio,Edwin_ACID-FAST STAINING FOR SKIN SLIT SMEAR"),
            (" de la Cruz ", " Ana ", " beatriz ", "LABURIA", "de la Cruz,Ana,B._URINALYSIS"),
            ("Dela/Cruz:", "Ana*?", " ", "LABHEMA", "DelaCruz,Ana_HEMATOLOGY"),
            ("Ehidio", "Edwin", "P.", "LABIMSER", "Ehidio,Edwin,P._IMMUNOSEROLOGY"),
            ("", "Edwin", "Perez", "LABCLCH", "Edwin,P._CLINICAL CHEMISTRY"),
            ("Ehidio", "", "", "LABSTOE", "Ehidio_FECALYSIS"),
            ("", "", "", "UNKNOWN", "Saved full name_Legacy Laboratory Request")
        };
        foreach (var item in cases)
        {
            var entry = new LabEntryRecord
            {
                LastName = item.Last, FirstName = item.First, MiddleName = item.Middle,
                LaboratoryCode = item.Code, PatientName = "Saved full name"
            };
            Equal(item.Expected, LabReportFiles.PdfBaseName(entry), $"Filename for {item.Code}, middle '{item.Middle}'");
        }
    }

    public static void Layout()
    {
        var html = LabReportHtml.Build(new LabEntryRecord
        {
            PatientName = "Synthetic PDF margin patient", LaboratoryCode = "LABASSS",
            DateOfBirth = new DateTime(1990, 1, 1), DateTimeReceived = new DateTime(2026, 10, 28)
        });
        Check(html.Contains("@page { size: 8.5in 13in; margin: 0.3mm 8mm 6mm; }", StringComparison.Ordinal),
            "Printed page must use the requested 0.03 cm top margin and retain 8 mm sides and a 6 mm bottom margin.");
        Check(html.Contains("padding: 0.3mm 8mm 6mm;", StringComparison.Ordinal),
            "On-screen preview must use the same top/left/right spacing as the printed page.");
        Check(html.Contains(".letterhead { align-self: flex-start; }", StringComparison.Ordinal),
            "The municipality line must stay at the top margin instead of being centered vertically beside the logos.");
    }

    public static void UniformPage()
    {
        foreach (var code in new[] { "LABURIA", "LABCLCH" })
        {
            var html = LabReportHtml.Build(new LabEntryRecord
            {
                PatientName = "Synthetic uniform page patient", LaboratoryCode = code,
                DateOfBirth = new DateTime(1990, 1, 1), DateTimeReceived = new DateTime(2026, 11, 3)
            });
            Check(html.Contains("@page { size: 8.5in 13in; margin: 0.3mm 8mm 6mm; }", StringComparison.Ordinal),
                $"{code} must print on the same long bond page with the same margins as every other laboratory.");
            Check(!html.Contains("size: 8.5in 6.5in", StringComparison.Ordinal) && !html.Contains("zoom:", StringComparison.Ordinal),
                $"{code} must not shrink its page box; a centered half-sheet box changes the top margin on long bond paper.");
            if (code != "LABURIA") continue;
            Check(html.Contains(".findings td, .findings th { font-size: 9pt; padding: 0.05mm 0.7mm; line-height: 1.08; }", StringComparison.Ordinal)
                && html.Contains(".band td { font-size: 9pt; padding: 0.2mm 0.7mm; letter-spacing: 0.3pt; }", StringComparison.Ordinal),
                "The findings area and the patient block shrink their spacing, and only in print, so each slip fits the top 6.5 in half of the sheet.");
            Check(html.Contains(".signatory .license { font-size: 8pt; margin-top: 0.3mm; }", StringComparison.Ordinal)
                && html.Contains(".letterhead p { margin: 0; font-size: 8pt; line-height: 1.15; }", StringComparison.Ordinal),
                "Signatory names/licenses/roles and the letterhead must keep their usual font sizes.");
        }
        foreach (var code in new[] { "LABHEMA", "LABHGB" })
            Check(LabReportHtml.Build(new LabEntryRecord
            {
                PatientName = "Synthetic half sheet patient", LaboratoryCode = code,
                DateOfBirth = new DateTime(1990, 1, 1), DateTimeReceived = new DateTime(2026, 11, 3)
            }).Contains(".findings td, .findings th { font-size: 9pt;", StringComparison.Ordinal),
                $"{code} must compact its findings table so the slip still starts inside the top half of the sheet.");
    }

    /// <summary>
    /// Half of the long bond sheet is the depth the workstation designs around, so the rules that hold a report
    /// inside it are checked as a set: the compact spacing has to be in print, the preview's measuring pass has to
    /// agree with it, and a hand edit must not pay sheet depth for the blank lines around its text.
    /// </summary>
    public static void HalfSheetSpacing()
    {
        var entry = new LabEntryRecord
        {
            PatientName = "Synthetic half sheet spacing patient", LaboratoryCode = "LABASSS",
            DateOfBirth = new DateTime(1990, 1, 1), DateTimeReceived = new DateTime(2026, 12, 3)
        };
        var html = LabReportHtml.Build(entry);
        foreach (var rule in new[]
        {
            ".patient { line-height: 1.06; }",
            ".patient td { padding: 0.15mm 1.2mm; }",
            ".custom-block { margin: 0.3mm 4mm 0; }",
            ".custom-fields { line-height: 1.06; }",
            ".custom-fields td { padding: 0.1mm 1.2mm; }"
        })
        {
            Check(html.Contains(rule, StringComparison.Ordinal), $"Print must keep the patient block compact: {rule}");
            // The preview finds the cut line by laying the sheet out exactly as it prints, so a rule that lands in
            // one block only makes the millimetres on screen disagree with the millimetres on the paper.
            Check(html.Contains("body.measure " + rule, StringComparison.Ordinal),
                $"The measuring pass must mirror the printed spacing: {rule}");
        }
        // The measuring pass once carried no size for the findings cells, so it laid the rows out at the enlarged
        // preview body size and the drawer's millimetres overstated the printed depth by around 5 mm on urinalysis.
        Check(html.Contains("body.measure .findings td, body.measure .findings th { font-size: 9pt; padding: 0.05mm 0.7mm; line-height: 1.08; }", StringComparison.Ordinal),
            "The measuring pass must state the printed findings size instead of inheriting the preview body size.");
        Check(html.Contains("body.measure .reference-text, body.measure .test .reference-text, body.measure .unit-inline { font-size: 8.5pt; }", StringComparison.Ordinal),
            "The measuring pass must carry the smallest printed text at its printed size too.");
        var document = new ReportDocument();
        document.SetOverride("patient.name", "FIRST EDITED LINE\n\n\nSECOND EDITED LINE\n");
        var edited = LabReportHtml.Build(document, entry, editable: false);
        Check(edited.Contains("FIRST EDITED LINE\n\nSECOND EDITED LINE<", StringComparison.Ordinal),
            "A hand edit keeps the paragraph break the operator typed, with a run of returns falling back to one blank line.");
        Check(!edited.Contains("SECOND EDITED LINE\n", StringComparison.Ordinal),
            "A return left after a hand edit must not print as a blank line of the sheet.");
    }

    public static void DuplicatePaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "MRHUPdfNames_" + Guid.NewGuid().ToString("N"));
        try
        {
            var entry = new LabEntryRecord { LastName = "Ehidio", FirstName = "Edwin", MiddleName = "Perez", LaboratoryCode = "LABASSS" };
            var first = LabReportFiles.SuggestPdfPath(root, new DateTime(2026, 10, 28), LabReportFiles.PdfBaseName(entry));
            Equal(Path.Combine(root, "October 2026", "10282026", "Ehidio,Edwin,P._ACID-FAST STAINING FOR SKIN SLIT SMEAR.pdf"), first, "Dated PDF path");
            File.WriteAllText(first, "Synthetic existing PDF sentinel");
            var second = LabReportFiles.SuggestPdfPath(root, new DateTime(2026, 10, 28), LabReportFiles.PdfBaseName(entry));
            Equal(Path.Combine(root, "October 2026", "10282026", "Ehidio,Edwin,P._ACID-FAST STAINING FOR SKIN SLIT SMEAR (2).pdf"), second, "Duplicate PDF name");
            Equal("Synthetic existing PDF sentinel", File.ReadAllText(first), "Existing PDF remains untouched");
            Check(!File.Exists(second), "Suggesting a filename must not create an empty PDF.");
            Directory.CreateDirectory(second);
            var third = LabReportFiles.SuggestPdfPath(root, new DateTime(2026, 10, 28), LabReportFiles.PdfBaseName(entry));
            Equal(Path.Combine(root, "October 2026", "10282026", "Ehidio,Edwin,P._ACID-FAST STAINING FOR SKIN SLIT SMEAR (3).pdf"), third,
                "A directory with a PDF name must also be skipped instead of retrying forever");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    public static void ExistingPdfDetection()
    {
        var root = Path.Combine(Path.GetTempPath(), "MRHUPdfExists_" + Guid.NewGuid().ToString("N"));
        var baseName = "Ehidio,Edwin,P._ACID-FAST STAINING FOR SKIN SLIT SMEAR";
        try
        {
            Check(!LabReportFiles.HasPdfFor(root, baseName), "A missing PDF folder must not claim a report was already saved.");

            var earlier = Path.Combine(root, "September 2026", "09152026");
            Directory.CreateDirectory(earlier);
            Check(!LabReportFiles.HasPdfFor(root, baseName), "An empty folder tree must not count as an existing PDF.");

            File.WriteAllText(Path.Combine(earlier, baseName + ".pdf"), "Synthetic existing PDF sentinel");
            Check(LabReportFiles.HasPdfFor(root, baseName), "A PDF saved on an earlier date must count as already existing.");

            File.WriteAllText(Path.Combine(earlier, baseName + " (12).pdf"), "Synthetic duplicate");
            Check(LabReportFiles.HasPdfFor(root, baseName), "A numbered duplicate must count as the same report.");

            File.WriteAllText(Path.Combine(earlier, "Ehidio,Edwin,P._ACID-FAST STAINING FOR SKIN SLIT SMEAR (copy).pdf"), "Synthetic manual copy");
            Check(!LabReportFiles.HasPdfFor(root, "Ehidio,Edwin,P._ACID-FAST STAINING FOR SKIN SLIT"),
                "A shorter base name must not match a longer patient name by prefix.");

            Check(!LabReportFiles.HasPdfFor(root, "Ehidio,Edwin,P._URINALYSIS"), "A different laboratory for the same patient must not match.");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    public static async Task CloseSaveWaitsForSuccessAsync()
    {
        var coordinator = new PdfPreviewCloseCoordinator();
        var decision = new TaskCompletionSource<PdfPreviewCloseChoice>();
        var audited = new TaskCompletionSource<bool>();
        var calls = new List<string>();
        Task<bool> CloseAsync() => coordinator.RequestCloseAsync(() => false,
            () => { calls.Add("prompt"); return decision.Task; },
            () => { calls.Add("signatories"); return Task.CompletedTask; },
            () => { calls.Add("export/audit"); return audited.Task; },
            () => throw new InvalidOperationException("Save must not warn about skipping export."),
            message => throw new InvalidOperationException(message));

        var closing = CloseAsync();
        Check(!closing.IsCompleted, "Close must wait for the user's decision.");
        Check(!await CloseAsync(), "A second close while prompting must be ignored.");
        decision.SetResult(PdfPreviewCloseChoice.Save);
        Check(!closing.IsCompleted, "Close must wait until export AND audit succeed.");
        Check(!await CloseAsync(), "A second close while saving must not start another export.");
        Check(calls.SequenceEqual(new[] { "prompt", "signatories", "export/audit" }),
            "Validate/save signatories before exporting, with exactly one prompt and export.");
        audited.SetResult(true);
        Check(await closing, "Successful export/audit must allow close.");
    }

    public static async Task CloseNoWaitsForAcknowledgementAsync()
    {
        var acknowledgement = new TaskCompletionSource();
        var warnings = 0;
        var coordinator = new PdfPreviewCloseCoordinator();
        var closing = coordinator.RequestCloseAsync(() => false,
            () => Task.FromResult(PdfPreviewCloseChoice.Discard),
            () => throw new InvalidOperationException("No must not save signatories."),
            () => throw new InvalidOperationException("No must not export or audit."),
            () => { warnings++; return acknowledgement.Task; },
            message => throw new InvalidOperationException(message));
        Check(warnings == 1 && !closing.IsCompleted, "No must wait for the informational warning acknowledgement.");
        acknowledgement.SetResult();
        Check(await closing, "Acknowledging No must allow close without exporting.");
    }

    public static async Task CloseCancelAndUnsuccessfulSaveStayOpenAsync()
    {
        var coordinator = new PdfPreviewCloseCoordinator();
        var prompts = 0;
        var saves = 0;
        var choice = PdfPreviewCloseChoice.Cancel;
        var saved = false;
        Task<bool> CloseAsync() => coordinator.RequestCloseAsync(() => false,
            () => { prompts++; return Task.FromResult(choice); }, () => Task.CompletedTask,
            () => { saves++; return Task.FromResult(saved); },
            () => throw new InvalidOperationException("Cancel must not show the No warning."),
            message => throw new InvalidOperationException(message));
        Check(!await CloseAsync() && saves == 0, "Cancel must leave the preview open without saving.");
        Check(!await CloseAsync() && prompts == 2, "Every new close after Cancel must ask again.");
        choice = PdfPreviewCloseChoice.Save;
        Check(!await CloseAsync() && saves == 1, "An unsuccessful/cancelled save must never be mistaken for success.");
        saved = true;
        Check(await CloseAsync() && prompts == 4 && saves == 2, "A failed save can be retried from a fresh close prompt.");
    }

    public static async Task CloseErrorsStayVisibleAndCanRetryAsync()
    {
        foreach (var failure in new[] { "prompt", "signatories", "export/audit", "warning" })
        {
            var coordinator = new PdfPreviewCloseCoordinator();
            var failed = true;
            var errors = new List<string>();
            var saves = 0;
            void Step(string step)
            {
                if (failed && step == failure) throw new IOException("Failure at " + step);
            }
            Task<bool> CloseAsync() => coordinator.RequestCloseAsync(() => false,
                () => { Step("prompt"); return Task.FromResult(failure == "warning" ? PdfPreviewCloseChoice.Discard : PdfPreviewCloseChoice.Save); },
                () => { Step("signatories"); return Task.CompletedTask; },
                () => { saves++; Step("export/audit"); return Task.FromResult(true); },
                () => { Step("warning"); return Task.CompletedTask; }, errors.Add);
            Check(!await CloseAsync(), "An error at " + failure + " must leave the preview open.");
            Check(errors.SequenceEqual(new[] { "Failure at " + failure }), "The actual error must be visible.");
            if (failure == "signatories") Check(saves == 0, "Invalid signatories must prevent export.");
            failed = false;
            Check(await CloseAsync(), "The close guard must be released after " + failure + " fails.");
        }
    }

    public static async Task CloseExpiryStopsFurtherWorkAsync()
    {
        foreach (var expiryAt in new[] { "before", "prompt", "signatories", "export/audit", "warning" })
        {
            var expired = expiryAt == "before";
            var calls = new List<string>();
            void Step(string name)
            {
                Check(!expired, "No further operation may start after expiry at " + expiryAt);
                calls.Add(name);
                if (expiryAt == name) expired = true;
            }
            var coordinator = new PdfPreviewCloseCoordinator();
            var close = await coordinator.RequestCloseAsync(() => expired,
                () => { Step("prompt"); return Task.FromResult(expiryAt == "warning" ? PdfPreviewCloseChoice.Discard : PdfPreviewCloseChoice.Save); },
                () => { Step("signatories"); return Task.CompletedTask; },
                () => { Step("export/audit"); return Task.FromResult(false); },
                () => { Step("warning"); return Task.CompletedTask; },
                message => throw new InvalidOperationException(message));
            Check(close, "Expiry bypasses the user confirmation/save outcome at " + expiryAt);
            if (expiryAt == "before") Check(calls.Count == 0, "An expired preview must not prompt or export.");
        }
    }

    public static async Task AutomaticSaveNeverOverwritesAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "MRHUPdfAuto_" + Guid.NewGuid().ToString("N"));
        try
        {
            var date = new DateTime(2026, 10, 28);
            var first = LabReportFiles.SuggestPdfPath(root, date, "Patient_HEMATOLOGY");
            File.WriteAllText(first, "Existing PDF");
            var second = Path.Combine(Path.GetDirectoryName(first)!, "Patient_HEMATOLOGY (2).pdf");
            File.WriteAllText(second, "");
            var collision = Path.Combine(Path.GetDirectoryName(first)!, "Patient_HEMATOLOGY (3).pdf");
            var exporting = new TaskCompletionSource();
            var bothStarted = new TaskCompletionSource();
            var started = 0;
            async Task<string?> SaveAsync(string content) => await LabReportFiles.SaveNewPdfAsync(root, date, "Patient_HEMATOLOGY", async path =>
            {
                Check(path != first && path != second && path != collision, "Native export must only write to an owned temporary file.");
                await File.WriteAllTextAsync(path, content);
                if (Interlocked.Increment(ref started) == 2) bothStarted.SetResult();
                await exporting.Task;
                return true;
            }, () => false);
            var one = SaveAsync("New PDF one");
            var two = SaveAsync("New PDF two");
            Check(!one.IsCompleted && !two.IsCompleted, "Saving must await native export before returning a destination.");
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            File.WriteAllText(collision, "Racing writer PDF");
            exporting.SetResult();
            var paths = await Task.WhenAll(one, two);
            Check(paths.Distinct().Count() == 2, "Concurrent automatic exports must receive different paths.");
            Check(paths.ToHashSet().SetEquals(new[] {
                Path.Combine(Path.GetDirectoryName(first)!, "Patient_HEMATOLOGY (4).pdf"),
                Path.Combine(Path.GetDirectoryName(first)!, "Patient_HEMATOLOGY (5).pdf") }), "Automatic saves retain dated naming and duplicate suffixes.");
            Equal("New PDF one", File.ReadAllText(paths[0]!), "First export contents");
            Equal("New PDF two", File.ReadAllText(paths[1]!), "Second export contents");
            Equal("Existing PDF", File.ReadAllText(first), "Existing PDF is never overwritten");
            Check(File.Exists(second) && new FileInfo(second).Length == 0, "Even an existing empty PDF must be preserved.");
            Equal("Racing writer PDF", File.ReadAllText(collision), "A racing writer's PDF is preserved");
            Check(Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length == 5, "Successful exports leave no temporary files.");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    public static async Task AutomaticSaveFailuresAndExpiryLeaveNoNewPdfAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "MRHUPdfFailure_" + Guid.NewGuid().ToString("N"));
        try
        {
            var date = new DateTime(2026, 10, 28);
            var existing = LabReportFiles.SuggestPdfPath(root, date, "Patient_HEMATOLOGY");
            File.WriteAllText(existing, "Existing PDF");
            foreach (var failure in new[] { "false", "exception", "empty", "expired-before", "expired-during" })
            {
                var expired = failure == "expired-before";
                var exports = 0;
                Exception? error = null;
                string? saved = null;
                try
                {
                    saved = await LabReportFiles.SaveNewPdfAsync(root, date, "Patient_HEMATOLOGY", async path =>
                    {
                        exports++;
                        if (failure != "empty") await File.WriteAllTextAsync(path, "Partial export");
                        if (failure == "exception") throw new IOException("Native export failed");
                        if (failure == "expired-during") expired = true;
                        return failure != "false";
                    }, () => expired);
                }
                catch (IOException ex) { error = ex; }
                Check(saved is null, "Failure/expiry cannot return a saved path: " + failure);
                Check(expired || error is not null, "An export failure must surface an error: " + failure);
                Check(exports == (failure == "expired-before" ? 0 : 1), "Expiry must prevent starting export.");
                Check(Directory.GetFiles(root, "*", SearchOption.AllDirectories).SequenceEqual(new[] { existing }),
                    "Failed/expired export removes only its own temporary output: " + failure);
                Equal("Existing PDF", File.ReadAllText(existing), "Existing PDF survives " + failure);
            }
            var blocked = Path.Combine(root, "blocked");
            File.WriteAllText(blocked, "Unrelated file");
            Exception? folderError = null;
            try
            {
                await LabReportFiles.SaveNewPdfAsync(blocked, date, "Patient_HEMATOLOGY",
                    _ => throw new InvalidOperationException("An invalid folder must fail before native export."), () => false);
            }
            catch (IOException ex) { folderError = ex; }
            Check(folderError is not null, "A real filesystem destination failure must be reported.");
            Equal("Unrelated file", File.ReadAllText(blocked), "Destination failure does not delete unrelated files");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private static void Equal(string expected, string actual, string message) =>
        Check(expected == actual, $"{message}: expected '{expected}', actual '{actual}'.");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
