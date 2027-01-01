using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.CommandResponseModels
{
    [ExcludeFromCodeCoverage]
    public class GiveStaffLoginsResponseModel
    {
        public bool Success { get; set; }
        public bool Forbidden { get; set; }
        public string? Message { get; set; }
        public List<StaffLoginResultDto> Results { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class StaffLoginResultDto
    {
        public Guid EmployeeId { get; set; }
        public string Name { get; set; } = "";
        /// <summary>The number they sign in with.</summary>
        public string? Mobile { get; set; }
        public bool Done { get; set; }
        /// <summary>Why no login was given.</summary>
        public string? Problem { get; set; }
    }
}
