using System.Diagnostics.CodeAnalysis;
using EasyHMSAPI.Api.Common;
using EasyHMSAPI.Application.ResponseModels.QueryResponseModels;
using EasyHMSAPI.Application.Services.Implementations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EasyHMSAPI.Api.Controllers.V1
{
    /// <summary>
    /// Team chat for staff of one hospital. Everyone signed in at the hospital may use it; each call
    /// checks the caller is in the chat. The hospital comes from the query string, so the hospital
    /// access filter checks membership first.
    /// </summary>
    [ApiController]
    [Authorize]
    [Route("api/v1/chat")]
    [EasyHMSAPI.Api.Common.OpenToEveryLogin]
    [ExcludeFromCodeCoverage]
    public class ChatController : ControllerBase
    {
        private readonly ChatService _chat;
        public ChatController(ChatService chat) => _chat = chat;

        private Guid Me => UserContextHelper.GetUserId(User) ?? Guid.Empty;

        private ActionResult Reply<T>(ChatResult<T> r)
        {
            if (r.Forbidden) return StatusCode(403, r);
            if (r.NotFound) return NotFound(r);
            return r.Success ? Ok(r) : BadRequest(r);
        }

        public class OpenDirectBody { public Guid UserId { get; set; } }
        public class GroupBody
        {
            public string? Title { get; set; }
            public List<Guid> MemberUserIds { get; set; } = new();
            public bool OnlyAdminsPost { get; set; }
        }
        public class MembersBody { public List<Guid> UserIds { get; set; } = new(); }
        public class MuteBody { public bool Muted { get; set; } }

        [HttpGet("conversations")]
        public async Task<ActionResult> List([FromQuery] Guid hospitalId, CancellationToken ct) =>
            Reply(await _chat.ListAsync(Me, hospitalId, ct));

        [HttpPost("conversations/direct")]
        public async Task<ActionResult> OpenDirect([FromQuery] Guid hospitalId, [FromBody] OpenDirectBody body, CancellationToken ct) =>
            Reply(await _chat.OpenDirectAsync(Me, hospitalId, body.UserId, ct));

        [HttpPost("conversations/group")]
        public async Task<ActionResult> CreateGroup([FromQuery] Guid hospitalId, [FromBody] GroupBody body, CancellationToken ct) =>
            Reply(await _chat.CreateGroupAsync(Me, hospitalId, body.Title, body.MemberUserIds, body.OnlyAdminsPost, ct));

        [HttpGet("conversations/{conversationId:guid}")]
        public async Task<ActionResult> Details(Guid conversationId, [FromQuery] Guid hospitalId, CancellationToken ct) =>
            Reply(await _chat.DetailsAsync(Me, hospitalId, conversationId, ct));

        [HttpPost("conversations/{conversationId:guid}/members")]
        public async Task<ActionResult> AddMembers(Guid conversationId, [FromQuery] Guid hospitalId, [FromBody] MembersBody body, CancellationToken ct) =>
            Reply(await _chat.AddMembersAsync(Me, hospitalId, conversationId, body.UserIds, ct));

        [HttpDelete("conversations/{conversationId:guid}/members/{userId:guid}")]
        public async Task<ActionResult> RemoveMember(Guid conversationId, Guid userId, [FromQuery] Guid hospitalId, CancellationToken ct) =>
            Reply(await _chat.RemoveMemberAsync(Me, hospitalId, conversationId, userId, ct));

        [HttpPut("conversations/{conversationId:guid}/mute")]
        public async Task<ActionResult> Mute(Guid conversationId, [FromQuery] Guid hospitalId, [FromBody] MuteBody body, CancellationToken ct) =>
            Reply(await _chat.SetMutedAsync(Me, hospitalId, conversationId, body.Muted, ct));

        [HttpPost("conversations/{conversationId:guid}/read")]
        public async Task<ActionResult> Read(Guid conversationId, [FromQuery] Guid hospitalId, CancellationToken ct) =>
            Reply(await _chat.MarkReadAsync(Me, hospitalId, conversationId, ct));

        [HttpGet("conversations/{conversationId:guid}/messages")]
        public async Task<ActionResult> Messages(Guid conversationId, [FromQuery] Guid hospitalId, [FromQuery] DateTime? before, [FromQuery] int take = 50, CancellationToken ct = default) =>
            Reply(await _chat.MessagesAsync(Me, hospitalId, conversationId, before, take, ct));

        /// <summary>Send a message: form fields body and urgent, and an optional file.</summary>
        [HttpPost("conversations/{conversationId:guid}/messages")]
        [RequestSizeLimit(16 * 1024 * 1024)]
        public async Task<ActionResult> Send(Guid conversationId, [FromQuery] Guid hospitalId, [FromForm] string? body, [FromForm] bool urgent, IFormFile? file, CancellationToken ct) =>
            Reply(await _chat.SendAsync(Me, hospitalId, conversationId, body, urgent, file, ct));

        [HttpDelete("messages/{messageId:guid}")]
        public async Task<ActionResult> DeleteMessage(Guid messageId, [FromQuery] Guid hospitalId, CancellationToken ct) =>
            Reply(await _chat.DeleteMessageAsync(Me, hospitalId, messageId, ct));

        [HttpGet("people")]
        public async Task<ActionResult> People([FromQuery] Guid hospitalId, [FromQuery] string? q, CancellationToken ct) =>
            Reply(await _chat.PeopleAsync(Me, hospitalId, q, ct));

        [HttpGet("patients")]
        [EasyHMSAPI.Api.Common.OpenToEveryLogin(false)]
        public async Task<ActionResult> Patients([FromQuery] Guid hospitalId, [FromQuery] string? q, CancellationToken ct) =>
            Reply(await _chat.PatientsAsync(Me, hospitalId, q, ct));

        [HttpGet("notifications")]
        public async Task<ActionResult> Notifications([FromQuery] Guid hospitalId, CancellationToken ct) =>
            Reply(await _chat.NotificationsAsync(Me, hospitalId, ct));

        // ─── Phone and desktop notifications (per person, not per hospital) ──────────

        public class PushBody
        {
            public string? Endpoint { get; set; }
            public string? P256dh { get; set; }
            public string? Auth { get; set; }
            public string? DeviceLabel { get; set; }
        }

        /// <summary>Whether the server can send notifications, its public key, and whether this device is on.</summary>
        [HttpGet("push")]
        public async Task<ActionResult> PushStatus([FromQuery] string? endpoint, [FromServices] ChatAlertService alerts, CancellationToken ct) =>
            Ok(ChatResult<ChatPushStatusDto>.Ok(await alerts.StatusAsync(Me, endpoint, ct)));

        [HttpPost("push")]
        public async Task<ActionResult> PushOn([FromBody] PushBody body, [FromServices] ChatAlertService alerts, CancellationToken ct) =>
            Reply(await alerts.SubscribeAsync(Me, body.Endpoint, body.P256dh, body.Auth, body.DeviceLabel, ct));

        /// <summary>Turns this device off; the web app calls it on sign-out.</summary>
        [HttpPost("push/off")]
        public async Task<ActionResult> PushOff([FromBody] PushBody body, [FromServices] ChatAlertService alerts, CancellationToken ct) =>
            Ok(ChatResult<bool>.Ok(await alerts.UnsubscribeAsync(Me, body.Endpoint, ct)));

        [HttpPost("push/test")]
        public async Task<ActionResult> PushTest([FromServices] ChatAlertService alerts, CancellationToken ct) =>
            Reply(await alerts.TestAsync(Me, ct));
    }
}
