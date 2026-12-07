using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using EasyHMSAPI.Application.Common;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using EasyHMSAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Services.Implementations
{
    /// <summary>Messages waiting to be turned into notifications. Sending a message only drops its id here.</summary>
    public interface IChatAlertQueue
    {
        void Enqueue(Guid chatMessageId);
        ChannelReader<Guid> Reader { get; }
    }

    public sealed class ChatAlertQueue : IChatAlertQueue
    {
        private readonly Channel<Guid> _channel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(5000) { FullMode = BoundedChannelFullMode.DropOldest });
        public void Enqueue(Guid chatMessageId) => _channel.Writer.TryWrite(chatMessageId);
        public ChannelReader<Guid> Reader => _channel.Reader;
    }

    public sealed class ChatPushStatusDto
    {
        public bool ServerReady { get; set; }
        public string? PublicKey { get; set; }
        public int Devices { get; set; }
        public bool ThisDevice { get; set; }
    }

    /// <summary>
    /// Team chat notifications.
    ///
    /// Who is told: everyone in the chat except the sender. An urgent announcement and a tag always notify.
    /// Any other message notifies only someone on duty who has not muted that chat. On duty means inside a
    /// shift on the duty plan (with half an hour either side); someone who is never on the duty plan counts
    /// as on duty from 8 am to 8 pm, India time.
    ///
    /// What is shown: who wrote and in which chat. Never the message, never a patient.
    ///
    /// Follow-up: an urgent message, or a tag of someone on duty, still unread after a few minutes goes to
    /// WhatsApp, and a few minutes after that by SMS.
    /// </summary>
    public sealed class ChatAlertService
    {
        public const string Mention = "MENTION";
        public const string Urgent = "URGENT";
        public const string WhatsAppTemplate = "team_chat_waiting";
        private const int MaxFailures = 5;
        private static readonly TimeSpan Ist = TimeSpan.FromMinutes(330);
        private static readonly TimeSpan Margin = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(60);

        // Busy groups: one notification a minute per person per chat, unless it is a tag or urgent.
        private static readonly ConcurrentDictionary<(Guid User, Guid Chat), DateTime> LastPush = new();

        private readonly AppDbContext _context;
        private readonly IWebPushSender _push;
        private readonly IWhatsAppMessagingService? _whatsApp;
        private readonly ISmsService? _sms;
        private readonly ILogger<ChatAlertService>? _log;
        private readonly TimeSpan _whatsAppAfter, _smsAfter;
        private readonly bool _followUp;
        private readonly string _webUrl;

        public ChatAlertService(AppDbContext context, IWebPushSender push, IConfiguration? config = null,
            IWhatsAppMessagingService? whatsApp = null, ISmsService? sms = null, ILogger<ChatAlertService>? log = null)
        {
            _context = context;
            _push = push;
            _whatsApp = whatsApp;
            _sms = sms;
            _log = log;
            _whatsAppAfter = TimeSpan.FromMinutes(Math.Max(1, int.TryParse(config?["Chat:WhatsAppAfterMinutes"], out var w) ? w : 5));
            _smsAfter = TimeSpan.FromMinutes(Math.Max(1, int.TryParse(config?["Chat:SmsAfterMinutes"], out var s) ? s : 10));
            if (_smsAfter <= _whatsAppAfter) _smsAfter = _whatsAppAfter + TimeSpan.FromMinutes(5);
            _followUp = !string.Equals(config?["Chat:FollowUpEnabled"], "false", StringComparison.OrdinalIgnoreCase);
            _webUrl = (config?["WebApp:BaseUrl"] ?? "https://1hms.nexeagle.com").TrimEnd('/');
        }

        // ─── Devices ────────────────────────────────────────────────────────────

        public static string Hash(string endpoint) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint))).ToLowerInvariant();

        public async Task<ChatPushStatusDto> StatusAsync(Guid me, string? endpoint, CancellationToken ct)
        {
            var hash = string.IsNullOrWhiteSpace(endpoint) ? null : Hash(endpoint);
            var mine = await _context.ChatPushSubscriptions.Where(s => s.UserId == me).Select(s => s.EndpointHash).ToListAsync(ct);
            return new ChatPushStatusDto { ServerReady = _push.IsConfigured, PublicKey = _push.PublicKey, Devices = mine.Count, ThisDevice = hash != null && mine.Contains(hash) };
        }

        /// <summary>Saves this device for the signed-in person. A device someone else used before is moved to them.</summary>
        public async Task<ChatResult<ChatPushStatusDto>> SubscribeAsync(Guid me, string? endpoint, string? p256dh, string? auth, string? label, CancellationToken ct)
        {
            if (!_push.IsConfigured) return ChatResult<ChatPushStatusDto>.Fail("Notifications are not set up on this server yet.");
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || endpoint!.Length > 1000)
                return ChatResult<ChatPushStatusDto>.Fail("This browser gave an address that cannot be used.");
            try
            {
                var key = WebPushCrypto.FromBase64Url(p256dh ?? "");
                if (key.Length != 65 || WebPushCrypto.FromBase64Url(auth ?? "").Length < 16) throw new FormatException();
            }
            catch (FormatException) { return ChatResult<ChatPushStatusDto>.Fail("This browser gave keys that cannot be used."); }

            var hash = Hash(endpoint);
            var row = await _context.ChatPushSubscriptions.FirstOrDefaultAsync(s => s.EndpointHash == hash, ct);
            if (row == null)
            {
                row = new ChatPushSubscription { EndpointHash = hash, Endpoint = endpoint };
                _context.ChatPushSubscriptions.Add(row);
            }
            row.UserId = me;
            row.P256dh = p256dh!.Trim();
            row.Auth = auth!.Trim();
            row.DeviceLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim()[..Math.Min(120, label.Trim().Length)];
            row.FailureCount = 0;
            await _context.SaveChangesAsync(ct);
            return ChatResult<ChatPushStatusDto>.Ok(await StatusAsync(me, endpoint, ct));
        }

        /// <summary>Forgets this device, for example on sign-out, so a shared phone stops getting the last person's alerts.</summary>
        public async Task<bool> UnsubscribeAsync(Guid me, string? endpoint, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(endpoint)) return false;
            var hash = Hash(endpoint);
            var rows = await _context.ChatPushSubscriptions.Where(s => s.EndpointHash == hash && s.UserId == me).ToListAsync(ct);
            _context.ChatPushSubscriptions.RemoveRange(rows);
            await _context.SaveChangesAsync(ct);
            return rows.Count > 0;
        }

        /// <summary>A test notification to this person's devices.</summary>
        public async Task<ChatResult<int>> TestAsync(Guid me, CancellationToken ct)
        {
            if (!_push.IsConfigured) return ChatResult<int>.Fail("Notifications are not set up on this server yet.");
            var sent = await PushToAsync(me, Payload("1HMS notifications are on", "You will be told here about tags and urgent messages.", "/chat", "chat-test", false), false, ct);
            return sent > 0 ? ChatResult<int>.Ok(sent) : ChatResult<int>.Fail("No device of yours took the notification. Turn notifications on again on this device.");
        }

        // ─── New message ────────────────────────────────────────────────────────

        public sealed record Plan(Guid UserId, string Reason, bool Push, bool FollowUp);

        /// <summary>Who hears about a message and how. Kept separate from sending so it can be tested.</summary>
        public static List<Plan> Decide(IEnumerable<Guid> recipients, ISet<Guid> tagged, ISet<Guid> muted, ISet<Guid> onDuty, bool urgent, bool direct)
        {
            var plans = new List<Plan>();
            foreach (var u in recipients.Distinct())
            {
                if (urgent) { plans.Add(new Plan(u, Urgent, true, true)); continue; }
                if (tagged.Contains(u)) { plans.Add(new Plan(u, Mention, true, onDuty.Contains(u))); continue; }
                plans.Add(new Plan(u, direct ? "DIRECT" : "MESSAGE", onDuty.Contains(u) && !muted.Contains(u), false));
            }
            return plans;
        }

        public async Task HandleMessageAsync(Guid messageId, DateTime nowUtc, CancellationToken ct)
        {
            var msg = await _context.ChatMessages.AsNoTracking().FirstOrDefaultAsync(m => m.ChatMessageId == messageId, ct);
            if (msg == null || msg.DeletedAt != null) return;
            var convo = await _context.ChatConversations.AsNoTracking().FirstOrDefaultAsync(c => c.ChatConversationId == msg.ChatConversationId, ct);
            if (convo == null) return;

            var members = await _context.ChatMembers.AsNoTracking().Where(m => m.ChatConversationId == convo.ChatConversationId).ToListAsync(ct);
            var recipients = convo.Kind == "ANNOUNCEMENT"
                ? await _context.HospitalUsers.Where(h => h.HospitalID == convo.HospitalId).Select(h => h.UserID).Distinct().ToListAsync(ct)
                : members.Where(m => m.LeftAt == null).Select(m => m.UserId).ToList();
            recipients.Remove(msg.SenderUserId);
            if (recipients.Count == 0) return;

            var tagged = (await _context.ChatMentions.Where(x => x.ChatMessageId == messageId && x.Kind == "USER" && x.UserId != null).Select(x => x.UserId!.Value).ToListAsync(ct)).ToHashSet();
            var muted = members.Where(m => m.Muted).Select(m => m.UserId).ToHashSet();
            var onDuty = await OnDutyAsync(convo.HospitalId, recipients, nowUtc, ct);
            var plans = Decide(recipients, tagged, muted, onDuty, msg.IsUrgent, convo.Kind == "DIRECT");

            var sender = (await HrAccess.NamesAsync(_context, new[] { msg.SenderUserId }, ct)).GetValueOrDefault(msg.SenderUserId, "Someone");
            var chatName = convo.Kind == "ANNOUNCEMENT" ? "Hospital announcements" : convo.Kind == "DIRECT" ? "your chat" : (convo.Title ?? "a group");

            foreach (var p in plans)
            {
                var pushed = 0;
                if (p.Push && _push.IsConfigured)
                {
                    var key = (p.UserId, convo.ChatConversationId);
                    var loud = p.Reason is Urgent or Mention;
                    if (loud || !LastPush.TryGetValue(key, out var last) || nowUtc - last >= Quiet)
                    {
                        var (title, body) = Words(p.Reason, sender, chatName, convo.Kind);
                        pushed = await PushToAsync(p.UserId, Payload(title, body, $"/chat?c={convo.ChatConversationId}", $"chat-{convo.ChatConversationId}", loud), loud, ct);
                        if (pushed > 0) LastPush[key] = nowUtc;
                    }
                }
                if (p.FollowUp)
                    _context.ChatAlerts.Add(new ChatAlert
                    {
                        HospitalId = convo.HospitalId, ChatConversationId = convo.ChatConversationId, ChatMessageId = messageId,
                        UserId = p.UserId, Reason = p.Reason, CreatedAt = msg.CreatedAt, PushedDevices = pushed,
                    });
            }
            await _context.SaveChangesAsync(ct);
        }

        /// <summary>The words on a lock screen: who wrote and in which chat, nothing from the message itself.</summary>
        public static (string Title, string Body) Words(string reason, string sender, string chatName, string kind) => reason switch
        {
            Urgent => ($"Urgent announcement from {sender}", "Open 1HMS to read it."),
            Mention => ($"{sender} tagged you", kind == "DIRECT" ? "In your chat. Open 1HMS to read it." : $"In {chatName}. Open 1HMS to read it."),
            "DIRECT" => (sender, "Sent you a message."),
            _ => kind == "ANNOUNCEMENT" ? ($"Announcement from {sender}", "Open 1HMS to read it.") : (chatName, $"New message from {sender}."),
        };

        private static string Payload(string title, string body, string url, string tag, bool loud) =>
            JsonSerializer.Serialize(new { title, body, url, tag, urgent = loud });

        private async Task<int> PushToAsync(Guid userId, string payload, bool urgent, CancellationToken ct)
        {
            var devices = await _context.ChatPushSubscriptions.Where(s => s.UserId == userId).ToListAsync(ct);
            var sent = 0;
            foreach (var d in devices)
            {
                var outcome = await _push.SendAsync(new WebPushTarget(d.Endpoint, d.P256dh, d.Auth), payload, urgent, ct);
                if (outcome == WebPushOutcome.Sent) { sent++; d.LastSuccessAt = DateTime.UtcNow; d.FailureCount = 0; }
                else if (outcome == WebPushOutcome.Gone || (outcome == WebPushOutcome.Failed && ++d.FailureCount >= MaxFailures)) _context.ChatPushSubscriptions.Remove(d);
            }
            await _context.SaveChangesAsync(ct);
            return sent;
        }

        // ─── Duty ───────────────────────────────────────────────────────────────

        /// <summary>Of these people, who is on duty at this moment.</summary>
        public async Task<HashSet<Guid>> OnDutyAsync(Guid hospitalId, IReadOnlyCollection<Guid> userIds, DateTime nowUtc, CancellationToken ct)
        {
            var nowIst = nowUtc + Ist;
            var today = DateOnly.FromDateTime(nowIst);
            var staff = await _context.HrEmployee.AsNoTracking()
                .Where(e => e.HospitalId == hospitalId && e.UserId != null && userIds.Contains(e.UserId.Value) && e.IsActive)
                .Select(e => new { e.HrEmployeeId, UserId = e.UserId!.Value }).ToListAsync(ct);
            var ids = staff.Select(s => s.HrEmployeeId).ToList();
            var from = today.AddDays(-7);
            var to = today.AddDays(7);
            var rows = await _context.HrDutyRoster.AsNoTracking()
                .Where(r => r.HospitalId == hospitalId && ids.Contains(r.HrEmployeeId) && r.RosterDate >= from && r.RosterDate <= to)
                .Select(r => new { r.HrEmployeeId, r.RosterDate, r.Status, r.HrHospitalShift.StartTime, r.HrHospitalShift.EndTime })
                .ToListAsync(ct);

            var onDuty = new HashSet<Guid>();
            var daytime = nowIst.TimeOfDay >= TimeSpan.FromHours(8) && nowIst.TimeOfDay < TimeSpan.FromHours(20);
            foreach (var user in userIds.Distinct())
            {
                var mine = staff.Where(s => s.UserId == user).Select(s => s.HrEmployeeId).ToHashSet();
                var plan = rows.Where(r => mine.Contains(r.HrEmployeeId)).ToList();
                if (plan.Count == 0) { if (daytime) onDuty.Add(user); continue; }
                if (plan.Any(r => r.Status != "ABSENT" && InShift(r.RosterDate, r.StartTime, r.EndTime, nowIst))) onDuty.Add(user);
            }
            return onDuty;
        }

        public static bool InShift(DateOnly day, TimeOnly start, TimeOnly end, DateTime nowIst)
        {
            var begins = day.ToDateTime(start);
            var ends = day.ToDateTime(end);
            if (ends <= begins) ends = ends.AddDays(1); // night shift into the next morning
            return nowIst >= begins - Margin && nowIst <= ends + Margin;
        }

        // ─── Follow-up on WhatsApp, then SMS ────────────────────────────────────

        public async Task<int> FollowUpAsync(DateTime nowUtc, CancellationToken ct)
        {
            var open = await _context.ChatAlerts.Where(a => a.ClosedAt == null).OrderBy(a => a.CreatedAt).Take(300).ToListAsync(ct);
            if (open.Count == 0) return 0;

            var messageIds = open.Select(a => a.ChatMessageId).Distinct().ToList();
            var messages = await _context.ChatMessages.AsNoTracking().Where(m => messageIds.Contains(m.ChatMessageId))
                .Select(m => new { m.ChatMessageId, m.SenderUserId, m.CreatedAt, m.DeletedAt }).ToDictionaryAsync(m => m.ChatMessageId, ct);
            var chatIds = open.Select(a => a.ChatConversationId).Distinct().ToList();
            var chats = await _context.ChatConversations.AsNoTracking().Where(c => chatIds.Contains(c.ChatConversationId)).ToDictionaryAsync(c => c.ChatConversationId, ct);
            var userIds = open.Select(a => a.UserId).Distinct().ToList();
            var reads = await _context.ChatMembers.AsNoTracking().Where(m => chatIds.Contains(m.ChatConversationId) && userIds.Contains(m.UserId))
                .Select(m => new { m.ChatConversationId, m.UserId, m.LastReadAt }).ToListAsync(ct);
            var mobiles = await _context.Users.AsNoTracking().Where(u => userIds.Contains(u.UserID)).ToDictionaryAsync(u => u.UserID, u => u.MobileNumber, ct);
            var senders = await HrAccess.NamesAsync(_context, messages.Values.Select(m => m.SenderUserId), ct);

            var acted = 0;
            foreach (var a in open)
            {
                if (!messages.TryGetValue(a.ChatMessageId, out var m) || m.DeletedAt != null) { Close(a, "DELETED", nowUtc); continue; }
                var read = reads.FirstOrDefault(r => r.ChatConversationId == a.ChatConversationId && r.UserId == a.UserId)?.LastReadAt;
                if (read != null && read >= m.CreatedAt) { Close(a, "READ", nowUtc); continue; }
                if (!_followUp || nowUtc - a.CreatedAt > TimeSpan.FromHours(12)) { Close(a, "DONE", nowUtc); continue; }

                var mobile = mobiles.GetValueOrDefault(a.UserId);
                if (string.IsNullOrWhiteSpace(mobile)) { Close(a, "NO_MOBILE", nowUtc); continue; }
                var sender = senders.GetValueOrDefault(m.SenderUserId, "Someone");
                chats.TryGetValue(a.ChatConversationId, out var chat);
                var chatName = chat == null ? "team chat" : chat.Kind == "ANNOUNCEMENT" ? "Hospital announcements" : chat.Kind == "DIRECT" ? "a direct message" : (chat.Title ?? "a group");
                var link = $"{_webUrl}/chat?c={a.ChatConversationId}";
                var what = a.Reason == Urgent ? "posted an urgent announcement in" : "tagged you in";

                if (a.WhatsAppAt == null && nowUtc - a.CreatedAt >= _whatsAppAfter)
                {
                    a.WhatsAppAt = nowUtc;
                    a.WhatsAppOk = _whatsApp != null && (await _whatsApp.SendNamedTemplateTrackedAsync(mobile, WhatsAppTemplate, new[]
                    {
                        new KeyValuePair<string, string>("sender_name", sender),
                        new KeyValuePair<string, string>("what", what),
                        new KeyValuePair<string, string>("chat_name", chatName),
                        new KeyValuePair<string, string>("link", link),
                    })).Accepted;
                    acted++;
                }
                else if (a.WhatsAppAt != null && a.SmsAt == null && nowUtc - a.CreatedAt >= _smsAfter)
                {
                    a.SmsAt = nowUtc;
                    a.SmsOk = _sms != null && await _sms.SendInvitationSmsAsync(mobile, SmsText(sender, what, chatName, link));
                    Close(a, "DONE", nowUtc);
                    acted++;
                }
            }
            await _context.SaveChangesAsync(ct);
            return acted;
        }

        public static string SmsText(string sender, string what, string chatName, string link)
        {
            var text = $"1HMS: {sender} {what} {chatName}. Open {link}";
            return text.Length <= 300 ? text : text[..300];
        }

        private static void Close(ChatAlert a, string why, DateTime at) { a.ClosedAt = at; a.ClosedReason = why; }
    }
}
