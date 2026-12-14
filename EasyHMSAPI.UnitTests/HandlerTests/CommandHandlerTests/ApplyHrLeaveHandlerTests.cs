using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    [TestFixture]
    public class ApplyHrLeaveHandlerTests
    {
        private AppDbContext _context = null!;
        private Guid _hospital;
        private Guid _hr;
        private HrEmployee _nurse = null!;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _hospital = Guid.NewGuid();
            _hr = HrAuthSeed.SeedMember(_context, _hospital, "hr.manage_leaves");
            _nurse = new HrEmployee
            {
                HrEmployeeId = Guid.NewGuid(), HospitalId = _hospital, EmployeeCode = "EMP-1", FirstName = "Rekha", LastName = "Kumari",
                Gender = "Female", DateOfBirth = new DateOnly(1994, 5, 2), ContactNumber = "9811111111", EmploymentType = "FULL_TIME_SALARIED",
                DepartmentId = Guid.NewGuid(), Designation = "Staff Nurse", DateOfJoining = new DateOnly(2026, 1, 1), PanNumber = "PQRST6789K",
                PayrollTrack = "TRACK_A_SALARIED", IsActive = true, Status = "ACTIVE",
            };
            _context.HrEmployee.Add(_nurse);
            // 14 Nov 2026 (a Saturday) is a declared holiday; Sundays are the default weekly off.
            _context.Set<HrHoliday>().Add(new HrHoliday { HrHolidayId = Guid.NewGuid(), HospitalId = _hospital, HolidayDate = new DateOnly(2026, 11, 14), Name = "Holiday" });
            _context.SaveChanges();
        }

        private ApplyHrLeaveRequestModel Leave(string type, DateOnly from, DateOnly to, bool half = false, Guid? caller = null) => new()
        {
            HospitalId = _hospital, HrEmployeeId = _nurse.HrEmployeeId, LeaveType = type, StartDate = from, EndDate = to,
            IsHalfDay = half, Reason = "Family function", CallerUserId = caller ?? _hr,
        };

        private Task<EasyHMSAPI.Application.ResponseModels.CommandResponseModels.ApplyHrLeaveResponseModel> Apply(ApplyHrLeaveRequestModel r)
            => new ApplyHrLeaveHandler(_context).Handle(r, CancellationToken.None);

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        [Test]
        public async Task AWeekOfLeave_CountsOnlyWorkingDays_AndWaitsForApproval()
        {
            // Thu 12 to Mon 16 Nov: 14th is a holiday and 15th a Sunday, so 3 days.
            var result = await Apply(Leave("CASUAL", new DateOnly(2026, 11, 12), new DateOnly(2026, 11, 16)));

            Assert.That(result.Success, Is.True, result.Message);
            Assert.That(result.TotalDays, Is.EqualTo(3m));
            Assert.That(result.BalanceAfter, Is.EqualTo(9m));
            var saved = _context.HrLeaveRequest.Single();
            Assert.That(saved.Status, Is.EqualTo("PENDING"));
            Assert.That(saved.TotalDays, Is.EqualTo(3m));
        }

        [Test]
        public async Task PendingRequestsCountAgainstTheBalance()
        {
            Assert.That((await Apply(Leave("CME", new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 5)))).Success, Is.True);

            var second = await Apply(Leave("CME", new DateOnly(2026, 11, 9), new DateOnly(2026, 11, 10)));

            Assert.That(second.Success, Is.False);
            Assert.That(second.Message, Does.Contain("1 day(s) left"));
        }

        [Test]
        public async Task OverlappingDates_AHalfDayOverSeveralDays_AndATypeTypo_AreRefused()
        {
            Assert.That((await Apply(Leave("SICK", new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 3)))).Success, Is.True);

            Assert.That((await Apply(Leave("CASUAL", new DateOnly(2026, 11, 3), new DateOnly(2026, 11, 4)))).Message, Does.Contain("overlap"));
            Assert.That((await Apply(Leave("CASUAL", new DateOnly(2026, 11, 9), new DateOnly(2026, 11, 10), half: true))).Success, Is.False);
            Assert.That((await Apply(Leave("ANNUAL", new DateOnly(2026, 11, 9), new DateOnly(2026, 11, 9)))).Success, Is.False);
        }

        [Test]
        public async Task OnlyWeeklyOffsAndHolidays_OrAcrossTheYearEnd_IsRefused()
        {
            var offOnly = await Apply(Leave("CASUAL", new DateOnly(2026, 11, 14), new DateOnly(2026, 11, 15)));
            Assert.That(offOnly.Success, Is.False);
            Assert.That(offOnly.Message, Does.Contain("weekly off or a holiday"));

            Assert.That((await Apply(Leave("CASUAL", new DateOnly(2026, 12, 30), new DateOnly(2027, 1, 2)))).Message, Does.Contain("31 December"));
        }

        [Test]
        public async Task AHalfDay_CountsHalf_AndMaternityIsNotLimitedByAQuota()
        {
            var half = await Apply(Leave("CASUAL", new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 2), half: true));
            Assert.That(half.TotalDays, Is.EqualTo(0.5m));

            var maternity = await Apply(Leave("MATERNITY", new DateOnly(2026, 11, 9), new DateOnly(2026, 11, 30)));
            Assert.That(maternity.Success, Is.True, maternity.Message);
        }

        [Test]
        public async Task SomeoneWithoutLeaveOrStaffPermission_IsForbidden()
        {
            var plain = HrAuthSeed.SeedMember(_context, _hospital);
            var result = await Apply(Leave("CASUAL", new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 2), caller: plain));
            Assert.That(result.Forbidden, Is.True);
            Assert.That(_context.HrLeaveRequest.Any(), Is.False);
        }
    }
}
