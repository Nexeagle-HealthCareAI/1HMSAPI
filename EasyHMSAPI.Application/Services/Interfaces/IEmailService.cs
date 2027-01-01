namespace EasyHMSAPI.Application.Services.Interfaces
{
    public interface IEmailService
    {
        Task<bool> SendOtpEmailAsync(string recipientEmail, string otp);
        Task<bool> SendInvitationEmailAsync(string recipientEmail, string subject, string htmlBody);

        /// <summary>
        /// An email someone signed up to receive. It carries the headers that let a mail program stop them in one click
        /// (List-Unsubscribe and List-Unsubscribe-Post, RFC 8058): <paramref name="oneClickStopUrl"/> must stop the emails on a bare POST.
        /// </summary>
        Task<bool> SendSubscribedEmailAsync(string recipientEmail, string subject, string htmlBody, string oneClickStopUrl) =>
            SendInvitationEmailAsync(recipientEmail, subject, htmlBody);
    }
}
