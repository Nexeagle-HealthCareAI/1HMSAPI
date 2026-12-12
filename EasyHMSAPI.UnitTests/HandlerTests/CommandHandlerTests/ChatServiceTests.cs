using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Common;
using EasyHMSAPI.Application.Services.Implementations;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using EasyHMSAPI.UnitTests.TestUtils;
using NUnit.Framework;

namespace EasyHMSAPI.UnitTests.HandlerTests.CommandHandlerTests
{
    [TestFixture]
    public class ChatServiceTests
    {
        private AppDbContext _context = null!;
        private ChatService _chat = null!;
        private Guid _hospital;
        private Guid _head;     // Admin doctor: sees patients, posts announcements
        private Guid _mary;     // ward sister: sees patients
        private Guid _neha;     // nurse: sees patients
        private Guid _ravi;     // lab: no patient access
        private Guid _outsider; // another hospital
        private readonly CancellationToken _ct = CancellationToken.None;

        [SetUp]
        public void SetUp()
        {
            _context = InMemoryDbContextFactory.CreateContext();
            _chat = new ChatService(_context);
            _hospital = Guid.NewGuid();

            var headRole = Role("AdminDoctor", "patients");
            var nurseRole = Role("Nurse", "patients");
            var labRole = Role("LabTech");
            _head = Person("Dr Avinash Kumar", headRole);
            _mary = Person("Mary Thomas", nurseRole);
            _neha = Person("Neha Tirkey", nurseRole);
            _ravi = Person("Ravi Ekka", labRole);
            _outsider = Guid.NewGuid();
            _context.Users.Add(new User { UserID = _outsider, MobileNumber = "9999999999", UserStatusId = 1 });

            _context.PatientRegistrations.Add(new PatientRegistration { RegistrationId = Guid.NewGuid(), HospitalId = _hospital, PatientId = "2026-00417", FullName = "Ramesh Oraon", Age = 58, AgeUnit = "Years", Sex = "Male", RegisteredAt = DateTime.UtcNow });
            _context.SaveChanges();
        }

        [TearDown]
        public void TearDown()
        {
            InMemoryDbContextFactory.Destroy(_context);
            _context.Dispose();
        }

        private Role Role(string name, params string[] keys)
        {
            var role = new Role { RoleID = Guid.NewGuid(), HospitalID = _hospital, RoleName = name };
            _context.Roles.Add(role);
            foreach (var k in keys) _context.RolePermissions.Add(new RolePermission { RoleID = role.RoleID, PermissionKey = k, IsAllowed = true });
            return role;
        }

        private Guid Person(string name, Role role)
        {
            var id = Guid.NewGuid();
            _context.Users.Add(new User { UserID = id, MobileNumber = "98" + new Random().Next(10000000, 99999999), UserStatusId = 1 });
            _context.UserProfiles.Add(new UserProfile { UserProfileID = Guid.NewGuid(), UserID = id, FullName = name, UserStatusId = 1 });
            _context.HospitalUsers.Add(new HospitalUser { HospitalUserID = Guid.NewGuid(), HospitalID = _hospital, UserID = id });
            _context.UserRoles.Add(new UserRole { UserID = id, RoleID = role.RoleID });
            return id;
        }

        private async Task<Guid> IcuGroup()
        {
            var g = await _chat.CreateGroupAsync(_mary, _hospital, "ICU night team", new[] { _neha, _ravi }, false, _ct);
            Assert.That(g.Success, Is.True, g.Message);
            return g.Data!.Id;
        }

        [Test]
        public async Task AOneToOneChat_IsTheSameChatFromEitherSide()
        {
            var a = await _chat.OpenDirectAsync(_mary, _hospital, _neha, _ct);
            var b = await _chat.OpenDirectAsync(_neha, _hospital, _mary, _ct);

            Assert.That(a.Success && b.Success, Is.True);
            Assert.That(b.Data!.Id, Is.EqualTo(a.Data!.Id));
            Assert.That(a.Data.Title, Is.EqualTo("Neha Tirkey"));
            Assert.That(b.Data.Title, Is.EqualTo("Mary Thomas"));

            var outside = await _chat.OpenDirectAsync(_mary, _hospital, _outsider, _ct);
            Assert.That(outside.Success, Is.False);
        }

