using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace EasyHMSAPI.Application.Nhcx.Gateway
{
    /// <summary>The x-hcx-* protocol headers, ids, paths and timestamps (spec G5). Pure functions, no network.</summary>
    public static class NhcxProtocol
    {
        public const string ApiCallId = "x-hcx-api_call_id";
        public const string RequestId = "x-hcx-request_id";
        public const string CorrelationId = "x-hcx-correlation_id";
        public const string Timestamp = "x-hcx-timestamp";
        public const string Status = "x-hcx-status";
        public const string SenderCode = "x-hcx-sender_code";
        public const string RecipientCode = "x-hcx-recipient_code";
        public const string WorkflowId = "x-hcx-workflow_id";

        public const string RequestInitiated = "request.initiated";
        public const string ResponseComplete = "response.complete";

        public static readonly string[] HeaderKeys =
            { SenderCode, RecipientCode, CorrelationId, RequestId, ApiCallId, WorkflowId, Status, Timestamp };

        public static string NormalizeCode(string? code)
        {
            var c = (code ?? string.Empty).Trim();
            // The suffix is matched case-insensitively, so "123@HCX" is not spelled "123@HCX@hcx" [REF].
            if (c.Length == 0 || c.EndsWith("@hcx", StringComparison.OrdinalIgnoreCase)) return c;
            return c + "@hcx";
        }

        public static bool SameCode(string? a, string? b)
            => string.Equals(NormalizeCode(a), NormalizeCode(b), StringComparison.OrdinalIgnoreCase);

        public static string CleanPath(string? path) => (path ?? string.Empty).Trim().Trim('/').Trim();

        public static string NewId() => Guid.NewGuid().ToString();

        public static bool IsId(string? s)
        {
            var t = (s ?? string.Empty).Trim();
            return t.Length == 36 && Guid.TryParseExact(t, "D", out _);
        }

        public static string EnsureId(string? s) => IsId(s) ? s!.Trim() : NewId();

        public static bool IsResponsePath(string? path)
        {
            var segs = CleanPath(path).Split('/', StringSplitOptions.RemoveEmptyEntries);
            return segs.Length > 0 && segs[^1].StartsWith("on_", StringComparison.Ordinal);
        }

        public static string DefaultStatus(string? path) => IsResponsePath(path) ? ResponseComplete : RequestInitiated;

        public static string EntityType(string? path)
        {
            var segs = CleanPath(path).Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 0) return string.Empty;
            string e;
            if (segs.Length == 1) e = segs[0];
            else
            {
                e = segs[^2];
                if (e == "v1") e = segs[^1];
            }
            if (e.StartsWith("on_", StringComparison.Ordinal)) e = e[3..];
            return e == "paymentnotice" ? "payment" : e;
        }

        public static string Action(string? path)
        {
            var segs = CleanPath(path).Split('/', StringSplitOptions.RemoveEmptyEntries);
            return segs.Length == 0 ? string.Empty : segs[^1];
        }

        public static string TargetUrl(string? baseUrl, string? path)
        {
            var b = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
            var p = CleanPath(path);
            if (p.Length == 0) return b;
            if (b.EndsWith("/v1", StringComparison.Ordinal) && p.StartsWith("v1/", StringComparison.Ordinal))
                b = b[..^3];
            return b + "/" + p;
        }

        /// <summary>x-hcx-timestamp: local time with a colon-less offset, e.g. 2023-11-06T13:22:06+0530.</summary>
        public static string FormatTimestamp(DateTimeOffset t)
        {
            var off = t.Offset;
            var sign = off < TimeSpan.Zero ? "-" : "+";
            var abs = off.Duration();
            return t.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)
                   + sign + abs.Hours.ToString("00", CultureInfo.InvariantCulture) + abs.Minutes.ToString("00", CultureInfo.InvariantCulture);
        }

        /// <summary>The 202 acceptance body time: DD/MM/YYYY hh:mm:ss:mmm.</summary>
        public static string AckTimestamp(DateTimeOffset t)
            => t.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture) + ":" + t.Millisecond.ToString("000", CultureInfo.InvariantCulture);

        public static string GetString(IDictionary<string, JsonNode?> headers, string key)
        {
            if (headers.TryGetValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s))
                return s.Trim();
            return string.Empty;
        }

        /// <summary>The complete x-hcx-* set for an outbound message. Caller values win; ids that are not plain UUIDs are replaced.</summary>
        public static Dictionary<string, JsonNode?> BuildProtectedHeaders(IDictionary<string, JsonNode?>? input, string path, Func<DateTimeOffset>? now = null)
        {
            var output = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            if (input != null)
            {
                foreach (var (k, v) in input)
                {
                    if (v is null) continue;
                    if (v is JsonValue jv && jv.TryGetValue<string>(out var s))
                    {
                        if (s.Trim().Length > 0) output[k] = JsonValue.Create(s.Trim());
                    }
                    else output[k] = v.DeepClone();
                }
            }

            foreach (var k in new[] { SenderCode, RecipientCode })
            {
                var c = NormalizeCode(GetString(output, k));
                if (c.Length > 0) output[k] = JsonValue.Create(c);
                else output.Remove(k);
            }

            output[CorrelationId] = JsonValue.Create(EnsureId(GetString(output, CorrelationId)));
            output[RequestId] = JsonValue.Create(EnsureId(GetString(output, RequestId)));
            output[ApiCallId] = JsonValue.Create(EnsureId(GetString(output, ApiCallId)));
            if (GetString(output, Status).Length == 0) output[Status] = JsonValue.Create(DefaultStatus(path));
            if (GetString(output, Timestamp).Length == 0) output[Timestamp] = JsonValue.Create(FormatTimestamp((now ?? (() => DateTimeOffset.Now))()));
            if (GetString(output, WorkflowId).Length == 0) output.Remove(WorkflowId);
            return output;
        }

        /// <summary>Drops nulls and gives the sender and recipient codes the @hcx spelling (inbound headers).</summary>
        public static Dictionary<string, JsonNode?> NormaliseInbound(IDictionary<string, JsonNode?>? h)
        {
            var output = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            if (h == null) return output;
            foreach (var (k, v) in h)
                if (v is not null) output[k] = v.DeepClone();
            foreach (var k in new[] { SenderCode, RecipientCode })
            {
                var c = NormalizeCode(GetString(output, k));
                if (c.Length > 0) output[k] = JsonValue.Create(c);
            }
            return output;
        }

        public static JsonObject ToJsonObject(IDictionary<string, JsonNode?> headers)
        {
            var o = new JsonObject();
            foreach (var (k, v) in headers.OrderBy(p => p.Key, StringComparer.Ordinal)) o[k] = v?.DeepClone();
            return o;
        }
    }
}
