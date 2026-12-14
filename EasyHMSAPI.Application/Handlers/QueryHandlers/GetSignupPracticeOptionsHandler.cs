using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Domain.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    /// <summary>
    /// The same shared Departments and Specializations the doctor profile uses, for a visitor who has no account yet.
    /// This is anonymous, so it returns the standard rows only: nothing owned by a hospital, and nothing a user typed.
    /// </summary>
    public class GetSignupPracticeOptionsHandler : IRequestHandler<GetSignupPracticeOptionsRequestModel, GetSignupPracticeOptionsResponseModel>
    {
        private readonly AppDbContext _context;

        public GetSignupPracticeOptionsHandler(AppDbContext context)
        {
            _context = context;
        }

        public async Task<GetSignupPracticeOptionsResponseModel> Handle(GetSignupPracticeOptionsRequestModel request, CancellationToken cancellationToken)
        {
            var departments = await _context.Departments.AsNoTracking()
                .Where(d => d.HospitalID == null && d.CreatedByUserID == null && d.IsActive)
                .OrderBy(d => d.Name)
                .Select(d => new SignupDepartmentOption { Id = d.DepartmentID, Name = d.Name })
                .ToListAsync(cancellationToken);

            var specialities = await _context.Specializations.AsNoTracking()
                .Where(s => s.HospitalID == null && s.CreatedByUserID == null && s.IsActive)
                .OrderBy(s => s.Name)
                .Select(s => new { s.SpecializationID, s.DepartmentID, s.Name })
                .ToListAsync(cancellationToken);

            var byDepartment = specialities.ToLookup(s => s.DepartmentID);
            foreach (var department in departments)
            {
                department.Specialities = byDepartment[department.Id]
                    .Select(s => new SignupSpecialityOption { Id = s.SpecializationID, Name = s.Name })
                    .ToList();
            }

            return new GetSignupPracticeOptionsResponseModel { Departments = departments };
        }
    }
}
