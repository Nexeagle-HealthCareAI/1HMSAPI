using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    [ExcludeFromCodeCoverage]
    public class GetSignupPracticeOptionsResponseModel
    {
        public List<SignupDepartmentOption> Departments { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class SignupDepartmentOption
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public List<SignupSpecialityOption> Specialities { get; set; } = new();
    }

    [ExcludeFromCodeCoverage]
    public class SignupSpecialityOption
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }
}
