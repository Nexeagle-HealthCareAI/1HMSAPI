using EasyHMSAPI.Application.Common;
using Microsoft.Extensions.Configuration;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Domain.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    public class GetHrEmployeesHandler : IRequestHandler<GetHrEmployeesRequestModel, GetHrEmployeesResponseModel>
    {
        private readonly AppDbContext _context;
        private readonly IBlobStorageService? _storage;
        private readonly string _photoContainer;

        public GetHrEmployeesHandler(AppDbContext context, IBlobStorageService? storage = null, IConfiguration? configuration = null)
        {
            _context = context;
            _storage = storage;
            _photoContainer = configuration != null ? HrStaffFiles.PhotoContainer(configuration) : "hrphotos";
        }

        public async Task<GetHrEmployeesResponseModel> Handle(GetHrEmployeesRequestModel request, CancellationToken cancellationToken)
        {
            var todayIst = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));
            var query = _context.HrEmployee
                .Include(e => e.Department)
                .Where(e => e.HospitalId == request.HospitalId);

            if (!string.IsNullOrEmpty(request.DepartmentId) && Guid.TryParse(request.DepartmentId, out Guid deptId))
            {
                query = query.Where(e => e.DepartmentId == deptId);
            }

            if (!string.IsNullOrEmpty(request.EmploymentType))
            {
                query = query.Where(e => e.EmploymentType == request.EmploymentType);
            }

            var totalCount = await query.CountAsync(cancellationToken);

            var employees = await query
                .OrderByDescending(e => e.CreatedAt)
                .Skip((request.PageNumber - 1) * request.PageSize)
                .Take(request.PageSize)
                .Select(e => new HrEmployeeDto
                {
                    HrEmployeeId = e.HrEmployeeId,
                    EmployeeCode = e.EmployeeCode,
                    FirstName = e.FirstName,
                    LastName = e.LastName,
                    Gender = e.Gender,
                    ContactNumber = e.ContactNumber,
                    Email = e.Email,
                    EmploymentType = e.EmploymentType,
                    Designation = e.Designation,
                    DepartmentName = e.Department != null ? e.Department.Name : "N/A",
                    DateOfJoining = e.DateOfJoining,
                    Status = e.Status,
                    HospitalId = e.HospitalId,
                    DateOfBirth = e.DateOfBirth,
                    BloodGroup = e.BloodGroup,
                    DepartmentId = e.DepartmentId,
                    ReportingManagerId = e.ReportingManagerId,
                    ProbationEndDate = e.ProbationEndDate,
                    PayrollTrack = e.PayrollTrack,
                    IsActive = e.IsActive,
                    HasLogin = e.UserId != null,
                    CreatedAt = e.CreatedAt,
                    PanNumber = e.PanNumber,
                    PhotoUrl = e.PhotoObjectUrl,
                    BankName = e.BankName,
                    BankAccountNumber = e.BankAccountNumber,
                    HasSalaryStructure = _context.HrSalaryStructure.Any(s => s.HrEmployeeId == e.HrEmployeeId),
                    // Today's salary; a later-dated revision is not today's pay (a new joiner's first one is).
                    MonthlyGross = _context.HrSalaryStructure.Where(s => s.HrEmployeeId == e.HrEmployeeId && s.EffectiveFrom <= todayIst)
                        .OrderByDescending(s => s.EffectiveFrom).Select(s => (decimal?)s.MonthlyGrossCtc).FirstOrDefault()
                        ?? _context.HrSalaryStructure.Where(s => s.HrEmployeeId == e.HrEmployeeId)
                            .OrderBy(s => s.EffectiveFrom).Select(s => (decimal?)s.MonthlyGrossCtc).FirstOrDefault(),
                    NextLicenceExpiry = _context.HrEmployeeCredential.Where(c => c.HrEmployeeId == e.HrEmployeeId)
                        .OrderBy(c => c.LicenseValidUntil).Select(c => (DateOnly?)c.LicenseValidUntil).FirstOrDefault()
                })
                .ToListAsync(cancellationToken);

            // Pay is shown only to those allowed to see salaries (and the Admin doctor).
            var showSalary = await HrSalaryVisibility.CanSeeAsync(_context, request.LoggedInUserId, request.HospitalId, cancellationToken);
            var loginMobiles = await MyHrLink.LoginMobilesAsync(_context, request.HospitalId, cancellationToken);
            foreach (var row in employees)
            {
                if (!row.HasLogin && MyHrLink.Last10(row.ContactNumber) is { } mobile) row.HasLogin = loginMobiles.Contains(mobile);
                if (!showSalary) row.MonthlyGross = null;
                row.PanNumber = HrMasking.Mask(row.PanNumber);
                row.BankAccountNumber = HrMasking.Mask(row.BankAccountNumber);
                if (row.PhotoUrl != null)
                    row.PhotoUrl = await HrStaffPhotos.FreshUrlAsync(_storage, _photoContainer, row.HrEmployeeId, row.PhotoUrl, cancellationToken);
            }

            return new GetHrEmployeesResponseModel
            {
                Success = true,
                Message = "Employees retrieved successfully",
                Employees = employees,
                TotalCount = totalCount,
                PageNumber = request.PageNumber,
                PageSize = request.PageSize
            };
        }
    }
}
