namespace EasyHMSAPI.Application.Exceptions
{
    // A correction to a patient's name, age or gender that needs a reason or an admin's approval, or is locked by the ABHA.
    public class PatientChangeException : Exception
    {
        /// <summary>"REASON_REQUIRED", "APPROVAL_REQUIRED", "APPROVAL_DETAILS_REQUIRED" or "ABHA_LOCKED".</summary>
        public string Code { get; }
        public string PatientId { get; init; } = string.Empty;
        public List<string> MajorFields { get; init; } = new();
        public string? OldName { get; init; }
        public string? NewName { get; init; }
        public string? OldAge { get; init; }
        public string? NewAge { get; init; }
        public string? OldSex { get; init; }
        public string? NewSex { get; init; }
        public int VisitCount { get; init; }

        public PatientChangeException(string code, string message) : base(message) { Code = code; }
    }
}
