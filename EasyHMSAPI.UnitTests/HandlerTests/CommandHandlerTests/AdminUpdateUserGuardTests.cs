using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.RequestModels.CommandRequestModels;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    /// <summary>
    /// Regression tests for admin/users/update: the person being edited must belong to the hospital
    /// in the request, the owner and other admins are protected, and role replacement stays inside the hospital.
    /// </summary>
    [TestFixture]
    public class AdminUpdateUserGuardTests
    {
        private AppDbContext _context = null!;
        private Guid _roleReceptionist;

        [SetUp]
        public void SetUp() => _context = InMemoryDbContextFactory.CreateContext();

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        private Guid SeedRole(Guid? hospitalId, string name, bool admin = false)
        {
            var roleId = Guid.NewGuid();
            _context.Roles.Add(new Role { RoleID = roleId, HospitalID = hospitalId, RoleName = name });
            if (admin)
                _context.RolePermissions.Add(new RolePermission { RoleID = roleId, PermissionKey = "admin_panel", IsAllowed = true });
            _context.SaveChanges();
            return roleId;
        }

        private Guid SeedMember(Guid hospitalId, Guid roleId, bool isPrimary = false, string mobile = "9000000001")
        {
            var user = TestDataFactory.SeedUser(_context);
            user.MobileNumber = mobile;
            _context.HospitalUsers.Add(new HospitalUser { HospitalUserID = Guid.NewGuid(), HospitalID = hospitalId, UserID = user.UserID, IsPrimary = isPrimary });
            _context.UserRoles.Add(new UserRole { UserID = user.UserID, RoleID = roleId });
            _context.SaveChanges();
            return user.UserID;
        }

        private AdminUpdateUserRequestModel Edit(Guid caller, Guid hospital, Guid target, string mobile = "9111111111") => new()
        {
            CallerUserId = caller,
            HospitalId = hospital,
            UserId = target,
            FullName = "Edited",
            MobileNumber = mobile,
            Roles = new System.Collections.Generic.List<string> { "receptionist" },
        };

        private async Task<string> MobileOf(Guid userId) =>
            (await _context.Users.AsNoTracking().FirstAsync(u => u.UserID == userId)).MobileNumber;

        [Test]
        public async Task AdminOfAnotherHospital_CannotEditUser_MobileAndRolesUnchanged()
        {
            var hospitalA = Guid.NewGuid();
            var hospitalB = Guid.NewGuid();
            var adminRoleA = SeedRole(hospitalA, "Admin", admin: true);
            _roleReceptionist = SeedRole(null, "receptionist");
            var roleB = SeedRole(hospitalB, "Doctor B");
            var adminA = SeedMember(hospitalA, adminRoleA, mobile: "9000000010");
            var victim = SeedMember(hospitalB, roleB, mobile: "9000000020");

            var response = await new AdminUpdateUserHandler(_context, null!).Handle(Edit(adminA, hospitalA, victim), CancellationToken.None);

            Assert.That(response.Success, Is.False);
            Assert.That(await MobileOf(victim), Is.EqualTo("9000000020"));
            Assert.That(await _context.UserRoles.AnyAsync(ur => ur.UserID == victim && ur.RoleID == roleB), Is.True);
        }

        [Test]
        public async Task Admin_CanEditPlainMemberOfOwnHospital_WithoutOtp()
        {
            var hospital = Guid.NewGuid();
            var adminRole = SeedRole(hospital, "Admin", admin: true);
            _roleReceptionist = SeedRole(null, "receptionist");
            var admin = SeedMember(hospital, adminRole);
            var staff = SeedMember(hospital, _roleReceptionist, mobile: "9000000030");

            var response = await new AdminUpdateUserHandler(_context, null!).Handle(Edit(admin, hospital, staff), CancellationToken.None);

            Assert.That(response.Success, Is.True, response.Message);
            Assert.That(await MobileOf(staff), Is.EqualTo("9111111111"));
        }

        [Test]
        public async Task Admin_CannotEditHospitalOwner()
        {
            var hospital = Guid.NewGuid();
            var adminRole = SeedRole(hospital, "Admin", admin: true);
            _roleReceptionist = SeedRole(null, "receptionist");
            var admin = SeedMember(hospital, adminRole);
            var owner = SeedMember(hospital, _roleReceptionist, isPrimary: true, mobile: "9000000040");

            var response = await new AdminUpdateUserHandler(_context, null!).Handle(Edit(admin, hospital, owner), CancellationToken.None);

            Assert.That(response.Success, Is.False);
            Assert.That(await MobileOf(owner), Is.EqualTo("9000000040"));
        }

        [Test]
        public async Task Admin_CannotEditAnotherAdmin()
        {
            var hospital = Guid.NewGuid();
            var adminRole = SeedRole(hospital, "Admin", admin: true);
            _roleReceptionist = SeedRole(null, "receptionist");
            var admin = SeedMember(hospital, adminRole);
            var otherAdmin = SeedMember(hospital, adminRole, mobile: "9000000050");

            var response = await new AdminUpdateUserHandler(_context, null!).Handle(Edit(admin, hospital, otherAdmin), CancellationToken.None);

            Assert.That(response.Success, Is.False);
            Assert.That(await MobileOf(otherAdmin), Is.EqualTo("9000000050"));
        }

        [Test]
        public async Task EditingAMember_KeepsTheirRolesAtAnotherHospital()
        {
            var hospitalA = Guid.NewGuid();
            var hospitalB = Guid.NewGuid();
            var adminRoleA = SeedRole(hospitalA, "Admin", admin: true);
            _roleReceptionist = SeedRole(null, "receptionist");
            var roleOfB = SeedRole(hospitalB, "Nurse B");
            var admin = SeedMember(hospitalA, adminRoleA);
            var shared = SeedMember(hospitalA, _roleReceptionist, mobile: "9000000060");
            _context.HospitalUsers.Add(new HospitalUser { HospitalUserID = Guid.NewGuid(), HospitalID = hospitalB, UserID = shared });
            _context.UserRoles.Add(new UserRole { UserID = shared, RoleID = roleOfB });
            _context.SaveChanges();

            var response = await new AdminUpdateUserHandler(_context, null!).Handle(Edit(admin, hospitalA, shared), CancellationToken.None);

            Assert.That(response.Success, Is.True, response.Message);
            Assert.That(await _context.UserRoles.AnyAsync(ur => ur.UserID == shared && ur.RoleID == roleOfB), Is.True,
                "a role owned by another hospital must survive an edit made in this one");
        }
    }
}
