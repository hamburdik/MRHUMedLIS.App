using System.Collections.ObjectModel;
using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using MRHUMedLIS.App.Models;

internal static class WorkbookModelTests
{
    public static async Task<int> RunAsync()
    {
        var runner = new TestRunner();
        await runner.RunAsync("Workbook: entry options exclude retired programs without losing historical categories or Hemoglobin", () =>
        {
            Equal("LABCLCH|LABIMSER|LABHEMA|LABASSS|LABSTOE|LABURIA|LABGRAM",
                string.Join('|', LaboratoryCategory.EntryOptions.Select(category => category.Code)));
            Equal("LABCLCH|LABIMSER|LABMAHP|LABCODP|LABHEMA|LABASSS|LABSTOE|LABURIA|LABGRAM|LABHGB",
                string.Join('|', LaboratoryCategory.All.Select(category => category.Code)));
            foreach (var category in LaboratoryCategory.All)
            {
                Equal(category.Name, new LabEntryRecord { LaboratoryCode = category.Code }.LaboratoryName);
                Check(category.CreateRows().Count > 0, "Historical category rows remain available: " + category.Code);
            }
            foreach (var category in LaboratoryCategory.EntryOptions)
                Equal(LaboratoryCategory.All.Single(item => item.Code == category.Code), category);
            Equal("MATERNAL HEALTH PROGRAM", new LabEntryRecord { LaboratoryCode = "LABMAHP" }.LaboratoryName);
            Equal("COMMUNICABLE DISEASE PROGRAM", new LabEntryRecord { LaboratoryCode = "LABCODP" }.LaboratoryName);
            Equal("HEMOGLOBIN", new LabEntryRecord { LaboratoryCode = "LABHGB" }.LaboratoryName);
            var hematology = LaboratoryCategory.EntryOptions.Single(category => category.Code == "LABHEMA");
            Equal("Hemoglobin", Find(hematology.CreateRows(), "Hemoglobin").Test);
            Check(hematology.Fields.Any(field => field.Test == "Hemoglobin"), "Hemoglobin keeps its hematology report mapping.");
        });
        foreach (var category in LaboratoryCategory.All)
        {
            await runner.RunAsync($"Workbook: {category.Code} includes every mapped field with blank findings", () =>
            {
                var rows = category.CreateRows();
                Check(rows.Count > 0, "Every category needs tests.");
                if (category.Code != "LABMAHP")
                {
                    Equal(category.Fields.Count, rows.Count);
                    Equal(string.Join('|', category.Fields.Select(field => field.Test)), string.Join('|', rows.Select(row => row.Test)));
                    foreach (var field in category.Fields)
                    {
                        // Serology rows 18-22 and every panel's remarks line are printed by the renderer itself, so
                        // their coordinates may be absent from the paper form they otherwise mirror. Urinalysis
                        // mucus threads and epithelial cells reuse blank left-half rows whose labels the renderer
                        // writes. Fecal occult blood is a newer assay with no line on the bundled stool form.
                        var synthetic = category.Code == "LABIMSER" || LaboratoryCategory.IsRemarks(field.Test)
                            || category.Code == "LABURIA" && field.Test is "Mucus Threads" or "Epithelial Cells"
                            || category.Code == "LABSTOE" && field.Test == LaboratoryCategory.FecalOccultBloodTest;
                        Check(category.Worksheet.Cells.ContainsKey(field.ResultCell) || synthetic, $"Missing result coordinate {field.ResultCell}.");
                        Check(category.Worksheet.Cell(field.LabelCell).Length > 0 || synthetic, $"Missing label {field.LabelCell}.");
                    }
                }
                foreach (var row in rows)
                {
                    Equal("", row.Result);
                    Equal("", row.Description);
                    Equal("", row.AfbField);
                    Check(row.Validate() is null, $"Invalid predefined row: {row.Test}.");
                    row.ApplySex("Female");
                    Check(row.Validate() is null, $"Invalid female limits: {row.Test}.");
                    row.ApplySex("Male");
                    Check(row.Validate() is null, $"Invalid male limits: {row.Test}.");
                }
            });
        }
        await runner.RunAsync("Workbook: only supported REMARKS inputs are bold and styling never enters saved data", () =>
        {
            foreach (var category in LaboratoryCategory.All)
            {
                var rows = category.CreateRows();
                foreach (var row in rows)
                {
                    // Maternal health inherits the urinalysis rows, so its remarks line carries the same flag.
                    var expected = category.Code is "LABGRAM" or "LABCLCH" or "LABHEMA" or "LABHGB" or "LABURIA" or "LABMAHP" && row.Test == "REMARKS";
                    Equal(expected, row.IsBoldResult);
                    var serialized = System.Text.Json.JsonSerializer.Serialize(row);
                    foreach (var flag in new[] { "IsBoldResult", "IsRemarksStatement", "IsHalfWidthTable" })
                        Check(!serialized.Contains($"\"{flag}\"", StringComparison.Ordinal), "Presentation flags must not change serialized results or submission hashes.");
                }
                if (LaboratoryCategory.EntryOptions.Contains(category))
                {
                    var draft = new EntryDraftLab { Code = category.Code, Rows = rows.Select(EntryDraftRow.Capture).ToList() };
                    var restored = draft.RestoreRows("Female");
                    foreach (var row in restored)
                        Equal(category.Code is "LABGRAM" or "LABCLCH" or "LABHEMA" or "LABURIA" && row.Test == "REMARKS",
                            row.IsBoldResult);
                }
            }
            // Every laboratory type closes its workbook test order with exactly one remarks line; the panels that
            // always had one keep it, and maternal health inherits the single line from the urinalysis rows.
            foreach (var category in LaboratoryCategory.All)
            {
                var rows = category.CreateRows();
                Check(LaboratoryCategory.IsRemarks(rows[^1].Test), $"{category.Code} must end with its remarks line.");
                // The remarks line has no workbook reference range, so it drops out of the three-column layout.
                var remarks = rows[^1];
                Check(remarks is { IsRemarksStatement: true, HasSideBySideColumns: false, HasReferenceRangeColumn: false },
                    $"{category.Code} remarks line must stack alone without reference limits.");
                Check(remarks.IsHalfWidthTable == category.HasTwoColumns && remarks.RemarksBoxColumnSpan == (category.HasTwoColumns ? 8 : 4) &&
                    remarks.RemarksBoxColumn * 2 + remarks.RemarksBoxColumnSpan == 10,
                    $"{category.Code} remarks boxes must stay centered and widen only in a half-width table.");
                Check(rows.Take(rows.Count - 1).All(row => !row.IsRemarksStatement), $"{category.Code} must flag only its remarks line.");
                if (category.Code != "LABMAHP")
                    Check(category.Fields.Count(field => LaboratoryCategory.IsRemarks(field.Test)) == 1,
                        $"{category.Code} must carry exactly one remarks line.");
            }
        });
        await runner.RunAsync("Workbook: reference dropdowns normalize quotes and numeric cells", () =>
        {
            Equal("O+|A+|B+|AB+|O-|A-|B-|AB-", string.Join('|', LaboratoryReferenceData.BloodTypes));
            Equal(7, LaboratoryReferenceData.SerologyTests.Count);
            Equal("NONREACTIVE|REACTIVE", string.Join('|', LaboratoryReferenceData.SerologyResults));
            Equal("1.005|1.010|1.015|1.020|1.025|1.030", string.Join('|', LaboratoryReferenceData.List("C", 4, 9)));
        });
        await runner.RunAsync("Workbook: urinalysis choices use their own reference columns", () =>
        {
            var rows = Rows("LABURIA");
            Equal("Colorless|Pale Yellow|Yellow|Dark Yellow|Amber|Orange|Red", string.Join('|', Find(rows, "Color").ResultChoices));
            Equal("Clear|Slightly Hazy|Hazy|Turbid", string.Join('|', Find(rows, "Transparency").ResultChoices));
            Equal("Negative|Trace|1+|2+|3+|4+", string.Join('|', Find(rows, "Protein").ResultChoices));
            Equal("0-2|2-5|5-10|10-25|25-50|>100", string.Join('|', Find(rows, "RBC").ResultChoices));
            Equal("0-2|2-5|5-10|10-25|25-50|>100", string.Join('|', Find(rows, "Pus Cells").ResultChoices));
            Equal("5|5.5|7|7.5|8", string.Join('|', Find(rows, "pH").ResultChoices));
            var parasites = Find(rows, "Parasites");
            Check(parasites.HasDescription && parasites.HasSeparateDescription && !parasites.HasInlineDescription,
                "Parasites gets a remarks input of its own beneath the row.");
            Equal(0, parasites.DescriptionChoices.Count);
            Equal("Remarks", parasites.DescriptionHeader);
            Check(!Find(rows, "Pus Cells").HasDescription, "Pus Cells has no remarks input.");
            Equal("1.005", Find(rows, "Specific Gravity").LowerLimit);
            Equal("1.030", Find(rows, "Specific Gravity").UpperLimit);
            Find(rows, "pH").Result = "4.5";
            Equal(-1, Find(rows, "pH").RangePosition);
            Find(rows, "pH").Result = "8.5";
            Equal(1, Find(rows, "pH").RangePosition);
            Equal(13, rows.Count(row => row.TemplateColumn == 0));
            Equal(12, rows.Count(row => row.TemplateColumn == 1));
            Equal(0, Find(rows, "Mucus Threads").TemplateColumn);
            Equal(0, Find(rows, "Epithelial Cells").TemplateColumn);
        });
        await runner.RunAsync("Workbook: sex-specific chemistry limits and exclusive thresholds", () =>
        {
            var rows = Rows("LABCLCH");
            var hdl = Find(rows, "HDL");
            Equal("Select Gender to compare", hdl.Comparison);
            hdl.ApplySex("Male");
            Equal("35.3", hdl.LowerLimit);
            Equal("79.5", hdl.UpperLimit);
            hdl.ApplySex("Female");
            Equal("42.0", hdl.LowerLimit);
            Equal("88.0", hdl.UpperLimit);
            var creatinine = Find(rows, "Creatinine");
            creatinine.ApplySex("Female");
            Equal("0.6", creatinine.LowerLimit);
            Equal("1.1", creatinine.UpperLimit);
            var cholesterol = Find(rows, "Cholesterol");
            cholesterol.Result = "199.9";
            Equal(0, cholesterol.RangePosition);
            cholesterol.Result = "200";
            Equal(1, cholesterol.RangePosition);
            Check(rows.All(row => row.Test != "SGPT/ALT"), "Do not invent absent workbook tests.");
        });
        foreach (var code in new[] { "LABHEMA", "LABHGB" })
            await runner.RunAsync($"Workbook: {code} preserves bundled drawing exponents without sample findings", () =>
            {
                var category = LaboratoryCategory.All.Single(category => category.Code == code);
                var sheet = LaboratoryWorkbook.Read(category.TemplateFile).Sheet(category.SheetName);
                Equal("4.5-5.5 x 10^12/L", sheet.Cell("C16"));
                // Preserve the supplied platelet exponent, even if it looks medically unusual.
                Equal("150-450 x 10^3/L", sheet.Cell("F16"));
                var withoutDrawings = ReadEditedWorkbook(category.TemplateFile, archive =>
                    EditXmlPart(archive, "xl/worksheets/sheet1.xml", document =>
                        document.Descendants(Spreadsheet + "drawing").Remove())).Sheet(category.SheetName);
                Equal(string.Join('|', withoutDrawings.Cells.Keys.Order()), string.Join('|', sheet.Cells.Keys.Order()));
                Equal("C16|F16", string.Join('|', sheet.Cells.Keys.Where(address => sheet.Cell(address) != withoutDrawings.Cell(address)).Order()));
                foreach (var field in category.Fields)
                    Equal(withoutDrawings.Cell(field.ResultCell), sheet.Cell(field.ResultCell));
                var rows = category.CreateRows();
                Equal(sheet.Cell("C16"), Find(rows, "Erythrocyte count").ReferenceRange);
                Equal(sheet.Cell("F16"), Find(rows, "Platelet Count").ReferenceRange);
                foreach (var row in rows)
                {
                    Equal("", row.Result);
                    Equal("", row.Description);
                    Equal("", row.AfbField);
                }
            });
        await runner.RunAsync("Workbook: Office math takes precedence over fallback without duplicating exponents", () =>
        {
            var sheet = ReadEditedWorkbook("HEMATOLOGY.xlsx", archive =>
                EditXmlPart(archive, "xl/drawings/drawing1.xml", document =>
                {
                    foreach (var text in document.Descendants(Compatibility + "Fallback").Descendants(Drawing + "t"))
                        text.Value = "10^9";
                })).Sheet("HEMA");
            Equal("4.5-5.5 x 10^12/L", sheet.Cell("C16"));
            Equal("150-450 x 10^3/L", sheet.Cell("F16"));
        });
        await runner.RunAsync("Workbook: numeric drawing fallback preserves both source exponents", () =>
        {
            var sheet = ReadEditedWorkbook("HEMATOLOGY.xlsx", archive =>
                EditXmlPart(archive, "xl/drawings/drawing1.xml", document =>
                    document.Descendants(Compatibility + "Choice").Remove())).Sheet("HEMA");
            Equal("4.5-5.5 x 10^12/L", sheet.Cell("C16"));
            Equal("150-450 x 10^3/L", sheet.Cell("F16"));
        });
        await runner.RunAsync("Workbook: unrelated drawing prose and exponents anchored to findings are ignored", () =>
        {
            var sheet = ReadEditedWorkbook("HEMATOLOGY.xlsx", archive =>
                EditXmlPart(archive, "xl/drawings/drawing1.xml", document =>
                {
                    document.Descendants(Compatibility + "Choice").Remove();
                    var anchors = document.Root!.Elements(SpreadsheetDrawing + "oneCellAnchor").ToArray();
                    anchors[0].Descendants(Drawing + "t").Single().Value = "Signed by someone 10^12";
                    anchors[1].Element(SpreadsheetDrawing + "from")!.Element(SpreadsheetDrawing + "col")!.Value = "4";
                })).Sheet("HEMA");
            Equal("4.5-5.5 x         /L", sheet.Cell("C16"));
            Equal("150-450 x      /L", sheet.Cell("F16"));
            Equal("", sheet.Cell("B16"));
            Equal("", sheet.Cell("E16"));
        });
        await runner.RunAsync("Workbook: pictures with numeric metadata never supply reference text", () =>
        {
            var sheet = ReadEditedWorkbook("HEMATOLOGY.xlsx", archive =>
                EditXmlPart(archive, "xl/drawings/drawing1.xml", document =>
                {
                    foreach (var alternate in document.Descendants(Compatibility + "AlternateContent").ToArray())
                        alternate.ReplaceWith(new XElement(SpreadsheetDrawing + "pic",
                            new XAttribute("descr", "10^12"),
                            new XElement(SpreadsheetDrawing + "txBody", new XElement(Drawing + "t", "10^12"))));
                })).Sheet("HEMA");
            Equal("4.5-5.5 x         /L", sheet.Cell("C16"));
            Equal("150-450 x      /L", sheet.Cell("F16"));
        });
        await runner.RunAsync("Workbook: safe ZIP-root and dot-segment relationships resolve locally", () =>
        {
            var sheet = ReadEditedWorkbook("HEMATOLOGY.xlsx", archive =>
            {
                EditXmlPart(archive, "xl/_rels/workbook.xml.rels", document =>
                    Relationship(document, "rId1").SetAttributeValue("Target", "/xl/worksheets/./sheet1.xml"));
                EditXmlPart(archive, "xl/worksheets/_rels/sheet1.xml.rels", document =>
                    Relationship(document, "rId3").SetAttributeValue("Target", "../drawings/../%64rawings/drawing1.xml"));
            }).Sheet("HEMA");
            Equal("4.5-5.5 x 10^12/L", sheet.Cell("C16"));
            Equal("150-450 x 10^3/L", sheet.Cell("F16"));
        });
        foreach (var relationshipPart in new[] { "xl/_rels/workbook.xml.rels", "xl/worksheets/_rels/sheet1.xml.rels" })
        {
            var id = relationshipPart == "xl/_rels/workbook.xml.rels" ? "rId1" : "rId3";
            foreach (var target in new[] { "https://example.invalid/drawing.xml", "../../../drawing.xml", "/../drawing.xml",
                         "%2e%2e/%2e%2e/%2e%2e/drawing.xml", "//example.invalid/drawing.xml", @"..\drawing.xml", "drawing.xml#fragment" })
                await runner.RunAsync($"Workbook: rejects unsafe {id} target {target}", () =>
                    Reject<InvalidDataException>(() => ReadEditedWorkbook("HEMATOLOGY.xlsx", archive =>
                        EditXmlPart(archive, relationshipPart, document => Relationship(document, id).SetAttributeValue("Target", target)))));
            await runner.RunAsync($"Workbook: rejects external relationship in {relationshipPart}", () =>
                Reject<InvalidDataException>(() => ReadEditedWorkbook("HEMATOLOGY.xlsx", archive =>
                    EditXmlPart(archive, relationshipPart, document => Relationship(document, id).SetAttributeValue("TargetMode", "External")))));
        }
        await runner.RunAsync("Workbook: drawing XML uses the DTD-prohibited reader", () =>
            Reject<XmlException>(() => ReadEditedWorkbook("HEMATOLOGY.xlsx", archive =>
                EditXmlPart(archive, "xl/drawings/drawing1.xml", document =>
                    document.AddFirst(new XDocumentType("xdr:wsDr", null, null, "<!ENTITY exponent '12'>"))))));
        foreach (var code in new[] { "LABHEMA", "LABHGB" })
            await runner.RunAsync($"Workbook: {code} keeps full panel, fixed limits and calculated Monocytes", () =>
            {
                var rows = LaboratoryCategory.All.Single(category => category.Code == code).CreateRows();
                Equal(18, rows.Count);
                Equal(11, rows.Count(row => row.TemplateColumn == 0));
                Equal(7, rows.Count(row => row.TemplateColumn == 1));
                Equal("0.55", Find(rows, "Segmenters").LowerLimit);
                Equal("0.65", Find(rows, "Segmenters").UpperLimit);
                HematologyDifferential.Track(rows);
                Find(rows, "Segmenters").Result = "0.62";
                Find(rows, "Lymphocytes").Result = "0.36";
                Equal("0.02", Find(rows, "Monocytes").Result);
                Equal("1.00 (valid)", Find(rows, "Lymphocytes").DifferentialTotal);
                Check(Find(rows, "Monocytes").IsResultReadOnly, "Calculated Monocytes must be read-only.");
                Check(HematologyDifferential.Validate(rows) is null, "Valid differential rejected.");
                var request = new LabRequest
                {
                    LaboratoryCode = code, FirstName = "Synthetic", LastName = "Patient", PatientAddress = "Synthetic address",
                    DateOfBirth = new DateTime(1991, 2, 3), Sex = "Female", CivilStatus = "Single", PhysicianId = "Synthetic Physician",
                    DateTimeReceived = new DateTime(2026, 10, 22, 9, 26, 0), Specimen = "Whole blood", CreatedByUserId = 1, Results = rows.ToList()
                };
                Check(request.Validate() is null, "Valid full panel rejected.");
                Find(rows, "Lymphocytes").Result = "0.50";
                Check(HematologyDifferential.Validate(rows) is not null, "Overfull differential accepted.");
                Check(request.Validate() is not null, "Invalid full panel must not be saved.");
                Check(HematologyDifferential.AppliesTo(code), "Full hematology panels need validation.");
            });
        foreach (var original in new[] { " 0.0200 ", "0.1700" })
            await runner.RunAsync($"Workbook: saved differential preserves Monocytes '{original}' until a differential result changes", () =>
            {
                var segmenters = new LabTestRow { Test = "Segmenters", Result = "0.62" };
                var lymphocytes = new LabTestRow { Test = "Lymphocytes", Result = "0.36" };
                var monocytes = new LabTestRow { Test = " mOnOcYtEs ", Result = original };
                var unrelated = new LabTestRow { Test = "Hemoglobin", Result = "12.0" };
                ObservableCollection<LabTestRow> rows = [segmenters, lymphocytes, monocytes, unrelated];
                var monocyteChanges = 0;
                monocytes.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(LabTestRow.Result)) monocyteChanges++;
                };
                HematologyDifferential.Track(rows, calculateOnLoad: false);
                Equal(original, monocytes.Result);
                Equal(" mOnOcYtEs ", monocytes.Test);
                Equal(0, monocyteChanges);
                Check(monocytes.IsResultReadOnly && !unrelated.IsResultReadOnly, "Saved editor retains calculated-field controls without rewriting results.");
                Equal(original == " 0.0200 " ? "1.00 (valid)" : "1.15 (must equal 1.00)", lymphocytes.DifferentialTotal);
                unrelated.Result = "13.5";
                Equal(original, monocytes.Result);
                foreach (var row in rows)
                {
                    row.Description = "Description correction";
                    row.AfbField = "Unrelated editable field";
                    Equal(original, monocytes.Result);
                }
                segmenters.Result = "0.62";
                Equal(0, monocyteChanges);
                Equal(original, monocytes.Result);
                segmenters.Result = "0.63";
                Equal("0.01", monocytes.Result);
                Equal(1, monocyteChanges);
                Equal("1.00 (valid)", lymphocytes.DifferentialTotal);
                lymphocytes.Result = "0.35";
                Equal("0.02", monocytes.Result);
                Equal(2, monocyteChanges);
                Equal(" mOnOcYtEs ", monocytes.Test);
                Check(HematologyDifferential.Validate(rows) is null, "An actual differential result change recalculates a valid total.");
            });
        await runner.RunAsync("Workbook: SSS has six editable removable sites with inline descriptions and original dropdowns", () =>
        {
            var rows = Rows("LABASSS");
            Equal(9, rows.Count);
            Equal("ONGOING TREATMENT", rows[0].Test);
            Equal("RESULT", rows[^2].Test);
            Equal("REMARKS", rows[^1].Test);
            var sites = rows.Where(row => row.HasAfbField).ToList();
            Equal(6, sites.Count);
            Equal("RIGHT EARLOBE|LEFT EARLOBE|RIGHT FOREARM|LEFT FOREARM|RIGHT LEG|LEFT LEG", string.Join('|', sites.Select(row => row.Test)));
            foreach (var row in sites)
            {
                Equal(16, row.ResultChoices.Count);
                Check(row.ResultChoices.SequenceEqual(LaboratoryReferenceData.List("C", 32, 47)), "Site result suggestions retain workbook order.");
                Check(row.DescriptionChoices.SequenceEqual(LaboratoryCategory.SkinSlitSmearDescriptions), "Site descriptions offer the three fixed findings.");
                Check(row.AfbFieldChoices.SequenceEqual(new[] { "1 field", "10 fields", "100 fields", "no bacilli in 100 fields" }), "AFB suggestions retain the configured field counts in order.");
                Check(row.IsSkinSlitSmearSite && row.IsTestEditable && !row.IsTestReadOnly, "Every site can be renamed or removed.");
                Check(row.HasDescription && row.HasInlineDescription && !row.HasSeparateDescription, "Site descriptions appear only beneath TEST.");
                Check(!row.IsRemovableFecalSmear && !row.IsUnitEditable, "Sites do not inherit fecal smear controls.");
            }
            var closing = Find(rows, "RESULT");
            foreach (var row in new[] { rows[0], closing, rows[^1] })
                Check(row.IsTestReadOnly && !row.IsSkinSlitSmearSite && !row.IsRemovableFecalSmear && !row.HasDescription && !row.HasAfbField,
                    "ONGOING TREATMENT, RESULT and remarks remain fixed non-site rows.");
            Check(rows[0].ResultChoices.Count == 0 && closing.ResultChoices.SequenceEqual(LaboratoryCategory.SkinSlitSmearResults),
                "ONGOING TREATMENT stays free text while RESULT offers POSITIVE or NEGATIVE.");
            Check(LaboratoryCategory.IsRemarks(rows[^1].Test) && rows[^1].ResultChoices.Count == 0,
                "The closing remarks line also stays free text.");
        });
        await runner.RunAsync("Workbook: additional skin slit smear factory supplies independent blank sites and original choices", () =>
        {
            var original = Find(Rows("LABASSS"), "RIGHT EARLOBE");
            var first = LaboratoryCategory.CreateAdditionalSkinSlitSmearRow();
            var second = LaboratoryCategory.CreateAdditionalSkinSlitSmearRow();
            Check(!ReferenceEquals(first, second), "Each Add action needs an independent site.");
            foreach (var row in new[] { first, second })
            {
                Equal("", row.Test);
                Equal("", row.Result);
                Equal("", row.Description);
                Equal("", row.AfbField);
                Equal("", row.Unit);
                Equal("", row.ReferenceRange);
                Equal("", row.LowerLimit);
                Equal("", row.UpperLimit);
                Check(row.IsSkinSlitSmearSite && row.IsTestEditable && !row.IsTestReadOnly && !row.IsRemovableFecalSmear, "Added sites use skin-only edit/remove controls.");
                Check(row.HasDescription && row.HasInlineDescription && !row.HasSeparateDescription && row.HasAfbField, "Added sites keep inline descriptions and AFB fields.");
                Check(row.HasResultChoices && !row.IsResultReadOnly && !row.HasUnit && row.IsUnitReadOnly, "Added sites retain editable results without a unit input.");
                Check(original.ResultChoices.SequenceEqual(row.ResultChoices), "Added sites retain bacteriological index suggestions.");
                Check(original.DescriptionChoices.SequenceEqual(row.DescriptionChoices), "Added sites retain description suggestions.");
                Check(original.AfbFieldChoices.SequenceEqual(row.AfbFieldChoices), "Added sites retain AFB suggestions.");
                Check(row.Validate() is not null, "An added site needs a name before saving.");
            }
            first.Test = "Custom site";
            first.Result = "Custom index";
            first.Description = "Custom description";
            first.AfbField = "Custom AFB finding";
            Check(first.Validate() is null, "Suggestions allow custom site findings.");
            Check(first.IsSkinSlitSmearSite && first.HasInlineDescription, "Renaming a site retains its controls.");
            Equal("", second.Test);
            Equal("", second.Result);
            Equal("", second.Description);
            Equal("", second.AfbField);
            Equal("RIGHT EARLOBE", original.Test);
            Equal("", original.Result);
            Equal("", original.Description);
            Equal("", original.AfbField);
        });
        await runner.RunAsync("Workbook: skin sites need names or removal, respect 100 rows and reset to six sites", () =>
        {
            var request = new LabRequest
            {
                LaboratoryCode = "LABASSS", FirstName = "Synthetic", LastName = "Patient", PatientAddress = "Synthetic address",
                DateOfBirth = new DateTime(1991, 2, 3), Sex = "Female", CivilStatus = "Single", PhysicianId = "Synthetic Physician",
                DateTimeReceived = new DateTime(2026, 10, 22, 9, 26, 0), Specimen = "Skin Slit Smear", CreatedByUserId = 1,
                Results = Rows("LABASSS").ToList()
            };
            Check(request.Validate() is null, "The default skin slit smear request is valid.");
            var added = LaboratoryCategory.CreateAdditionalSkinSlitSmearRow();
            // A new site belongs above the closing RESULT line; the remarks line stays last on the form.
            request.Results.Insert(request.Results.IndexOf(Find(request.Results, "RESULT")), added);
            Equal("REMARKS", request.Results[^1].Test);
            Check(ReferenceEquals(added, request.Results[^3]), "New sites precede the final RESULT.");
            foreach (var name in new[] { "", " \t\r\n", new string('x', 201) })
            {
                added.Test = name;
                Check(added.Validate() is not null && request.Validate() is not null, "Blank or overlength site names prevent saving.");
            }
            added.Test = new string('x', 200);
            Check(request.Validate() is null, "A named site may have blank findings.");
            added.Test = "";
            added.Result = "A result is not a site name";
            Check(request.Validate() is not null, "A finding cannot replace the site name.");
            Check(request.Results.Remove(added) && request.Validate() is null, "Removing an unnamed site restores validity.");
            var original = Find(request.Results, "RIGHT EARLOBE");
            original.Test = "";
            Check(request.Validate() is not null, "Renamed predefined sites also require names.");
            Check(request.Results.Remove(original) && request.Validate() is null, "Predefined sites may be removed.");
            var finalResult = Find(request.Results, "RESULT");
            while (request.Results.Count < 100)
            {
                var site = LaboratoryCategory.CreateAdditionalSkinSlitSmearRow();
                site.Test = "Additional site " + request.Results.Count;
                // Sites always land above the closing RESULT line; the remarks line stays last.
                request.Results.Insert(request.Results.IndexOf(finalResult), site);
            }
            Check(request.Validate() is null, "A request may contain 100 total rows.");
            var excess = LaboratoryCategory.CreateAdditionalSkinSlitSmearRow();
            excess.Test = "Excess site";
            request.Results.Insert(request.Results.IndexOf(finalResult), excess);
            Check(request.Validate() is not null, "A request cannot exceed 100 total rows.");
            Check(request.Results.Remove(excess) && request.Validate() is null, "Removing the excess site restores validity.");
            Equal("ONGOING TREATMENT", request.Results[0].Test);
            Equal("RESULT", request.Results[^2].Test);
            Equal("REMARKS", request.Results[^1].Test);
            var fresh = Rows("LABASSS");
            Equal(9, fresh.Count);
            Equal(6, fresh.Count(row => row.IsSkinSlitSmearSite));
            Equal("RIGHT EARLOBE", fresh[1].Test);
            Check(fresh.All(row => row.Result.Length == 0 && row.Description.Length == 0 && row.AfbField.Length == 0), "Fresh drafts do not inherit site edits.");
            Check(Rows("LABSTOE").All(row => !row.IsSkinSlitSmearSite), "Fecalysis drafts do not inherit skin sites.");
        });
        await runner.RunAsync("Workbook: Gram stain maps result and remarks to their bundled label anchors", () =>
        {
            var category = LaboratoryCategory.All.Single(category => category.Code == "LABGRAM");
            Equal("A13/B13|A16/B16", string.Join('|', category.Fields.Select(field => $"{field.LabelCell}/{field.ResultCell}")));
            Equal("RESULT:", category.Worksheet.Cell("A13"));
            Equal("REMARKS:", category.Worksheet.Cell("A16"));
        });
        await runner.RunAsync("Workbook: fecalysis and Gram findings use supplied reference lists", () =>
        {
            var stool = Rows("LABSTOE");
            Equal(5, Find(stool, "Color").ResultChoices.Count);
            Equal(4, Find(stool, "Consistency").ResultChoices.Count);
            Equal(11, Find(stool, "DIRECT FECAL SMEAR").ResultChoices.Count);
            Equal(11, Find(stool, "DIRECT FECAL SMEAR (additional)").ResultChoices.Count);
            Equal("/lpf", Find(stool, "DIRECT FECAL SMEAR").Unit);
            var occult = Find(stool, LaboratoryCategory.FecalOccultBloodTest);
            Equal(2, occult.ResultChoices.Count);
            Check(occult.ResultChoices.SequenceEqual(new[] { "POSITIVE", "NEGATIVE" }),
                "Fecal occult blood offers only POSITIVE and NEGATIVE.");
            Equal("/lpf", occult.Unit);
            // The new assay prints between the primary smear and its optional extra line.
            Equal(FindIndex(stool, LaboratoryCategory.FecalOccultBloodTest) + 1,
                FindIndex(stool, LaboratoryCategory.AdditionalFecalSmearTest));
            var cells = Find(stool, "CELL STRUCTURE");
            Check(cells.HasDescription && cells.HasSeparateDescription && !cells.HasInlineDescription, "Cell structure keeps its separate cell-type dropdown.");
            Equal(5, cells.DescriptionChoices.Count);
            Equal("Description / Cell Structure", cells.DescriptionHeader);
            Equal(5, cells.ResultChoices.Count);
            Equal("/hpf", cells.Unit);
            Equal(2, Find(Rows("LABGRAM"), "RESULT").ResultChoices.Count);
        });
        await runner.RunAsync("Workbook: only optional fecal smears and skin sites have editable predefined test names", () =>
        {
            var defaultRow = new LabTestRow();
            Check(!defaultRow.IsTestEditable && defaultRow.IsTestReadOnly, "Saved and ad hoc rows default to fixed test names.");
            foreach (var category in LaboratoryCategory.All)
                foreach (var row in category.CreateRows())
                {
                    var fecal = category.Code == "LABSTOE" && row.Test == LaboratoryCategory.AdditionalFecalSmearTest;
                    // Fecal occult blood keeps its fixed name but is dropped when the assay was not performed.
                    var occult = category.Code == "LABSTOE" && row.Test == LaboratoryCategory.FecalOccultBloodTest;
                    // The closing remarks line, like the ongoing-treatment and RESULT lines, keeps a fixed name.
                    var skin = category.Code == "LABASSS" && row.Test is not ("ONGOING TREATMENT" or "RESULT")
                        && !LaboratoryCategory.IsRemarks(row.Test);
                    Equal(fecal || skin, row.IsTestEditable);
                    Equal(!(fecal || skin), row.IsTestReadOnly);
                    Equal(fecal || occult, row.IsRemovableFecalSmear);
                    Equal(skin, row.IsSkinSlitSmearSite);
                    Equal(skin, row.HasInlineDescription);
                }
            var optional = Find(Rows("LABSTOE"), "DIRECT FECAL SMEAR (additional)");
            optional.Test = "Custom parasite ova";
            Equal("Custom parasite ova", optional.Test);
            Check(optional.IsRemovableFecalSmear && optional.Validate() is null, "The predefined optional smear can be renamed and removed.");
        });
        await runner.RunAsync("Workbook: only the fecal smear and occult blood units are editable and clearing them keeps input visible", () =>
        {
            var defaultRow = new LabTestRow();
            Check(!defaultRow.IsUnitEditable && defaultRow.IsUnitReadOnly && !defaultRow.HasUnit, "Default rows do not gain editable units.");
            foreach (var category in LaboratoryCategory.All)
                foreach (var row in category.CreateRows())
                {
                    var editable = category.Code == "LABSTOE" && row.Test is "DIRECT FECAL SMEAR"
                        or LaboratoryCategory.AdditionalFecalSmearTest or LaboratoryCategory.FecalOccultBloodTest;
                    Equal(editable, row.IsUnitEditable);
                    Equal(!editable, row.IsUnitReadOnly);
                }
            var stool = Rows("LABSTOE");
            foreach (var row in new[]
            {
                Find(stool, "DIRECT FECAL SMEAR"), Find(stool, LaboratoryCategory.FecalOccultBloodTest),
                Find(stool, LaboratoryCategory.AdditionalFecalSmearTest), LaboratoryCategory.CreateAdditionalFecalSmearRow()
            })
            {
                var changes = new List<string?>();
                row.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
                Equal("/lpf", row.Unit);
                Check(row.IsUnitEditable && !row.IsUnitReadOnly && row.HasUnit, "Predefined and added smears have editable unit inputs.");
                row.Test = "Named smear";
                row.Unit = "";
                Check(row.HasUnit && row.Validate() is null, "A cleared editable unit remains visible and valid.");
                Check(changes.Contains(nameof(LabTestRow.Unit)) && changes.Contains(nameof(LabTestRow.HasUnit)), "Unit visibility is notified when the unit changes.");
                row.Unit = " ";
                Check(row.HasUnit, "Whitespace does not hide an editable unit.");
                row.Unit = new string('u', 50);
                Check(row.Validate() is null, "Units allow 50 characters.");
                row.Unit += "u";
                Check(row.Validate() is not null, "Units reject more than 50 characters.");
            }
            Equal("/hpf", Find(stool, "CELL STRUCTURE").Unit);
            Check(Find(stool, "CELL STRUCTURE").IsUnitReadOnly, "Cell structure units remain fixed.");
        });
        await runner.RunAsync("Workbook: additional fecal smear factory supplies blank independent editable rows and original suggestions", () =>
        {
            var original = Find(Rows("LABSTOE"), "DIRECT FECAL SMEAR");
            var first = LaboratoryCategory.CreateAdditionalFecalSmearRow();
            var second = LaboratoryCategory.CreateAdditionalFecalSmearRow();
            Check(!ReferenceEquals(first, second), "Each Add action needs a new row instance.");
            foreach (var row in new[] { first, second })
            {
                Equal("", row.Test);
                Equal("", row.Result);
                Equal("DIRECT FECAL SMEAR", row.Section);
                Equal("/lpf", row.Unit);
                Equal("", row.ReferenceRange);
                Equal("", row.LowerLimit);
                Equal("", row.UpperLimit);
                Equal("", row.Description);
                Equal("", row.AfbField);
                Equal(11, row.ResultChoices.Count);
                Check(original.ResultChoices.SequenceEqual(row.ResultChoices), "Added smears use the original 11 result suggestions in order.");
                Check(row.IsTestEditable && !row.IsTestReadOnly && row.IsRemovableFecalSmear && !row.IsSkinSlitSmearSite, "Added smear names are editable with fecal-only removal.");
                Check(row.HasUnit && row.IsUnitEditable && !row.IsUnitReadOnly && row.HasResultChoices && !row.IsResultReadOnly, "Added smear results and units remain usable.");
                Check(!row.HasDescription && !row.HasAfbField, "Smears do not inherit cell-structure or AFB controls.");
            }
            first.Test = "Custom parasite";
            first.Result = "Custom finding outside suggestions";
            first.Unit = "custom unit";
            first.Section = "Custom section";
            Check(first.Validate() is null, "Suggestions do not prohibit a custom finding.");
            Equal("", second.Test);
            Equal("", second.Result);
            Equal("/lpf", second.Unit);
            Equal("DIRECT FECAL SMEAR", second.Section);
            Equal("DIRECT FECAL SMEAR", original.Test);
            Equal("", original.Result);
            Equal("/lpf", original.Unit);
            Equal("DIRECT FECAL SMEAR (additional)", Find(Rows("LABSTOE"), "DIRECT FECAL SMEAR (additional)").Test);
        });
        await runner.RunAsync("Workbook: added fecal smear requires a name up to 200 characters or removal before saving", () =>
        {
            var request = new LabRequest
            {
                LaboratoryCode = "LABSTOE", FirstName = "Synthetic", LastName = "Patient", PatientAddress = "Synthetic address",
                DateOfBirth = new DateTime(1991, 2, 3), Sex = "Female", CivilStatus = "Single", PhysicianId = "Synthetic Physician",
                DateTimeReceived = new DateTime(2026, 10, 22, 9, 26, 0), Specimen = "Stool", CreatedByUserId = 1,
                Results = Rows("LABSTOE").ToList()
            };
            Check(request.Validate() is null, "The unmodified fecalysis request is valid.");
            var added = LaboratoryCategory.CreateAdditionalFecalSmearRow();
            request.Results.Insert(request.Results.FindIndex(row => row.Test == "CELL STRUCTURE"), added);
            foreach (var name in new[] { "", " \t\r\n", new string('x', 201) })
            {
                added.Test = name;
                Check(added.Validate() is not null, "Blank or overlength test names are rejected.");
                Check(request.Validate() is not null, "An invalid added row prevents saving the request.");
            }
            added.Test = new string('x', 200);
            Check(added.Validate() is null && request.Validate() is null, "A 200-character test name is valid even without a result.");
            added.Test = "";
            added.Result = "Finding does not replace a test name";
            Check(request.Validate() is not null, "A result cannot make an unnamed row valid.");
            Check(request.Results.Remove(added), "The blank optional row can be removed.");
            Check(request.Validate() is null, "Removing the unnamed row restores a valid request.");
            Check(request.Results.Select(row => row.Test).SequenceEqual(Rows("LABSTOE").Select(row => row.Test)),
                "Removing the added smear leaves the original tests in order.");
        });
        await runner.RunAsync("Workbook: immunoserology uses the exact eight entry tests, coordinates and result suggestions", () =>
        {
            var category = LaboratoryCategory.All.Single(category => category.Code == "LABIMSER");
            var rows = category.CreateRows();
            Equal(9, rows.Count);
            Equal("HBsAG|Rapid Syphilis Test|HIV 1/2|Dengue NS1 Antigen|Dengue IgG|Dengue IgM|Typhidot|Rapid Malaria Test|REMARKS",
                string.Join('|', rows.Select(row => row.Test)));
            Equal("A14/D14|A15/D15|A16/D16|A17/D17|A18/D18|A19/D19|A20/D20|A21/D21|A22/D22",
                string.Join('|', category.Fields.Select(field => $"{field.LabelCell}/{field.ResultCell}")));
            foreach (var row in rows)
            {
                // Reactive/nonreactive belongs to the tests; the closing remarks line stays free text.
                if (row.Test == "REMARKS") Check(!row.HasResultChoices, "Serology remarks keep a free-text result.");
                else Equal("NONREACTIVE|REACTIVE", string.Join('|', row.ResultChoices));
                Check(row.IsTestReadOnly && row.IsUnitReadOnly && (row.HasResultChoices || row.Test == "REMARKS"),
                    "New serology rows retain fixed tests and editable result suggestions.");
                row.Result = "Custom finding";
                Check(row.Validate() is null, "Serology suggestions permit custom findings.");
            }
        });
        await runner.RunAsync("Workbook: legacy serology source and historical programs keep their original tests and choices", () =>
        {
            Equal("HBsAg (Hepatitis B Surface Antigen)|Blood Type|Dengue NS1 Antigen|Dengue IgG|Dengue IgM|Rapid Syphilis Test|HIV 1/2",
                string.Join('|', LaboratoryReferenceData.SerologyTests));
            Equal("NONREACTIVE|REACTIVE", string.Join('|', LaboratoryReferenceData.SerologyResults));
            var communicable = LaboratoryCategory.All.Single(category => category.Code == "LABCODP");
            Equal("HBsAg (Hepatitis B Surface Antigen)|HIV 1/2|Rapid Syphilis Test|REMARKS", string.Join('|', communicable.CreateRows().Select(row => row.Test)));
            Equal("A14/D14|A16/D16|A17/D17|A18/D18", string.Join('|', communicable.Fields.Select(field => $"{field.LabelCell}/{field.ResultCell}")));
            foreach (var row in communicable.CreateRows().Where(row => !LaboratoryCategory.IsRemarks(row.Test)))
                Equal("NONREACTIVE|REACTIVE", string.Join('|', row.ResultChoices));
            var maternal = Rows("LABMAHP");
            var expected = new[] { "Hemoglobin", "HBsAg (Hepatitis B Surface Antigen)", "Blood Type", "Rapid Syphilis Test", "Random Blood Glucose" }
                .Concat(Rows("LABURIA").Select(row => row.Test));
            Equal(string.Join('|', expected), string.Join('|', maternal.Select(row => row.Test)));
            Equal("O+|A+|B+|AB+|O-|A-|B-|AB-", string.Join('|', Find(maternal, "Blood Type").ResultChoices));
            foreach (var test in new[] { "HBsAg (Hepatitis B Surface Antigen)", "Rapid Syphilis Test" })
                Equal("NONREACTIVE|REACTIVE", string.Join('|', Find(maternal, test).ResultChoices));
        });
        await runner.RunAsync("Workbook: numeric interpretation is culture invariant", () =>
        {
            var previous = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                var row = Find(Rows("LABCLCH"), "Creatinine");
                row.ApplySex("Male");
                row.Result = "0.5";
                Equal(-1, row.RangePosition);
                row.Result = "1.4";
                Equal(1, row.RangePosition);
            }
            finally { CultureInfo.CurrentCulture = previous; }
        });
        await runner.RunAsync("Workbook: missing-result scan lists required blanks per laboratory and formats the warning", () =>
        {
            var rows = Rows("LABURIA");
            var missing = LabResultCompleteness.FindMissing(new[] { ("URINALYSIS", (IEnumerable<LabTestRow>)rows) });
            Equal(1, missing.Count);
            Equal("URINALYSIS", missing[0].Laboratory);
            foreach (var test in new[] { "Color", "Transparency", "pH", "Specific Gravity", "Protein", "RBC" })
                Check(missing[0].Tests.Contains(test), $"Required urinalysis result was not reported missing: {test}");
            Check(!missing[0].Tests.Contains("PREGNANCY TEST"), "PREGNANCY TEST must stay optional.");
            var message = LabResultCompleteness.FormatMessage(missing);
            Check(message.Contains("- URINALYSIS"), "Warning must name the laboratory type.");
            Check(message.Contains("    - Color"), "Warning must indent each missing test description.");
            Check(message.EndsWith("Please complete all missing laboratory results before submitting."), "Warning must keep the closing instruction.");
            foreach (var row in rows.Where(LabResultCompleteness.IsRequired)) row.Result = "entered";
            Equal(0, LabResultCompleteness.FindMissing(new[] { ("URINALYSIS", (IEnumerable<LabTestRow>)rows) }).Count);
        });
        await runner.RunAsync("Workbook: an untouched /lpf unit never blocks the additional smear but stays editable", () =>
        {
            var rows = Rows("LABSTOE");
            foreach (var row in rows.Where(LabResultCompleteness.IsRequired)) row.Result = "entered";
            Equal(0, LabResultCompleteness.FindMissing(new[] { ("FECALYSIS", (IEnumerable<LabTestRow>)rows) }).Count);
            var smear = Find(rows, LaboratoryCategory.AdditionalFecalSmearTest);
            Check(LaboratoryCategory.FecalSmearUnit == smear.Unit, "Leaving the unit alone must not be reported as a missing result.");
            Check(smear.IsUnitEditable && !smear.IsUnitReadOnly, "The pre-filled /lpf unit is still open for editing.");
            smear.Unit = "/hpf";
            Equal(0, LabResultCompleteness.FindMissing(new[] { ("FECALYSIS", (IEnumerable<LabTestRow>)rows) }).Count);
            // Rows added with the Add Entry button, and the occult blood assay, keep /lpf without prompting.
            var added = LaboratoryCategory.CreateAdditionalFecalSmearRow();
            added.Test = "Added parasite smear";
            added.Result = "entered";
            Equal(0, LabResultCompleteness.FindMissing(new[] { ("FECALYSIS", rows.Append(added)) }).Count);
            smear.Result = "";
            var lines = LabResultCompleteness.FormatMessage(
                LabResultCompleteness.FindMissing(new[] { ("FECALYSIS", (IEnumerable<LabTestRow>)rows) }))
                .Split('\n').Select(line => line.Trim()).ToList();
            Check(lines.Contains($"- {LaboratoryCategory.AdditionalFecalSmearTest}"),
                "A blank result is still listed by its plain name, with no unit annotation.");
        });
        await runner.RunAsync("Workbook: differential, pregnancy test and calculated results are never required", () =>
        {
            foreach (var test in new[] { "Neutrophils", "Segmenters", "Stabs", "Juveniles", "Lymphocytes", "Eosinophils", "Monocytes", "Basophils", "PREGNANCY TEST", "segmenters" })
                Check(!LabResultCompleteness.IsRequired(new LabTestRow { Test = test }), $"Optional row was treated as required: {test}");
            Check(!LabResultCompleteness.IsRequired(new LabTestRow { Test = "Monocytes", IsResultReadOnly = true }), "Calculated results are not typed by the user.");
            Check(LabResultCompleteness.IsRequired(new LabTestRow { Test = "Hemoglobin" }), "A measured result stays required.");
            var hematology = Rows("LABHEMA");
            Find(hematology, "Segmenters").Result = "0.60";
            var missing = LabResultCompleteness.FindMissing(new[] { ("HEMATOLOGY", (IEnumerable<LabTestRow>)hematology) });
            Check(missing.Count == 1 && !missing[0].Tests.Contains("Segmenters") && !missing[0].Tests.Contains("Lymphocytes"),
                "A partially entered differential is left to the existing total-must-equal-1.00 validation.");
        });
        await runner.RunAsync("Workbook: every entry laboratory type is scanned and a fully entered request reports nothing", () =>
        {
            var requests = LaboratoryCategory.EntryOptions
                .Select(category => (category.Name, (IEnumerable<LabTestRow>)category.CreateRows())).ToList();
            foreach (var (_, rows) in requests)
                foreach (var row in rows.Where(LabResultCompleteness.IsRequired)) row.Result = "entered";
            Equal(0, LabResultCompleteness.FindMissing(requests).Count);
            foreach (var (name, rows) in requests)
            {
                var required = rows.First(LabResultCompleteness.IsRequired);
                required.Result = string.Empty;
                var missing = LabResultCompleteness.FindMissing(new[] { (name, rows) });
                Equal(1, missing.Count);
                Equal(name, missing[0].Laboratory);
                Check(missing[0].Tests.Contains(required.Test.Trim()), $"{name} did not report its blank required result.");
                required.Result = "entered";
            }
        });
        Console.WriteLine($"Workbook models: {runner.Passed} passed, {runner.Failed} failed.");
        return runner.Failed == 0 ? 0 : 1;
    }

    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace SpreadsheetDrawing = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Compatibility = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private static readonly XNamespace PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";

    private static LaboratoryWorkbook ReadEditedWorkbook(string fileName, Action<ZipArchive> edit)
    {
        // Mutate only an in-memory copy of the actual bundled template.
        using var memory = new MemoryStream();
        using (var source = new FileStream(Path.Combine(AppContext.BaseDirectory, "Assets", fileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            source.CopyTo(memory);
        memory.Position = 0;
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Update, leaveOpen: true)) edit(archive);
        memory.Position = 0;
        return LaboratoryWorkbook.Read(memory);
    }

    private static void EditXmlPart(ZipArchive archive, string part, Action<XDocument> edit)
    {
        var entry = archive.GetEntry(part) ?? throw new InvalidDataException($"Missing test workbook part: {part}.");
        XDocument document;
        using (var input = entry.Open())
        using (var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 5_000_000 }))
            document = XDocument.Load(reader);
        edit(document);
        entry.Delete();
        using var output = archive.CreateEntry(part).Open();
        document.Save(output);
    }

    private static XElement Relationship(XDocument document, string id) => document.Root!
        .Elements(PackageRelationships + "Relationship").Single(element => (string?)element.Attribute("Id") == id);

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static IReadOnlyList<LabTestRow> Rows(string code) => LaboratoryCategory.All.Single(category => category.Code == code).CreateRows();
    private static LabTestRow Find(IEnumerable<LabTestRow> rows, string test) => rows.Single(row => row.Test == test);
    private static int FindIndex(IEnumerable<LabTestRow> rows, string test) => rows.Select(row => row.Test).ToList().IndexOf(test);
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private static void Equal<T>(T expected, T actual) => Check(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected '{expected}', got '{actual}'.");
}
