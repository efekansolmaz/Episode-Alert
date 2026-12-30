using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers;
using EpisodeAlert.Infrastructure.Providers.AniList;
using EpisodeAlert.Infrastructure.Providers.Fixtures;
using EpisodeAlert.Infrastructure.Providers.Tmdb;
using EpisodeAlert.Infrastructure.Providers.TvMaze;
using Hangfire;
using Hangfire.PostgreSql;
using Lib.Net.Http.WebPush;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;

namespace EpisodeAlert.Infrastructure;

public static class DependencyInjection
{
    public const string DataProtectionApplicationName = "EpisodeAlert";

    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddSingleton(TimeProvider.System);
        var cacheSizeLimit = Math.Max(64L, configuration.GetValue("Caching:MemorySizeLimit", 4096L));
        services.AddMemoryCache(options =>
        {
            options.SizeLimit = cacheSizeLimit;
            options.CompactionPercentage = 0.25;
        });

        var dpBuilder = services.AddDataProtection()
            .SetApplicationName(DataProtectionApplicationName)
            .PersistKeysToDbContext<AppDbContext>();

        var (primaryCert, decryptionCerts) = LoadDataProtectionCertificates(configuration);
        if (environment.IsProduction() && primaryCert is null)
        {
            throw new InvalidOperationException(
                "DataProtection certificate encryption (DataProtection:CertificateBase64 or DataProtection:CertificatePath) is required in Production.");
        }
        if (primaryCert is not null)
        {
            dpBuilder.ProtectKeysWithCertificate(primaryCert);
        }
        if (decryptionCerts.Count > 0)
        {
            dpBuilder.UnprotectKeysWithAnyCertificate([.. decryptionCerts]);
        }

        services.Configure<JwtOptions>(configuration.GetSection(JwtOptions.Section));
        services.Configure<AppOptions>(configuration.GetSection(AppOptions.Section));
        services.Configure<SmtpOptions>(configuration.GetSection(SmtpOptions.Section));
        services.AddOptions<EmailNotificationOptions>()
            .Configure(options => EmailNotificationOptions.BindFromConfiguration(configuration, options));
        services.AddSingleton<IOptionsChangeTokenSource<EmailNotificationOptions>>(
            new ConfigurationChangeTokenSource<EmailNotificationOptions>(configuration));
        services.AddOptions<NotificationSmtpOptions>()
            .Configure(options => NotificationSmtpOptions.BindFromConfiguration(configuration, options));
        services.AddSingleton<IOptionsChangeTokenSource<NotificationSmtpOptions>>(
            new ConfigurationChangeTokenSource<NotificationSmtpOptions>(configuration));
        services.AddSingleton<EmailNotificationConfig>();
        services.AddSingleton<IEmailNotificationConfig>(sp => sp.GetRequiredService<EmailNotificationConfig>());
        services.AddSingleton<IEmailNotificationRuntimeOptions>(sp => sp.GetRequiredService<EmailNotificationConfig>());
        services.Configure<ProviderOptions>(configuration.GetSection(ProviderOptions.Section));
        services.Configure<TmdbOptions>(configuration.GetSection(TmdbOptions.Section));
        services.Configure<WebPushOptions>(configuration.GetSection(WebPushOptions.Section));
        services.Configure<SeedOptions>(configuration.GetSection(SeedOptions.Section));

