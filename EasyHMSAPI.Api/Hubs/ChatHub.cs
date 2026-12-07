using EasyHMSAPI.Api.Common;
using EasyHMSAPI.Application.Services.Implementations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace EasyHMSAPI.Api.Hubs
{
    /// <summary>
    /// Live team-chat updates. Each signed-in person joins their own channel; the server only says
    /// "chat X changed" and the screen fetches what it may see, so no message text or patient detail
    /// travels over this connection.
    /// </summary>
    [Authorize]
    public class ChatHub : Hub
    {
        public static string UserChannel(Guid userId) => $"user:{userId:D}";

        public override async Task OnConnectedAsync()
        {
            var userId = UserContextHelper.GetUserId(Context.User);
            if (userId == null)
            {
                Context.Abort();
                return;
            }
            await Groups.AddToGroupAsync(Context.ConnectionId, UserChannel(userId.Value));
            await base.OnConnectedAsync();
        }
    }

    public class SignalRChatRealtime : IChatRealtime
    {
        private readonly IHubContext<ChatHub> _hub;
        private readonly ILogger<SignalRChatRealtime> _logger;

        public SignalRChatRealtime(IHubContext<ChatHub> hub, ILogger<SignalRChatRealtime> logger)
        {
            _hub = hub;
            _logger = logger;
        }

        public async Task ChatChangedAsync(IReadOnlyCollection<Guid> userIds, Guid conversationId, string change, CancellationToken ct)
        {
            try
            {
                var channels = userIds.Distinct().Select(ChatHub.UserChannel).ToList();
                await _hub.Clients.Groups(channels).SendAsync("chatChanged", new { conversationId, change }, ct);
            }
            catch (Exception ex)
            {
                // A live update that fails is not worth failing the message for; screens also refresh on a timer.
                _logger.LogWarning(ex, "Chat live update failed for {ConversationId}", conversationId);
            }
        }
    }
}