        [Test]
        public async Task TaggingSomeone_CountsAsAMentionForThem_AndShowsInTheirBell()
        {
            var group = await IcuGroup();
            var sent = await _chat.SendAsync(_mary, _hospital, group, $"@[Neha Tirkey](user:{_neha}) please see bed 3", false, null, _ct);
            Assert.That(sent.Success, Is.True, sent.Message);

            var nehaList = (await _chat.ListAsync(_neha, _hospital, _ct)).Data!;
            var icu = nehaList.Single(c => c.Id == group);
            Assert.That(icu.UnreadCount, Is.EqualTo(1));
            Assert.That(icu.MentionCount, Is.EqualTo(1));
            Assert.That(icu.LastMessagePreview, Is.EqualTo("@Neha Tirkey please see bed 3"));

            var bell = (await _chat.NotificationsAsync(_neha, _hospital, _ct)).Data!;
            Assert.That(bell.UnreadMentions, Is.EqualTo(1));
            Assert.That(bell.Items.First().Kind, Is.EqualTo("MENTION"));

            // Ravi was not tagged: unread, but no mention.
            var ravi = (await _chat.ListAsync(_ravi, _hospital, _ct)).Data!.Single(c => c.Id == group);
            Assert.That(ravi.MentionCount, Is.EqualTo(0));

            await _chat.MarkReadAsync(_neha, _hospital, group, _ct);
            Assert.That((await _chat.ListAsync(_neha, _hospital, _ct)).Data!.Single(c => c.Id == group).UnreadCount, Is.EqualTo(0));
            var mine = (await _chat.MessagesAsync(_mary, _hospital, group, null, 50, _ct)).Data!.Messages.Single();
            Assert.That(mine.SeenBy, Is.EqualTo(1));
            Assert.That(mine.SeenByNames, Is.EqualTo(new[] { "Neha Tirkey" }));
        }

        [Test]
        public async Task TaggingSomeoneOutsideTheChat_IsRefused()
        {
            var group = await IcuGroup();
            var sent = await _chat.SendAsync(_mary, _hospital, group, $"@[Dr Avinash Kumar](user:{_head}) FYI", false, null, _ct);
            Assert.That(sent.Success, Is.False);
            Assert.That(sent.Message, Does.Contain("not in this chat"));
        }

        [Test]
        public async Task APatientTag_IsHiddenFromStaffWhoMayNotSeePatients()
        {
            var group = await IcuGroup();
            var sent = await _chat.SendAsync(_neha, _hospital, group, "BP 88/54 #[Ramesh Oraon](patient:2026-00417)", false, null, _ct);
            Assert.That(sent.Success, Is.True, sent.Message);
            Assert.That(_context.ChatMentions.Single(m => m.Kind == "PATIENT").PatientId, Is.EqualTo("2026-00417"));

            var forMary = (await _chat.MessagesAsync(_mary, _hospital, group, null, 50, _ct)).Data!.Messages.Single();
            Assert.That(forMary.Body, Does.Contain("Ramesh Oraon"));
            Assert.That(forMary.Patients.Single().AgeSex, Is.EqualTo("58 M"));

            var forRavi = (await _chat.MessagesAsync(_ravi, _hospital, group, null, 50, _ct)).Data!.Messages.Single();
            Assert.That(forRavi.Body, Does.Not.Contain("Ramesh"));
            Assert.That(forRavi.Body, Does.Contain("#[A patient](patient:hidden)"));
            Assert.That(forRavi.Patients, Is.Empty);
            Assert.That((await _chat.ListAsync(_ravi, _hospital, _ct)).Data!.Single(c => c.Id == group).LastMessagePreview, Is.EqualTo("BP 88/54 a patient"));

            var byRavi = await _chat.SendAsync(_ravi, _hospital, group, "#[Ramesh Oraon](patient:2026-00417) sample", false, null, _ct);
            Assert.That(byRavi.Forbidden, Is.True);

            var unknown = await _chat.SendAsync(_neha, _hospital, group, "#[Somebody](patient:2099-1)", false, null, _ct);
            Assert.That(unknown.Success, Is.False);
        }

        [Test]
        public async Task Announcements_ReachEveryone_ButOnlyTheAdminDoctorAndHrManagersPost()
        {
            var list = (await _chat.ListAsync(_neha, _hospital, _ct)).Data!;
            var ann = list.Single(c => c.Kind == ChatService.Announcement);
            Assert.That(ann.CanPost, Is.False);

            var byNeha = await _chat.SendAsync(_neha, _hospital, ann.Id, "Hello all", false, null, _ct);
            Assert.That(byNeha.Forbidden, Is.True);

            var byHead = await _chat.SendAsync(_head, _hospital, ann.Id, "Fire drill on Saturday at 11", true, null, _ct);
            Assert.That(byHead.Success, Is.True, byHead.Message);
            Assert.That(_context.ChatMessages.Single().IsUrgent, Is.True);

            // Ravi never opened chat before; he still has it unread.
            var ravi = (await _chat.ListAsync(_ravi, _hospital, _ct)).Data!.Single(c => c.Kind == ChatService.Announcement);
            Assert.That(ravi.UnreadCount, Is.EqualTo(1));

            await _chat.MarkReadAsync(_ravi, _hospital, ann.Id, _ct);
            var page = (await _chat.MessagesAsync(_head, _hospital, ann.Id, null, 50, _ct)).Data!;
            Assert.That(page.AudienceCount, Is.EqualTo(4));
            Assert.That(page.Messages.Single().SeenBy, Is.EqualTo(1));

            // An HR manager may post too.
            var managerRole = Role("HR manager: Mary", HrAccess.ApproveLeave);
            _context.UserRoles.Add(new UserRole { UserID = _mary, RoleID = managerRole.RoleID });
            _context.SaveChanges();
            Assert.That((await _chat.SendAsync(_mary, _hospital, ann.Id, "Roster for January is out", false, null, _ct)).Success, Is.True);
        }

