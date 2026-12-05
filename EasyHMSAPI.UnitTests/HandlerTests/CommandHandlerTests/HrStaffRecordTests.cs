using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
    /// Staff records after creation (HR Suite, Dec 2026): before this nothing in the API could set a salary,
    /// edit a staff member or record a credential, vaccination or needle-stick, so salaried payroll had
    /// nothing to calculate from and License Alerts stayed empty.
    /// </summary>
    [TestFixture]
    public class HrStaffRecordTests
    {
        private AppDbContext _context = null!;
        private Guid _hospitalA, _hospitalB, _departmentId;
        private HrEmployee _nurseA = null!, _nurseB = null!;
        private Guid _hrManagerA;   // staff records only
        private Guid _payrollA;     // staff records and payroll
        private Guid _managerB;     // everything, but at hospital B
        private Guid _viewerA;      // dashboard only

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _hospitalA = Guid.NewGuid();
            _hospitalB = Guid.NewGuid();
            _departmentId = Guid.NewGuid();
            foreach (var (id, name) in new[] { (_hospitalA, "Hospital A"), (_hospitalB, "Hospital B") })
                _context.Hospitals.Add(new Hospital
                {
                    HospitalID = id, Name = name, Email = "e@m.com", Type = "General", RegistrationNumber = "REG-" + id.ToString()[..6],
                    Contact = "1234567890", Location = "L", City = "C", State = "S", Country = "IN", Pincode = "123456", CreatedByUserID = Guid.NewGuid(),
                });
            _context.Departments.Add(new Department { DepartmentID = _departmentId, Name = "Nursing" });
            _nurseA = Employee(_hospitalA, "Asha");
            _nurseB = Employee(_hospitalB, "Bikram");
            _context.HrEmployee.AddRange(_nurseA, _nurseB);
            _context.SaveChanges();

            _hrManagerA = HrAuthSeed.SeedMember(_context, _hospitalA, "hr.manage_employees");
            _payrollA = HrAuthSeed.SeedMember(_context, _hospitalA, "hr.manage_employees", "hr.manage_payroll");
            _managerB = HrAuthSeed.SeedMember(_context, _hospitalB, "hr.manage_employees", "hr.manage_payroll");
            _viewerA = HrAuthSeed.SeedMember(_context, _hospitalA, "hr.view_dashboard");
            foreach (var u in new[] { _hrManagerA, _payrollA })
                if (!_context.Users.Any(x => x.UserID == u)) _context.Users.Add(new User { UserID = u, MobileNumber = "9" + u.ToString("N")[..9], UserStatusId = 1 });
            _context.SaveChanges();
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context?.Dispose();
        }

        // ─── Salary ──────────────────────────────────────────────────────────

        [Test]
        public async Task SettingASalary_LeavesExactlyOneActiveStructure_AndKeepsTheOldOneAsHistory()
        {
            var handler = new SetHrSalaryStructureHandler(_context);
            var first = await handler.Handle(Salary(_payrollA, _nurseA, basic: 20000m, hra: 8000m), CancellationToken.None);
            var second = await handler.Handle(Salary(_payrollA, _nurseA, basic: 22000m, hra: 8800m), CancellationToken.None);

            Assert.That(first.Success && second.Success, Is.True, second.Message);
            var rows = _context.HrSalaryStructure.Where(s => s.HrEmployeeId == _nurseA.HrEmployeeId).ToList();
            Assert.That(rows, Has.Count.EqualTo(2));
            var active = rows.Single(s => s.IsActive);
            Assert.That(active.BasicSalary, Is.EqualTo(22000m));
            Assert.That(active.MonthlyGrossCtc, Is.EqualTo(22000m + 8800m + 1000m), "gross is the sum of the components");
        }

        [Test]
        public async Task SettingASalary_NeedsPayrollPermission_AtThatHospital()
        {
            var handler = new SetHrSalaryStructureHandler(_context);

            var hrOnly = await handler.Handle(Salary(_hrManagerA, _nurseA, 20000m, 8000m), CancellationToken.None);
            var otherHospital = await handler.Handle(Salary(_managerB, _nurseA, 20000m, 8000m), CancellationToken.None);

            Assert.That(hrOnly.Forbidden, Is.True);
            Assert.That(otherHospital.Forbidden, Is.True, "a manager at B holds no permission at A");
            Assert.That(_context.HrSalaryStructure.Any(), Is.False);
        }

        [Test]
        public async Task ASalaryForAnotherHospitalsEmployee_IsNotFound()
        {
            var request = Salary(_payrollA, _nurseB, 20000m, 8000m); // claims hospital A, names B's employee
            var result = await new SetHrSalaryStructureHandler(_context).Handle(request, CancellationToken.None);

            Assert.That(result.NotFound, Is.True);
            Assert.That(_context.HrSalaryStructure.Any(), Is.False);
        }

        [Test]
        public async Task AZeroBasicOrAnUnknownRegime_IsRefused()
        {
            var handler = new SetHrSalaryStructureHandler(_context);
            var zero = await handler.Handle(Salary(_payrollA, _nurseA, 0m, 8000m), CancellationToken.None);
            var badRegime = Salary(_payrollA, _nurseA, 20000m, 8000m);
            badRegime.TaxRegime = "FLAT";
            var regime = await handler.Handle(badRegime, CancellationToken.None);

            Assert.That(zero.Success, Is.False);
            Assert.That(regime.Success, Is.False);
            Assert.That(_context.HrSalaryStructure.Any(), Is.False);
        }

        // ─── Profile edit ────────────────────────────────────────────────────

        [Test]
        public async Task EditingAProfile_SavesTheStatutoryFields_AndExitingMakesTheEmployeeInactive()
        {
            var request = Edit(_hrManagerA, _nurseA);
            request.UanNumber = "100200300400";
            request.EsiNumber = "3100123456";
            request.BloodGroup = "B+";
            request.Status = "exited";
            var result = await new UpdateHrEmployeeHandler(_context).Handle(request, CancellationToken.None);

            Assert.That(result.Success, Is.True, result.Message);
            var saved = _context.HrEmployee.Single(e => e.HrEmployeeId == _nurseA.HrEmployeeId);
            Assert.That(saved.UanNumber, Is.EqualTo("100200300400"));
            Assert.That(saved.BloodGroup, Is.EqualTo("B+"));
            Assert.That(saved.Status, Is.EqualTo("EXITED"));
            Assert.That(saved.IsActive, Is.False);
        }

        [Test]
        public async Task LeavingTheBankAccountEmpty_KeepsTheStoredOne()
        {
            _nurseA.BankAccountNumber = "123456789012";
            _context.SaveChanges();
            var request = Edit(_hrManagerA, _nurseA);
            request.BankAccountNumber = "";
            await new UpdateHrEmployeeHandler(_context).Handle(request, CancellationToken.None);

            Assert.That(_context.HrEmployee.Single(e => e.HrEmployeeId == _nurseA.HrEmployeeId).BankAccountNumber, Is.EqualTo("123456789012"));
        }

        [Test]
        public async Task AManagerCannotReportToThemselves_OrToSomeoneAtAnotherHospital()
        {
            var self = Edit(_hrManagerA, _nurseA);
            self.ReportingManagerId = _nurseA.HrEmployeeId;
            var other = Edit(_hrManagerA, _nurseA);
            other.ReportingManagerId = _nurseB.HrEmployeeId;
            var handler = new UpdateHrEmployeeHandler(_context);

            Assert.That((await handler.Handle(self, CancellationToken.None)).Success, Is.False);
            Assert.That((await handler.Handle(other, CancellationToken.None)).Success, Is.False);
        }

        [Test]
        public async Task AViewerCannotEdit()
        {
            var result = await new UpdateHrEmployeeHandler(_context).Handle(Edit(_viewerA, _nurseA), CancellationToken.None);
            Assert.That(result.Forbidden, Is.True);
        }

        // ─── Credentials, vaccinations, incidents ────────────────────────────

        [Test]
        public async Task ACredentialCanBeAddedThenUpdated_AndVerificationRecordsWhoAndWhen()
        {
            var handler = new SaveHrCredentialHandler(_context);
            var add = await handler.Handle(Credential(_hrManagerA, _nurseA, new DateOnly(2027, 3, 31), verified: false), CancellationToken.None);
            var update = Credential(_hrManagerA, _nurseA, new DateOnly(2029, 3, 31), verified: true);
            update.HrEmployeeCredentialId = add.Id;
            var updated = await handler.Handle(update, CancellationToken.None);

            Assert.That(updated.Success, Is.True, updated.Message);
            var c = _context.HrEmployeeCredential.Single();
            Assert.That(c.LicenseValidUntil, Is.EqualTo(new DateOnly(2029, 3, 31)));
            Assert.That(c.IsVerified, Is.True);
            Assert.That(c.VerifiedByUserId, Is.EqualTo(_hrManagerA));
        }

        [Test]
        public async Task ACredentialOfAnotherEmployee_CannotBeUpdatedThroughThisOne()
        {
            var handler = new SaveHrCredentialHandler(_context);
            var forB = await handler.Handle(Credential(_managerB, _nurseB, new DateOnly(2027, 1, 1), false), CancellationToken.None);
            var hijack = Credential(_hrManagerA, _nurseA, new DateOnly(2030, 1, 1), true);
            hijack.HrEmployeeCredentialId = forB.Id;
            var result = await handler.Handle(hijack, CancellationToken.None);

            Assert.That(result.NotFound, Is.True);
            Assert.That(_context.HrEmployeeCredential.Single().LicenseValidUntil, Is.EqualTo(new DateOnly(2027, 1, 1)));
        }

        [Test]
        public async Task AVaccinationInTheFuture_OrDueBeforeItWasGiven_IsRefused()
        {
            var handler = new AddHrVaccinationHandler(_context);
            var future = Vaccine(_hrManagerA, _nurseA, DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10)), null);
            var dueBefore = Vaccine(_hrManagerA, _nurseA, new DateOnly(2026, 6, 1), new DateOnly(2026, 5, 1));
            var good = Vaccine(_hrManagerA, _nurseA, new DateOnly(2026, 6, 1), new DateOnly(2026, 7, 1));

            Assert.That((await handler.Handle(future, CancellationToken.None)).Success, Is.False);
            Assert.That((await handler.Handle(dueBefore, CancellationToken.None)).Success, Is.False);
            Assert.That((await handler.Handle(good, CancellationToken.None)).Success, Is.True);
            Assert.That(_context.HrVaccinationRecord.Count(), Is.EqualTo(1));
        }

        [Test]
        public async Task ANeedleStickIsRecorded_AndAPepDateIsDroppedWhenPepWasNotStarted()
        {
            var request = new AddHrNeedleStickRequestModel
            {
                HospitalId = _hospitalA, HrEmployeeId = _nurseA.HrEmployeeId, CallerUserId = _hrManagerA,
                IncidentDateTime = DateTime.UtcNow.AddHours(-3), SourcePatientStatus = "UNKNOWN",
                PepStarted = false, PepStartDate = DateTime.UtcNow, ReportedBy = "Ward sister"
            };
            var result = await new AddHrNeedleStickHandler(_context).Handle(request, CancellationToken.None);

            Assert.That(result.Success, Is.True, result.Message);
            Assert.That(_context.HrNeedleStickLog.Single().PepStartDate, Is.Null);
        }

        [Test]
        public async Task PepStartedTheSameDayAsTheIncident_IsAccepted()
        {
            // The form sends PEP as a date (midnight) and the incident with its time.
            var incident = DateTime.UtcNow.Date.AddHours(-14);
            var request = new AddHrNeedleStickRequestModel
            {
                HospitalId = _hospitalA, HrEmployeeId = _nurseA.HrEmployeeId, CallerUserId = _hrManagerA,
                IncidentDateTime = incident, SourcePatientStatus = "UNKNOWN",
                PepStarted = true, PepStartDate = incident.Date, ReportedBy = "Ward sister"
            };
            var result = await new AddHrNeedleStickHandler(_context).Handle(request, CancellationToken.None);

            Assert.That(result.Success, Is.True, result.Message);
            Assert.That(_context.HrNeedleStickLog.Single().PepStartDate, Is.EqualTo(incident.Date));

            request.PepStartDate = incident.Date.AddDays(-1);
            Assert.That((await new AddHrNeedleStickHandler(_context).Handle(request, CancellationToken.None)).Success, Is.False);
        }

        // ─── Add staff with salary and credential ────────────────────────────

        [Test]
        public async Task AddingStaff_SavesTheSalaryAndCredentialTogether()
        {
            var result = await new CreateHrEmployeeHandler(_context).Handle(NewStaff(_payrollA, withSalary: true), CancellationToken.None);

            Assert.That(result.Success, Is.True, result.Message);
            var e = _context.HrEmployee.Single(x => x.HrEmployeeId == result.HrEmployeeId);
            Assert.That(e.UanNumber, Is.EqualTo("100200300400"));
            Assert.That(_context.HrSalaryStructure.Single(s => s.HrEmployeeId == e.HrEmployeeId).MonthlyGrossCtc, Is.EqualTo(30000m));
            Assert.That(_context.HrEmployeeCredential.Single(c => c.HrEmployeeId == e.HrEmployeeId).RegistrationNumber, Is.EqualTo("BNRC-4567"));
        }

        [Test]
        public async Task AddingStaff_WithAVerifiedCredential_RecordsWhoVerifiedIt()
        {
            var request = NewStaff(_payrollA, withSalary: false);
            request.Credential!.IsVerified = true;
            var result = await new CreateHrEmployeeHandler(_context).Handle(request, CancellationToken.None);

            Assert.That(result.Success, Is.True, result.Message);
            var c = _context.HrEmployeeCredential.Single(x => x.HrEmployeeId == result.HrEmployeeId);
            Assert.That(c.IsVerified, Is.True);
            Assert.That(c.VerifiedByUserId, Is.EqualTo(_payrollA));
            Assert.That(c.VerifiedAt, Is.Not.Null);
        }

        [Test]
        public async Task AddingStaffWithASalary_WithoutPayrollPermission_SavesNothing()
        {
            var before = _context.HrEmployee.Count();
            var result = await new CreateHrEmployeeHandler(_context).Handle(NewStaff(_hrManagerA, withSalary: true), CancellationToken.None);

            Assert.That(result.Success, Is.False);
            Assert.That(_context.HrEmployee.Count(), Is.EqualTo(before));
        }

        [Test]
        public async Task AddingStaff_WithoutADateOfBirthOrPan_IsAccepted()
        {
            var request = NewStaff(_hrManagerA, withSalary: false);
            request.DateOfBirth = null;
            request.PanNumber = null;
            var result = await new CreateHrEmployeeHandler(_context).Handle(request, CancellationToken.None);

            Assert.That(result.Success, Is.True, result.Message);
            var e = _context.HrEmployee.Single(x => x.HrEmployeeId == result.HrEmployeeId);
            Assert.That(e.DateOfBirth, Is.Null);
            Assert.That(e.PanNumber, Is.EqualTo(string.Empty));
        }

        [Test]
        public async Task EditingAProfile_CanClearTheDateOfBirth()
        {
            var request = Edit(_hrManagerA, _nurseA);
            request.DateOfBirth = null;
            var result = await new UpdateHrEmployeeHandler(_context).Handle(request, CancellationToken.None);

            Assert.That(result.Success, Is.True, result.Message);
            Assert.That(_context.HrEmployee.Single(x => x.HrEmployeeId == _nurseA.HrEmployeeId).DateOfBirth, Is.Null);
        }

        [Test]
        public async Task AddingStaffWithoutADepartment_IsRefused()
        {
            var request = NewStaff(_hrManagerA, withSalary: false);
            request.DepartmentId = Guid.Empty;
            var result = await new CreateHrEmployeeHandler(_context).Handle(request, CancellationToken.None);
            Assert.That(result.Success, Is.False);
            Assert.That(result.Message, Does.Contain("department"));
        }

        // ─── Detail ──────────────────────────────────────────────────────────

        [Test]
        public async Task TheDetail_MasksPanAndBank_UnlessTheCallerManagesPayroll()
        {
            _nurseA.BankAccountNumber = "123456789012";
            _context.SaveChanges();
            var handler = new GetHrEmployeeDetailHandler(_context);

            var viewer = await handler.Handle(new GetHrEmployeeDetailRequestModel { HospitalId = _hospitalA, HrEmployeeId = _nurseA.HrEmployeeId, CallerUserId = _viewerA }, CancellationToken.None);
            var payroll = await handler.Handle(new GetHrEmployeeDetailRequestModel { HospitalId = _hospitalA, HrEmployeeId = _nurseA.HrEmployeeId, CallerUserId = _payrollA }, CancellationToken.None);

            Assert.That(viewer.Employee!.BankAccountNumber, Is.EqualTo("••••••••9012"));
            Assert.That(viewer.Employee.PanNumber, Does.EndWith("234F").And.StartWith("•"));
            Assert.That(viewer.Employee.SensitiveShown, Is.False);
            Assert.That(payroll.Employee!.BankAccountNumber, Is.EqualTo("123456789012"));
        }

        [Test]
        public async Task TheDetail_OfAnotherHospitalsEmployee_IsNotFound()
        {
            var result = await new GetHrEmployeeDetailHandler(_context).Handle(
                new GetHrEmployeeDetailRequestModel { HospitalId = _hospitalA, HrEmployeeId = _nurseB.HrEmployeeId, CallerUserId = _payrollA }, CancellationToken.None);
            Assert.That(result.NotFound, Is.True);
            Assert.That(result.Employee, Is.Null);
        }

        // ─── Builders ────────────────────────────────────────────────────────

        private HrEmployee Employee(Guid hospitalId, string firstName) => new()
        {
            HrEmployeeId = Guid.NewGuid(), HospitalId = hospitalId, EmployeeCode = "EMP-2026-0001", FirstName = firstName, LastName = "Tester",
            Gender = "Female", DateOfBirth = new DateOnly(1990, 1, 1), ContactNumber = "9800000000", EmploymentType = "FULL_TIME_SALARIED",
            DepartmentId = _departmentId, Designation = "Staff Nurse", DateOfJoining = new DateOnly(2020, 1, 1), PanNumber = "ABCDE1234F",
            PayrollTrack = "TRACK_A_SALARIED", IsActive = true, Status = "ACTIVE",
        };

        private SetHrSalaryStructureRequestModel Salary(Guid caller, HrEmployee e, decimal basic, decimal hra) => new()
        {
            HospitalId = _hospitalA, HrEmployeeId = e.HrEmployeeId, CallerUserId = caller, EffectiveFrom = new DateOnly(2026, 12, 1),
            BasicSalary = basic, Hra = hra, MedicalAllowance = 1000m, ProfessionalTax = 200m, TaxRegime = "NEW"
        };

        private UpdateHrEmployeeRequestModel Edit(Guid caller, HrEmployee e) => new()
        {
            HospitalId = _hospitalA, HrEmployeeId = e.HrEmployeeId, CallerUserId = caller, FirstName = e.FirstName, LastName = e.LastName,
            Gender = e.Gender, DateOfBirth = e.DateOfBirth, ContactNumber = e.ContactNumber, EmploymentType = e.EmploymentType,
            DepartmentId = _departmentId, Designation = e.Designation, DateOfJoining = e.DateOfJoining, PanNumber = e.PanNumber
        };

        private SaveHrCredentialRequestModel Credential(Guid caller, HrEmployee e, DateOnly validUntil, bool verified) => new()
        {
            HospitalId = e.HospitalId, HrEmployeeId = e.HrEmployeeId, CallerUserId = caller, CouncilName = "Bihar Nurses Registration Council",
            RegistrationNumber = "BNRC-" + validUntil.Year, QualificationDegree = "B.Sc Nursing", DegreeCompletionYear = 2012,
            LicenseValidUntil = validUntil, IsVerified = verified
        };

        private AddHrVaccinationRequestModel Vaccine(Guid caller, HrEmployee e, DateOnly given, DateOnly? due) => new()
        {
            HospitalId = _hospitalA, HrEmployeeId = e.HrEmployeeId, CallerUserId = caller, VaccineName = "Hepatitis B",
            DoseNumber = 1, AdministeredOn = given, NextDueDate = due
        };

        private CreateHrEmployeeRequestModel NewStaff(Guid caller, bool withSalary) => new()
        {
            HospitalId = _hospitalA, UserId = caller, FirstName = "Rekha", LastName = "Kumari", Gender = "Female",
            DateOfBirth = new DateOnly(1994, 5, 2), ContactNumber = "9811111111", EmploymentType = "FULL_TIME_SALARIED",
            DepartmentId = _departmentId, Designation = "Staff Nurse", DateOfJoining = new DateOnly(2026, 12, 1),
            PanNumber = "pqrst6789k", PayrollTrack = "TRACK_A_SALARIED", UanNumber = "100200300400",
            Salary = withSalary ? new SetHrSalaryStructureRequestModel { BasicSalary = 18000m, Hra = 7200m, SpecialAllowance = 4800m, ProfessionalTax = 200m } : null,
            Credential = new SaveHrCredentialRequestModel { CouncilName = "Bihar Nurses Registration Council", RegistrationNumber = "BNRC-4567",
                QualificationDegree = "GNM", DegreeCompletionYear = 2015, LicenseValidUntil = new DateOnly(2028, 12, 31) }
        };

        [Test]
        public async Task ARaiseDatedNextMonth_ShowsAsUpcoming_NotAsTodaysSalary()
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5));
            await new SetHrSalaryStructureHandler(_context).Handle(new SetHrSalaryStructureRequestModel
            { HospitalId = _hospitalA, HrEmployeeId = _nurseA.HrEmployeeId, CallerUserId = _payrollA, EffectiveFrom = today.AddMonths(-1), BasicSalary = 20000m, Hra = 8000m, TaxRegime = "NEW" }, CancellationToken.None);
            await new SetHrSalaryStructureHandler(_context).Handle(new SetHrSalaryStructureRequestModel
            { HospitalId = _hospitalA, HrEmployeeId = _nurseA.HrEmployeeId, CallerUserId = _payrollA, EffectiveFrom = today.AddMonths(1), BasicSalary = 24000m, Hra = 9600m, TaxRegime = "NEW" }, CancellationToken.None);

            var detail = await new GetHrEmployeeDetailHandler(_context).Handle(new GetHrEmployeeDetailRequestModel
            { HospitalId = _hospitalA, HrEmployeeId = _nurseA.HrEmployeeId, CallerUserId = _payrollA }, CancellationToken.None);

            Assert.That(detail.Employee!.SalaryStructure!.MonthlyGrossCtc, Is.EqualTo(28000m));
            Assert.That(detail.Employee.UpcomingSalaryStructure!.MonthlyGrossCtc, Is.EqualTo(33600m));
            Assert.That(detail.Employee.MonthlyGross, Is.EqualTo(28000m));
        }
    }
}
