using EasyHMSAPI.Application.Nhcx.Gateway;
using EasyHMSAPI.Application.Handlers.CommandHandlers;
using EasyHMSAPI.Application.Helpers.Implementations;
using EasyHMSAPI.Application.Helpers.Interfaces;
using EasyHMSAPI.Application.Services.Implementations;
using EasyHMSAPI.Application.Services.Interfaces;
using EasyHMSAPI.Domain.Context;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using System.Text;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// ------------------------------------------------------------
// Load configuration
// ------------------------------------------------------------
builder.Configuration
    .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.json", optional: true, reloadOnChange: true)
    // Untracked local overrides for real secrets (see .gitignore). Loaded after the committed
    // env file so it wins over the placeholder values, but before env vars so prod still overrides.
    .AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.local.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables();

// ------------------------------------------------------------
// Logging setup (console + debug; container stdout is collected on the VM)
// ------------------------------------------------------------
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

// ------------------------------------------------------------
// Add services
// ------------------------------------------------------------
builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient();
builder.Services.AddMemoryCache();
// Multi-tenant guard: blocks a signed-in user from acting on a hospital they don't belong to.
builder.Services.AddScoped<EasyHMSAPI.Api.Common.HospitalAccessFilter>();
// Board-level guard: blocks a signed-in user from an action carrying [RequiresPermission(...)]
// unless their role(s) grant one of the listed PermissionKeys. Fails open when unannotated.
builder.Services.AddScoped<EasyHMSAPI.Api.Common.PermissionAuthorizationFilter>();
builder.Services.AddScoped<EasyHMSAPI.Api.Common.RoleFreeLoginFilter>();
// Public (Nexeagle) API-key gate — applied per-controller via [ServiceFilter], not globally.
builder.Services.AddScoped<EasyHMSAPI.Api.Common.PublicApiKeyFilter>();
// Connected apps (NexMarket): hospital-bound keys with permissions, see LinkController.
builder.Services.AddScoped<EasyHMSAPI.Api.Common.LinkKeyFilter>();
// Mandatory shared-key gate for server-to-server /internal/* endpoints (Health Wiki writes).
builder.Services.AddScoped<EasyHMSAPI.Api.Common.InternalApiKeyFilter>();
builder.Services.AddScoped<EasyHMSAPI.Api.Common.ContributorSessionFilter>();
builder.Services.AddControllers(options =>
{
    options.Filters.Add<EasyHMSAPI.Api.Common.HospitalAccessFilter>();
    options.Filters.Add<EasyHMSAPI.Api.Common.RoleFreeLoginFilter>();
    options.Filters.Add<EasyHMSAPI.Api.Common.PermissionAuthorizationFilter>();
});

// ------------------------------------------------------------
// Swagger
// ------------------------------------------------------------
// Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "NexEagle EasyHMS API", Version = "v1" });

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        In = ParameterLocation.Header,
        Description = "Please enter JWT with Bearer into field",
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        BearerFormat = "JWT",
        Scheme = "bearer"
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
            },
            Array.Empty<string>()
        }
    });
});

// ------------------------------------------------------------
// CORS
// ------------------------------------------------------------
builder.Services.AddCors(options =>
{
    options.AddPolicy("FrontendCors", policy =>
    {
        policy.WithOrigins(
                "http://localhost:3000",
                "http://localhost:5173",
                "https://1hms.nexeagle.com",
                "http://1hms.nexeagle.com",
                "https://1hms-dev.nexeagle.com",
                "https://nexeagle.com",
                "http://nexeagle.com",
                "http://151.185.45.77:81",
                "http://151.185.45.67:81"
              )
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials(); // Explicit origins allow for credentials if needed
    });
});

// ------------------------------------------------------------
// JWT Auth
// ------------------------------------------------------------
var jwtIssuer = builder.Configuration["Jwt:Issuer"]
                ?? throw new InvalidOperationException("Jwt:Issuer missing.");
var jwtAudience = builder.Configuration["Jwt:Audience"]
                ?? throw new InvalidOperationException("Jwt:Audience missing.");
var jwtSecret = builder.Configuration["Jwt:SecretKey"]
                ?? throw new InvalidOperationException("Jwt:SecretKey missing.");

