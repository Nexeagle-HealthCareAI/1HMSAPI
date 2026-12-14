using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Common;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>
    /// The HR access model: the Admin doctor is head of HR and gives HR managers their switches; everyone
    /// applies for their own leave; staff leave goes to HR managers, theirs to the Admin doctor, and the
    /// Admin doctor's own is recorded.
    /// </summary>
    [TestFixture]
    public class HrAccessAndMyHrTests
    {
        private AppDbContext _context = null!;
        private Guid _hospital;
        private Guid _head;      // Admin doctor
        private Guid _sunita;    // will be made HR manager
        private Guid _neha;      // staff nurse
        private HrEmployee _nehaRecord = null!;
        private HrEmployee _sunitaRecord = null!;
        private HrEmployee _headRecord = null!;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _hospital = Guid.NewGuid();

            _head = Person("Dr Imran Akbari", "9800000001");
            var headRole = new Role { RoleID = Guid.NewGuid(), HospitalID = _hospital, RoleName = "AdminDoctor" };
            _context.Roles.Add(headRole);
            foreach (var k in HrAccess.ManagerKeys.Append(HrAccess.Dashboard))
                _context.RolePermissions.Add(new RolePermission { RoleID = headRole.RoleID, PermissionKey = k, IsAllowed = true });
            _context.UserRoles.Add(new UserRole { UserID = _head, RoleID = headRole.RoleID });

            _sunita = Person("Sunita Kumari", "9800000002");
            _neha = Person("Neha Tirkey", "+91 98000 00003");

            _headRecord = Staff("Imran", "Akbari", "9800000001", _head);
            _sunitaRecord = Staff("Sunita", "Kumari", "9800000002", _sunita);
            // Neha's record is not linked yet; her login has the same mobile number.
            _nehaRecord = Staff("Neha", "Tirkey", "98000-00003", null);
            _context.SaveChanges();
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        private Guid Person(string name, string mobile)
        {
            var id = Guid.NewGuid();
            _context.Users.Add(new User { UserID = id, MobileNumber = mobile, UserStatusId = 1 });
            _context.UserProfiles.Add(new UserProfile { UserProfileID = Guid.NewGuid(), UserID = id, FullName = name, UserStatusId = 1 });
            _context.HospitalUsers.Add(new HospitalUser { HospitalUserID = Guid.NewGuid(), HospitalID = _hospital, UserID = id });
            return id;
        }

        private HrEmployee Staff(string first, string last, string phone, Guid? userId)
        {
            var e = new HrEmployee
            {
                HrEmployeeId = Guid.NewGuid(), HospitalId = _hospital, EmployeeCode = "E-" + first, FirstName = first, LastName = last,
                Gender = "Female", ContactNumber = phone, EmploymentType = "FULL_TIME_SALARIED", DepartmentId = Guid.NewGuid(),
                Designation = "Staff", DateOfJoining = new DateOnly(2025, 1, 1), PanNumber = "", PayrollTrack = "TRACK_A_SALARIED",
                IsActive = true, Status = "ACTIVE", UserId = userId,
            };
            _context.HrEmployee.Add(e);
            return e;
        }

        private Task<EasyHMSAPI.Application.ResponseModels.QueryResponseModels.GetHrAccessResponseModel> SetAccess(Guid caller, Guid target, params string[] keys)
            => new SetHrAccessHandler(_context).Handle(new SetHrAccessRequestModel { HospitalId = _hospital, CallerUserId = caller, TargetUserId = target, Keys = keys.ToList() }, CancellationToken.None);

        private Task<EasyHMSAPI.Application.ResponseModels.CommandResponseModels.ApplyHrLeaveResponseModel> ApplyMine(Guid caller, DateOnly from, DateOnly to)
            => new ApplyHrLeaveHandler(_context).Handle(new ApplyHrLeaveRequestModel
            {
                HospitalId = _hospital, LeaveType = "CASUAL", StartDate = from, EndDate = to, Reason = "Family", CallerUserId = caller, SelfService = true,
            }, CancellationToken.None);

        private Task<EasyHMSAPI.Application.ResponseModels.CommandResponseModels.DecideHrLeaveResponseModel> Decide(Guid caller, Guid leaveId, string status = "APPROVED")
            => new DecideHrLeaveHandler(_context).Handle(new DecideHrLeaveRequestModel { LeaveId = leaveId, Status = status, ApprovedByUserId = caller }, CancellationToken.None);

        [Test]
        public async Task TheAdminDoctor_GivesAnHrManagerTheirSwitches_AndCanTakeThemAway()
        {
            var result = await SetAccess(_head, _sunita, HrAccess.ApproveLeave, HrAccess.Roster);

            Assert.That(result.Success, Is.True, result.Message);
            var keys = await HrAccess.KeysAtHospitalAsync(_context, _sunita, _hospital, CancellationToken.None);
            Assert.That(keys, Is.EquivalentTo(new[] { HrAccess.ApproveLeave, HrAccess.Roster, HrAccess.Dashboard }));
            var row = result.People.Single(p => p.UserId == _sunita);
            Assert.That(row.IsManager, Is.True);
            Assert.That(row.Keys, Is.EqualTo(new[] { HrAccess.ApproveLeave, HrAccess.Roster }));
            Assert.That(result.People.Single(p => p.UserId == _head).IsHead, Is.True);

            await SetAccess(_head, _sunita);
            Assert.That(await HrAccess.KeysAtHospitalAsync(_context, _sunita, _hospital, CancellationToken.None), Is.Empty);
            Assert.That(_context.Roles.Any(r => r.Description == HrAccess.RoleMarker(_sunita)), Is.False);
        }

        [Test]
        public async Task OnlyTheAdminDoctor_ChangesAccess_AndNotForThemselves()
        {
            await SetAccess(_head, _sunita, HrAccess.Staff);

            var bySunita = await SetAccess(_sunita, _neha, HrAccess.ApproveLeave);
            Assert.That(bySunita.Forbidden, Is.True);

            var self = await SetAccess(_head, _head, HrAccess.Staff);
            Assert.That(self.Success, Is.False);

            var unknown = await SetAccess(_head, _neha, "admin_panel");
            Assert.That(unknown.Success, Is.False);
            Assert.That(await HrAccess.KeysAtHospitalAsync(_context, _neha, _hospital, CancellationToken.None), Is.Empty);
        }

        [Test]
        public async Task StaffApplyForTheirOwnLeave_AndAnHrManagerApprovesIt()
        {
            await SetAccess(_head, _sunita, HrAccess.ApproveLeave);

            var applied = await ApplyMine(_neha, new DateOnly(2026, 12, 9), new DateOnly(2026, 12, 10));
            Assert.That(applied.Success, Is.True, applied.Message);
            Assert.That(applied.Status, Is.EqualTo("PENDING"));
            Assert.That(applied.ApproverText, Does.Contain("Sunita Kumari"));
            // Her login was linked to her staff record by its mobile number.
            Assert.That(_context.HrEmployee.Find(_nehaRecord.HrEmployeeId)!.UserId, Is.EqualTo(_neha));

            var ownDecision = await Decide(_neha, applied.LeaveId!.Value);
            Assert.That(ownDecision.Success, Is.False);

            var decided = await Decide(_sunita, applied.LeaveId!.Value);
            Assert.That(decided.Success, Is.True, decided.Message);
        }

        [Test]
        public async Task AnHrManagersLeave_GoesToTheAdminDoctor_NotToAnotherManager()
        {
            await SetAccess(_head, _sunita, HrAccess.ApproveLeave);
            var other = Person("Ravi Ekka", "9800000009");
            _context.SaveChanges();
            await SetAccess(_head, other, HrAccess.ApproveLeave);

            var applied = await ApplyMine(_sunita, new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 22));
            Assert.That(applied.ApproverText, Does.Contain("Admin doctor"));

            var byOtherManager = await Decide(other, applied.LeaveId!.Value);
            Assert.That(byOtherManager.Success, Is.False);
            Assert.That(byOtherManager.Message, Does.Contain("Admin doctor"));

            var byHead = await Decide(_head, applied.LeaveId!.Value);
            Assert.That(byHead.Success, Is.True, byHead.Message);
        }

        [Test]
        public async Task TheAdminDoctorsOwnLeave_IsRecordedStraightAway()
        {
            var applied = await ApplyMine(_head, new DateOnly(2026, 12, 28), new DateOnly(2026, 12, 29));

            Assert.That(applied.Success, Is.True, applied.Message);
            Assert.That(applied.Status, Is.EqualTo("APPROVED"));
            Assert.That(_context.HrLeaveRequest.Single().Status, Is.EqualTo("APPROVED"));
            Assert.That(_context.HrLeaveBalance.Single(b => b.HrEmployeeId == _headRecord.HrEmployeeId).CasualLeaveUsed, Is.EqualTo(2m));
        }

        [Test]
        public async Task MyHrPage_ShowsLeaveLeft_TheMonth_AndWhoDecides()
        {
            await SetAccess(_head, _sunita, HrAccess.ApproveLeave);
            await ApplyMine(_neha, new DateOnly(2026, 12, 9), new DateOnly(2026, 12, 10));

            var page = await new GetMyHrHandler(_context).Handle(new GetMyHrRequestModel
            {
                HospitalId = _hospital, CallerUserId = _neha, Year = 2026, Month = 12, Today = new DateOnly(2026, 12, 7),
            }, CancellationToken.None);

            Assert.That(page.Linked, Is.True);
            Assert.That(page.Name, Is.EqualTo("Neha Tirkey"));
            var casual = page.Balances.Single(b => b.LeaveType == "CASUAL");
            Assert.That(casual.Pending, Is.EqualTo(2m));
            Assert.That(page.Requests.Single().CanDecide, Is.False);
            Assert.That(page.Days, Has.Count.EqualTo(31));
            Assert.That(page.Days.Single(d => d.Date == new DateOnly(2026, 12, 6)).Status, Is.EqualTo("WEEKLY_OFF"));
            Assert.That(page.ApproverText, Does.Contain("Sunita Kumari"));
        }

        [Test]
        public async Task SomeoneWithoutAStaffRecord_IsToldToAskHr()
        {
            var visitor = Person("Locum", "9811112222");
            _context.SaveChanges();

            var page = await new GetMyHrHandler(_context).Handle(new GetMyHrRequestModel { HospitalId = _hospital, CallerUserId = visitor }, CancellationToken.None);
            Assert.That(page.Linked, Is.False);

            var applied = await ApplyMine(visitor, new DateOnly(2026, 12, 9), new DateOnly(2026, 12, 9));
            Assert.That(applied.NotFound, Is.True);
        }

        [Test]
        public async Task StaffCanWithdrawTheirOwnWaitingRequest_ButNotSomeoneElses()
        {
            var applied = await ApplyMine(_neha, new DateOnly(2026, 12, 9), new DateOnly(2026, 12, 9));

            var bySunita = await new CancelMyHrLeaveHandler(_context).Handle(new CancelMyHrLeaveRequestModel { LeaveId = applied.LeaveId!.Value, CallerUserId = _sunita }, CancellationToken.None);
            Assert.That(bySunita.Success, Is.False);

            var mine = await new CancelMyHrLeaveHandler(_context).Handle(new CancelMyHrLeaveRequestModel { LeaveId = applied.LeaveId!.Value, CallerUserId = _neha }, CancellationToken.None);
            Assert.That(mine.Success, Is.True);
            Assert.That(_context.HrLeaveRequest.Single().Status, Is.EqualTo("CANCELLED"));
        }

        [Test]
        public async Task SalariesAreHidden_FromHrManagersWithoutThatSwitch()
        {
            await SetAccess(_head, _sunita, HrAccess.Staff);
            Assert.That(await HrSalaryVisibility.CanSeeAsync(_context, _sunita, _hospital, CancellationToken.None), Is.False);

            await SetAccess(_head, _sunita, HrAccess.Staff, HrAccess.Salaries);
            Assert.That(await HrSalaryVisibility.CanSeeAsync(_context, _sunita, _hospital, CancellationToken.None), Is.True);
            Assert.That(await HrSalaryVisibility.CanSeeAsync(_context, _head, _hospital, CancellationToken.None), Is.True);
        }

        [Test]
        public async Task AnHrManagersLeave_EnteredByHr_StillGoesToTheAdminDoctor()
        {
            // Sunita's record has no login yet; HR enters her leave. Her login is found by her mobile.
            await SetAccess(_head, _sunita, HrAccess.ApproveLeave);
            _sunitaRecord.UserId = null;
            _context.SaveChanges();

            var entered = await new ApplyHrLeaveHandler(_context).Handle(new ApplyHrLeaveRequestModel
            {
                HospitalId = _hospital, HrEmployeeId = _sunitaRecord.HrEmployeeId, LeaveType = "CASUAL",
                StartDate = new DateOnly(2026, 12, 21), EndDate = new DateOnly(2026, 12, 21), Reason = "Family", CallerUserId = _head,
            }, CancellationToken.None);

            Assert.That(entered.Success, Is.True, entered.Message);
            Assert.That(entered.ApproverText, Does.Contain("Admin doctor"));
            Assert.That(_context.HrEmployee.Find(_sunitaRecord.HrEmployeeId)!.UserId, Is.EqualTo(_sunita));
        }
    }
}