        var connectionString = GetConnectionString(configuration);
        var useInMemory = string.Equals(connectionString, "InMemory", StringComparison.OrdinalIgnoreCase)
                          || connectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase);
        services.AddDbContext<AppDbContext>(options =>
        {
            if (useInMemory)
            {
                var dbName = connectionString.Contains(':') ? connectionString[(connectionString.IndexOf(':') + 1)..] : "episodealert_inmemory";
                options.UseInMemoryDatabase(dbName)
                       .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning));
            }
            else
            {
                options.UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
                       .UseSnakeCaseNamingConvention();
            }
        });
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddScoped<ICleanupStore, CleanupStore>();

        services.AddIdentityCore<ApplicationUser>(options =>
            {
                options.User.RequireUniqueEmail = true;
                options.Password.RequiredLength = 8;
                options.Password.RequireDigit = true;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 8;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
                options.Tokens.EmailConfirmationTokenProvider = EmailVerificationDataProtectionTokenProvider<ApplicationUser>.ProviderName;
            })
            .AddEntityFrameworkStores<AppDbContext>()
            .AddDefaultTokenProviders()
            .AddTokenProvider<EmailVerificationDataProtectionTokenProvider<ApplicationUser>>(
                EmailVerificationDataProtectionTokenProvider<ApplicationUser>.ProviderName);

        services.Configure<DataProtectionTokenProviderOptions>(options =>
        {
            options.TokenLifespan = TimeSpan.FromHours(1);
        });
        services.AddOptions<EmailVerificationTokenProviderOptions>()
            .Configure<IOptions<EmailNotificationOptions>>((options, emailOptions) =>
            {
                options.Name = EmailVerificationDataProtectionTokenProvider<ApplicationUser>.ProviderName;
                options.TokenLifespan = emailOptions.Value.GetEmailVerificationTokenLifetime();
            });

        services.AddScoped<IAuthService, AuthService>();
        services.AddSingleton<IEmailSender, EmailSender>();
        services.AddScoped<DatabaseSeeder>();

        AddProviders(services, configuration, environment);
        AddNotifications(services);

        return services;
    }

    public static IServiceCollection AddHangfireStorage(this IServiceCollection services, IConfiguration configuration)
    {
        var cs = GetConnectionString(configuration);
        services.AddHangfire(cfg => cfg
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UsePostgreSqlStorage(o => o.UseNpgsqlConnection(cs), new PostgreSqlStorageOptions
            {
                SchemaName = "hangfire",
                PrepareSchemaIfNecessary = true,
                QueuePollInterval = TimeSpan.FromSeconds(5),
                DistributedLockTimeout = TimeSpan.FromMinutes(15),
                InvisibilityTimeout = TimeSpan.FromMinutes(30),
            }));
        return services;
    }

    public static string GetConnectionString(IConfiguration configuration) =>
        configuration.GetConnectionString("Default")
        ?? throw new InvalidOperationException("ConnectionStrings:Default must be configured.");

    public static X509Certificate2? LoadDataProtectionCertificate(IConfiguration configuration) =>
        LoadDataProtectionCertificates(configuration).PrimaryCertificate;

    public static (X509Certificate2? PrimaryCertificate, IReadOnlyList<X509Certificate2> DecryptionCertificates)
        LoadDataProtectionCertificates(IConfiguration configuration)
    {
        var primary = TryLoadSingleCertificate(
            configuration["DataProtection:CertificateBase64"],
            configuration["DataProtection:CertificatePath"],
            configuration["DataProtection:CertificatePassword"],
            "DataProtection:Certificate");

        var decryption = new List<X509Certificate2>();
        if (primary is not null)
        {
            decryption.Add(primary);
        }

        // Optional flat fallback certificate env vars for zero-downtime rotation in Docker/Kubernetes.
        var fallback = TryLoadSingleCertificate(
            configuration["DataProtection:FallbackCertificateBase64"],
            configuration["DataProtection:FallbackCertificatePath"],
            configuration["DataProtection:FallbackCertificatePassword"],
            "DataProtection:FallbackCertificate");
        if (fallback is not null)
        {
            decryption.Add(fallback);
        }

        // Optional indexed array: DataProtection:DecryptionCertificates:0:{Base64|Path|Password}
        var extraSection = configuration.GetSection("DataProtection:DecryptionCertificates");
        foreach (var child in extraSection.GetChildren())
        {
            var extra = TryLoadSingleCertificate(
                child["Base64"],
                child["Path"],
                child["Password"],
                $"DataProtection:DecryptionCertificates:{child.Key}");
            if (extra is not null)
            {
                decryption.Add(extra);
            }
        }

        return (primary, decryption);
    }

    private static X509Certificate2? TryLoadSingleCertificate(string? certBase64, string? certPath, string? certPassword, string label)
    {
        if (!string.IsNullOrWhiteSpace(certBase64))
        {
            try
            {
                var rawBytes = Convert.FromBase64String(certBase64.Trim());
                return X509CertificateLoader.LoadPkcs12(rawBytes, certPassword, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to load {label} from Base64 configuration. Verify the PFX payload and password.", ex);
            }
        }

        if (!string.IsNullOrWhiteSpace(certPath))
        {
            var trimmedPath = certPath.Trim();
            if (!File.Exists(trimmedPath))
            {
                throw new InvalidOperationException($"Configured {label} file was not found at '{trimmedPath}'.");
            }
            try
            {
                return X509CertificateLoader.LoadPkcs12FromFile(trimmedPath, certPassword, X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Failed to load {label} from file '{trimmedPath}'. Verify the PFX file and password.", ex);
            }
        }

        return null;
    }

    private static void AddProviders(IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddSingleton<ProviderRateLimiterRegistry>();

        var providerOptions = configuration.GetSection(ProviderOptions.Section).Get<ProviderOptions>() ?? new ProviderOptions();
        if (providerOptions.UseFixtures)
        {
            if (environment.IsProduction())
            {
                throw new InvalidOperationException("Providers:Mode=Fixtures is not allowed in Production.");
            }
            services.AddSingleton<FixtureTvMazeProvider>();
            services.AddSingleton<ITvMazeProvider>(sp => sp.GetRequiredService<FixtureTvMazeProvider>());
            services.AddSingleton<ITmdbProvider, FixtureTmdbProvider>();
            services.AddSingleton<IAniListProvider, FixtureAniListProvider>();
            return;
        }

        var maxResponseBytes = Math.Clamp(
            configuration.GetValue("Providers:MaxResponseBytes", ProviderHttpHelper.DefaultMaxResponseBytes),
            64L * 1024,
            ProviderHttpHelper.HardMaxResponseBytes);

        // TVmaze: >= 20 req / 10 s -> 2 req/s token bucket.
        AddProviderClient<ITvMazeProvider, TvMazeProvider>(
            services,
            TvMazeProvider.ClientName,
            "https://api.tvmaze.com/",
            permitLimit: 4,
            replenishmentPeriod: TimeSpan.FromSeconds(1),
            tokensPerPeriod: 2,
            queueLimit: 16,
            maxResponseBytes);

        // TMDB: ~40 req/s soft limit -> 20 req/s token bucket.
        services.AddTransient<TmdbApiKeyRedactingHandler>();
        var tmdbBuilder = AddProviderClient<ITmdbProvider, TmdbProvider>(
            services,
            TmdbProvider.ClientName,
            "https://api.themoviedb.org/3/",
            permitLimit: 20,
            replenishmentPeriod: TimeSpan.FromSeconds(1),
            tokensPerPeriod: 20,
            queueLimit: 32,
            maxResponseBytes);
        // Strip v3 api_key from wire exceptions before Polly logs them, and remove HttpClient URL loggers.
        tmdbBuilder.AddHttpMessageHandler<TmdbApiKeyRedactingHandler>();
        tmdbBuilder.RemoveAllLoggers();

        // AniList: 30 req/min in degraded mode -> 1 token per 2 seconds.
        AddProviderClient<IAniListProvider, AniListProvider>(
            services,
            AniListProvider.ClientName,
            "https://graphql.anilist.co",
            permitLimit: 3,
            replenishmentPeriod: TimeSpan.FromSeconds(2),
            tokensPerPeriod: 1,
            queueLimit: 8,
            maxResponseBytes);
    }

    private static IHttpClientBuilder AddProviderClient<TInterface, TImplementation>(
        IServiceCollection services,
        string name,
        string baseUrl,
        int permitLimit,
        TimeSpan replenishmentPeriod,
        int tokensPerPeriod,
        int queueLimit,
        long maxResponseBytes)
        where TInterface : class
        where TImplementation : class, TInterface
    {
        var builder = services.AddHttpClient<TInterface, TImplementation>(name, client =>
        {
            client.BaseAddress = new Uri(baseUrl);
            client.MaxResponseContentBufferSize = maxResponseBytes;
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("EpisodeAlert", "0.1.0"));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        });

        // Register resilience outer to rate limiting so each Polly retry attempt consumes a fresh token
        // and queue wait + wire I/O stay bounded by AttemptTimeout / TotalRequestTimeout.
        builder.AddStandardResilienceHandler(options =>
        {
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(10);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(25);
            options.Retry.MaxRetryAttempts = 2;
            options.Retry.Delay = TimeSpan.FromMilliseconds(500);
            options.Retry.BackoffType = Polly.DelayBackoffType.Exponential;
            options.Retry.UseJitter = true;
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(60);
            options.CircuitBreaker.MinimumThroughput = 10;
            options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(30);
        });

        builder.AddHttpMessageHandler(sp =>
        {
            var registry = sp.GetRequiredService<ProviderRateLimiterRegistry>();
            var limiter = registry.GetOrCreate(name, permitLimit, replenishmentPeriod, tokensPerPeriod, queueLimit);
            return new RateLimitingHandler(limiter);
        });

        return builder;
    }

    private static void AddNotifications(IServiceCollection services)
    {
        services.AddScoped<OutboxStore>();
        services.AddScoped<IOutboxStore>(sp => sp.GetRequiredService<OutboxStore>());
        services.AddScoped<IEmailOutboxStore>(sp => sp.GetRequiredService<OutboxStore>());
        services.AddScoped<IScheduledNotificationStore, ScheduledNotificationStore>();
        services.AddScoped<IReleaseEventStore, ReleaseEventStore>();
        services.AddSingleton<IAppPublicUrlProvider, AppPublicUrlProvider>();
        services.AddSingleton<IMailKitSmtpClientFactory, MailKitSmtpClientFactory>();
        services.AddSingleton<INotificationEmailTransport>(sp => new MailKitNotificationEmailTransport(
            sp.GetRequiredService<IOptionsMonitor<NotificationSmtpOptions>>(),
            sp.GetRequiredService<IEmailNotificationRuntimeOptions>(),
            sp.GetRequiredService<IHostEnvironment>(),
            sp.GetRequiredService<IMailKitSmtpClientFactory>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MailKitNotificationEmailTransport>>()));
        services.AddSingleton<ISmtpCircuitBreaker, PostgresSmtpCircuitBreaker>();
        services.AddSingleton<IEmailDeliveryAvailabilityService, EmailDeliveryAvailabilityService>();
        services.AddSingleton<IEmailConfigDiagnosticsProvider, EmailConfigDiagnosticsProvider>();
        services.AddSingleton<IEmailUnsubscribeTokenService, DataProtectionEmailUnsubscribeTokenService>();
        services.AddScoped<IEmailVerificationSender, EmailVerificationSender>();
        services.AddScoped<EmailOperationalRecoveryService>();
        services.AddScoped<PushKeyProvider>();
        services.AddScoped<IPushConfiguration>(sp => sp.GetRequiredService<PushKeyProvider>());
        services.AddHttpClient<PushServiceClient>(client =>
            {
                client.Timeout = TimeSpan.FromSeconds(15);
                client.MaxResponseContentBufferSize = 64 * 1024;
            })
            .ConfigurePrimaryHttpMessageHandler(HttpWebPushSender.CreateSafePushHttpHandler);
        services.AddScoped<IWebPushSender, HttpWebPushSender>();
        services.AddScoped<INotificationChannel, InAppNotificationChannel>();
        services.AddScoped<INotificationChannel, WebPushNotificationChannel>();
    }
}
