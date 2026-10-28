using System.Net;
using System.Text;
using MSHCMedLIS.App.Models;
using MSHCMedLIS.App.Services;

internal static class WorkbookPreviewSmoke
{
    public static async Task<int> RunAsync()
    {
        var reports = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var category in LaboratoryCategory.All)
        {
            var entry = Entry(category, "Female");
            reports[category.Code] = LabReportHtml.Build(entry);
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
        using var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:8766/");
        listener.Start();
        Console.WriteLine("Synthetic workbook previews ready at http://127.0.0.1:8766/LABHEMA");
        while (true)
        {
            var context = await listener.GetContextAsync();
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
            if (row.HasDescription) row.Description = row.DescriptionChoices.First();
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
            CivilStatus = "Single", PhysicianId = "Synthetic Physician", Specimen = category.Code == "LABURIA" ? "Urine" : "Synthetic specimen",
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
