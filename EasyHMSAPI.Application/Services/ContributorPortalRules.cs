using System.Text;
using System.Text.RegularExpressions;
using EasyHMSAPI.Domain.Entities;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>Rules for the contributor pages that need no database, so they can be unit-tested on their own.</summary>
    public static class ContributorPortalRules
    {
        public const string ConsentVersion = "2026-10-b";
        public const int MaxOpenTopics = 5;
        public const int MinRegistrationYear = 1950;

        /// <summary>The three roles the pages offer. A hospital doctor or staff row shows as the closest one.</summary>
        public static string EnrolRole(string contributorType) => contributorType switch
        {
            HealthWikiContributor.TypeHealthWorker => HealthWikiContributor.TypeHealthWorker,
            HealthWikiContributor.TypeWriter => HealthWikiContributor.TypeWriter,
            HealthWikiContributor.TypeIndependentDoctor or HealthWikiContributor.TypeHospitalDoctor => HealthWikiContributor.TypeIndependentDoctor,
            _ => HealthWikiContributor.TypeWriter,
        };

        /// <summary>A profile the team has not rejected and that has been filled in can write and suggest topics.</summary>
        public static bool IsProfileAccepted(string status) =>
            status == HealthWikiContributor.StatusPending || status == HealthWikiContributor.StatusVerified;

        public static readonly IReadOnlyList<string> Professions = new[] { "RESEARCHER", "ENGINEER", "FOUNDER_EXECUTIVE", "POLICY", "JOURNALIST", "STUDENT", "OTHER" };

        /// <summary>The profession as stored (upper case), or null when it is not one of the list.</summary>
        public static string? NormalizeProfession(string? profession)
        {
            var p = profession?.Trim().ToUpperInvariant();
            return p != null && Professions.Contains(p) ? p : null;
        }

        /// <summary>URL-friendly slug from a title: lowercase letters and digits joined by single hyphens, at most 80 chars.</summary>
        public static string Slugify(string? title)
        {
            var sb = new StringBuilder();
            var lastHyphen = true;
            foreach (var ch in (title ?? string.Empty).ToLowerInvariant())
            {
                if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') { sb.Append(ch); lastHyphen = false; }
                else if (!lastHyphen) { sb.Append('-'); lastHyphen = true; }
            }
            var slug = sb.ToString().Trim('-');
            if (slug.Length > 80) slug = slug[..80].Trim('-');
            return slug.Length == 0 ? "article" : slug;
        }

        public static bool TryParseRegistrationYear(string? input, out int year)
        {
            year = 0;
            return int.TryParse(input?.Trim(), out year) && year >= MinRegistrationYear && year <= DateTime.UtcNow.Year;
        }

        /// <summary>"MBBS, MD • Endocrinologist • Reg. 48213 · Delhi Medical Council", kept with a review so the badge text it earned can be shown later.</summary>
        public static string RegistrationLine(HealthWikiContributor c)
        {
            var parts = new[] { c.Qualification, c.Speciality }.Where(p => !string.IsNullOrWhiteSpace(p));
            var line = string.Join(" • ", parts);
            if (!string.IsNullOrWhiteSpace(c.RegistrationNumber))
                line += (line.Length > 0 ? " • " : string.Empty) + $"Reg. {c.RegistrationNumber}" + (string.IsNullOrWhiteSpace(c.RegistrationCouncil) ? "" : $" · {c.RegistrationCouncil}");
            return line.Length > 250 ? line[..250] : line;
        }

        public const int MaxBioLength = 1000;
        public const int MaxProfileLinkLength = 300;

        private static readonly Regex OrcidPattern = new(@"^\d{4}-\d{4}-\d{4}-\d{3}[\dX]$", RegexOptions.Compiled);

        /// <summary>
        /// An ORCID iD as the bare 16 characters ("0000-0002-1825-0097"), from the id itself or its orcid.org address. Null when it is not
        /// one: the last character is a check digit (ISO 7064 mod 11-2), so a mistyped id is refused instead of pointing at someone else.
        /// </summary>
        public static string? NormalizeOrcid(string? input)
        {
            var v = input?.Trim();
            if (string.IsNullOrEmpty(v)) return null;
            foreach (var prefix in new[] { "https://orcid.org/", "http://orcid.org/", "orcid.org/" })
                if (v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { v = v[prefix.Length..]; break; }
            v = v.TrimEnd('/').ToUpperInvariant();
            if (!OrcidPattern.IsMatch(v)) return null;
            var total = 0;
            foreach (var ch in v.Replace("-", string.Empty)[..15]) total = (total + (ch - '0')) * 2;
            var check = (12 - total % 11) % 11;
            var expected = check == 10 ? 'X' : (char)('0' + check);
            return v[^1] == expected ? v : null;
        }

        /// <summary>
        /// An https address on the named site, or null. `hosts` are the site's own names: the address may be on one of them or on a
        /// sub-domain of it ("in.linkedin.com"). Empty `hosts` accepts any https site (a personal or company website).
        /// </summary>
        public static string? NormalizeProfileUrl(string? input, params string[] hosts)
        {
            var v = input?.Trim();
            if (string.IsNullOrEmpty(v) || v.Length > MaxProfileLinkLength) return null;
            if (!v.Contains("://", StringComparison.Ordinal)) v = "https://" + v;
            if (v.Length > MaxProfileLinkLength || !Uri.TryCreate(v, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return null;
            if (!string.IsNullOrEmpty(u.UserInfo) || !u.Host.Contains('.')) return null;
            var host = u.Host.ToLowerInvariant();
            if (hosts.Length > 0 && !hosts.Any(h => host == h || host.EndsWith("." + h, StringComparison.Ordinal))) return null;
            return u.AbsoluteUri;
        }

        /// <summary>A Google Scholar profile: scholar.google.com or a country version of it (scholar.google.co.in).</summary>
        public static string? NormalizeScholarUrl(string? input)
        {
            var url = NormalizeProfileUrl(input);
            if (url == null) return null;
            var host = new Uri(url).Host.ToLowerInvariant();
            return host.StartsWith("scholar.google.", StringComparison.Ordinal) ? url : null;
        }

        /// <summary>
        /// Links are shown to readers only for a person the team has verified (a hospital doctor: verified in the 1HMS doctor list), so a
        /// new, unchecked profile cannot use an article page to advertise an address.
        /// </summary>
        public static bool ShowsProfileLinks(string contributorType, string contributorStatus, bool doctorRegistrationVerified) =>
            contributorType == HealthWikiContributor.TypeHospitalDoctor ? doctorRegistrationVerified : contributorStatus == HealthWikiContributor.StatusVerified;

        public static bool IsHttpsOrEmpty(string? url) => string.IsNullOrWhiteSpace(url) || HealthArticleRules.IsHttpsUrl(url);
    }
}