if (jwtSecret.Length < 32)
    throw new InvalidOperationException("Jwt:SecretKey too short; use at least 32 chars.");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtIssuer,
            ValidAudience = jwtAudience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret)),
            // Zero tolerance here means any clock drift between the process that issued a token
            // and the process validating it (e.g. a container clock a few seconds off host time)
            // rejects an otherwise-valid, non-expired token outright. A small buffer is the
            // standard mitigation — tokens still expire on schedule (see JwtAuthService, 1 hour),
            // this only forgives a few seconds/minutes of clock disagreement at the edges.
            ClockSkew = TimeSpan.FromMinutes(2)
        };
        // Team chat's live connection cannot send headers from a browser: it passes the token in the query.
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var token = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(token) && context.HttpContext.Request.Path.StartsWithSegments("/hubs/chat"))
                    context.Token = token;
                return Task.CompletedTask;
            },
            // A token issued before the user's sessions were ended (UserTokenRevocations) is refused. A token with no "iat" claim was
            // issued before this check existed, so it predates any revocation and is refused too.
            OnTokenValidated = async context =>
            {
                var userId = EasyHMSAPI.Api.Common.UserContextHelper.GetUserId(context.Principal);
                if (userId == null) return;
                var revocations = context.HttpContext.RequestServices.GetRequiredService<EasyHMSAPI.Application.Services.Interfaces.ITokenRevocationService>();
                var validAfter = await revocations.GetValidAfterUnixAsync(userId.Value, context.HttpContext.RequestAborted);
                if (validAfter == null) return;
                var iat = context.Principal?.FindFirst("iat")?.Value;
                if (!long.TryParse(iat, out var issuedAt) || issuedAt < validAfter.Value)
                    context.Fail("Session ended.");
            }
        };
    });

// ------------------------------------------------------------
// EF Core
// ------------------------------------------------------------
var sqlConn = builder.Configuration.GetConnectionString("DefaultConnection")
             ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection missing.");

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(
        sqlConn,
        sql =>
        {
            sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null);
            sql.CommandTimeout(60);
        }
    ));

// ------------------------------------------------------------
// MediatR
// ------------------------------------------------------------
builder.Services.AddMediatR(cfg =>
{
    cfg.RegisterServicesFromAssembly(typeof(UserLoginHandler).Assembly);
    // Notes which hospital a request is for, so ABHA (M1) calls land in that hospital's activity log.
    cfg.AddOpenBehavior(typeof(EasyHMSAPI.Application.Services.AbdmHospitalScopeBehavior<,>));
});
builder.Services.AddScoped<EasyHMSAPI.Application.Services.AbdmCallScope>();
builder.Services.AddSingleton<EasyHMSAPI.Application.Services.IAbdmM1CallLog, EasyHMSAPI.Application.Services.AbdmM1CallLog>();

// ------------------------------------------------------------
// Custom Services
// ------------------------------------------------------------
builder.Services.AddScoped<IJwtAuthService, JwtAuthService>();
// Ends a user's signed-in sessions from the server (an admin changing a member's mobile or e-mail). See TokenRevocationService.
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Interfaces.ITokenRevocationService, EasyHMSAPI.Application.Services.Implementations.TokenRevocationService>();
// Sign-up option A: the signup token (own audience; no [Authorize] endpoint accepts it). See SignupTokenService.
builder.Services.AddSingleton<ISignupTokenService, SignupTokenService>();
builder.Services.AddScoped<IMagicLinkService, MagicLinkService>();
builder.Services.AddScoped<IMaskingService, MaskingService>();
// Object storage: S3-compatible (MinIO) bucket.
builder.Services.AddScoped<IBlobStorageService, S3StorageService>();

