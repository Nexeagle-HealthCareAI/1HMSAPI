using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace EasyHMSAPI.Application.Nhcx.Gateway
{
    /// <summary>
    /// The gateway error shape of G3S: a stable code, a message for the operator, whether the same call may be
    /// repeated, and the upstream status and clipped body when an ABDM service answered.
    /// </summary>
    public class NhcxGatewayException : Exception
    {
        public string Code { get; }
        public bool Retryable { get; }
        public int? UpstreamStatus { get; }
        public string? UpstreamBody { get; }

        public NhcxGatewayException(string code, string message, bool retryable = false, int? upstreamStatus = null,
            string? upstreamBody = null, Exception? cause = null)
            : base(message, cause)
        {
            Code = code;
            Retryable = retryable;
            UpstreamStatus = upstreamStatus;
            UpstreamBody = Clip(upstreamBody, 4096);
        }

        public override string ToString()
            => InnerException == null ? $"{Code}: {Message}" : $"{Code}: {Message}: {InnerException.Message}";

        public static string? Clip(string? s, int max)
            => s == null ? null : (s.Length <= max ? s : s[..max] + "…");

        public static bool RetryableStatus(int status) => status >= 500 || status == 429;
    }

    /// <summary>
    /// A send that failed after the protocol headers were built still names the ids it went out under (G7S):
    /// the message may have reached NHCX, so the caller stores them on the leg.
    /// </summary>
    public sealed class NhcxSendException : NhcxGatewayException
    {
        public string? LedgerId { get; init; }
        public IReadOnlyDictionary<string, JsonNode?>? Headers { get; init; }
        public string? CorrelationId { get; init; }
        public string? ApiCallId { get; init; }
        public string? RequestId { get; init; }

        public NhcxSendException(NhcxGatewayException inner)
            : base(inner.Code, inner.Message, inner.Retryable, inner.UpstreamStatus, inner.UpstreamBody, inner.InnerException) { }

        public NhcxSendException(string code, string message, bool retryable = false)
            : base(code, message, retryable) { }
    }
}
