using EasyHMSAPI.Api.Common;
using EasyHMSAPI.Application.Nhcx.Gateway;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;

namespace EasyHMSAPI.Api.Controllers
{
    /// <summary>
    /// The only routes the NHCX gateway mounts (G1): the inbound door NHCX posts every message to, and the health
    /// probes. Register the participant's endpoint_url as https://&lt;api host&gt;/nhcx/in (or /in): NHCX appends
    /// the message path, e.g. /nhcx/in/v1/preauth/on_submit. Messages are encrypted to this hospital's
    /// certificate and opened with its private key, so the door needs no login; anything else answers 400.
    /// </summary>
    [ExcludeFromCodeCoverage]
    [ApiController]
    [AllowAnonymous]
    [SkipHospitalAccessCheck]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class NhcxInboundController : ControllerBase
    {
        private readonly NhcxGateway _gateway;
        private readonly ILogger<NhcxInboundController> _logger;

        public NhcxInboundController(NhcxGateway gateway, ILogger<NhcxInboundController> logger)
        {
            _gateway = gateway;
            _logger = logger;
        }

        [HttpGet("healthz"), HttpPost("healthz"), HttpGet("in/healthz"), HttpPost("in/healthz"),
         HttpGet("nhcx/in/healthz"), HttpPost("nhcx/in/healthz")]
        public async Task<IActionResult> Healthz()
        {
            string? nonce = null;
            if (HttpMethods.IsPost(Request.Method))
            {
                try
                {
                    var buf = new byte[4096];
                    var n = 0;
                    int read;
                    while (n < buf.Length && (read = await Request.Body.ReadAsync(buf.AsMemory(n, buf.Length - n))) > 0) n += read;
                    if (n > 0 && System.Text.Json.Nodes.JsonNode.Parse(buf.AsSpan(0, n)) is JsonObject o) nonce = o["probe"]?.ToString();
                }
                catch (Exception) { /* a malformed body is ignored */ }
            }
            return Ok(_gateway.Health(nonce));
        }

        [HttpGet("readyz"), HttpGet("nhcx/readyz")]
        public IActionResult Readyz()
        {
            if (_gateway.Ready) return Ok(new JsonObject { ["status"] = "ready" });
            return StatusCode(503, new JsonObject
            {
                ["status"] = _gateway.IsOpen ? "no session token" : "gateway unavailable",
                ["error"] = _gateway.OpenError,
            });
        }

        [HttpPost("in/{**path}"), HttpPost("nhcx/in/{**path}")]
        [RequestSizeLimit(104_857_600)]
        public Task<IActionResult> InboundIn(string path, CancellationToken ct) => Inbound(path, ct);

        [HttpPost("v1/{**path}")]
        [RequestSizeLimit(104_857_600)]
        public Task<IActionResult> InboundV1(string path, CancellationToken ct) => Inbound("v1/" + path, ct);

        private async Task<IActionResult> Inbound(string path, CancellationToken ct)
        {
            var requestId = Request.Headers["X-Request-Id"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 128) requestId = Guid.NewGuid().ToString();
            Response.Headers["X-Request-Id"] = requestId;

            var max = Math.Max(1, _gateway.Options.MaxBodyBytes);
            var sizeFeature = HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = max;

            byte[] body;
            try
            {
                // Read the raw stream whatever the framing: NHCX may post chunked, with no Content-Length.
                using var ms = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                while ((read = await Request.Body.ReadAsync(buffer, ct)) > 0)
                {
                    if (ms.Length + read > max)
                        return Answer(NhcxGateway.Refusal(new NhcxGatewayException("BODY_TOO_LARGE", $"request body exceeds {max} bytes"), requestId, null));
                    ms.Write(buffer, 0, read);
                }
                body = ms.ToArray();
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == 413)
            {
                return Answer(NhcxGateway.Refusal(new NhcxGatewayException("BODY_TOO_LARGE", $"request body exceeds {max} bytes"), requestId, null));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "NHCX inbound body could not be read");
                return Answer(NhcxGateway.Refusal(new NhcxGatewayException("BODY_READ", "request body could not be read"), requestId, null));
            }

            var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
            try
            {
                var answer = await _gateway.ReceiveAsync(path, body, ip, requestId, ct);
                return Answer(answer);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "NHCX inbound handler failed on {Path}", path);
                return StatusCode(500, new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = new JsonObject { ["code"] = "INTERNAL", ["message"] = "internal error" },
                });
            }
        }

        private IActionResult Answer(NhcxInboundAnswer answer)
        {
            if (!string.IsNullOrEmpty(answer.LedgerId)) Response.Headers["X-Nhcx-Ledger-Id"] = answer.LedgerId;
            return new ContentResult
            {
                StatusCode = answer.Status,
                ContentType = "application/json",
                Content = answer.Body.ToJsonString(),
            };
        }
    }
}
