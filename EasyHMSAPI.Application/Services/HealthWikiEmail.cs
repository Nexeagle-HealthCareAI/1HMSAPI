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

        private static string Button(string url, string text) =>
            $"<p style='margin:20px 0'><a href='{WebUtility.HtmlEncode(url)}' style='background:#15796f;color:#ffffff;text-decoration:none;font-weight:bold;padding:12px 20px;border-radius:10px;display:inline-block'>{WebUtility.HtmlEncode(text)}</a></p>";

        /// <summary>Asks a reader to confirm that they want a writer's new articles by email. Nothing is sent to them until they do.</summary>
        public static (string Subject, string Body) FollowConfirm(string writerName, string confirmUrl)
        {
            var name = WebUtility.HtmlEncode(writerName);
            var html = $"<p style='font-size:16px;line-height:1.5'>Someone asked for an email whenever <b>{name}</b> publishes on the Doctor Dekho Health Wiki, using this address.</p>"
                + "<p style='font-size:16px;line-height:1.5'>If that was you, please confirm:</p>"
                + Button(confirmUrl, "Yes, email me new articles")
                + "<p style='font-size:14px;color:#475569'>If it was not you, ignore this email. You will not hear from us again.</p>";
            return (OneLine($"Confirm: follow {writerName} on Doctor Dekho"), string.Format(Frame, html));
        }

        /// <summary>Tells a follower that a writer they follow has a new article. Always carries the link that stops these emails.</summary>
        public static (string Subject, string Body) NewArticle(string writerName, string title, string? description, string articleUrl, string unsubscribeUrl)
        {
            var html = $"<p style='font-size:14px;color:#475569;margin-bottom:4px'>New from {WebUtility.HtmlEncode(writerName)}</p>"
                + $"<p style='font-size:22px;font-weight:bold;line-height:1.3;margin:0 0 8px'>{WebUtility.HtmlEncode(title)}</p>"
                + (string.IsNullOrWhiteSpace(description) ? string.Empty : $"<p style='font-size:16px;line-height:1.5'>{WebUtility.HtmlEncode(description.Trim())}</p>")
                + Button(articleUrl, "Read the article")
                + $"<p style='font-size:13px;color:#64748b'>You get this because you follow {WebUtility.HtmlEncode(writerName)} on Doctor Dekho. <a href='{WebUtility.HtmlEncode(unsubscribeUrl)}' style='color:#64748b'>Stop these emails</a>.</p>";
            return (OneLine($"New from {writerName}: {title}"), string.Format(Frame, html));
        }

        /// <summary>Tells an author that readers have commented. It counts; it never repeats what a reader wrote.</summary>
        public static (string Subject, string Body) ReaderComments(string authorName, IReadOnlyList<(string Title, int Count)> perArticle, int held, string inboxUrl)
        {
            var total = perArticle.Sum(a => a.Count);
            var many = total == 1 ? "A reader has commented" : $"{total} readers' comments";
            var html = $"<p style='font-size:16px'>Hello {WebUtility.HtmlEncode(authorName)},</p>"
                + $"<p style='font-size:16px;line-height:1.5'>{(total == 1 ? "A reader has commented on your article." : $"Readers have left {total} new comments on your articles.")}</p>"
                + "<ul style='font-size:15px;line-height:1.6;padding-left:20px'>"
                + string.Concat(perArticle.Take(10).Select(a => $"<li>{WebUtility.HtmlEncode(a.Title)}{(a.Count > 1 ? $" ({a.Count})" : string.Empty)}</li>"))
                + "</ul>"
                + (held > 0 ? $"<p style='font-size:15px;line-height:1.5;background:#fffbeb;border:1px solid #fde68a;border-radius:8px;padding:12px'>{(held == 1 ? "One of them is" : $"{held} of them are")} held back for the wording and will not show until you allow it.</p>" : string.Empty)
                + Button(inboxUrl, "Read and reply")
                + "<p style='font-size:13px;color:#64748b'>You get at most one of these emails every few hours. To stop readers commenting on an article, switch comments off on its page.</p>";
            return (OneLine(perArticle.Count == 1 ? $"{many} on “{perArticle[0].Title}”" : $"{many} on your articles"), string.Format(Frame, html));
        }

        /// <summary>Tells the checking doctor that an article's Hindi version waits for them.</summary>
        public static (string Subject, string Body) HindiWaiting(string doctorName, string articleTitle, string url)
        {
            var html = $"<p style='font-size:16px'>Hello {WebUtility.HtmlEncode(doctorName)},</p>"
                + $"<p style='font-size:16px;line-height:1.5'>The Hindi version of <b>{WebUtility.HtmlEncode(articleTitle)}</b> is ready for your check. Readers will see it only after you approve it.</p>"
                + Button(url, "Check the Hindi version")
                + "<p style='font-size:14px;color:#475569'>Please read it against the English, above all the names of medicines, the doses and the numbers.</p>";
            return (OneLine($"Hindi version to check: {articleTitle}"), string.Format(Frame, html));
        }

        private static string OneLine(string subject)
        {
            subject = subject.Replace('\r', ' ').Replace('\n', ' ');
            return subject.Length > 150 ? subject[..150] : subject;
        }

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
