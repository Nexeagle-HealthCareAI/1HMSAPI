using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Handlers.QueryHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Application.RequestModels.QueryRequestModels;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Moq;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>Staff photo and documents on the HR staff record (Dec 2026).</summary>
    [TestFixture]
    public class HrStaffFileTests
    {
        private AppDbContext _context = null!;
        private Mock<IBlobStorageService> _storage = null!;
        private IConfiguration _configuration = null!;
        private Guid _hospitalA, _hospitalB, _departmentId;
        private HrEmployee _staffA = null!, _staffB = null!;
        private Guid _hrManagerA, _viewerA;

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
            _context.Departments.Add(new Department { DepartmentID = _departmentId, Name = "Accounts" });
            _staffA = Staff(_hospitalA, "Fahim");
            _staffB = Staff(_hospitalB, "Bikram");
            _context.HrEmployee.AddRange(_staffA, _staffB);
            _context.SaveChanges();
            _hrManagerA = HrAuthSeed.SeedMember(_context, _hospitalA, "hr.manage_employees");
            _viewerA = HrAuthSeed.SeedMember(_context, _hospitalA, "hr.view_dashboard");

            _storage = new Mock<IBlobStorageService>();
            _storage.Setup(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<IFormFile?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, IFormFile? _, string container, CancellationToken _) => $"https://files.test/{container}/{id}?sig=1");
            _storage.Setup(s => s.RefreshUrlAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string container, string prefix, string? stored, CancellationToken _) => $"https://files.test/{container}/{prefix}?sig=fresh");
            _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context?.Dispose();
        }

        [Test]
        public async Task APhoto_IsStoredUnderTheStaffMember_AndShownFreshInTheDetail()
        {
            var result = await new UploadHrEmployeePhotoHandler(_context, _storage.Object, _configuration).Handle(
                new UploadHrEmployeePhotoRequestModel { HospitalId = _hospitalA, HrEmployeeId = _staffA.HrEmployeeId, CallerUserId = _hrManagerA, File = File("fahim.jpg", 2000) },
                CancellationToken.None);

            Assert.That(result.Success, Is.True, result.Message);
            Assert.That(_context.HrEmployee.Single(e => e.HrEmployeeId == _staffA.HrEmployeeId).PhotoObjectUrl, Does.StartWith("https://files.test/hrphotos/"));
            var detail = await Detail(_hrManagerA);
            Assert.That(detail.Employee!.PhotoUrl, Does.EndWith("sig=fresh"));
        }

        [Test]
        public async Task APhoto_ThatIsNotAPicture_OrTooLarge_IsRefused()
        {
            var handler = new UploadHrEmployeePhotoHandler(_context, _storage.Object, _configuration);
            var pdf = await handler.Handle(PhotoRequest(File("cv.pdf", 2000)), CancellationToken.None);
            var huge = await handler.Handle(PhotoRequest(File("big.jpg", 6 * 1024 * 1024)), CancellationToken.None);

            Assert.That(pdf.Success, Is.False);
            Assert.That(huge.Success, Is.False);
            _storage.Verify(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<IFormFile?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task AViewer_CannotUploadAPhoto()
        {
            var request = PhotoRequest(File("fahim.jpg", 2000));
            request.CallerUserId = _viewerA;
            var result = await new UploadHrEmployeePhotoHandler(_context, _storage.Object, _configuration).Handle(request, CancellationToken.None);
            Assert.That(result.Forbidden, Is.True);
        }

        [Test]
        public async Task Documents_AreKeptSeparately_AndRemovingOneKeepsItAsDeleted()
        {
            var add = new AddHrEmployeeDocumentHandler(_context, _storage.Object, _configuration);
            var aadhaar = await add.Handle(DocRequest("aadhaar.pdf", "AADHAAR", "Aadhaar card"), CancellationToken.None);
            var letter = await add.Handle(DocRequest("appointment.pdf", "appointment_letter", null), CancellationToken.None);
            Assert.That(aadhaar.Success && letter.Success, Is.True, aadhaar.Message + letter.Message);

            var removed = await new RemoveHrEmployeeDocumentHandler(_context).Handle(new RemoveHrEmployeeDocumentRequestModel
            {
                HospitalId = _hospitalA, HrEmployeeId = _staffA.HrEmployeeId, CallerUserId = _hrManagerA, DocumentId = aadhaar.Id!.Value
            }, CancellationToken.None);
            Assert.That(removed.Success, Is.True, removed.Message);

            var detail = await Detail(_hrManagerA);
            Assert.That(detail.Employee!.DocumentsShown, Is.True);
            Assert.That(detail.Employee.Documents.Select(d => d.DocumentType), Is.EqualTo(new[] { "APPOINTMENT_LETTER" }));
            Assert.That(detail.Employee.Documents[0].Url, Does.EndWith("sig=fresh"));
            var stored = _context.HrEmployeeDocument.Single(d => d.HrEmployeeDocumentId == aadhaar.Id);
            Assert.That(stored.IsDeleted, Is.True);
            Assert.That(stored.DeletedByUserId, Is.EqualTo(_hrManagerA));
        }

        [Test]
        public async Task ADocument_OfAnUnknownKind_OrWrongFileType_IsRefused()
        {
            var add = new AddHrEmployeeDocumentHandler(_context, _storage.Object, _configuration);
            Assert.That((await add.Handle(DocRequest("a.pdf", "PASSPORT_PHOTO", null), CancellationToken.None)).Success, Is.False);
            Assert.That((await add.Handle(DocRequest("a.exe", "OTHER", null), CancellationToken.None)).Success, Is.False);
            Assert.That(_context.HrEmployeeDocument.Count(), Is.Zero);
        }

        [Test]
        public async Task ADocument_CannotBeAddedToAnotherHospitalsStaff_OrRemovedThroughAnotherRecord()
        {
            var add = new AddHrEmployeeDocumentHandler(_context, _storage.Object, _configuration);
            var request = DocRequest("a.pdf", "OTHER", null);
            request.HrEmployeeId = _staffB.HrEmployeeId;
            Assert.That((await add.Handle(request, CancellationToken.None)).Success, Is.False);

            var mine = await add.Handle(DocRequest("a.pdf", "OTHER", null), CancellationToken.None);
            var other = Staff(_hospitalA, "Other");
            _context.HrEmployee.Add(other);
            _context.SaveChanges();
            var wrong = await new RemoveHrEmployeeDocumentHandler(_context).Handle(new RemoveHrEmployeeDocumentRequestModel
            {
                HospitalId = _hospitalA, HrEmployeeId = other.HrEmployeeId, CallerUserId = _hrManagerA, DocumentId = mine.Id!.Value
            }, CancellationToken.None);
            Assert.That(wrong.NotFound, Is.True);
        }

        [Test]
        public async Task ADashboardViewer_SeesThePhoto_ButNotTheDocuments()
        {
            await new AddHrEmployeeDocumentHandler(_context, _storage.Object, _configuration).Handle(DocRequest("a.pdf", "AADHAAR", null), CancellationToken.None);
            var detail = await Detail(_viewerA);
            Assert.That(detail.Success, Is.True, detail.Message);
            Assert.That(detail.Employee!.DocumentsShown, Is.False);
            Assert.That(detail.Employee.Documents, Is.Empty);
        }

        // ─── Builders ────────────────────────────────────────────────────────

        private Task<EasyHMSAPI.Application.ResponseModels.QueryResponseModels.GetHrEmployeeDetailResponseModel> Detail(Guid caller) =>
            new GetHrEmployeeDetailHandler(_context, _storage.Object, _configuration).Handle(new GetHrEmployeeDetailRequestModel
            {
                HospitalId = _hospitalA, HrEmployeeId = _staffA.HrEmployeeId, CallerUserId = caller
            }, CancellationToken.None);

        private UploadHrEmployeePhotoRequestModel PhotoRequest(IFormFile file) => new()
        {
            HospitalId = _hospitalA, HrEmployeeId = _staffA.HrEmployeeId, CallerUserId = _hrManagerA, File = file
        };

        private AddHrEmployeeDocumentRequestModel DocRequest(string fileName, string type, string? title) => new()
        {
            HospitalId = _hospitalA, HrEmployeeId = _staffA.HrEmployeeId, CallerUserId = _hrManagerA,
            File = File(fileName, 4000), DocumentType = type, Title = title
        };

        private static IFormFile File(string name, int bytes) =>
            new FormFile(new MemoryStream(new byte[bytes]), 0, bytes, "file", name) { Headers = new HeaderDictionary(), ContentType = "application/octet-stream" };

        private HrEmployee Staff(Guid hospitalId, string firstName) => new()
        {
            HrEmployeeId = Guid.NewGuid(), HospitalId = hospitalId, EmployeeCode = "EMP-2026-0001", FirstName = firstName, LastName = "Reza",
            Gender = "Male", ContactNumber = "9800000000", EmploymentType = "FULL_TIME_SALARIED",
            DepartmentId = _departmentId, Designation = "Billing Cashier", DateOfJoining = new DateOnly(2026, 12, 1), PanNumber = "",
            PayrollTrack = "TRACK_A_SALARIED", IsActive = true, Status = "ACTIVE",
        };
    }
}
