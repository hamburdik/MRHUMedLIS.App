namespace MSHCMedLIS.App.Models;

public sealed record SavedLabRequest(int EntryId, string PatientId, long SerialNumber);
