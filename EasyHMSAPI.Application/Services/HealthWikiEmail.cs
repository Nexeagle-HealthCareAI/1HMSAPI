using System.Net;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>
    /// The emails the Health Wiki sends to a contributor who signs in by email: the sign-in code, and the notices that others get on
    /// WhatsApp. Everything that came from a person (names, titles, comments) is HTML-encoded, and a link is used only when it is https.
    /// </summary>
    public static class HealthWikiEmail
    {
        private const string Frame = "<div style='font-family:Arial,sans-serif;max-width:560px;margin:0 auto;padding:24px;color:#1e293b'>{0}<p style='font-size:12px;color:#94a3b8;margin-top:28px'>Doctor Dekho Health Wiki, by NexEagle. This is an automated message.</p></div>";

        public static string CodeBody(string code) => string.Format(Frame,
            "<p style='font-size:16px'>Your sign-in code for the Doctor Dekho Health Wiki is:</p>"
            + $"<p style='font-size:32px;font-weight:bold;letter-spacing:6px;margin:16px 0'>{WebUtility.HtmlEncode(code)}</p>"
            + "<p style='font-size:14px;color:#475569'>It works for 10 minutes. NexEagle will never ask you for this code. If you did not ask for it, ignore this email.</p>");

        /// <summary>The subject and HTML body for a notice. <paramref name="label"/> is the notifier's own short name for it ("article published").</summary>
        public static (string Subject, string Body) Notice(string label, IEnumerable<KeyValuePair<string, string>> parameters)
        {
            var p = parameters.GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First().Value ?? string.Empty);
            string Get(string key) => p.TryGetValue(key, out var v) ? v.Trim() : string.Empty;
            var name = p.Where(x => x.Key.EndsWith("_name")).Select(x => x.Value?.Trim()).FirstOrDefault(v => !string.IsNullOrEmpty(v));
            var title = Get("article_title");
            if (title.Length == 0) title = Get("topic_title");
            var about = title.Length == 0 ? string.Empty : $" “{title}”";

            var (subject, text) = label switch
            {
                "profile approved" => ("Your Health Wiki profile is approved", "Your profile has been approved. You can now write and send articles."),
                "profile not approved" => ("Your Health Wiki profile was not approved", "Your profile was not approved."),
                "registration received" => ("We have your Health Wiki details", "Thank you for joining the Health Wiki. Our team checks new profiles, usually within one working day. You can start writing meanwhile."),
                "review requested" => ($"Please review{about}", $"An article is waiting for your review:{about}."),
                "changes requested" => ($"Changes requested on{about}", $"Changes were requested on your article{about}."),
                "article published" => ($"Published:{about}", $"Your article{about} is now live on Doctor Dekho."),
                _ => ($"Health Wiki: {label}", $"There is an update on the Health Wiki: {label}{about}."),
            };

            var html = $"<p style='font-size:16px'>Hello{(name == null ? string.Empty : " " + WebUtility.HtmlEncode(name))},</p><p style='font-size:16px;line-height:1.5'>{WebUtility.HtmlEncode(text)}</p>";
            foreach (var (key, heading) in new[] { ("requested_by", "Requested by"), ("comment", "Comment"), ("reason", "Reason") })
                if (Get(key).Length > 0)
                    html += $"<p style='font-size:15px;line-height:1.5;background:#f8fafc;border:1px solid #e2e8f0;border-radius:8px;padding:12px'><b>{heading}:</b> {WebUtility.HtmlEncode(Get(key))}</p>";
            var url = Get("url");
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(url, UriKind.Absolute, out _))
                html += $"<p style='margin:20px 0'><a href='{WebUtility.HtmlEncode(url)}' style='background:#15796f;color:#ffffff;text-decoration:none;font-weight:bold;padding:12px 20px;border-radius:10px;display:inline-block'>Open in the Health Wiki</a></p>";

            // A subject is one line.
            subject = subject.Replace('\r', ' ').Replace('\n', ' ');
            return (subject.Length > 150 ? subject[..150] : subject, string.Format(Frame, html));
        }
    }
}
