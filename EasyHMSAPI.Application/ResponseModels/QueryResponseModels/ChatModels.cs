namespace EasyHMSAPI.Application.ResponseModels.QueryResponseModels
{
    /// <summary>The usual answer from a chat call. Forbidden and NotFound let the controller pick 403 and 404.</summary>
    public class ChatResult<T>
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        public bool Forbidden { get; set; }
        public bool NotFound { get; set; }
        public T? Data { get; set; }

        public static ChatResult<T> Ok(T data) => new() { Success = true, Data = data };
        public static ChatResult<T> Fail(string message) => new() { Message = message };
        public static ChatResult<T> Missing(string message = "Chat not found.") => new() { NotFound = true, Message = message };
        public static ChatResult<T> Denied(string message) => new() { Forbidden = true, Message = message };
    }

    public class ChatConversationDto
    {
        public Guid Id { get; set; }
        /// <summary>DIRECT, GROUP or ANNOUNCEMENT.</summary>
        public string Kind { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        /// <summary>For a one-to-one chat: the other person.</summary>
        public Guid? OtherUserId { get; set; }
        public string? Subtitle { get; set; }
        public int MemberCount { get; set; }
        public DateTime? LastMessageAt { get; set; }
        /// <summary>The last message in words, tags shown as @Name, and patients as "a patient" when the reader may not see them.</summary>
        public string? LastMessagePreview { get; set; }
        public string? LastMessageSender { get; set; }
        public int UnreadCount { get; set; }
        /// <summary>Unread messages that tag the reader.</summary>
        public int MentionCount { get; set; }
        public bool Muted { get; set; }
        public bool CanPost { get; set; }
        public bool IsAdmin { get; set; }
    }

    public class ChatMemberDto
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Role { get; set; }
        public bool IsAdmin { get; set; }
        public bool IsMe { get; set; }
    }

    public class ChatPatientDto
    {
        public string PatientId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        /// <summary>e.g. "58 M"</summary>
        public string? AgeSex { get; set; }
        /// <summary>e.g. "Admitted, IP 2026-00031", when the patient is in hospital now.</summary>
        public string? Status { get; set; }
    }

    public class ChatFileDto
    {
        public Guid MessageId { get; set; }
        public string FileName { get; set; } = string.Empty;
        public string? ContentType { get; set; }
        public long SizeBytes { get; set; }
        public string? Url { get; set; }
        public DateTime SentAt { get; set; }
        public string? SenderName { get; set; }
    }

    public class ChatDetailsDto
    {
        public ChatConversationDto Conversation { get; set; } = new();
        public string? CreatedByName { get; set; }
        public List<ChatMemberDto> Members { get; set; } = new();
        public List<ChatFileDto> Files { get; set; } = new();
        /// <summary>Patients tagged in this chat that the reader may see.</summary>
        public List<ChatPatientDto> Patients { get; set; } = new();
        /// <summary>For announcements: how many people the hospital has.</summary>
        public int AudienceCount { get; set; }
    }

    public class ChatMessageDto
    {
        public Guid Id { get; set; }
        public Guid ConversationId { get; set; }
        public Guid SenderUserId { get; set; }
        public string SenderName { get; set; } = string.Empty;
        /// <summary>Text with tags as tokens; patient tokens the reader may not see read #[A patient](patient:hidden).</summary>
        public string Body { get; set; } = string.Empty;
        public bool IsUrgent { get; set; }
        public bool IsMine { get; set; }
        public bool MentionsMe { get; set; }
        public bool Deleted { get; set; }
        public DateTime CreatedAt { get; set; }
        public ChatFileDto? File { get; set; }
        /// <summary>Patients tagged, as the reader may see them; hidden ones are left out.</summary>
        public List<ChatPatientDto> Patients { get; set; } = new();
        /// <summary>For the reader's own messages: how many others have read it.</summary>
        public int? SeenBy { get; set; }
        /// <summary>For the reader's own messages: up to three names of those who have read it.</summary>
        public List<string> SeenByNames { get; set; } = new();
    }

    public class ChatMessagesPageDto
    {
        public List<ChatMessageDto> Messages { get; set; } = new();
        /// <summary>True when there are older messages to load.</summary>
        public bool HasMore { get; set; }
        /// <summary>For announcements: how many people the hospital has, for "Read by X of Y".</summary>
        public int? AudienceCount { get; set; }
    }

    public class ChatPersonDto
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Role { get; set; }
    }

    public class ChatNotificationDto
    {
        /// <summary>MENTION, DIRECT or ANNOUNCEMENT.</summary>
        public string Kind { get; set; } = string.Empty;
        public Guid ConversationId { get; set; }
        public Guid MessageId { get; set; }
        public string ConversationTitle { get; set; } = string.Empty;
        public string SenderName { get; set; } = string.Empty;
        public string Preview { get; set; } = string.Empty;
        public DateTime At { get; set; }
        public bool Unread { get; set; }
        public bool IsUrgent { get; set; }
    }

    public class ChatNotificationsDto
    {
        public int UnreadMessages { get; set; }
        public int UnreadMentions { get; set; }
        public List<ChatNotificationDto> Items { get; set; } = new();
    }
}
