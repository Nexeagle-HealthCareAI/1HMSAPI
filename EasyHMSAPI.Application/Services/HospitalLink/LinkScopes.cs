using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EasyHMSAPI.Application.Services.HospitalLink
{
    /// <summary>
    /// What a connected app (NexMarket) may do with one hospital's 1HMS, as the hospital's admin ticked it in
    /// Settings › Connected apps. Stored as JSON in HospitalLinkKey.ScopesJson. Everything is off unless ticked.
    /// </summary>
    public sealed class LinkScopes
    {
        public bool BookOpd { get; set; }
        public bool RequestAdmission { get; set; }
        public bool Prescriptions { get; set; }
        public bool Discharge { get; set; }
        public OpdScope Opd { get; set; } = new();
        public IpdScope Ipd { get; set; } = new();
        /// <summary>Doctors the app may act for and see; empty means every doctor of the hospital.</summary>
        public List<Guid> DoctorIds { get; set; } = new();
        /// <summary>Records before this day are never sent.</summary>
        public DateTime? RecordsFrom { get; set; }

        public sealed class OpdScope
        {
            public bool On { get; set; }
            public bool Contact { get; set; }
            public bool Address { get; set; }
            public bool AgeSex { get; set; }
            public bool Problem { get; set; }
            public bool Amount { get; set; }
        }

        public sealed class IpdScope
        {
            public bool On { get; set; }
            public bool Contact { get; set; }
            public bool Address { get; set; }
            public bool AgeSex { get; set; }
            public bool Diagnosis { get; set; }
            public bool Bill { get; set; }
            public bool Insurance { get; set; }
        }

        private static readonly JsonSerializerOptions Json = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        };

        public static LinkScopes Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new LinkScopes();
            try { return JsonSerializer.Deserialize<LinkScopes>(json, Json) ?? new LinkScopes(); }
            catch (JsonException) { return new LinkScopes(); } // a damaged row grants nothing
        }

        public string ToJson() => JsonSerializer.Serialize(this, Json);

        /// <summary>The permission a /link action needs; null for actions any valid key may call (whoami).</summary>
        public static string? Needed(string action) => action switch
        {
            "whoami" => null,
            "appointments.book" or "appointments.cancel" or "appointments.reschedule" => "book_opd",
            "admission.request" or "admission.list" => "request_admission",
            "documents.list" => "documents",
            "documents.prescription" => "prescriptions",
            "documents.discharge" => "discharge",
            "opd.pull" => "opd_records",
            "ipd.pull" => "ipd_records",
            _ => "unknown",
        };

        public bool Allows(string? permission) => permission switch
        {
            null => true,
            "book_opd" => BookOpd,
            "request_admission" => RequestAdmission,
            "prescriptions" => Prescriptions,
            "discharge" => Discharge,
            "documents" => Prescriptions || Discharge,
            "opd_records" => Opd.On,
            "ipd_records" => Ipd.On,
            _ => false,
        };

        public bool AllowsDoctor(Guid? doctorId) => DoctorIds.Count == 0 || (doctorId != null && DoctorIds.Contains(doctorId.Value));

        /// <summary>The permissions as short names, for whoami and the activity screen.</summary>
        public List<string> Names()
        {
            var n = new List<string>();
            if (BookOpd) n.Add("book_opd");
            if (RequestAdmission) n.Add("request_admission");
            if (Prescriptions) n.Add("prescriptions");
            if (Discharge) n.Add("discharge");
            if (Opd.On) n.Add("opd_records");
            if (Ipd.On) n.Add("ipd_records");
            return n;
        }
    }

    /// <summary>Making, hashing and recognising link keys, and the phone-number form both systems match on.</summary>
    public static class LinkKeys
    {
        public const string Prefix = "hms_link_";
        private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

        /// <summary>A new raw key: the prefix and 40 random characters. Shown once, never stored.</summary>
        public static string NewKey()
        {
            var bytes = RandomNumberGenerator.GetBytes(40);
            var chars = bytes.Select(b => Alphabet[b % Alphabet.Length]).ToArray();
            return Prefix + new string(chars);
        }

        public static string Hash(string raw) => ApiKeyHasher.Hash(raw.Trim());

        public static string Hint(string raw) => raw.Length >= 4 ? raw[^4..] : raw;

        public static bool LooksLikeKey(string? raw) => raw != null && raw.Trim().StartsWith(Prefix, StringComparison.Ordinal) && raw.Trim().Length >= Prefix.Length + 20;

        /// <summary>The last ten digits of an Indian mobile number ("+91 98765 43210", "09876543210" → "9876543210"), or null.</summary>
        public static string? Mobile10(string? phone)
        {
            if (string.IsNullOrWhiteSpace(phone)) return null;
            var d = new string(phone.Where(char.IsDigit).ToArray());
            return d.Length >= 10 ? d[^10..] : null;
        }
    }
}
