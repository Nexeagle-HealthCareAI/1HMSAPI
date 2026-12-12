using System.Text.RegularExpressions;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>
    /// The rules for correcting a patient's name, age and gender (appointment standardisation, decisions D-13 to D-16).
    /// Pure functions: no database, so every rule is unit tested on its own.
    /// A correction is "minor" (spelling, short or full form, initials, newborn name, small age change) or "major"
    /// (a different-looking name, a different gender, an age outside the limit). One major change needs a reason;
    /// two or more need a reason and an identity document check by the staff member saving it (an admin or a receptionist).
    /// </summary>
    public static class PatientDetailChangeRules
    {
        public enum NameChange { None, Spelling, ShortOrFullForm, Initials, Newborn, WordsChanged, Major }

        // Short and full forms that mean the same word. Add to this list as new ones turn up (document 05, section 6.3).
        private static readonly Dictionary<string, string> Equivalents = new(StringComparer.OrdinalIgnoreCase)
        {
            ["md"] = "muhammad", ["mohd"] = "muhammad", ["mohammed"] = "muhammad", ["mohammad"] = "muhammad",
            ["muhammad"] = "muhammad", ["mohamad"] = "muhammad", ["mohamed"] = "muhammad", ["muhammed"] = "muhammad",
            ["mhd"] = "muhammad", ["mohmmad"] = "muhammad",
            ["kr"] = "kumar", ["kumar"] = "kumar",
            ["sri"] = "shri", ["shri"] = "shri", ["shree"] = "shri",
            ["smt"] = "smt", ["shrimati"] = "smt",
            ["ch"] = "chandra", ["chandra"] = "chandra",
            ["pd"] = "prasad", ["prasad"] = "prasad",
            ["bahadur"] = "bahadur", ["bdr"] = "bahadur",
        };

        // Titles are not part of the name: "Mr Ravi Kumar" and "Ravi Kumar" are the same person.
        private static readonly HashSet<string> Titles = new(StringComparer.OrdinalIgnoreCase)
        {
            "mr", "mrs", "ms", "miss", "dr", "smt", "shri", "sri", "shree", "master", "late", "prof",
        };

        // Sound-alike spellings written the same way: "Ameet" and "Amit", "Aarav" and "Arav", "Poonam" and "Punam".
        private static string Sound(string token)
        {
            var t = token.Replace("ee", "i").Replace("oo", "u").Replace("ph", "f").Replace("ck", "k");
            var sb = new System.Text.StringBuilder();
            foreach (var c in t) if (sb.Length == 0 || sb[^1] != c) sb.Append(c);
            return sb.ToString();
        }

        private static readonly Regex NewbornName = new(@"^\s*(baby|b/o|bo|infant|new\s*born|newborn|twin\s*\d*\s+of|child\s+of)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static List<string> Tokens(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return new List<string>();
            var cleaned = Regex.Replace(name.ToLowerInvariant(), @"[.,\-_/']", " ");
            return cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        }

        private static List<string> WithoutTitles(List<string> tokens)
        {
            var kept = tokens.Where(t => !Titles.Contains(t)).ToList();
            return kept.Count == 0 ? tokens : kept; // a name that is only a title is left alone
        }

        // Two words are the same word: equal, a short and a full form, or a sound-alike spelling.
        private static bool SameWord(string x, string y)
            => x == y || Canon(x) == Canon(y) || Sound(Canon(x)) == Sound(Canon(y)) || IsSpellingVariant(Sound(Canon(x)), Sound(Canon(y)));

        /// <summary>
        /// Every word of the shorter name is found, once, in the longer one, in any order: a surname or middle name added or dropped,
        /// or the same words in another order. At least one matched word must be a whole word (not just an initial).
        /// </summary>
        private static bool WordsAddedDroppedOrReordered(List<string> a, List<string> b)
        {
            var (shorter, longer) = a.Count <= b.Count ? (a, b) : (b, a);
            if (shorter.Count == 0) return false;
            var used = new bool[longer.Count];
            var wholeWord = false;
            foreach (var w in shorter)
            {
                var found = -1;
                for (var i = 0; i < longer.Count; i++)
                {
                    if (used[i]) continue;
                    if (SameWord(w, longer[i])) { found = i; wholeWord |= w.Length > 1; break; }
                }
                if (found < 0) return false;
                used[found] = true;
            }
            return wholeWord;
        }

        private static string Canon(string token) => Equivalents.TryGetValue(token, out var c) ? c : token;

        private static bool IsVowel(char c) => "aeiou".IndexOf(c) >= 0;

        /// <summary>One token differs from another by a spelling variant only: a letter added or dropped, two neighbouring letters swapped, or one vowel for another.</summary>
        public static bool IsSpellingVariant(string a, string b)
        {
            if (a == b) return true;
            if (a.Length < 3 || b.Length < 3) return false;
            if (Math.Abs(a.Length - b.Length) > 1) return false;
            if (a.Length == b.Length)
            {
                var diffs = new List<int>();
                for (var i = 0; i < a.Length; i++) if (a[i] != b[i]) diffs.Add(i);
                if (diffs.Count == 1) return IsVowel(a[diffs[0]]) && IsVowel(b[diffs[0]]);
                if (diffs.Count == 2 && diffs[1] == diffs[0] + 1) return a[diffs[0]] == b[diffs[1]] && a[diffs[1]] == b[diffs[0]];
                return false;
            }
            var (shorter, longer) = a.Length < b.Length ? (a, b) : (b, a);
            for (var i = 0; i < longer.Length; i++)
            {
                if (longer.Remove(i, 1) == shorter) return true;
            }
            return false;
        }

        private static bool SameTokens(List<string> a, List<string> b, out bool usedInitials, out bool usedForms, out bool usedSpelling)
        {
            usedInitials = usedForms = usedSpelling = false;
            if (a.Count != b.Count) return false;
            var differing = 0;
            for (var i = 0; i < a.Count; i++)
            {
                var x = a[i]; var y = b[i];
                if (x == y) continue;
                if (Canon(x) == Canon(y)) { usedForms = true; continue; }
                if ((x.Length == 1 && y.StartsWith(x)) || (y.Length == 1 && x.StartsWith(y))) { usedInitials = true; continue; }
                if (IsSpellingVariant(Canon(x), Canon(y))) { usedSpelling = true; differing++; continue; }
                return false;
            }
            // Only one word may be re-spelled: two re-spelled words look like another person.
            return differing <= 1;
        }

        // "R K Sharma" written as "RK Sharma": split a short all-letter token into initials when the other name has more words.
        private static List<string> ExpandInitials(List<string> tokens, int target)
        {
            if (tokens.Count >= target) return tokens;
            var result = new List<string>();
            foreach (var t in tokens)
            {
                if (t.Length is >= 2 and <= 3 && !Equivalents.ContainsKey(t) && result.Count + 1 < target + 1 && tokens.Count < target)
                    result.AddRange(t.Select(c => c.ToString()));
                else result.Add(t);
            }
            return result;
        }

        public static NameChange ClassifyName(string? oldName, string? newName, bool oldIsBabyUnderOneYear)
        {
            var a = Tokens(oldName);
            var b = Tokens(newName);
            if (b.Count == 0 || a.Count == 0) return NameChange.None; // a blank new name is not a change; the form requires a name
            if (a.SequenceEqual(b)) return NameChange.None;

            // Titles do not count; the same words in the same order after that are no change at all.
            a = WithoutTitles(a);
            b = WithoutTitles(b);
            if (a.SequenceEqual(b)) return NameChange.Spelling;

            if (SameTokens(a, b, out var ini, out var forms, out var spell))
                return ini ? NameChange.Initials : forms ? NameChange.ShortOrFullForm : NameChange.Spelling;

            var a2 = ExpandInitials(a, b.Count);
            var b2 = ExpandInitials(b, a.Count);
            if ((a2 != a || b2 != b) && SameTokens(a2, b2, out _, out _, out _)) return NameChange.Initials;

            if (oldIsBabyUnderOneYear && NewbornName.IsMatch(oldName ?? string.Empty)) return NameChange.Newborn;

            // A surname or middle name added or dropped, or the same words in another order, is a plain correction.
            if (WordsAddedDroppedOrReordered(a, b)) return NameChange.WordsChanged;
            return NameChange.Major;
        }

        // ---- age ----

        private static double? ToMonths(short? age, string? unit)
        {
            if (age is null) return null;
            var u = (unit ?? "Y").Trim().ToUpperInvariant();
            if (u.StartsWith("D")) return age.Value / 30.4375;
            if (u.StartsWith("M")) return age.Value;
            return age.Value * 12.0;
        }

        public static bool IsBabyUnderOneYear(short? age, string? unit)
        {
            var m = ToMonths(age, unit);
            return m is not null && m < 12;
        }

        /// <summary>
        /// The age a patient is expected to have now: the age recorded at <paramref name="recordedAt"/> plus the time since.
        /// </summary>
        public static double? ExpectedAgeMonths(short? recordedAge, string? recordedUnit, DateTime? recordedAt, DateTime nowUtc)
        {
            var m = ToMonths(recordedAge, recordedUnit);
            if (m is null) return null;
            var elapsedMonths = recordedAt is null ? 0 : Math.Max(0, (nowUtc - recordedAt.Value).TotalDays / 30.4375);
            return m + elapsedMonths;
        }

        /// <summary>True if the new age is outside the limit without a reason: 2 months for a baby (under 1 year), otherwise 5 years.</summary>
        public static bool AgeOutsideLimit(short? recordedAge, string? recordedUnit, DateTime? recordedAt, short? newAge, string? newUnit, DateTime nowUtc)
        {
            var expected = ExpectedAgeMonths(recordedAge, recordedUnit, recordedAt, nowUtc);
            var proposed = ToMonths(newAge, newUnit);
            if (expected is null || proposed is null) return false;
            var babyLimit = 2.0;
            var adultLimit = 60.0;
            var recordedMonths = ToMonths(recordedAge, recordedUnit)!.Value;
            var limit = recordedMonths < 12 ? babyLimit : adultLimit;
            // The age on screen is the recorded one, not the expected one. Saving it unchanged is never a change.
            if (Math.Abs(proposed.Value - recordedMonths) < 0.5) return false;
            return Math.Abs(proposed.Value - expected.Value) > limit;
        }

        public static bool AgeChanged(short? recordedAge, string? recordedUnit, short? newAge, string? newUnit)
        {
            if (newAge is null) return false;
            var a = ToMonths(recordedAge, recordedUnit);
            var b = ToMonths(newAge, newUnit);
            return a is null || b is null || Math.Abs(a.Value - b.Value) >= 0.5;
        }

        // ---- gender ----

        public static string? NormalSex(string? sex)
        {
            if (string.IsNullOrWhiteSpace(sex)) return null;
            var s = sex.Trim().ToLowerInvariant();
            if (s.StartsWith("m")) return "male";
            if (s.StartsWith("f")) return "female";
            return "other";
        }

        public static bool SexChanged(string? oldSex, string? newSex)
        {
            var n = NormalSex(newSex);
            if (n is null) return false;
            return NormalSex(oldSex) != n;
        }

        // ---- the whole decision ----

        public sealed class Evaluation
        {
            public NameChange Name { get; init; }
            public bool NameChanged => Name != NameChange.None;
            public bool NameMajor => Name == NameChange.Major;
            public bool GenderChanged { get; init; }
            public bool AgeChanged { get; init; }
            public bool AgeOutsideLimit { get; init; }
            public bool MobileChanged { get; init; }
            public int MajorCount => (NameMajor ? 1 : 0) + (GenderChanged ? 1 : 0) + (AgeOutsideLimit ? 1 : 0);
            public bool AnyLoggedChange => NameChanged || GenderChanged || AgeChanged || MobileChanged;
            public List<string> MajorFields
            {
                get
                {
                    var l = new List<string>();
                    if (NameMajor) l.Add("name");
                    if (GenderChanged) l.Add("gender");
                    if (AgeOutsideLimit) l.Add("age");
                    return l;
                }
            }
        }

        public static Evaluation Evaluate(
            string? oldName, short? oldAge, string? oldAgeUnit, string? oldSex, string? oldMobile, DateTime? ageRecordedAt,
            string? newName, short? newAge, string? newAgeUnit, string? newSex, string? newMobile, DateTime nowUtc)
        {
            var baby = IsBabyUnderOneYear(oldAge, oldAgeUnit);
            return new Evaluation
            {
                Name = ClassifyName(oldName, newName, baby),
                GenderChanged = SexChanged(oldSex, newSex),
                AgeChanged = AgeChanged(oldAge, oldAgeUnit, newAge, newAgeUnit),
                AgeOutsideLimit = AgeOutsideLimit(oldAge, oldAgeUnit, ageRecordedAt, newAge, newAgeUnit ?? oldAgeUnit, nowUtc),
                MobileChanged = !string.IsNullOrWhiteSpace(newMobile) && !string.Equals(Digits(oldMobile), Digits(newMobile), StringComparison.Ordinal),
            };
        }

        private static string Digits(string? s) => new string((s ?? string.Empty).Where(char.IsDigit).ToArray());
    }
}
