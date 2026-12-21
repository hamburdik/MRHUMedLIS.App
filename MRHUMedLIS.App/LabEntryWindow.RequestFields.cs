using Microsoft.UI.Xaml.Media.Imaging;
using MRHUMedLIS.App.Models;
using MRHUMedLIS.App.Services;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;

namespace MRHUMedLIS.App;

/// <summary>
/// The wording this workstation chose for the Patient Laboratory Request page. The page is built with its designed
/// wordings, so it reads correctly before the stored names arrive and stays readable if they cannot be read at all.
/// A renamed wording is a display name only: it never reaches a laboratory record, a saved request or a report.
/// </summary>
public sealed partial class LabEntryWindow
{
    private IReadOnlyDictionary<string, string> _requestWording = new Dictionary<string, string>(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, string> _appWording = new Dictionary<string, string>(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, ReportFieldStyle> _appStyles = new Dictionary<string, ReportFieldStyle>(StringComparer.Ordinal);

    /// <summary>What one field prints on this page: the stored wording when the workstation renamed it, otherwise the designed one.</summary>
    private string RequestWording(string key) => RequestFieldCatalog.Effective(key, _requestWording);

    /// <summary>
    /// Reads the stored wordings away from the page's thread and paints them over the form. Nothing here may fail the
    /// page: an unreadable settings row leaves the designed wording standing, because the request still has to be encoded.
    /// </summary>
    private async Task ApplyRequestFieldWordingAsync()
    {
        var actorId = _userId;
        Dictionary<string, string>? stored = null;
        Dictionary<string, string>? application = null;
        try
        {
            stored = await Task.Run(() => RequestFieldSettingsService.ReadAsync(actorId));
        }
        catch (Exception) { /* The page prints the wording it was built with. */ }
        try
        {
            application = await Task.Run(() => AppWordingSettingsService.ReadAsync(actorId));
        }
        catch (Exception) { /* The header prints the name the application ships with. */ }
        Dictionary<string, ReportFieldStyle>? appStyles = null;
        try
        {
            appStyles = await Task.Run(() => AppWordingSettingsService.ReadStylesAsync(actorId));
        }
        catch (Exception) { /* The header prints the typeface the application ships with. */ }
        if (_isClosed) return;
        _requestWording = stored ?? new Dictionary<string, string>(StringComparer.Ordinal);
        _appWording = application ?? new Dictionary<string, string>(StringComparer.Ordinal);
        _appStyles = appStyles ?? new Dictionary<string, ReportFieldStyle>(StringComparer.Ordinal);
        ApplyRequestFieldWording();
        ApplyAppWording();
        await ApplyRequestLogosAsync();
    }

    /// <summary>
    /// The header of this window, which names the role the way this workstation reads it. The tabs and buttons of the
    /// app bar print the text the application ships with. The title bar already carries the same wording, because it
    /// was read while the window was built.
    /// </summary>
    private void ApplyAppWording()
    {
        EntryRoleHeaderText.Text = AppWordingCatalog.Effective("header.entryRole", _appWording);
        WordingStyleApply.To(EntryRoleHeaderText, "header.entryRole", _appStyles);
    }

    private void ApplyRequestFieldWording()
    {
        LetterheadMunicipalityText.Text = RequestWording("letterhead.municipality");
        LetterheadOfficeText.Text = RequestWording("letterhead.office");
        LetterheadClinicText.Text = RequestWording("letterhead.clinic");
        LetterheadAddressText.Text = RequestWording("letterhead.address");
        LetterheadEmailText.Text = RequestWording("letterhead.email");
        LetterheadAccreditationText.Text = RequestWording("letterhead.accreditation");
        RequestEntryTab.Content = RequestWording("page.title");
        LaboratoryTypeBandText.Text = RequestWording("band.laboratoryType");
        PatientInformationBandText.Text = RequestWording("band.patientInformation");
        PatientIdBandText.Text = RequestWording("band.patientId");
        RequestDetailsBandText.Text = RequestWording("band.requestDetails");
        RequestingPhysicianBandText.Text = RequestWording("band.requestingPhysician");
        PatientFirstNameInput.Header = RequestWording("field.firstName");
        PatientLastNameInput.Header = RequestWording("field.lastName");
        PatientMiddleNameInput.Header = RequestWording("field.middleName");
        PatientSuffixInput.Header = RequestWording("field.suffix");
        PatientAddressInput.Header = RequestWording("field.address");
        BarangayInput.Header = RequestWording("field.barangay");
        MunicipalityInput.Header = RequestWording("field.municipality");
        DateOfBirthInput.Header = RequestWording("field.dateOfBirth");
        AgeInput.Header = RequestWording("field.age");
        SexInput.Header = RequestWording("field.gender");
        PregnancyStatusInput.Header = RequestWording("field.pregnancy");
        CivilStatusInput.Header = RequestWording("field.civilStatus");
        ReceivedDateInput.Header = RequestWording("field.received");
        EditLabInput.Header = RequestWording("field.editRows");
        SpecimenTypeInput.Header = RequestWording("field.specimen");
        ResultsToggle.Header = RequestWording("field.resultsToggle");
        TestColumnHeader.Text = RequestWording("column.test");
        SecondaryTestColumnHeader.Text = RequestWording("column.test");
        ReferenceColumnHeader.Text = RequestWording("column.reference");
        SecondaryReferenceColumnHeader.Text = RequestWording("column.reference");
        // The result column carries a different name for the acid-fast workbook, so it is only reworded while it
        // still prints what the page was built with.
        if (ResultColumnHeader.Text == RequestFieldCatalog.Designed("column.result")) ResultColumnHeader.Text = RequestWording("column.result");
        SecondaryResultColumnHeader.Text = RequestWording("column.result");
        RequiredNoteText.Text = RequestWording("note.required");
        PatientIdHint.Text = RequestWording("note.patientId");
        ReceivedNoteText.Text = RequestWording("note.received");
        NoLaboratoryText.Text = RequestWording("note.noLaboratory");
        DraftNoticeText.Text = RequestWording("note.footer");
    }

    /// <summary>
    /// The two logos of the letterhead, taken from the same slots the reports embed, so a seal or a logo that the
    /// clinic replaced on this workstation prints on the request page too. No stored copy means the shipped image.
    /// </summary>
    private async Task ApplyRequestLogosAsync()
    {
        foreach (var (slot, target) in new (string, Microsoft.UI.Xaml.Controls.Image)[]
                 {
                     (ReportLetterhead.MunicipalitySlot, MunicipalitySealImage),
                     (ReportLetterhead.OfficeSlot, LaboratoryLogoImage)
                 })
        {
            byte[]? bytes;
            try { bytes = await Task.Run(() => ReportLetterhead.IsReplaced(slot) ? ReportLetterhead.Load(slot)?.Bytes : null); }
            catch (Exception) { continue; }
            if (_isClosed || bytes is null) continue;
            try
            {
                var bitmap = new BitmapImage();
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);
                await bitmap.SetSourceAsync(stream);
                target.Source = bitmap;
            }
            catch (Exception) { /* An unreadable replacement leaves the shipped image on the page. */ }
        }
    }
}