// Team chat: the service, and live updates over SignalR.
builder.Services.AddSignalR();
builder.Services.AddSingleton<EasyHMSAPI.Application.Services.Implementations.IChatRealtime, EasyHMSAPI.Api.Hubs.SignalRChatRealtime>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Implementations.ChatService>();
// Team chat notifications: web push to phones and desktops, then WhatsApp and SMS for unread urgent messages and tags.
builder.Services.AddSingleton<EasyHMSAPI.Application.Services.Implementations.IChatAlertQueue, EasyHMSAPI.Application.Services.Implementations.ChatAlertQueue>();
builder.Services.AddSingleton<EasyHMSAPI.Application.Services.Implementations.IWebPushSender, EasyHMSAPI.Application.Services.Implementations.WebPushSender>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Implementations.ChatAlertService>();
builder.Services.AddHostedService<EasyHMSAPI.Api.BackgroundServices.ChatAlertBackgroundService>();
builder.Services.AddHttpClient("webpush", c => c.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddScoped<ISmsService, SmsService>();
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<IWhatsAppMessagingService, WhatsAppMessagingService>();
builder.Services.AddScoped<IHealthArticleService, HealthArticleService>();
builder.Services.AddScoped<IHealthArticleReviewService, HealthArticleReviewService>();
builder.Services.AddScoped<IHealthWikiStaffService, HealthWikiStaffService>();
builder.Services.AddScoped<IHealthArticleStatsService, HealthArticleStatsService>();
builder.Services.AddScoped<IHealthWikiNotifier, HealthWikiNotifier>();
builder.Services.AddScoped<IHealthWikiMaintenanceService, HealthWikiMaintenanceService>();
builder.Services.AddScoped<IHealthWikiTopicService, HealthWikiTopicService>();
// Unclaimed doctors on Doctor Dekho (/public/unclaimed, /public/help-calls, /internal/unclaimed).
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Unclaimed.IUnclaimedPublicService, EasyHMSAPI.Application.Services.Unclaimed.UnclaimedPublicService>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Unclaimed.IUnclaimedAdminService, EasyHMSAPI.Application.Services.Unclaimed.UnclaimedAdminService>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Unclaimed.IUnclaimedJobRunner, EasyHMSAPI.Application.Services.Unclaimed.UnclaimedJobRunner>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Unclaimed.IUnclaimedClaimService, EasyHMSAPI.Application.Services.Unclaimed.UnclaimedClaimService>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Unclaimed.IUnclaimedTodayService, EasyHMSAPI.Application.Services.Unclaimed.UnclaimedTodayService>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Unclaimed.IPartnerDirectory, EasyHMSAPI.Application.Services.Unclaimed.PartnerDirectory>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Unclaimed.IDoctorDekhoOverviewService, EasyHMSAPI.Application.Services.Unclaimed.DoctorDekhoOverviewService>();
builder.Services.AddHttpClient<EasyHMSAPI.Application.Services.Unclaimed.IDoctorDekhoRefresher, EasyHMSAPI.Application.Services.Unclaimed.DoctorDekhoRefresher>();
builder.Services.AddScoped<IHealthWikiHandoffService, HealthWikiHandoffService>();
builder.Services.AddSingleton<IHealthWikiImageStore, HealthWikiImageStore>();
builder.Services.AddScoped<IHealthWikiImageService, HealthWikiImageService>();
builder.Services.AddScoped<IUsageLimitService, UsageLimitService>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Interfaces.IPatientTokenValidator, EasyHMSAPI.Application.Services.Implementations.PatientTokenValidator>();
// Visitor region lookup: the self-hosted GeoLite2 file when Tracking:GeoLite2CityDbPath points at
// one; otherwise ip-api.com stays as the stop-gap (decided 2026-10-19) until the file is set up.
var geoLite2Path = builder.Configuration["Tracking:GeoLite2CityDbPath"];
if (!string.IsNullOrWhiteSpace(geoLite2Path) && File.Exists(geoLite2Path))
{
    builder.Services.AddSingleton<EasyHMSAPI.Application.Services.Interfaces.IGeoIpLookupService>(sp =>
        new EasyHMSAPI.Application.Services.Implementations.GeoLite2LookupService(
            geoLite2Path,
            sp.GetRequiredService<ILogger<EasyHMSAPI.Application.Services.Implementations.GeoLite2LookupService>>()));
}
else
{
    builder.Services.AddScoped<EasyHMSAPI.Application.Services.Interfaces.IGeoIpLookupService, EasyHMSAPI.Application.Services.Implementations.IpApiGeoLookupService>();
}
builder.Services.AddScoped<IVoiceRxService, VoiceRxService>();
builder.Services.AddScoped<IDoctorValidationHelper, DoctorValidationHelper>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Interfaces.IWhatsAppQueueNotifier, EasyHMSAPI.Application.Services.WhatsAppQueueNotifier>();
builder.Services.AddScoped<ISubscriptionLimitHelper, SubscriptionLimitHelper>();

// MCP server for Vita (NLP router): read-only doctor tools at POST /mcp, gated by
// McpServiceKeyMiddleware below. Stateless: the tools never call back to the client, so no
// session affinity is needed and any API instance can answer any request.
builder.Services.AddMcpServer()
    .WithHttpTransport(options => options.Stateless = true)
    .WithTools<EasyHMSAPI.Api.Mcp.DoctorTools>();
// Pharmacy Phase 3b: daily 90/60/30-day batch-expiry digest — the only scheduled job in the API.
builder.Services.AddHostedService<EasyHMSAPI.Api.BackgroundServices.ExpiryAlertBackgroundService>();
builder.Services.AddHostedService<EasyHMSAPI.Api.BackgroundServices.HealthWikiMaintenanceBackgroundService>();
builder.Services.AddHostedService<EasyHMSAPI.Api.BackgroundServices.HealthWikiFollowerMailBackgroundService>();
// Daily deletion of old website-tracking rows; switch on/off via JobSettings "TrackingDataRetention".
builder.Services.AddHostedService<EasyHMSAPI.Api.BackgroundServices.TrackingRetentionBackgroundService>();
// Visit reminders and the after-visit message (Vita vision, Phase 4); off until the JobSettings row 'VisitMessages' is switched on.
builder.Services.AddHostedService<EasyHMSAPI.Api.BackgroundServices.VisitMessagesBackgroundService>();
builder.Services.AddHostedService<EasyHMSAPI.Api.BackgroundServices.UnclaimedDoctorsBackgroundService>();
builder.Services.AddHostedService<EasyHMSAPI.Api.BackgroundServices.AbdmHiuSweepBackgroundService>();
builder.Services.AddHostedService<EasyHMSAPI.Api.BackgroundServices.AbdmAutoLinkBackgroundService>();
// NHCX (National Health Claims Exchange): the in-process gateway (send, receive, ledger) and its token and pruning loop.
// Closed unless Nhcx:Enabled is true and the participant code, credentials and private key are set.
builder.Services.AddNhcxGateway(builder.Configuration);
builder.Services.AddHostedService<EasyHMSAPI.Api.BackgroundServices.NhcxGatewayBackgroundService>();
builder.Services.AddHostedService<EasyHMSAPI.Api.BackgroundServices.NhcxPreauthWithdrawBackgroundService>();
// ABDM M1: ABHA creation (Aadhaar-OTP) + existing-ABHA login (Mobile/Aadhaar-OTP).
// Own client with a 30 s timeout: the default 100 s turned a dead ABDM endpoint into a 100 s hang
// at the counter. 30 s still leaves room for Aadhaar OTP calls, which go through UIDAI.
static void AbdmClient(HttpClient c) => c.Timeout = TimeSpan.FromSeconds(30);
builder.Services.AddHttpClient<EasyHMSAPI.Application.Services.Interfaces.IAbdmEncryptionService, EasyHMSAPI.Application.Services.Implementations.AbdmEncryptionService>(AbdmClient);
builder.Services.AddHttpClient<EasyHMSAPI.Application.Services.Interfaces.IAbdmGatewayService, EasyHMSAPI.Application.Services.Implementations.AbdmGatewayService>(AbdmClient);
builder.Services.AddHttpClient<EasyHMSAPI.Application.Services.Interfaces.IAbdmAbhaService, EasyHMSAPI.Application.Services.Implementations.AbdmAbhaService>(AbdmClient);
builder.Services.AddSingleton<EasyHMSAPI.Application.Services.IAbhaLinkProofStore, EasyHMSAPI.Application.Services.AbhaLinkProofStore>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.IAbdmCallbackGuard, EasyHMSAPI.Application.Services.AbdmCallbackGuard>();
builder.Services.AddHttpClient<EasyHMSAPI.Application.Services.Interfaces.IAbdmProfileShareService, EasyHMSAPI.Application.Services.Implementations.AbdmProfileShareService>(AbdmClient);
// ABDM M2: HIE-CM calls recorded as exchanges, joined to their callbacks by REQUEST-ID.
builder.Services.AddScoped<EasyHMSAPI.Application.Services.IAbdmExchangeLog, EasyHMSAPI.Application.Services.AbdmExchangeLog>();
builder.Services.AddHttpClient<EasyHMSAPI.Application.Services.Interfaces.IAbdmHieService, EasyHMSAPI.Application.Services.Implementations.AbdmHieService>(AbdmClient);
builder.Services.AddScoped<EasyHMSAPI.Application.Services.IAbdmLinkingService, EasyHMSAPI.Application.Services.AbdmLinkingService>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.IAbdmAutoLinkService, EasyHMSAPI.Application.Services.AbdmAutoLinkService>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.IAbdmUserLinkingService, EasyHMSAPI.Application.Services.AbdmUserLinkingService>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Fhir.IAbdmDocumentFiles, EasyHMSAPI.Application.Services.Fhir.AbdmDocumentFiles>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Fhir.IAbdmRecordSource, EasyHMSAPI.Application.Services.Fhir.AbdmRecordSource>();
builder.Services.AddHttpClient<EasyHMSAPI.Application.Services.IAbdmDataPushClient, EasyHMSAPI.Application.Services.AbdmDataPushClient>(AbdmClient)
    .ConfigurePrimaryHttpMessageHandler(EasyHMSAPI.Application.Services.AbdmDataPushClient.CreateHandler);
builder.Services.AddScoped<EasyHMSAPI.Application.Services.IAbdmDataFlowService, EasyHMSAPI.Application.Services.AbdmDataFlowService>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.IAbdmHiuService, EasyHMSAPI.Application.Services.AbdmHiuService>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.IAbdmCallbackProcessor, EasyHMSAPI.Application.Services.AbdmCallbackProcessor>();
// HR biometric attendance: stores device scans and rebuilds attendance from them.
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Interfaces.IBiometricPunchIngestionService, EasyHMSAPI.Application.Services.Implementations.BiometricPunchIngestionService>();
builder.Services.AddScoped<EasyHMSAPI.Application.Services.Interfaces.IZktecoPushService, EasyHMSAPI.Application.Services.Implementations.ZktecoPushService>();

builder.Services.AddHttpClient<ITranslationService, GroqTranslationService>();
builder.Services.AddHttpClient<EasyHMSAPI.Application.Services.IHealthWikiTranslator, EasyHMSAPI.Application.Services.GroqHealthWikiTranslator>();
builder.Services.AddHttpClient<IClinicalAiClient, GroqClinicalAiClient>();
builder.Services.AddHttpClient<IBillingInsightService, GroqBillingInsightService>();
builder.Services.AddHttpClient<IPatientVolumeInsightService, GroqPatientVolumeInsightService>();
builder.Services.AddHttpClient<IPatientChurnInsightService, GroqPatientChurnInsightService>();

// RxNorm (RxNav): free, unauthenticated NLM API used to enrich a medicine's generic/salt
// ingredients (available strengths, US-naming cross-reference). Fixed public base URL, no
// per-environment config needed.
builder.Services.AddHttpClient<EasyHMSAPI.Application.Services.Interfaces.IRxNormService, EasyHMSAPI.Application.Services.Implementations.RxNormService>(client =>
{
    client.BaseAddress = new Uri("https://rxnav.nlm.nih.gov/REST/");
    client.Timeout = TimeSpan.FromSeconds(10);
});

// openFDA Drug Label API: free, unauthenticated FDA API used for usage/side-effect text that
// neither the 1mg import nor RxNorm carries. Fixed public base URL, no per-environment config.
builder.Services.AddHttpClient<EasyHMSAPI.Application.Services.Interfaces.IDrugLabelService, EasyHMSAPI.Application.Services.Implementations.OpenFdaLabelService>(client =>
{
    client.BaseAddress = new Uri("https://api.fda.gov/");
    client.Timeout = TimeSpan.FromSeconds(10);
});

// ------------------------------------------------------------
// Rate Limiting
// ------------------------------------------------------------
// NexEagleWebsite proxies every public/patient-auth call server-to-server (see easyhmsFetch) —
// both apps run in separate Docker containers on the same VM, so RemoteIpAddress alone sees the
// Docker bridge address for ALL of that traffic, not the actual visitor's IP. TrustedProxyIpResolver
// recovers the real IP from a header, but only trusts it when a shared secret also matches —
// unset by default (see appsettings.json), in which case every policy below behaves exactly as
// before (falls back to RemoteIpAddress).
var proxyForwardingSecret = builder.Configuration["Internal:ProxyForwardingSecret"];
var botServiceKey = EasyHMSAPI.Api.Common.BotServiceTier.NormaliseKey(builder.Configuration["Internal:BotServiceKey"]);
var botServicePermitPerMinute = builder.Configuration.GetValue<int?>("Internal:BotServicePermitPerMinute") is > 0 and var configuredBotPermit
    ? configuredBotPermit
    : EasyHMSAPI.Api.Common.BotServiceTier.DefaultPermitPerMinute;

builder.Services.AddRateLimiter(options =>
{
     // A request over the limit is "429 Too Many Requests" with a Retry-After, not the framework's default 503 ("the service is down"),
     // so a page can tell a person to slow down and callers can tell a limit from an outage.
     options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
     options.OnRejected = async (rejected, cancellationToken) =>
     {
         if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
             rejected.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
         rejected.HttpContext.Response.ContentType = "application/json";
         await rejected.HttpContext.Response.WriteAsync("{\"message\":\"Too many requests. Please wait a moment and try again.\"}", cancellationToken);
     };
     options.AddPolicy("PerIpPolicy", context =>
         RateLimitPartition.GetFixedWindowLimiter(
         partitionKey: EasyHMSAPI.Api.Common.TrustedProxyIpResolver.Resolve(context, proxyForwardingSecret),
         factory: key => new FixedWindowRateLimiterOptions
         {
             PermitLimit = 100,
             Window = TimeSpan.FromMinutes(1),
             QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
             QueueLimit = 0
         })
     );

     // Public (Nexeagle) endpoints — external, unauthenticated-by-JWT surface, tighter than
     // the general per-IP policy above since a leaked/scraped API key is a higher abuse risk.
     // The WhatsApp bot calls from one address, so it gets its own bucket when it sends the shared key
     // (X-Bot-Service-Key = Internal:BotServiceKey). No key configured, or no/wrong key sent: the per-IP
     // bucket below applies exactly as before.
     options.AddPolicy("PublicBookingPolicy", context =>
         EasyHMSAPI.Api.Common.BotServiceTier.PublicBookingPartition(
             context, botServiceKey, botServicePermitPerMinute, proxyForwardingSecret, ipPermitPerMinute: 20)
     );

     // Emergency takeover alerts (Vita): each one sends WhatsApp messages to up to five hospitals, so far tighter than booking. A real
     // patient's emergency raises one alert (repeats in the same chat session are answered from the first one) and maybe one shared
     // number; this stops one visitor from paging hospitals over and over.
     options.AddPolicy("EmergencyAlertPolicy", context =>
         RateLimitPartition.GetFixedWindowLimiter(
         partitionKey: EasyHMSAPI.Api.Common.TrustedProxyIpResolver.Resolve(context, proxyForwardingSecret),
         factory: key => new FixedWindowRateLimiterOptions
         {
             PermitLimit = 4,
             Window = TimeSpan.FromMinutes(10),
             QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
             QueueLimit = 0
         })
     );

     // Patient WhatsApp-OTP login (Doctor Dekho) — tighter per-IP ceiling than PublicBookingPolicy.
     // This is on top of, not instead of, the per-mobile-number cooldown/daily-cap enforced inside
     // PatientOtpSendHandler itself: this policy stops one IP from hammering many different numbers,
     // the handler-level check stops any single number from being spammed regardless of IP rotation.
     options.AddPolicy("PatientAuthPolicy", context =>
         RateLimitPartition.GetFixedWindowLimiter(
         partitionKey: EasyHMSAPI.Api.Common.TrustedProxyIpResolver.Resolve(context, proxyForwardingSecret),
         factory: key => new FixedWindowRateLimiterOptions
         {
             PermitLimit = 8,
             Window = TimeSpan.FromMinutes(1),
             QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
             QueueLimit = 0
         })
     );

     // Health Wiki contributor sign-in (invitation link, WhatsApp code). The per-number limits (60 s between codes, 5 a day, 5 tries
     // per code) are enforced in the handlers; this stops one IP from trying many numbers.
     options.AddPolicy("ContributorAuthPolicy", context =>
         RateLimitPartition.GetFixedWindowLimiter(
         partitionKey: EasyHMSAPI.Api.Common.TrustedProxyIpResolver.Resolve(context, proxyForwardingSecret),
         factory: key => new FixedWindowRateLimiterOptions
         {
             PermitLimit = 8,
             Window = TimeSpan.FromMinutes(1),
             QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
             QueueLimit = 0
         })
     );

     // One-tap sign-in links from WhatsApp/email notifications. Tokens are 256-bit random so
     // guessing is hopeless regardless; this only caps how fast one IP can probe the endpoint.
     options.AddPolicy("MagicLinkPolicy", context =>
         RateLimitPartition.GetFixedWindowLimiter(
         partitionKey: EasyHMSAPI.Api.Common.TrustedProxyIpResolver.Resolve(context, proxyForwardingSecret),
         factory: key => new FixedWindowRateLimiterOptions
         {
             PermitLimit = 10,
             Window = TimeSpan.FromMinutes(1),
             QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
             QueueLimit = 0
         })
     );

     // Staff sign-in (password / OTP send / OTP verify). Per-IP ceiling on top of the per-account
     // lockout enforced in UserLoginHandler / OtpVerifyHandler. Deliberately above a single user's
     // needs: a whole hospital often shares one NAT'd IP at shift start.
     options.AddPolicy("StaffAuthPolicy", context =>
         RateLimitPartition.GetFixedWindowLimiter(
         partitionKey: EasyHMSAPI.Api.Common.TrustedProxyIpResolver.Resolve(context, proxyForwardingSecret),
         factory: key => new FixedWindowRateLimiterOptions
         {
             PermitLimit = 30,
             Window = TimeSpan.FromMinutes(1),
             QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
             QueueLimit = 0
         })
     );

     // Page-view beacons — fires on every page load, so this needs a much more generous ceiling
     // than the booking/auth policies above (a visitor browsing normally shouldn't get throttled).
     // Vita's MCP doctor lookups: a few calls per chat turn from a handful of router instances,
     // so the limit is per caller IP and generous; it only exists to cap a runaway client.
     options.AddPolicy("McpPolicy", context =>
         RateLimitPartition.GetFixedWindowLimiter(
         partitionKey: EasyHMSAPI.Api.Common.TrustedProxyIpResolver.Resolve(context, proxyForwardingSecret),
         factory: key => new FixedWindowRateLimiterOptions
         {
             PermitLimit = 600,
             Window = TimeSpan.FromMinutes(1),
             QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
             QueueLimit = 0
         })
     );

     options.AddPolicy("TrackVisitPolicy", context =>
         RateLimitPartition.GetFixedWindowLimiter(
         partitionKey: EasyHMSAPI.Api.Common.TrustedProxyIpResolver.Resolve(context, proxyForwardingSecret),
         factory: key => new FixedWindowRateLimiterOptions
         {
             PermitLimit = 60,
             Window = TimeSpan.FromMinutes(1),
             QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
             QueueLimit = 0
         })
     );
});

// ------------------------------------------------------------
// Build and Configure Pipeline
// ------------------------------------------------------------
// --- App Pipeline ---
var app = builder.Build();

// Safety net for anything that throws OUTSIDE an individual controller action's own try/catch --
// most notably the globally-registered action filters (HospitalAccessFilter,
// PermissionAuthorizationFilter), which run before the action method body starts, so an unhandled
// exception there bypasses every per-controller catch block entirely. Without this, that exception
// falls through to the framework's own default handling: an unlogged, opaque 500 with no
// diagnostic trail. Registered first so it wraps the entire pipeline. Never echoes ex.Message to
// the client -- only the server-side log gets the real exception.
app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        var exceptionFeature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>();
        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
        logger.LogError(exceptionFeature?.Error, "Unhandled exception for {Method} {Path}", context.Request.Method, context.Request.Path);

        context.Response.ContentType = "application/json";
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsJsonAsync(new { Message = "An unexpected error occurred. Please try again." });
    });
});

// Always enable Swagger, regardless of environment
app.UseSwagger();
app.UseSwaggerUI(c =>
{
 c.SwaggerEndpoint("/swagger/v1/swagger.json", "NexEagle EasyHMS API v1");
});

app.UseStaticFiles();
app.UseHttpsRedirection();
app.UseRouting();
app.UseCors("FrontendCors");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/mcp"),
    branch => branch.UseMiddleware<EasyHMSAPI.Api.Mcp.McpServiceKeyMiddleware>());
app.MapControllers();
app.MapHub<EasyHMSAPI.Api.Hubs.ChatHub>("/hubs/chat");
app.MapMcp("/mcp")
    .RequireRateLimiting("McpPolicy")
    .ExcludeFromDescription();

// Simple redirect for root
app.MapGet("/", context =>
{
    context.Response.Redirect("/swagger/index.html");
    return Task.CompletedTask;
});

app.Run();
