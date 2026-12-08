using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using MediatR;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.RequestModels.QueryRequestModels
{
    /// <summary>GET auth/signup/practice-options: departments and specialities for sign-up Step 1.</summary>
    [ExcludeFromCodeCoverage]
    public class GetSignupPracticeOptionsRequestModel : IRequest<GetSignupPracticeOptionsResponseModel>
    {
    }
}
