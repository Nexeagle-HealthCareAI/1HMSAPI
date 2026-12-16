using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using EasyHMSAPI.Application.Services.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Nhcx.Gateway
{
    /// <summary>The ABDM module's session, borrowed when NHCX runs on the same client id (one session per client id).</summary>
    public sealed class AbdmModuleSharedSession : INhcxSharedSession
    {
        private readonly IServiceScopeFactory _scopes;
        public AbdmModuleSharedSession(IServiceScopeFactory scopes) => _scopes = scopes;

        public async Task<string> GetTokenAsync(CancellationToken ct)
        {
            using var scope = _scopes.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IAbdmGatewayService>().GetAccessTokenAsync(ct);
        }

        public void Invalidate()
        {
            using var scope = _scopes.CreateScope();
            scope.ServiceProvider.GetRequiredService<IAbdmGatewayService>().InvalidateAccessToken();
        }
    }

    public static class NhcxServiceCollectionExtensions
    {
        public const string HttpClientName = "nhcx";

        /// <summary>
        /// Registers the in-process NHCX gateway. It opens at startup with no network call; a missing or bad configuration
        /// leaves it closed and logged, and the rest of 1HMS runs as before.
        /// </summary>
        public static IServiceCollection AddNhcxGateway(this IServiceCollection services, IConfiguration configuration)
        {
            var options = new NhcxOptions();
            configuration.GetSection(NhcxOptions.Section).Bind(options);
            services.AddSingleton(options);
            services.AddHttpClient(HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(Math.Max(5, options.OutboundTimeoutSeconds)));
            // C1: the callback door, and the message archive (off unless Nhcx:Archive:Dir is set).
            services.AddSingleton(sp => new EasyHMSAPI.Application.Nhcx.Claims.NhcxArchive(
                configuration["Nhcx:Archive:Dir"], sp.GetRequiredService<ILoggerFactory>().CreateLogger("Nhcx")));
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.NhcxCallbackDoor>();
            services.AddScoped<INhcxCallbackDoor>(sp => sp.GetRequiredService<EasyHMSAPI.Application.Nhcx.Claims.NhcxCallbackDoor>());
            services.AddSingleton<INhcxSharedSession, AbdmModuleSharedSession>();
            // Claims settings (S19, S20) and the participant master (D32).
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Settings.NhcxPayerConfigs>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Settings.NhcxParticipantMaster>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Settings.NhcxSettingsService>();
            // Policy search, eligibility and the claim list (phase 4); C2 answers the eligibility check.
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.NhcxEligibility>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.NhcxClaimQueries>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.INhcxLegCallback, EasyHMSAPI.Application.Nhcx.Claims.NhcxCoverageCallback>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.NhcxPlans>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.NhcxLines>();
            services.AddSingleton<EasyHMSAPI.Application.Nhcx.Claims.INhcxFollowUps, EasyHMSAPI.Application.Nhcx.Claims.NhcxFollowUps>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.INhcxLegCallback, EasyHMSAPI.Application.Nhcx.Claims.NhcxPlanCallback>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.INhcxLegCallback, EasyHMSAPI.Application.Nhcx.Claims.NhcxAuthCallback>();
            // The pre-authorisation (phase 6): its draft, forms and documents, the send and C5.
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.NhcxPreauthDraft>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.NhcxPreauths>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.INhcxLegCallback, EasyHMSAPI.Application.Nhcx.Claims.NhcxPreauthCallback>();
            // Withdrawing it and asking where it stands (phase 6 part 2): C7 and C8.
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.NhcxCancels>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.INhcxLegCallback, EasyHMSAPI.Application.Nhcx.Claims.NhcxCancelCallback>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.INhcxLegCallback, EasyHMSAPI.Application.Nhcx.Claims.NhcxEnquiryCallback>();
            // Beneficiary verification (phase 6 part 3): ABDM's biometric service and the attempts.
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.INhcxBioService, EasyHMSAPI.Application.Nhcx.Claims.NhcxBioHttpService>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.NhcxBiometrics>();
            // Payer communication (phase 7): C9 files the payer's message, A7 answers or acknowledges it.
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.NhcxCommunications>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.INhcxLegCallback, EasyHMSAPI.Application.Nhcx.Claims.NhcxCommunicationCallback>();
            // The claim (phase 8): the claim leg and C6.
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.NhcxClaimLeg>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.INhcxLegCallback, EasyHMSAPI.Application.Nhcx.Claims.NhcxClaimCallback>();
            // Payments (phase 9): C10 records the notice, posts it to the bill and acknowledges it (A8).
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.NhcxPayments>();
            services.AddScoped<EasyHMSAPI.Application.Nhcx.Claims.INhcxLegCallback, EasyHMSAPI.Application.Nhcx.Claims.NhcxPaymentCallback>();
            services.AddSingleton(sp =>
            {
                var env = sp.GetRequiredService<IHostEnvironment>();
                var isProd = env.IsProduction();
                var factory = sp.GetRequiredService<IHttpClientFactory>();
                return new NhcxGateway(
                    options,
                    () => factory.CreateClient(HttpClientName),
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Nhcx"),
                    configuration[isProd ? "Abdm:ABDM_ClientId_Prod" : "Abdm:ABDM_ClientId_Dev"],
                    configuration[isProd ? "Abdm:ABDM_ClientSecret_Prod" : "Abdm:ABDM_ClientSecret_Dev"],
                    sp.GetRequiredService<INhcxSharedSession>(),
                    env.ContentRootPath);
            });
            return services;
        }
    }
}
