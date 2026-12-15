namespace MRHUMedLIS.App.Models;

public sealed class LabRequest
{
    private string _firstName = string.Empty;
    private string _middleName = string.Empty;
    private string _lastName = string.Empty;
    private string _suffix = string.Empty;
    private string _patientAddress = string.Empty;

    public Guid SubmissionId { get; set; } = Guid.NewGuid();
    public string LaboratoryCode { get; set; } = string.Empty;
    public string FirstName
    {
        get => _firstName;
        set => _firstName = PatientTextField.ProperCase(value);
    }
    public string MiddleName
    {
        get => _middleName;
        set => _middleName = PatientTextField.ProperCase(value);
    }
    public string LastName
    {
        get => _lastName;
        set => _lastName = PatientTextField.ProperCase(value);
    }
    public string Suffix
    {
        get => _suffix;
        set => _suffix = PatientTextField.ProperCase(value, isSuffix: true);
    }
    public string PatientName => PatientTextField.ComposeName(FirstName, MiddleName, LastName, Suffix);
    public string PatientAddress
    {
        get => _patientAddress;
        set => _patientAddress = PatientTextField.ProperCase(value);
    }
    public DateTime DateOfBirth { get; set; }
    public string Sex { get; set; } = string.Empty;
    public string PregnancyStatus { get; set; } = string.Empty;
    public string CivilStatus { get; set; } = string.Empty;
    public string PhysicianId { get; set; } = string.Empty;
    public DateTime DateTimeReceived { get; set; }
    public string Specimen { get; set; } = string.Empty;
    public int CreatedByUserId { get; set; }
    public List<LabTestRow> Results { get; set; } = new();

    public string? Validate()
    {
        if (SubmissionId == Guid.Empty) return "A valid submission identifier is required.";
        if (!LaboratoryCategory.All.Any(category => category.Code == LaboratoryCode))
            return "Please select a supported laboratory request.";
        if (CreatedByUserId <= 0) return "A valid creating account is required.";
        if (string.IsNullOrWhiteSpace(FirstName) || string.IsNullOrWhiteSpace(LastName) ||
            string.IsNullOrWhiteSpace(PatientAddress) || string.IsNullOrWhiteSpace(PhysicianId) ||
            string.IsNullOrWhiteSpace(Specimen))
            return "Please fill in the first name, last name, address, requesting physician, and specimen.";
        if (FirstName.Length > 50 || (MiddleName?.Length ?? 0) > 50 || LastName.Length > 50 ||
            (Suffix?.Length ?? 0) > 20 || PatientAddress.Length > 500 || PhysicianId.Length > 50)
            return "Name parts may contain up to 50 characters, suffix up to 20, requesting physician up to 50, and address up to 500.";
        if (DateOfBirth == default || DateOfBirth.Date > DateTime.Today)
            return "Please select a date of birth that is not in the future.";
        if (Sex is not ("Male" or "Female")) return "Please select the patient's sex.";
        if (PregnancyStatus is not ("" or "Pregnant" or "Not pregnant" or "Unknown")) return "Select a valid pregnancy status.";
        if (Sex != "Female" && PregnancyStatus.Length > 0) return "Pregnancy status is available only when Gender is Female.";
        if (CivilStatus is not ("Single" or "Married" or "Widowed" or "Separated" or "Divorced"))
            return "Please select the patient's civil status.";
        if (DateTimeReceived == default)
            return "Please select the date and time received.";
        if (Results is null || Results.Count is < 1 or > 100)
            return "Enter between 1 and 100 test rows.";
        foreach (var row in Results)
        {
            if (row is null) return "A test row is missing.";
            if (row.Validate() is { } error) return error;
        }
        if (HematologyDifferential.AppliesTo(LaboratoryCode) && HematologyDifferential.Validate(Results) is { } differentialError)
            return differentialError;
        return null;
    }
}
