using System.Text.RegularExpressions;
using EasyHMSAPI.Application.Common;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace EasyHMSAPI.Application.Services.Implementations
{
    /// <summary>Tells people's open screens that something changed. The API sends it over SignalR; tests use nothing.</summary>
    public interface IChatRealtime
    {
        /// <summary>A message was sent, deleted or read in a chat; each listed person's screen refreshes it.</summary>
        Task ChatChangedAsync(IReadOnlyCollection<Guid> userIds, Guid conversationId, string change, CancellationToken ct);
    }

    /// <summary>
    /// Team chat for staff of one hospital: one-to-one chats, groups anyone makes, and the hospital's
    /// announcements. Messages tag people with @[Name](user:id) or @[Everyone](all) and patients with
    /// #[Name](patient:id). A patient tag is only shown to readers who may see patient records; others
    /// read "a patient". Every call checks that the caller is in the chat.
    /// </summary>
    public class ChatService
    {
        public const string Direct = "DIRECT";
        public const string Group = "GROUP";
        public const string Announcement = "ANNOUNCEMENT";
        public const string PatientPermission = "patients";
        public const long MaxFileBytes = 15L * 1024 * 1024;
        public const int MaxBody = 4000;

        public static readonly string[] FileExtensions =
            { ".jpg", ".jpeg", ".png", ".webp", ".heic", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".txt" };

        private static readonly Regex UserTag = new(@"@\[([^\]\r\n]{1,80})\]\((user:([0-9a-fA-F-]{36})|all)\)", RegexOptions.Compiled);
        private static readonly Regex PatientTag = new(@"#\[([^\]\r\n]{1,80})\]\(patient:([^)\s]{1,50})\)", RegexOptions.Compiled);

        private readonly AppDbContext _context;
        private readonly IChatRealtime? _realtime;
        private readonly IBlobStorageService? _storage;
        private readonly string _container;
        private readonly IChatAlertQueue? _alerts;

        public ChatService(AppDbContext context, IChatRealtime? realtime = null, IBlobStorageService? storage = null, IConfiguration? configuration = null, IChatAlertQueue? alerts = null)
        {
            _context = context;
            _alerts = alerts;
            _realtime = realtime;
            _storage = storage;
            _container = configuration?["BlobStorage:ChatFilesContainer"] ?? "chatfiles";
        }

        // ─── Conversations ────────────────────────────────────────────────

        public async Task<ChatResult<List<ChatConversationDto>>> ListAsync(Guid me, Guid hospitalId, CancellationToken ct)
        {
            if (!await IsMemberOfHospital(me, hospitalId, ct)) return ChatResult<List<ChatConversationDto>>.Denied("You are not part of this hospital.");
            var announcements = await EnsureAnnouncementsAsync(me, hospitalId, ct);

            var mine = await _context.ChatMembers
                .Where(m => m.UserId == me && m.LeftAt == null)
                .Join(_context.ChatConversations.Where(c => c.HospitalId == hospitalId), m => m.ChatConversationId, c => c.ChatConversationId, (m, c) => new { m, c })
                .ToListAsync(ct);

            var list = new List<ChatConversationDto>();
            var canSeePatients = await CanSeePatients(me, hospitalId, ct);
            var canAnnounce = await CanAnnounce(me, hospitalId, ct);
            foreach (var row in mine)
                list.Add(await ToDtoAsync(row.c, row.m, me, canSeePatients, canAnnounce, ct));

            return ChatResult<List<ChatConversationDto>>.Ok(list
                .OrderByDescending(c => c.Kind == Announcement && c.UnreadCount > 0)
                .ThenByDescending(c => c.LastMessageAt ?? DateTime.MinValue)
                .ToList());
        }

        /// <summary>Opens the one-to-one chat with another person at the hospital, making it the first time.</summary>
        public async Task<ChatResult<ChatConversationDto>> OpenDirectAsync(Guid me, Guid hospitalId, Guid other, CancellationToken ct)
        {
            if (!await IsMemberOfHospital(me, hospitalId, ct)) return ChatResult<ChatConversationDto>.Denied("You are not part of this hospital.");
            if (other == me) return ChatResult<ChatConversationDto>.Fail("Choose someone else to message.");
            if (!await IsMemberOfHospital(other, hospitalId, ct)) return ChatResult<ChatConversationDto>.Fail("That person is not part of this hospital.");

            var key = DirectKey(me, other);
            var convo = await _context.ChatConversations.FirstOrDefaultAsync(c => c.HospitalId == hospitalId && c.DirectKey == key, ct);
            if (convo == null)
            {
                convo = new ChatConversation { HospitalId = hospitalId, Kind = Direct, DirectKey = key, CreatedByUserId = me };
                _context.ChatConversations.Add(convo);
                _context.ChatMembers.Add(new ChatMember { ChatConversationId = convo.ChatConversationId, UserId = me });
                _context.ChatMembers.Add(new ChatMember { ChatConversationId = convo.ChatConversationId, UserId = other });
                await _context.SaveChangesAsync(ct);
            }
            var member = await _context.ChatMembers.FirstAsync(m => m.ChatConversationId == convo.ChatConversationId && m.UserId == me, ct);
            return ChatResult<ChatConversationDto>.Ok(await ToDtoAsync(convo, member, me, await CanSeePatients(me, hospitalId, ct), false, ct));
        }

        public async Task<ChatResult<ChatConversationDto>> CreateGroupAsync(Guid me, Guid hospitalId, string? title, IEnumerable<Guid> memberIds, bool onlyAdminsPost, CancellationToken ct)
        {
            if (!await IsMemberOfHospital(me, hospitalId, ct)) return ChatResult<ChatConversationDto>.Denied("You are not part of this hospital.");
            var name = (title ?? string.Empty).Trim();
            if (name.Length == 0) return ChatResult<ChatConversationDto>.Fail("Give the group a name.");
            if (name.Length > 120) return ChatResult<ChatConversationDto>.Fail("Keep the group name under 120 characters.");

            var ids = memberIds.Where(i => i != Guid.Empty && i != me).Distinct().ToList();
            var valid = await HospitalUserIds(hospitalId, ids, ct);
            if (valid.Count == 0) return ChatResult<ChatConversationDto>.Fail("Add at least one other person.");

            var convo = new ChatConversation { HospitalId = hospitalId, Kind = Group, Title = name, OnlyAdminsPost = onlyAdminsPost, CreatedByUserId = me };
            _context.ChatConversations.Add(convo);
            var mine = new ChatMember { ChatConversationId = convo.ChatConversationId, UserId = me, IsAdmin = true, LastReadAt = DateTime.UtcNow };
            _context.ChatMembers.Add(mine);
            foreach (var id in valid)
                _context.ChatMembers.Add(new ChatMember { ChatConversationId = convo.ChatConversationId, UserId = id });
            await _context.SaveChangesAsync(ct);
            await Notify(valid, convo.ChatConversationId, "added", ct);
            return ChatResult<ChatConversationDto>.Ok(await ToDtoAsync(convo, mine, me, await CanSeePatients(me, hospitalId, ct), false, ct));
        }

        public async Task<ChatResult<ChatDetailsDto>> DetailsAsync(Guid me, Guid hospitalId, Guid conversationId, CancellationToken ct)
        {
            var (convo, member, error) = await OpenAsync<ChatDetailsDto>(me, hospitalId, conversationId, ct);
            if (error != null) return error;

            var canSeePatients = await CanSeePatients(me, hospitalId, ct);
            var dto = new ChatDetailsDto { Conversation = await ToDtoAsync(convo!, member!, me, canSeePatients, await CanAnnounce(me, hospitalId, ct), ct) };

            if (convo!.Kind != Announcement)
            {
                var members = await _context.ChatMembers.Where(m => m.ChatConversationId == conversationId && m.LeftAt == null).ToListAsync(ct);
                var names = await HrAccess.NamesAsync(_context, members.Select(m => m.UserId), ct);
                var roles = await RoleNames(hospitalId, members.Select(m => m.UserId), ct);
                dto.Members = members
                    .Select(m => new ChatMemberDto { UserId = m.UserId, Name = names.GetValueOrDefault(m.UserId, "Staff"), Role = roles.GetValueOrDefault(m.UserId), IsAdmin = m.IsAdmin, IsMe = m.UserId == me })
                    .OrderByDescending(m => m.IsAdmin).ThenBy(m => m.Name).ToList();
            }
            dto.AudienceCount = convo.Kind == Announcement
                ? await _context.HospitalUsers.Where(h => h.HospitalID == hospitalId).Select(h => h.UserID).Distinct().CountAsync(ct)
                : dto.Members.Count;
            dto.CreatedByName = (await HrAccess.NamesAsync(_context, new[] { convo.CreatedByUserId }, ct)).GetValueOrDefault(convo.CreatedByUserId);

            var files = await _context.ChatMessages
                .Where(m => m.ChatConversationId == conversationId && m.DeletedAt == null && m.FileName != null)
                .OrderByDescending(m => m.CreatedAt).Take(30).ToListAsync(ct);
            var senders = await HrAccess.NamesAsync(_context, files.Select(f => f.SenderUserId), ct);
            foreach (var f in files)
                dto.Files.Add(await FileDto(f, senders.GetValueOrDefault(f.SenderUserId), ct));

            if (canSeePatients)
            {
                var patientIds = await _context.ChatMentions
                    .Where(x => x.ChatConversationId == conversationId && x.Kind == "PATIENT" && x.PatientId != null)
                    .OrderByDescending(x => x.CreatedAt).Select(x => x.PatientId!).Distinct().Take(20).ToListAsync(ct);
                dto.Patients = await PatientCards(hospitalId, patientIds, ct);
            }
            return ChatResult<ChatDetailsDto>.Ok(dto);
        }

        public async Task<ChatResult<ChatDetailsDto>> AddMembersAsync(Guid me, Guid hospitalId, Guid conversationId, IEnumerable<Guid> userIds, CancellationToken ct)
        {
            var (convo, member, error) = await OpenAsync<ChatDetailsDto>(me, hospitalId, conversationId, ct);
            if (error != null) return error;
            if (convo!.Kind != Group) return ChatResult<ChatDetailsDto>.Fail("People can only be added to a group.");
            if (!member!.IsAdmin) return ChatResult<ChatDetailsDto>.Denied("Only the group's admins can add people.");

            var valid = await HospitalUserIds(hospitalId, userIds.Distinct().ToList(), ct);
            var existing = await _context.ChatMembers.Where(m => m.ChatConversationId == conversationId).ToListAsync(ct);
            var added = new List<Guid>();
            foreach (var id in valid)
            {
                var row = existing.FirstOrDefault(m => m.UserId == id);
                if (row == null) { _context.ChatMembers.Add(new ChatMember { ChatConversationId = conversationId, UserId = id }); added.Add(id); }
                else if (row.LeftAt != null) { row.LeftAt = null; row.JoinedAt = DateTime.UtcNow; added.Add(id); }
            }
            await _context.SaveChangesAsync(ct);
            await Notify(added, conversationId, "added", ct);
            return await DetailsAsync(me, hospitalId, conversationId, ct);
        }

        /// <summary>A group admin removes someone, or anyone leaves a group themselves.</summary>
        public async Task<ChatResult<ChatDetailsDto>> RemoveMemberAsync(Guid me, Guid hospitalId, Guid conversationId, Guid userId, CancellationToken ct)
        {
            var (convo, member, error) = await OpenAsync<ChatDetailsDto>(me, hospitalId, conversationId, ct);
            if (error != null) return error;
            if (convo!.Kind != Group) return ChatResult<ChatDetailsDto>.Fail("Only a group has people to remove.");
            if (userId != me && !member!.IsAdmin) return ChatResult<ChatDetailsDto>.Denied("Only the group's admins can remove people.");

            var row = await _context.ChatMembers.FirstOrDefaultAsync(m => m.ChatConversationId == conversationId && m.UserId == userId && m.LeftAt == null, ct);
            if (row == null) return ChatResult<ChatDetailsDto>.Missing("That person is not in the group.");
            row.LeftAt = DateTime.UtcNow;
            if (row.IsAdmin)
            {
                row.IsAdmin = false;
                // A group always keeps an admin: the longest-standing member takes over.
                var others = await _context.ChatMembers.Where(m => m.ChatConversationId == conversationId && m.LeftAt == null && m.UserId != userId).ToListAsync(ct);
                if (others.Count > 0 && !others.Any(o => o.IsAdmin))
                    others.OrderBy(o => o.JoinedAt).First().IsAdmin = true;
            }
            await _context.SaveChangesAsync(ct);
            if (userId == me) return ChatResult<ChatDetailsDto>.Ok(new ChatDetailsDto());
            return await DetailsAsync(me, hospitalId, conversationId, ct);
        }

        public async Task<ChatResult<bool>> SetMutedAsync(Guid me, Guid hospitalId, Guid conversationId, bool muted, CancellationToken ct)
        {
            var (_, member, error) = await OpenAsync<bool>(me, hospitalId, conversationId, ct);
            if (error != null) return error;
            member!.Muted = muted;
            await _context.SaveChangesAsync(ct);
            return ChatResult<bool>.Ok(muted);
        }

        public async Task<ChatResult<bool>> MarkReadAsync(Guid me, Guid hospitalId, Guid conversationId, CancellationToken ct)
        {
            var (convo, member, error) = await OpenAsync<bool>(me, hospitalId, conversationId, ct);
            if (error != null) return error;
            member!.LastReadAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(ct);
            // Senders' screens update "Seen by"; announcements are too wide to tell everyone.
            if (convo!.Kind != Announcement)
                await Notify(await ActiveMemberIds(conversationId, ct), conversationId, "read", ct);
            return ChatResult<bool>.Ok(true);
        }

        // ─── Messages ─────────────────────────────────────────────────────

        public async Task<ChatResult<ChatMessagesPageDto>> MessagesAsync(Guid me, Guid hospitalId, Guid conversationId, DateTime? before, int take, CancellationToken ct)
        {
            var (convo, member, error) = await OpenAsync<ChatMessagesPageDto>(me, hospitalId, conversationId, ct);
            if (error != null) return error;
            take = Math.Clamp(take, 1, 100);

            var q = _context.ChatMessages.Where(m => m.ChatConversationId == conversationId);
            // Someone who left keeps what was said while they were in the group.
            if (member!.LeftAt != null) q = q.Where(m => m.CreatedAt <= member.LeftAt);
            if (before.HasValue) q = q.Where(m => m.CreatedAt < before.Value);
            var rows = await q.OrderByDescending(m => m.CreatedAt).Take(take + 1).ToListAsync(ct);
            var hasMore = rows.Count > take;
            rows = rows.Take(take).OrderBy(m => m.CreatedAt).ToList();

            var canSeePatients = await CanSeePatients(me, hospitalId, ct);
            var names = await HrAccess.NamesAsync(_context, rows.Select(r => r.SenderUserId), ct);
            var ids = rows.Select(r => r.ChatMessageId).ToList();
            var mentions = await _context.ChatMentions.Where(x => ids.Contains(x.ChatMessageId)).ToListAsync(ct);
            var patientIds = mentions.Where(x => x.Kind == "PATIENT" && x.PatientId != null).Select(x => x.PatientId!).Distinct().ToList();
            var cards = canSeePatients ? await PatientCards(hospitalId, patientIds, ct) : new List<ChatPatientDto>();

            // Read positions of everyone else, for "Seen by" on the reader's own messages.
            var readers = convo!.Kind == Announcement
                ? new List<ChatMember>()
                : await _context.ChatMembers.Where(m => m.ChatConversationId == conversationId && m.UserId != me && m.LeftAt == null && m.LastReadAt != null).ToListAsync(ct);
            var readerNames = await HrAccess.NamesAsync(_context, readers.Select(r => r.UserId), ct);
            var announcementReads = convo.Kind == Announcement
                ? await _context.ChatMembers.Where(m => m.ChatConversationId == conversationId && m.UserId != me && m.LastReadAt != null).Select(m => m.LastReadAt!.Value).ToListAsync(ct)
                : new List<DateTime>();

            var page = new ChatMessagesPageDto { HasMore = hasMore };
            if (convo.Kind == Announcement)
                page.AudienceCount = await _context.HospitalUsers.Where(h => h.HospitalID == hospitalId).Select(h => h.UserID).Distinct().CountAsync(ct);

            foreach (var r in rows)
            {
                var mine = r.SenderUserId == me;
                var dto = new ChatMessageDto
                {
                    Id = r.ChatMessageId,
                    ConversationId = r.ChatConversationId,
                    SenderUserId = r.SenderUserId,
                    SenderName = names.GetValueOrDefault(r.SenderUserId, "Staff"),
                    Body = r.DeletedAt != null ? string.Empty : ForReader(r.Body, canSeePatients),
                    IsUrgent = r.IsUrgent,
                    IsMine = mine,
                    Deleted = r.DeletedAt != null,
                    CreatedAt = r.CreatedAt,
                    MentionsMe = mentions.Any(x => x.ChatMessageId == r.ChatMessageId && x.Kind == "USER" && x.UserId == me),
                };
                if (r.DeletedAt == null)
                {
                    if (r.FileName != null) dto.File = await FileDto(r, dto.SenderName, ct);
                    var tagged = mentions.Where(x => x.ChatMessageId == r.ChatMessageId && x.Kind == "PATIENT").Select(x => x.PatientId).ToHashSet();
                    dto.Patients = cards.Where(c => tagged.Contains(c.PatientId)).ToList();
                }
                if (mine)
                {
                    if (convo.Kind == Announcement)
                        dto.SeenBy = announcementReads.Count(t => t >= r.CreatedAt);
                    else
                    {
                        var seen = readers.Where(x => x.LastReadAt >= r.CreatedAt).ToList();
                        dto.SeenBy = seen.Count;
                        dto.SeenByNames = seen.Select(x => readerNames.GetValueOrDefault(x.UserId, "Staff")).Take(3).ToList();
                    }
                }
                page.Messages.Add(dto);
            }
            return ChatResult<ChatMessagesPageDto>.Ok(page);
        }

        /// <summary>
        /// Sends a message, with an optional file. Tags of people outside the chat, and patient tags
        /// from someone who may not see patient records, are refused rather than silently dropped.
        /// </summary>
        public async Task<ChatResult<ChatMessageDto>> SendAsync(Guid me, Guid hospitalId, Guid conversationId, string? body, bool urgent, IFormFile? file, CancellationToken ct)
        {
            var (convo, member, error) = await OpenAsync<ChatMessageDto>(me, hospitalId, conversationId, ct);
            if (error != null) return error;
            if (member!.LeftAt != null) return ChatResult<ChatMessageDto>.Denied("You are no longer in this group.");

            var canAnnounce = await CanAnnounce(me, hospitalId, ct);
            if (!CanPost(convo!, member, canAnnounce))
                return ChatResult<ChatMessageDto>.Denied(convo!.Kind == Announcement
                    ? "Only the Admin doctor and HR managers post announcements."
                    : "Only the group's admins can post here.");

            var text = (body ?? string.Empty).Trim();
            if (text.Length == 0 && file == null) return ChatResult<ChatMessageDto>.Fail("Write a message or attach a file.");
            if (text.Length > MaxBody) return ChatResult<ChatMessageDto>.Fail($"Keep a message under {MaxBody} characters.");
            if (file != null)
            {
                var problem = CheckFile(file);
                if (problem != null) return ChatResult<ChatMessageDto>.Fail(problem);
                if (_storage == null) return ChatResult<ChatMessageDto>.Fail("File storage is not set up on this server.");
            }

            // People tagged: only those in the chat (everyone at the hospital for announcements).
            var audience = convo.Kind == Announcement
                ? await _context.HospitalUsers.Where(h => h.HospitalID == hospitalId).Select(h => h.UserID).Distinct().ToListAsync(ct)
                : await ActiveMemberIds(conversationId, ct);
            var tagged = new HashSet<Guid>();
            foreach (Match m in UserTag.Matches(text))
            {
                if (m.Groups[2].Value == "all")
                {
                    if (convo.Kind == Announcement) continue; // announcements already reach everyone
                    foreach (var u in audience) tagged.Add(u);
                    continue;
                }
                var id = Guid.Parse(m.Groups[3].Value);
                if (!audience.Contains(id)) return ChatResult<ChatMessageDto>.Fail($"{m.Groups[1].Value} is not in this chat.");
                tagged.Add(id);
            }
            tagged.Remove(me);

            var patients = PatientTag.Matches(text).Select(m => m.Groups[2].Value).Distinct().ToList();
            if (patients.Count > 0)
            {
                if (!await CanSeePatients(me, hospitalId, ct)) return ChatResult<ChatMessageDto>.Denied("You cannot tag patients.");
                var known = await _context.PatientRegistrations.Where(p => p.HospitalId == hospitalId && p.PatientId != null && patients.Contains(p.PatientId!)).Select(p => p.PatientId!).ToListAsync(ct);
                var missing = patients.Except(known).ToList();
                if (missing.Count > 0) return ChatResult<ChatMessageDto>.Fail($"No patient {missing[0]} at this hospital.");
            }

            var msg = new ChatMessage
            {
                ChatConversationId = conversationId,
                HospitalId = hospitalId,
                SenderUserId = me,
                Body = text,
                IsUrgent = urgent && convo.Kind == Announcement,
            };
            if (file != null)
            {
                var url = await _storage!.UploadAsync(msg.ChatMessageId.ToString(), file, _container, ct);
                msg.FileName = Path.GetFileName(file.FileName);
                msg.FileContentType = file.ContentType;
                msg.FileSizeBytes = file.Length;
                msg.FileUrl = url.Length <= 2000 ? url : KeyPrefix(msg.ChatMessageId);
            }
            _context.ChatMessages.Add(msg);
            foreach (var u in tagged)
                _context.ChatMentions.Add(new ChatMention { ChatMessageId = msg.ChatMessageId, ChatConversationId = conversationId, Kind = "USER", UserId = u, CreatedAt = msg.CreatedAt });
            foreach (var p in patients)
                _context.ChatMentions.Add(new ChatMention { ChatMessageId = msg.ChatMessageId, ChatConversationId = conversationId, Kind = "PATIENT", PatientId = p, CreatedAt = msg.CreatedAt });
            convo.LastMessageAt = msg.CreatedAt;
            member.LastReadAt = msg.CreatedAt;
            // Someone who had left a one-to-one chat is back in it when the other writes.
            if (convo.Kind == Direct)
                foreach (var other in await _context.ChatMembers.Where(m => m.ChatConversationId == conversationId && m.LeftAt != null).ToListAsync(ct))
                    other.LeftAt = null;
            await _context.SaveChangesAsync(ct);

            await Notify(audience, conversationId, "message", ct);
            _alerts?.Enqueue(msg.ChatMessageId); // phone and desktop notifications go out in the background
            var page = await MessagesAsync(me, hospitalId, conversationId, null, 1, ct);
            var sent = page.Data?.Messages.LastOrDefault(m => m.Id == msg.ChatMessageId);
            return sent != null ? ChatResult<ChatMessageDto>.Ok(sent) : ChatResult<ChatMessageDto>.Ok(new ChatMessageDto { Id = msg.ChatMessageId, ConversationId = conversationId, Body = text, IsMine = true, CreatedAt = msg.CreatedAt });
        }

        /// <summary>The sender takes back a message; it shows as "Message removed". Tags go with it.</summary>
        public async Task<ChatResult<bool>> DeleteMessageAsync(Guid me, Guid hospitalId, Guid messageId, CancellationToken ct)
        {
            var msg = await _context.ChatMessages.FirstOrDefaultAsync(m => m.ChatMessageId == messageId && m.HospitalId == hospitalId, ct);
            if (msg == null || msg.SenderUserId != me) return ChatResult<bool>.Missing("Message not found.");
            if (msg.DeletedAt != null) return ChatResult<bool>.Ok(true);
            msg.DeletedAt = DateTime.UtcNow;
            _context.ChatMentions.RemoveRange(_context.ChatMentions.Where(x => x.ChatMessageId == messageId));
            await _context.SaveChangesAsync(ct);
            await Notify(await ActiveMemberIds(msg.ChatConversationId, ct), msg.ChatConversationId, "message", ct);
            return ChatResult<bool>.Ok(true);
        }

        // ─── People, patients, the bell ───────────────────────────────────

        public async Task<ChatResult<List<ChatPersonDto>>> PeopleAsync(Guid me, Guid hospitalId, string? query, CancellationToken ct)
        {
            if (!await IsMemberOfHospital(me, hospitalId, ct)) return ChatResult<List<ChatPersonDto>>.Denied("You are not part of this hospital.");
            var ids = await _context.HospitalUsers.Where(h => h.HospitalID == hospitalId && h.UserID != me).Select(h => h.UserID).Distinct().ToListAsync(ct);
            var names = await HrAccess.NamesAsync(_context, ids, ct);
            var roles = await RoleNames(hospitalId, ids, ct);
            var q = (query ?? string.Empty).Trim().ToLowerInvariant();
            return ChatResult<List<ChatPersonDto>>.Ok(names
                .Select(n => new ChatPersonDto { UserId = n.Key, Name = n.Value, Role = roles.GetValueOrDefault(n.Key) })
                .Where(p => q.Length == 0 || p.Name.ToLowerInvariant().Contains(q) || (p.Role ?? "").ToLowerInvariant().Contains(q))
                .OrderBy(p => p.Name).Take(50).ToList());
        }

        /// <summary>Patients to tag: by UHID or name. Only for staff who may see patient records.</summary>
        public async Task<ChatResult<List<ChatPatientDto>>> PatientsAsync(Guid me, Guid hospitalId, string? query, CancellationToken ct)
        {
            if (!await CanSeePatients(me, hospitalId, ct)) return ChatResult<List<ChatPatientDto>>.Denied("You cannot tag patients.");
            var q = (query ?? string.Empty).Trim();
            if (q.Length < 2) return ChatResult<List<ChatPatientDto>>.Ok(new());
            var ids = await _context.PatientRegistrations
                .Where(p => p.HospitalId == hospitalId && p.PatientId != null && (p.PatientId!.Contains(q) || (p.FullName != null && p.FullName.Contains(q))))
                .OrderByDescending(p => p.RegisteredAt).Select(p => p.PatientId!).Distinct().Take(10).ToListAsync(ct);
            return ChatResult<List<ChatPatientDto>>.Ok(await PatientCards(hospitalId, ids, ct));
        }

        /// <summary>The chat bell: tags of the reader, unread one-to-one messages and announcements, newest first.</summary>
        public async Task<ChatResult<ChatNotificationsDto>> NotificationsAsync(Guid me, Guid hospitalId, CancellationToken ct)
        {
            var listed = await ListAsync(me, hospitalId, ct);
            if (!listed.Success) return new ChatResult<ChatNotificationsDto> { Forbidden = listed.Forbidden, Message = listed.Message };
            var chats = listed.Data!;
            var canSeePatients = await CanSeePatients(me, hospitalId, ct);
            var reads = await _context.ChatMembers.Where(m => m.UserId == me).ToDictionaryAsync(m => m.ChatConversationId, m => m.LastReadAt, ct);
            var since = DateTime.UtcNow.AddDays(-14);

            var mentionRows = await _context.ChatMentions
                .Where(x => x.UserId == me && x.Kind == "USER" && x.CreatedAt >= since)
                .Join(_context.ChatMessages.Where(m => m.HospitalId == hospitalId && m.DeletedAt == null), x => x.ChatMessageId, m => m.ChatMessageId, (x, m) => m)
                .OrderByDescending(m => m.CreatedAt).Take(20).ToListAsync(ct);

            var latest = await _context.ChatMessages
                .Where(m => m.HospitalId == hospitalId && m.DeletedAt == null && m.SenderUserId != me && m.CreatedAt >= since)
                .Join(_context.ChatConversations.Where(c => c.Kind == Direct || c.Kind == Announcement), m => m.ChatConversationId, c => c.ChatConversationId, (m, c) => m)
                .OrderByDescending(m => m.CreatedAt).Take(60).ToListAsync(ct);
            var myChats = chats.ToDictionary(c => c.Id);
            latest = latest.Where(m => myChats.ContainsKey(m.ChatConversationId)).GroupBy(m => m.ChatConversationId).Select(g => g.First()).ToList();

            var names = await HrAccess.NamesAsync(_context, mentionRows.Concat(latest).Select(m => m.SenderUserId), ct);
            bool Unread(ChatMessage m) => !reads.TryGetValue(m.ChatConversationId, out var r) || r == null || m.CreatedAt > r;

            var items = new List<ChatNotificationDto>();
            foreach (var m in mentionRows.Where(m => myChats.ContainsKey(m.ChatConversationId)))
                items.Add(Item("MENTION", m));
            foreach (var m in latest.Where(m => items.All(i => i.MessageId != m.ChatMessageId)))
                items.Add(Item(myChats[m.ChatConversationId].Kind == Announcement ? "ANNOUNCEMENT" : "DIRECT", m));

            return ChatResult<ChatNotificationsDto>.Ok(new ChatNotificationsDto
            {
                UnreadMessages = chats.Where(c => !c.Muted).Sum(c => c.UnreadCount),
                UnreadMentions = chats.Sum(c => c.MentionCount),
                Items = items.OrderByDescending(i => i.At).Take(30).ToList(),
            });

            ChatNotificationDto Item(string kind, ChatMessage m) => new()
            {
                Kind = kind,
                ConversationId = m.ChatConversationId,
                MessageId = m.ChatMessageId,
                ConversationTitle = myChats[m.ChatConversationId].Title,
                SenderName = names.GetValueOrDefault(m.SenderUserId, "Staff"),
                Preview = Preview(m, canSeePatients),
                At = m.CreatedAt,
                Unread = Unread(m),
                IsUrgent = m.IsUrgent,
            };
        }

        // ─── Rules ────────────────────────────────────────────────────────

        public static bool CanPost(ChatConversation c, ChatMember m, bool canAnnounce) =>
            c.Kind == Announcement ? canAnnounce : (!c.OnlyAdminsPost || m.IsAdmin);

        public static string DirectKey(Guid a, Guid b)
        {
            var (x, y) = string.CompareOrdinal(a.ToString(), b.ToString()) < 0 ? (a, b) : (b, a);
            return $"{x:N}{y:N}";
        }

        /// <summary>Patient tags become "A patient" for readers who may not see patient records.</summary>
        public static string ForReader(string body, bool canSeePatients) =>
            canSeePatients ? body : PatientTag.Replace(body, "#[A patient](patient:hidden)");

        /// <summary>The message as plain words for lists and the bell: @Name, #Name or "a patient".</summary>
        public static string Preview(ChatMessage m, bool canSeePatients)
        {
            if (m.DeletedAt != null) return "Message removed";
            var text = UserTag.Replace(m.Body, x => "@" + x.Groups[1].Value);
            text = PatientTag.Replace(text, x => canSeePatients ? "#" + x.Groups[1].Value : "a patient");
            if (text.Length == 0 && m.FileName != null) text = "Sent a file: " + m.FileName;
            return text.Length > 140 ? text[..140] + "…" : text;
        }

        public static string? CheckFile(IFormFile file)
        {
            if (file.Length <= 0) return "The file is empty.";
            if (file.Length > MaxFileBytes) return "Files can be up to 15 MB.";
            var ext = Path.GetExtension(file.FileName ?? string.Empty).ToLowerInvariant();
            if (!FileExtensions.Contains(ext)) return "Send a photo, PDF, Word, Excel or text file.";
            return null;
        }

        // ─── Helpers ──────────────────────────────────────────────────────

        private async Task<(ChatConversation? convo, ChatMember? member, ChatResult<T>? error)> OpenAsync<T>(Guid me, Guid hospitalId, Guid conversationId, CancellationToken ct)
        {
            var convo = await _context.ChatConversations.FirstOrDefaultAsync(c => c.ChatConversationId == conversationId && c.HospitalId == hospitalId, ct);
            if (convo == null) return (null, null, ChatResult<T>.Missing());
            var member = await _context.ChatMembers.FirstOrDefaultAsync(m => m.ChatConversationId == conversationId && m.UserId == me, ct);
            if (convo.Kind == Announcement && member == null && await IsMemberOfHospital(me, hospitalId, ct))
            {
                member = new ChatMember { ChatConversationId = conversationId, UserId = me };
                _context.ChatMembers.Add(member);
                await _context.SaveChangesAsync(ct);
            }
            // Someone removed from a group can still read up to when they left, but not a chat they were never in.
            if (member == null || (member.LeftAt != null && convo.Kind != Group)) return (null, null, ChatResult<T>.Missing());
            return (convo, member, null);
        }

        /// <summary>Every hospital has one announcements chat; everyone there is in it.</summary>
        private async Task<ChatConversation> EnsureAnnouncementsAsync(Guid me, Guid hospitalId, CancellationToken ct)
        {
            var convo = await _context.ChatConversations.FirstOrDefaultAsync(c => c.HospitalId == hospitalId && c.Kind == Announcement, ct);
            if (convo == null)
            {
                convo = new ChatConversation { HospitalId = hospitalId, Kind = Announcement, Title = "Hospital announcements", CreatedByUserId = me };
                _context.ChatConversations.Add(convo);
            }
            if (!await _context.ChatMembers.AnyAsync(m => m.ChatConversationId == convo.ChatConversationId && m.UserId == me, ct))
                _context.ChatMembers.Add(new ChatMember { ChatConversationId = convo.ChatConversationId, UserId = me });
            await _context.SaveChangesAsync(ct);
            return convo;
        }

        private async Task<ChatConversationDto> ToDtoAsync(ChatConversation c, ChatMember m, Guid me, bool canSeePatients, bool canAnnounce, CancellationToken ct)
        {
            var dto = new ChatConversationDto
            {
                Id = c.ChatConversationId,
                Kind = c.Kind,
                Title = c.Title ?? string.Empty,
                LastMessageAt = c.LastMessageAt,
                Muted = m.Muted,
                IsAdmin = m.IsAdmin,
                CanPost = m.LeftAt == null && CanPost(c, m, canAnnounce),
            };
            if (c.Kind == Direct)
            {
                var other = await _context.ChatMembers.Where(x => x.ChatConversationId == c.ChatConversationId && x.UserId != me).Select(x => x.UserId).FirstOrDefaultAsync(ct);
                dto.OtherUserId = other;
                dto.Title = (await HrAccess.NamesAsync(_context, new[] { other }, ct)).GetValueOrDefault(other, "Staff");
                dto.Subtitle = (await RoleNames(c.HospitalId, new[] { other }, ct)).GetValueOrDefault(other);
                dto.MemberCount = 2;
            }
            else if (c.Kind == Group)
            {
                dto.MemberCount = await _context.ChatMembers.CountAsync(x => x.ChatConversationId == c.ChatConversationId && x.LeftAt == null, ct);
                dto.Subtitle = $"{dto.MemberCount} members";
            }
            else
            {
                dto.MemberCount = await _context.HospitalUsers.Where(h => h.HospitalID == c.HospitalId).Select(h => h.UserID).Distinct().CountAsync(ct);
                dto.Subtitle = "Only the Admin doctor and HR managers post";
            }

            var visible = _context.ChatMessages.Where(x => x.ChatConversationId == c.ChatConversationId && x.DeletedAt == null);
            if (m.LeftAt != null) visible = visible.Where(x => x.CreatedAt <= m.LeftAt);
            var last = await visible.OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(ct);
            if (last != null)
            {
                dto.LastMessagePreview = Preview(last, canSeePatients);
                dto.LastMessageSender = last.SenderUserId == me ? "You" : (await HrAccess.NamesAsync(_context, new[] { last.SenderUserId }, ct)).GetValueOrDefault(last.SenderUserId, "Staff");
            }
            var unread = visible.Where(x => x.SenderUserId != me && (m.LastReadAt == null || x.CreatedAt > m.LastReadAt));
            dto.UnreadCount = await unread.CountAsync(ct);
            dto.MentionCount = dto.UnreadCount == 0 ? 0 : await unread.CountAsync(x => _context.ChatMentions.Any(t => t.ChatMessageId == x.ChatMessageId && t.UserId == me), ct);
            return dto;
        }

        private async Task<ChatFileDto> FileDto(ChatMessage m, string? sender, CancellationToken ct)
        {
            string? url = m.FileUrl != null && m.FileUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? m.FileUrl : null;
            if (_storage != null)
            {
                var fresh = await _storage.RefreshUrlAsync(_container, KeyPrefix(m.ChatMessageId), url, ct);
                if (fresh != null && fresh.StartsWith("http", StringComparison.OrdinalIgnoreCase)) url = fresh;
            }
            return new ChatFileDto { MessageId = m.ChatMessageId, FileName = m.FileName ?? "file", ContentType = m.FileContentType, SizeBytes = m.FileSizeBytes ?? 0, Url = url, SentAt = m.CreatedAt, SenderName = sender };
        }

        private string KeyPrefix(Guid messageId) => $"{messageId}_{_container}";

        private async Task<List<ChatPatientDto>> PatientCards(Guid hospitalId, List<string> patientIds, CancellationToken ct)
        {
            if (patientIds.Count == 0) return new();
            var regs = await _context.PatientRegistrations
                .Where(p => p.HospitalId == hospitalId && p.PatientId != null && patientIds.Contains(p.PatientId!))
                .Select(p => new { p.PatientId, p.FullName, p.Age, p.AgeUnit, p.Sex })
                .ToListAsync(ct);
            var admitted = await _context.Admission
                .Where(a => a.HospitalId == hospitalId && patientIds.Contains(a.PatientId) && a.StatusCode == "ADMITTED")
                .Select(a => new { a.PatientId, a.AdmissionNo })
                .ToListAsync(ct);
            return patientIds
                .Select(id => regs.FirstOrDefault(r => r.PatientId == id))
                .Where(r => r != null)
                .Select(r => new ChatPatientDto
                {
                    PatientId = r!.PatientId!,
                    Name = string.IsNullOrWhiteSpace(r.FullName) ? r.PatientId! : r.FullName!.Trim(),
                    AgeSex = string.Join(" ", new[]
                    {
                        r.Age.HasValue ? $"{r.Age}{(string.IsNullOrEmpty(r.AgeUnit) || r.AgeUnit!.StartsWith("Y", StringComparison.OrdinalIgnoreCase) ? "" : r.AgeUnit!.Substring(0, 1).ToLowerInvariant())}" : null,
                        string.IsNullOrWhiteSpace(r.Sex) ? null : r.Sex!.Substring(0, 1).ToUpperInvariant(),
                    }.Where(s => s != null)),
                    Status = admitted.FirstOrDefault(a => a.PatientId == r.PatientId) is { } a ? $"Admitted, {a.AdmissionNo}" : null,
                })
                .ToList();
        }

        private Task<bool> IsMemberOfHospital(Guid userId, Guid hospitalId, CancellationToken ct) =>
            CallerGuards.IsHospitalMemberAsync(_context, userId, hospitalId, ct);

        private async Task<bool> CanSeePatients(Guid me, Guid hospitalId, CancellationToken ct) =>
            await CallerGuards.IsAdminAtHospitalAsync(_context, me, hospitalId, ct)
            || await CallerGuards.HasPermissionAtHospitalAsync(_context, me, hospitalId, PatientPermission, ct);

        /// <summary>The Admin doctor and HR managers post announcements.</summary>
        private async Task<bool> CanAnnounce(Guid me, Guid hospitalId, CancellationToken ct) =>
            await CallerGuards.IsAdminAtHospitalAsync(_context, me, hospitalId, ct)
            || (await HrAccess.ManagersAsync(_context, hospitalId, new[] { me }, ct)).Count > 0;

        private async Task<List<Guid>> HospitalUserIds(Guid hospitalId, List<Guid> ids, CancellationToken ct) =>
            ids.Count == 0 ? new() : await _context.HospitalUsers.Where(h => h.HospitalID == hospitalId && ids.Contains(h.UserID)).Select(h => h.UserID).Distinct().ToListAsync(ct);

        private Task<List<Guid>> ActiveMemberIds(Guid conversationId, CancellationToken ct) =>
            _context.ChatMembers.Where(m => m.ChatConversationId == conversationId && m.LeftAt == null).Select(m => m.UserId).ToListAsync(ct);

        /// <summary>A short role for each person: their staff designation, else their main role name.</summary>
        private async Task<Dictionary<Guid, string>> RoleNames(Guid hospitalId, IEnumerable<Guid> userIds, CancellationToken ct)
        {
            var ids = userIds.Distinct().ToList();
            var staff = await _context.HrEmployee.Where(e => e.HospitalId == hospitalId && e.UserId != null && ids.Contains(e.UserId!.Value))
                .Select(e => new { UserId = e.UserId!.Value, e.Designation }).ToListAsync(ct);
            var roles = await _context.UserRoles.Where(r => ids.Contains(r.UserID) && (r.Role.HospitalID == null || r.Role.HospitalID == hospitalId) && (r.Role.Description == null || !r.Role.Description.StartsWith("hr-access:")))
                .Select(r => new { r.UserID, r.Role.RoleName }).ToListAsync(ct);
            var result = new Dictionary<Guid, string>();
            foreach (var id in ids)
            {
                var d = staff.FirstOrDefault(s => s.UserId == id)?.Designation;
                var r = roles.FirstOrDefault(x => x.UserID == id)?.RoleName;
                var label = !string.IsNullOrWhiteSpace(d) ? d : r == "AdminDoctor" ? "Admin doctor" : r;
                if (!string.IsNullOrWhiteSpace(label)) result[id] = label!;
            }
            return result;
        }

        private Task Notify(IReadOnlyCollection<Guid> userIds, Guid conversationId, string change, CancellationToken ct) =>
            _realtime == null || userIds.Count == 0 ? Task.CompletedTask : _realtime.ChatChangedAsync(userIds, conversationId, change, ct);
    }
}
