using System.Net;
using System.Threading.RateLimiting;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Sync;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Serilog;

if (args is ["generate-vapid-keys"])
{
    var (pub, priv) = PushKeyProvider.GenerateVapidKeys();
    Console.WriteLine($"WEBPUSH_PUBLIC_KEY={pub}");
    Console.WriteLine($"WEBPUSH_PRIVATE_KEY={priv}");
    return;
}

var emailCli = EmailOperationalCliParser.TryParse(args);
if (!emailCli.IsValid)
{
    await Console.Error.WriteLineAsync(emailCli.ErrorMessage);
    if (!string.IsNullOrWhiteSpace(emailCli.Usage))
    {
        await Console.Error.WriteLineAsync(emailCli.Usage);
    }

    Environment.ExitCode = 2;
    return;
}

var isMigrateCli = args is ["migrate"];
var isEmailCli = emailCli.Command != EmailCliCommandKind.None;
var isMaintenanceCli = isMigrateCli || isEmailCli;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((ctx, services, lc) =>
{
    lc.ReadFrom.Configuration(ctx.Configuration)
        .Enrich.FromLogContext()
        .Enrich.With<SensitivePathRedactionEnricher>()
        .WriteTo.Console();
    foreach (var sink in services.GetServices<Serilog.Core.ILogEventSink>())
    {
        lc.WriteTo.Sink(sink);
    }
}, preserveStaticLogger: true);

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, HttpCurrentUser>();
builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
if (!isMaintenanceCli)
{
    builder.Services.AddEmailConfigDiagnosticsMonitoring(EmailConfigDiagnosticValues.Services.Api);
}
builder.Services.AddHostedService<AvailabilitySyncBackgroundService>();

builder.Services.Configure<ApiBehaviorOptions>(o => o.SuppressModelStateInvalidFilter = true);
builder.Services.AddControllers(o =>
    {
        o.ModelBinderProviders.Insert(0, new SnakeCaseEnumModelBinderProvider());
        o.Filters.Add<ValidationActionFilter>();
    })
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new SnakeCaseEnumJsonConverterFactory()));

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer();
if (builder.Environment.IsProduction() && !isMaintenanceCli)
{
    var startupJwt = builder.Configuration.GetSection(JwtOptions.Section).Get<JwtOptions>() ?? new JwtOptions();
    startupJwt.ValidateForProduction();
    EmailNotificationStartupValidator.ValidateForStartup(builder.Configuration, builder.Environment);
}
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<Microsoft.Extensions.Options.IOptions<JwtOptions>, TimeProvider>((options, jwtOpt, timeProvider) =>
    {
        var jwt = jwtOpt.Value;
        options.MapInboundClaims = false;
        options.TimeProvider = timeProvider;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwt.Issuer,
            ValidateAudience = true,
            ValidAudience = jwt.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = jwt.GetKey(),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidateLifetime = true,
            LifetimeValidator = (notBefore, expires, _, parameters) =>
            {
                if (expires is null)
                {
                    return false;
                }

                var now = timeProvider.GetUtcNow().UtcDateTime;
                var skew = parameters.ClockSkew;
                if (notBefore is not null && notBefore.Value > now.Add(skew))
                {
                    return false;
                }

                return expires.Value > now.Subtract(skew);
            },
            ClockSkew = TimeSpan.FromSeconds(30),
        };
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                if (!ApiAuthSecurity.RequiresAuthentication(context.HttpContext))
                {
                    context.NoResult();
                    return Task.CompletedTask;
                }

                var authorization = context.Request.Headers.Authorization.ToString();
                if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    && authorization.Length - "Bearer ".Length > ApiAuthSecurity.MaxBearerTokenLength)
                {
                    context.Fail("Access token exceeds maximum allowed length.");
                    return Task.CompletedTask;
                }

                return Task.CompletedTask;
            },
            OnTokenValidated = context =>
            {
                if (!ApiAuthSecurity.TryExtractSessionClaims(context.Principal, out _, out _, out _))
                {
                    context.Fail("Invalid or incomplete session claims.");
                }

                return Task.CompletedTask;
            },
        };
    });
builder.Services.AddAuthorization();

