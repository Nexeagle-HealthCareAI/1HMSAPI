using System.Text.RegularExpressions;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>
    /// What a reader may post under an article. Anyone can comment with just a name and it shows at once, so the checks here are the
    /// whole defence: no web addresses, email addresses or phone numbers (most spam needs one), a limit on how often one visitor
    /// posts, and a words check that holds a comment back for a moderator instead of showing it.
    /// </summary>
    public static class ReaderCommentRules
    {
        public const int MinName = 2;
        public const int MaxName = 60;
        public const int MinBody = 3;
        public const int MaxBody = 1000;
        public static readonly TimeSpan OneEvery = TimeSpan.FromMinutes(1);
        public const int MaxPerHour = 5;
        public const int MaxReportsPerHour = 10;
        // What one page shows.
        public const int MaxShown = 200;

        public const string NoContactDetails = "Comments cannot contain web addresses, email addresses or phone numbers.";

        private static readonly Regex Spaces = new(@"[ \t\u00A0]+", RegexOptions.Compiled);
        private static readonly Regex BlankLines = new(@"(\r?\n\s*){3,}", RegexOptions.Compiled);
        private static readonly Regex Link = new(
            @"https?://|www\.|\b[a-z0-9-]{2,}\s*(\.|\[dot\]|\(dot\))\s*(com|in|org|net|co|io|info|biz|xyz|me|ly|app|shop|online|site|link|live|store|club|top|ru|cn)\b|[^\s@]+@[^\s@]+\.[a-z]{2,}|\bt\.me\b|\bwa\.me\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // Ten or more digits, however they are spaced: a mobile number. A reading, a dose or a span of years ("2020-2025") has fewer.
        private static readonly Regex Phone = new(@"(\d[\s\-().]*){10,}", RegexOptions.Compiled);

        // Abuse in English and in Hindi written in English letters. Kept short on purpose: a comment that trips it is held for a
        // person to read, not refused. More can be added in HealthWiki:BlockedWords (comma separated) without a release.
        private static readonly string[] Blocked =
        {
            "fuck", "fucker", "fucking", "motherfucker", "shit", "bullshit", "bitch", "bastard", "asshole", "dick", "cunt", "slut", "whore",
            "idiot", "moron", "scam", "scammer", "fraud", "quack",
            "chutiya", "chutiye", "madarchod", "behenchod", "bhenchod", "bhosdike", "bhosdi", "gandu", "harami", "haramkhor", "kamina", "kamine",
            "kutiya", "randi", "lodu", "lund", "chor",
        };

        /// <summary>The name as kept: one line, single spaces. Null when it is too short, too long or carries a contact detail.</summary>
        public static string? NormalizeName(string? input)
        {
            var n = Spaces.Replace((input ?? string.Empty).Replace('\r', ' ').Replace('\n', ' '), " ").Trim();
            return n.Length < MinName || n.Length > MaxName || HasContactDetail(n) || n.Any(c => c is '<' or '>') ? null : n;
        }

        /// <summary>The comment as kept: trimmed, runs of spaces and of blank lines squeezed. Null when too short or too long.</summary>
        public static string? NormalizeBody(string? input)
        {
            var b = BlankLines.Replace(Spaces.Replace((input ?? string.Empty).Replace("\r\n", "\n"), " "), "\n\n").Trim();
            return b.Length < MinBody || b.Length > MaxBody ? null : b;
        }

        public static bool HasContactDetail(string text) => Link.IsMatch(text) || Phone.IsMatch(text);

        /// <summary>True when the words check stops the comment until a moderator has read it.</summary>
        public static bool NeedsALook(string text, string? extraWords = null)
        {
            var words = Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(w => w.Length > 0).ToHashSet();
            if (Blocked.Any(words.Contains)) return true;
            return (extraWords ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(w => words.Contains(w.ToLowerInvariant()));
        }
    }
}
