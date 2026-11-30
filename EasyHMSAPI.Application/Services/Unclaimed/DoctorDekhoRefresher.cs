using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Services.Unclaimed
{
    /// <summary>Asks Doctor Dekho to refresh its unclaimed-doctor pages now (POST {DoctorDekho:BaseUrl}/api/revalidate/unclaimed with
    /// DoctorDekho:RevalidateSecret), after a publish, change, delist or claim. Without the settings it does nothing and the pages
    /// refresh on their hourly schedule. Never throws: a page that refreshes an hour late is not worth failing a save for.</summary>
    public interface IDoctorDekhoRefresher
    {
        Task RefreshUnclaimedAsync(CancellationToken ct);
    }

    public class DoctorDekhoRefresher : IDoctorDekhoRefresher
    {
        private readonly HttpClient _http;
        private readonly ILogger<DoctorDekhoRefresher> _logger;
        private readonly string? _url, _secret;

        public DoctorDekhoRefresher(HttpClient http, IConfiguration config, ILogger<DoctorDekhoRefresher> logger)
        {
            _http = http;
            _logger = logger;
            static string? Set(string? v) => string.IsNullOrWhiteSpace(v) || v.StartsWith("<", StringComparison.Ordinal) ? null : v.Trim();
            var baseUrl = Set(config["DoctorDekho:BaseUrl"]);
            _url = baseUrl == null ? null : baseUrl.TrimEnd('/') + "/api/revalidate/unclaimed";
            _secret = Set(config["DoctorDekho:RevalidateSecret"]);
        }

        public async Task RefreshUnclaimedAsync(CancellationToken ct)
        {
            if (_url == null || _secret == null) return;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, _url);
                request.Headers.Add("X-Revalidate-Secret", _secret);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                using var response = await _http.SendAsync(request, cts.Token);
                if (!response.IsSuccessStatusCode) _logger.LogWarning("Doctor Dekho refresh answered {Status}", (int)response.StatusCode);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                _logger.LogWarning(ex, "Doctor Dekho refresh failed; pages update within the hour.");
            }
        }
    }
}