var origins = (builder.Configuration["Cors:AllowedOrigins"] ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
{
    if (origins.Length > 0)
    {
        p.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
    }
    else if (builder.Environment.IsDevelopment())
    {
        p.SetIsOriginAllowed(u => new Uri(u).Host is "localhost" or "127.0.0.1")
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    }
}));

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = async (ctx, ct) =>
    {
        ctx.HttpContext.Response.Headers.RetryAfter = "60";
        ctx.HttpContext.Response.ContentType = "application/problem+json";
        var problem = new ProblemDetails
        {
            Type = "https://httpstatuses.io/429",
            Title = "Too many requests",
            Status = 429,
            Detail = "Rate limit exceeded. Please try again shortly.",
        };
        problem.Extensions["code"] = "rate_limited";
        problem.Extensions["traceId"] = ctx.HttpContext.TraceIdentifier;
        await ctx.HttpContext.Response.WriteAsJsonAsync(problem, ct);
    };
    o.AddPolicy("auth", http =>
    {
        var cfg = http.RequestServices.GetRequiredService<IConfiguration>();
        var permit = Math.Max(1, cfg.GetValue("RateLimiting:AuthPermitPerMinute", 10));
        return RateLimitPartition.GetFixedWindowLimiter(
            ApiAuthSecurity.ResolveClientIpKey(http),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
    o.AddPolicy("calendar_feed", http =>
    {
        var cfg = http.RequestServices.GetRequiredService<IConfiguration>();
        var permit = Math.Max(1, cfg.GetValue("RateLimiting:CalendarFeedPermitPerMinute", 60));
        return RateLimitPartition.GetFixedWindowLimiter(
            ApiAuthSecurity.ResolveClientIpKey(http),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });

    void AddPerUserPolicy(string name, string configKey, int defaultPermit) =>
        o.AddPolicy(name, http =>
        {
            var cfg = http.RequestServices.GetRequiredService<IConfiguration>();
            var permit = Math.Max(1, cfg.GetValue(configKey, defaultPermit));
            return RateLimitPartition.GetFixedWindowLimiter(
                ApiAuthSecurity.ResolveRateLimitPartitionKey(http),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = permit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
        });

    AddPerUserPolicy("user_import", "RateLimiting:UserImportPermitPerMinute", 10);
    AddPerUserPolicy("notifications_test", "RateLimiting:NotificationsTestPermitPerMinute", 5);
    AddPerUserPolicy("notifications_email_test", "RateLimiting:NotificationsEmailTestPermitPerMinute", 3);
    AddPerUserPolicy("notifications_email_consent", "RateLimiting:NotificationsEmailConsentPermitPerMinute", 10);
    o.AddPolicy("email_verification_send", http =>
    {
        var cfg = http.RequestServices.GetRequiredService<IConfiguration>();
        var permit = Math.Max(1, cfg.GetValue("RateLimiting:EmailVerificationSendPermitPerWindow", 3));
        var windowMinutes = Math.Max(1, cfg.GetValue("RateLimiting:EmailVerificationSendWindowMinutes", 15));
        return RateLimitPartition.GetFixedWindowLimiter(
            ApiAuthSecurity.ResolveRateLimitPartitionKey(http),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permit, Window = TimeSpan.FromMinutes(windowMinutes), QueueLimit = 0 });
    });
    o.AddPolicy("email_unsubscribe", http =>
    {
        var cfg = http.RequestServices.GetRequiredService<IConfiguration>();
        var permit = Math.Max(1, cfg.GetValue("RateLimiting:EmailUnsubscribePermitPerMinute", 20));
        return RateLimitPartition.GetFixedWindowLimiter(
            ApiAuthSecurity.ResolveClientIpKey(http),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
    AddPerUserPolicy("notifications_devices", "RateLimiting:NotificationsDevicesPermitPerMinute", 20);
    AddPerUserPolicy("shows_import", "RateLimiting:ShowsImportPermitPerMinute", 30);
    AddPerUserPolicy("shows_search", "RateLimiting:ShowsSearchPermitPerMinute", 30);
    AddPerUserPolicy("shows_popular", "RateLimiting:ShowsPopularPermitPerMinute", 60);
    AddPerUserPolicy("users_recommendations", "RateLimiting:UsersRecommendationsPermitPerMinute", 10);
    AddPerUserPolicy("user_streaming_services", "RateLimiting:UserStreamingServicesPermitPerMinute", 30);
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
    {
        var cfg = http.RequestServices.GetRequiredService<IConfiguration>();
        var permit = Math.Max(1, cfg.GetValue("RateLimiting:GlobalPermitPerMinute", 300));
        return RateLimitPartition.GetFixedWindowLimiter(
            ApiAuthSecurity.ResolveRateLimitPartitionKey(http),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "EpisodeAlert API",
        Version = "v1",
        Description = "Global TV series & anime release tracking API.",
    });
    var scheme = new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "JWT Bearer access token.",
    };
    c.AddSecurityDefinition("Bearer", scheme);
    c.AddSecurityRequirement(doc => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", doc)] = [],
    });
});

var cs = EpisodeAlert.Infrastructure.DependencyInjection.GetConnectionString(builder.Configuration);
var hc = builder.Services.AddHealthChecks();
if (!cs.StartsWith("InMemory", StringComparison.OrdinalIgnoreCase))
{
    hc.AddNpgSql(
        sp => EpisodeAlert.Infrastructure.DependencyInjection.GetConnectionString(sp.GetRequiredService<IConfiguration>()),
        name: "postgres",
        tags: ["ready"]);
}

builder.Services.AddOptions<ForwardedHeadersOptions>()
    .Configure<IConfiguration>((o, cfg) =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.ForwardLimit = Math.Clamp(cfg.GetValue("ReverseProxy:ForwardLimit", 1), 1, 10);
        o.KnownProxies.Clear();
        o.KnownIPNetworks.Clear();

        var proxies = (cfg["ReverseProxy:KnownProxies"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var proxy in proxies)
        {
            if (IPAddress.TryParse(proxy, out var ip))
            {
                o.KnownProxies.Add(ip);
            }
        }

        var networks = (cfg["ReverseProxy:KnownNetworks"] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var cidr in networks)
        {
            if (System.Net.IPNetwork.TryParse(cidr, out var network))
            {
                o.KnownIPNetworks.Add(network);
            }
        }
    });

var app = builder.Build();

if (isMigrateCli)
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    await scope.ServiceProvider.GetRequiredService<DatabaseSeeder>().SeedReferencePlatformsAsync(CancellationToken.None);
    return;
}

if (emailCli.Command == EmailCliCommandKind.EmailDiagnostics)
{
    using var scope = app.Services.CreateScope();
    var recovery = scope.ServiceProvider.GetRequiredService<EmailOperationalRecoveryService>();
    var snapshot = await recovery.GetDiagnosticsAsync(CancellationToken.None);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(snapshot, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    return;
}

if (emailCli.Command == EmailCliCommandKind.EmailBreakerReset)
{
    using var scope = app.Services.CreateScope();
    var recovery = scope.ServiceProvider.GetRequiredService<EmailOperationalRecoveryService>();
    var updated = await recovery.ResetBreakerAsync(emailCli.BreakerResetReason, CancellationToken.None);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(updated, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    return;
}

if (emailCli.Command == EmailCliCommandKind.EmailRequeueFailed)
{
    using var scope = app.Services.CreateScope();
    var recovery = scope.ServiceProvider.GetRequiredService<EmailOperationalRecoveryService>();
    var result = await recovery.RequeueFailedOutboxAsync(
        TimeSpan.FromHours(emailCli.RequeueSinceHours),
        emailCli.RequeueMaxRows,
        emailCli.RequeueDryRun,
        CancellationToken.None);
    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    return;
}

if (app.Configuration.GetValue("Database:MigrateOnStartup", false))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (db.Database.IsRelational())
    {
        await db.Database.MigrateAsync();
    }
    await scope.ServiceProvider.GetRequiredService<DatabaseSeeder>().SeedAsync(CancellationToken.None);
}

if (app.Configuration.GetValue("ReverseProxy:Enabled", false))
{
    app.UseForwardedHeaders();
}

app.Use(async (ctx, next) =>
{
    var requestPath = ctx.Request.Path;
    ApiSecurityHeaders.Apply(ctx.Response, requestPath);
    ctx.Response.OnStarting(static state =>
    {
        var (response, path) = ((HttpResponse Response, PathString Path))state;
        ApiSecurityHeaders.Apply(response, path);
        if (path.StartsWithSegments("/api") &&
            Microsoft.Extensions.Primitives.StringValues.IsNullOrEmpty(response.Headers.CacheControl))
        {
            response.Headers.CacheControl = "no-store";
            response.Headers.Pragma = "no-cache";
        }
        return Task.CompletedTask;
    }, (ctx.Response, requestPath));

    if (requestPath.StartsWithSegments("/api/auth"))
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers.Pragma = "no-cache";
    }
    await next();
});

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseSerilogRequestLogging(options =>
{
    options.Logger = app.Services.GetService<Serilog.ILogger>();
    options.MessageTemplate = "HTTP {RequestMethod} {RedactedRequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
    options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
    {
        diagnosticContext.Set("RedactedRequestPath", RequestPathRedactor.Redact(httpContext.Request.Path.Value));
    };
});
app.UseExceptionHandler();
if (!app.Environment.IsProduction())
{
    app.UseSwagger();
    app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "EpisodeAlert API v1"));
}
app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseMiddleware<JwtSessionValidationMiddleware>();
app.UseAuthorization();

app.MapControllers();
app.MapHealthChecks("/health/live", HealthResponseWriter.CreateOptions(_ => false)).AllowAnonymous();
app.MapHealthChecks("/health/ready", HealthResponseWriter.CreateOptions(r => r.Tags.Contains("ready"))).AllowAnonymous();

app.Run();

public partial class Program;
