using System.Net;
using System.Text;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;

internal static class WorkbookPreviewSmoke
{
    public static async Task<int> RunAsync()
    {
        var reports = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [""] = "<!DOCTYPE html><html lang=\"en\"><head><title>Synthetic report checks</title></head><body><h1>Synthetic report checks</h1></body></html>"
        };
        foreach (var category in LaboratoryCategory.All)
        {
            var entry = Entry(category, "Female");
            reports[category.Code] = LabReportHtml.Build(entry);
            var remarks = Entry(category, "Female");
            remarks.Results = [new() { Test = "REMARKS", Result = "MiXeD <remark & saved> 123.45 +/% #" }, new() { Test = "Other", Result = "Other 123" }];
            reports[category.Code + "-remarks"] = LabReportHtml.Build(remarks);
            remarks.Results[0].Result = "123.45";
            reports[category.Code + "-remarks-numeric"] = LabReportHtml.Build(remarks);
            var partial = Entry(category, "Female");
            foreach (var row in partial.Results) row.Result = row.Description = row.AfbField = string.Empty;
            partial.Results[0].Result = "Saved partial 123";
            reports[category.Code + "-partial"] = LabReportHtml.Build(partial);
            if (category.Code == "LABURIA")
            {
                var reference = Entry(category, "Female");
                var values = new Dictionary<string, string>
                {
                    ["Color"] = "Yellow", ["Transparency"] = "Hazy", ["pH"] = "6", ["Specific Gravity"] = "1.025",
                    ["Protein"] = "Negative", ["Glucose"] = "Negative", ["RBC"] = "0-2", ["Pus Cells"] = "0-2",
                    ["Mucus Threads"] = "Moderate", ["Epithelial Cells"] = "Moderate"
                };
                foreach (var row in reference.Results) row.Result = values.GetValueOrDefault(row.Test, "");
                reports[category.Code + "-reference"] = LabReportHtml.Build(reference);
                reference.Results.Single(row => row.Test == "Bacteria").Result = "Mixed <saved> & " + new string('X', 120);
                reports[category.Code + "-long"] = LabReportHtml.Build(reference);
                reference.Results.Single(row => row.Test == "PREGNANCY TEST").Result = "NEGATIVE";
                reports[category.Code + "-pregnancy-negative"] = LabReportHtml.Build(reference);
                reference.Results = [new() { Test = "Historical RBC", Result = "0-2", Unit = "/hpf" }];
                reports[category.Code + "-historical"] = LabReportHtml.Build(reference);
            }
            if (category.Code is "LABCLCH" or "LABHEMA")
            {
                var longReference = Entry(category, "Female");
                longReference.Results[0].ReferenceRange = "Saved long reference " + new string('X', 2000) + " END-REFERENCE";
                reports[category.Code + "-long-reference"] = LabReportHtml.Build(longReference);
                foreach (var row in longReference.Results) row.Result = row.Description = row.AfbField = string.Empty;
                longReference.Results[0].Result = "123";
                reports[category.Code + "-partial"] = LabReportHtml.Build(longReference);
            }
            if (category.Code == "LABHEMA")
            {
                var longRemarks = Entry(category, "Female");
                longRemarks.Results.Single(row => row.Test == "REMARKS").Result = "Mixed <saved> & " + new string('X', 2000) + " END-REMARKS";
                reports[category.Code + "-long-remarks"] = LabReportHtml.Build(longRemarks);
            }
            if (category.Code == "LABASSS")
            {
                var longTreatment = Entry(category, "Female");
                longTreatment.Results.Single(row => row.Test == "ONGOING TREATMENT").Result = "Treatment <saved> & " + new string('X', 500) + " END-TREATMENT";
                reports[category.Code + "-long-treatment"] = LabReportHtml.Build(longTreatment);
            }
            foreach (var row in entry.Results) row.Result = row.Description = row.AfbField = string.Empty;
            reports[category.Code + "-blank"] = LabReportHtml.Build(entry, includeVerifier: false);
        }
        var longEntry = Entry(LaboratoryCategory.All.Single(category => category.Code == "LABGRAM"), "Male");
        longEntry.PatientName = new string('N', 200);
        longEntry.PatientAddress = new string('A', 500);
        longEntry.Results[0].Result = new string('R', 200);
        longEntry.Results[1].Result = new string('M', 200);
        foreach (var signatory in longEntry.Signatories.Where(item => item.Role != LabSignatory.Pathologist))
            signatory.Name = new string('T', 150);
        reports["long"] = LabReportHtml.Build(longEntry);
        var legacy = Entry(LaboratoryCategory.All.Single(category => category.Code == "LABCLCH"), "Male");
        legacy.Results = [new LabTestRow { Test = "Legacy result", Result = "<saved & unchanged>", ReferenceRange = "Stored reference", Description = "Stored description", Unit = "saved unit" }];
        reports["legacy"] = LabReportHtml.Build(legacy);
        HttpListener? listener = null;
        // Windows reserves dynamic port blocks, so the fixed starting port can already be taken.
        foreach (var port in Enumerable.Range(8766, 20))
        {
            var candidate = new HttpListener();
            candidate.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                candidate.Start();
                listener = candidate;
                break;
            }
            catch (HttpListenerException) { candidate.Close(); }
        }
        if (listener is not { } activeListener) throw new InvalidOperationException("No free loopback port between 8766 and 8785.");
        using var server = activeListener;
        var previewBase = activeListener.Prefixes.Cast<string>().First().TrimEnd('/');
        Console.WriteLine($"Synthetic workbook previews ready at {previewBase}/LABHEMA");
        while (true)
        {
            var context = await activeListener.GetContextAsync();
            var key = context.Request.Url!.AbsolutePath.Trim('/');
            if (key == "stop")
            {
                context.Response.Close();
                break;
            }
            if (!reports.TryGetValue(key, out var html))
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
                continue;
            }
            var bytes = Encoding.UTF8.GetBytes(html);
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }
        return 0;
    }

    private static LabEntryRecord Entry(LaboratoryCategory category, string sex)
    {
        var rows = category.CreateRows();
        foreach (var row in rows)
        {
            row.ApplySex(sex);
            row.Result = row.ResultChoices.FirstOrDefault() ?? (row.Test == "REMARKS" ? "Synthetic remark" : "1.25");
            if (row.HasDescription) row.Description = row.DescriptionChoices.FirstOrDefault() ?? "Synthetic description";
            if (row.HasAfbField) row.AfbField = row.AfbFieldChoices.First();
        }
        if (HematologyDifferential.AppliesTo(category.Code))
        {
            rows.Single(row => row.Test == "Segmenters").Result = "0.62";
            rows.Single(row => row.Test == "Lymphocytes").Result = "0.36";
            rows.Single(row => row.Test == "Monocytes").Result = "0.02";
        }
        return new LabEntryRecord
        {
            LaboratoryCode = category.Code, PatientId = "SYNTHETIC-001", PatientName = "Synthetic Preview Patient",
            PatientAddress = "Synthetic address only", DateOfBirth = new DateTime(1991, 2, 3), Sex = sex,
            CivilStatus = "Single", PhysicianId = "Synthetic Physician", Specimen = category.Code switch { "LABURIA" => "Urine", "LABGRAM" => "Whole blood", _ => "Synthetic specimen" },
            DateTimeReceived = new DateTime(2026, 10, 22, 9, 26, 0), DateTimeReleased = new DateTime(2026, 10, 22, 10, 51, 0),
            Results = rows.ToList(), Signatories =
            [
                new() { Role = LabSignatory.Pathologist, Name = LabSignatory.PathologistName },
                new() { Role = LabSignatory.Examiner, Name = "Synthetic Examiner", UserId = 1001, PrcLicenseNumber = "SYN-1001" },
                new() { Role = LabSignatory.Verifier, Name = "Synthetic Verifier", UserId = 1002, PrcLicenseNumber = "SYN-1002" }
            ]
        };
    }
}