        [Test]
        public async Task SomeoneRemoved_CannotPostOrReadNewMessages()
        {
            var group = await IcuGroup();
            await _chat.SendAsync(_mary, _hospital, group, "Before", false, null, _ct);

            var byNeha = await _chat.RemoveMemberAsync(_neha, _hospital, group, _ravi, _ct);
            Assert.That(byNeha.Forbidden, Is.True);

            await _chat.RemoveMemberAsync(_mary, _hospital, group, _ravi, _ct);
            await _chat.SendAsync(_mary, _hospital, group, "After", false, null, _ct);

            Assert.That((await _chat.SendAsync(_ravi, _hospital, group, "Hello?", false, null, _ct)).Success, Is.False);
            var seen = (await _chat.MessagesAsync(_ravi, _hospital, group, null, 50, _ct)).Data!.Messages.Select(m => m.Body);
            Assert.That(seen, Is.EqualTo(new[] { "Before" }));
            Assert.That((await _chat.ListAsync(_ravi, _hospital, _ct)).Data!.Any(c => c.Id == group), Is.False);
        }

        [Test]
        public async Task AChatSomeoneIsNotIn_LooksLikeItDoesNotExist()
        {
            var direct = (await _chat.OpenDirectAsync(_mary, _hospital, _neha, _ct)).Data!.Id;
            var peek = await _chat.MessagesAsync(_ravi, _hospital, direct, null, 50, _ct);
            Assert.That(peek.NotFound, Is.True);
            Assert.That((await _chat.SendAsync(_ravi, _hospital, direct, "hi", false, null, _ct)).NotFound, Is.True);
        }

        [Test]
        public async Task TheSender_CanTakeBackAMessage()
        {
            var direct = (await _chat.OpenDirectAsync(_mary, _hospital, _neha, _ct)).Data!.Id;
            var sent = await _chat.SendAsync(_mary, _hospital, direct, $"@[Neha Tirkey](user:{_neha}) wrong chat", false, null, _ct);

            Assert.That((await _chat.DeleteMessageAsync(_neha, _hospital, sent.Data!.Id, _ct)).Success, Is.False);
            Assert.That((await _chat.DeleteMessageAsync(_mary, _hospital, sent.Data!.Id, _ct)).Success, Is.True);

            var shown = (await _chat.MessagesAsync(_neha, _hospital, direct, null, 50, _ct)).Data!.Messages.Single();
            Assert.That(shown.Deleted, Is.True);
            Assert.That(shown.Body, Is.Empty);
            Assert.That(_context.ChatMentions.Any(), Is.False);
        }

        [Test]
        public async Task OnlyAdminsPost_KeepsOthersReading()
        {
            var g = await _chat.CreateGroupAsync(_mary, _hospital, "Ward notices", new[] { _neha }, true, _ct);
            Assert.That((await _chat.SendAsync(_neha, _hospital, g.Data!.Id, "Can I post?", false, null, _ct)).Forbidden, Is.True);
            Assert.That((await _chat.SendAsync(_mary, _hospital, g.Data!.Id, "Linen change at 6", false, null, _ct)).Success, Is.True);
        }

        [Test]
        public void TheModel_KnowsTheChatForeignKeys_SoTagsAreSavedAfterTheirMessage()
        {
            // The in-memory database does not enforce foreign keys; SQL Server does. Without these EF could
            // insert a tag before its message and every tagged message failed on the real database.
            bool Has<TDependent, TPrincipal>() => _context.Model.FindEntityType(typeof(TDependent))!
                .GetForeignKeys().Any(fk => fk.PrincipalEntityType.ClrType == typeof(TPrincipal));
            Assert.That(Has<ChatMention, ChatMessage>(), Is.True);
            Assert.That(Has<ChatMessage, ChatConversation>(), Is.True);
            Assert.That(Has<ChatMember, ChatConversation>(), Is.True);
        }
    }
}
