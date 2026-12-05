using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Domain.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EasyHMSAPI.Application.Handlers.QueryHandlers
{
    public class GetLicenseExpiryAlertsHandler : IRequestHandler<GetLicenseExpiryAlertsRequestModel, GetLicenseExpiryAlertsResponseModel>
    {
        private readonly AppDbContext _context;

        public GetLicenseExpiryAlertsHandler(AppDbContext context)
        {
            _context = context;
        }

        public async Task<GetLicenseExpiryAlertsResponseModel> Handle(GetLicenseExpiryAlertsRequestModel request, CancellationToken cancellationToken)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));

            var credentials = await _context.HrEmployeeCredential
                .Include(c => c.HrEmployee)
                .Where(c => c.HrEmployee.HospitalId == request.HospitalId && c.HrEmployee.IsActive && c.HrEmployee.Status != "INACTIVE")
                .ToListAsync(cancellationToken);

            var alerts = Collect(credentials, today, 60).Select(a => a.Alert).ToList();

            return new GetLicenseExpiryAlertsResponseModel
            {
                Success = true,
                Message = "Alerts retrieved",
                Alerts = alerts.OrderBy(a => a.DaysLeft).ToList()
            };
        }

        /// <summary>
        /// Every registration and life-support certificate (BLS, ACLS, PALS) expiring within
        /// <paramref name="windowDays"/> or already expired. The HR overview uses the same list with a
        /// 30-day window, so its count matches the License Alerts tab.
        /// </summary>
        public static List<(LicenseAlertDto Alert, DateOnly Expiry)> Collect(IEnumerable<HrEmployeeCredential> credentials, DateOnly today, int windowDays)
        {
            var result = new List<(LicenseAlertDto, DateOnly)>();
            foreach (var cred in credentials)
            {
                var name = $"{cred.HrEmployee.FirstName} {cred.HrEmployee.LastName}".Trim();
                void Add(string document, DateOnly? expiry)
                {
                    if (expiry is not DateOnly e) return;
                    var days = e.DayNumber - today.DayNumber;
                    if (days > windowDays) return;
                    result.Add((new LicenseAlertDto
                    {
                        HrEmployeeId = cred.HrEmployeeId,
                        EmployeeName = name,
                        Designation = cred.HrEmployee.Designation,
                        DocumentName = document,
                        ExpiryDate = e.ToString("MMM dd, yyyy"),
                        DaysLeft = days,
                        Severity = Severity(days),
                    }, e));
                }
                Add($"{cred.CouncilName} Registration", cred.LicenseValidUntil);
                Add("BLS Certification", cred.BlsExpiryDate);
                Add("ACLS Certification", cred.AclsExpiryDate);
                Add("PALS Certification", cred.PalsExpiryDate);
            }
            return result.OrderBy(r => r.Item1.DaysLeft).ToList();
        }

        public static string Severity(int daysLeft)
        {
            if (daysLeft <= 7) return "CRITICAL";
            if (daysLeft <= 30) return "HIGH";
            return "MEDIUM";
        }

        private string DetermineSeverity(int daysLeft)
        {
            if (daysLeft <= 7) return "CRITICAL";
            if (daysLeft <= 30) return "HIGH";
            return "MEDIUM";
        }
    }
}
