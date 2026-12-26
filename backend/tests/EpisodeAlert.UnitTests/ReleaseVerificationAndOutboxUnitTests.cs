using System.Net;
using System.Text;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Notifications;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers.TvMaze;
using FluentAssertions;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class ReleaseVerificationAndOutboxUnitTests
{
    [Fact]
    public async Task TvMaze_GetShowDetailsAsync_EmitsBroadcastAndWebChannelReleases_ForHybridShow()
    {
        const string json = """
            {
              "id": 700,
              "name": "Hybrid Series",
              "type": "Scripted",
              "language": "English",
              "status": "Running",
              "network": { "id": 1, "name": "ABC", "country": { "code": "US" } },
              "webChannel": { "id": 2, "name": "Disney+", "country": null },
              "_embedded": {
                "seasons": [{ "number": 1, "name": "Season 1", "premiereDate": "2026-11-01" }],
                "episodes": [
                  {
                    "id": 1001,
                    "name": "Pilot",
                    "season": 1,
                    "number": 1,
                    "airdate": "2026-11-20",
                    "airtime": "20:00",
                    "airstamp": "2026-11-21T01:00:00+00:00",
                    "runtime": 45
                  }
                ]
              }
            }
            """;

        using var http = new HttpClient(new StaticJsonHandler(json))
        {
            BaseAddress = new Uri("https://api.tvmaze.com/"),
        };
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var provider = new TvMazeProvider(http, cache, NullLogger<TvMazeProvider>.Instance);

        var details = await provider.GetShowDetailsAsync("700", CancellationToken.None);

        details.Should().NotBeNull();
        details!.Episodes.Should().ContainSingle();
        var ep = details.Episodes[0];
        ep.Release.Should().NotBeNull();
        ep.Release!.CountryCode.Should().Be("US");
        ep.Release.Network.Should().Be("ABC");
        ep.AdditionalReleases.Should().NotBeNull().And.ContainSingle();
        ep.AdditionalReleases![0].CountryCode.Should().Be(RegionCodes.Worldwide);
        ep.AdditionalReleases[0].PlatformName.Should().Be("Disney+");
    }

    [Fact]
    public void NotificationComposer_Truncates_500Char_ShowTitle_Preserving_EpisodeCode()
    {
        var now = new DateTimeOffset(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);
        var longTitle = new string('A', 500);
        var show = new Show { Title = longTitle, ShowType = ShowType.Tv };
        var ep = new Episode { ShowId = show.Id, SeasonNumber = 2, EpisodeNumber = 14, Name = "Long Title Episode" };
        var rel = EpisodeRelease.Create(ep.Id, "US", now, true, ProviderKind.Tvmaze, Confidence.High, now);

        var payload = NotificationComposer.Compose(
            NotificationType.Aired, "en", show, ep, rel, TimeZoneInfo.Utc, null);

        payload.Title.Length.Should().BeLessThanOrEqualTo(NotificationComposer.MaxTitleLength);
        payload.Title.Should().EndWith(" — S02E14");
        payload.Title.Should().Contain("… — S02E14");
    }

    [Fact]
    public void FindSecurityViolation_Ignores_Plain_InvalidOperationException_And_Returns_Only_PushEndpointSecurityException()
    {
        var generic = new HttpRequestException("outer", new InvalidOperationException("connection closed"));
        HttpWebPushSender.FindSecurityViolation(generic).Should().BeNull();

        var ssrf = new PushEndpointSecurityException("Blocked private IP");
        var wrapped = new AggregateException(new InvalidOperationException("unrelated"), new Exception("inner", ssrf));
        HttpWebPushSender.FindSecurityViolation(wrapped).Should().BeSameAs(ssrf);
    }

    [Fact]
    public void PushServiceClient_DI_Configures_15sTimeout_64KbBuffer_And_NoProxy()
    {
        var services = new ServiceCollection();
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "InMemory:push_di_test",
                ["Providers:Mode"] = "Fixtures",
            })
            .Build();
        services.AddInfrastructure(cfg, new StubHostEnvironment(Environments.Development));

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var pushClient = scope.ServiceProvider.GetRequiredService<PushServiceClient>();
        var httpField = typeof(PushServiceClient).GetField("_httpClient",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        httpField.Should().NotBeNull();
        var client = (HttpClient)httpField!.GetValue(pushClient)!;
        client.Timeout.Should().Be(TimeSpan.FromSeconds(15));
        client.MaxResponseContentBufferSize.Should().Be(64 * 1024);

        using var handler = HttpWebPushSender.CreateSafePushHttpHandler();
        handler.UseProxy.Should().BeFalse();
        handler.AllowAutoRedirect.Should().BeFalse();
        handler.UseCookies.Should().BeFalse();
    }

    [Fact]
    public async Task WebPushNotificationChannel_Treats_InvalidStoredKey_As_PermanentFailure()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"push-key-perm-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        await using var db = new AppDbContext(opts);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var device = new NotificationDevice
        {
            UserId = userId,
            DeviceType = DeviceType.WebPush,
            PushEndpoint = "https://fcm.googleapis.com/fcm/send/abc",
            PublicKey = "not-valid-base64!!!",
            AuthKey = "bad",
            IsActive = true,
            CreatedAt = clock.GetUtcNow(),
        };
        db.NotificationDevices.Add(device);
        await db.SaveChangesAsync();

        var dp = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test");
        var vapid = PushKeyProvider.GenerateVapidKeys();
        var webPushOpts = Options.Create(new WebPushOptions { PublicKey = vapid.PublicKey, PrivateKey = vapid.PrivateKey });
        var keyProvider = new PushKeyProvider(db, dp, webPushOpts, clock, NullLogger<PushKeyProvider>.Instance);
        var channel = new WebPushNotificationChannel(
            db, keyProvider, new ThrowingFormatSender(), webPushOpts, clock, NullLogger<WebPushNotificationChannel>.Instance);

        var msg = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, clock.GetUtcNow());
        var payload = NotificationPayload.Deserialize(msg.Payload);

        var results = new List<ChannelDeliveryResult>();
        await foreach (var r in channel.DeliverAsync(msg, payload, new HashSet<Guid>(), CancellationToken.None))
        {
            results.Add(r);
        }

        results.Should().ContainSingle();
        results[0].IsTransientFailure.Should().BeFalse("malformed stored key material must fail permanently without 6x retries");
        results[0].Status.Should().Be(DeliveryStatus.Failed);
        device.FailureCount.Should().Be(1);
    }

    [Fact]
    public async Task WebPushNotificationChannel_Treats_ArgumentException_And_HttpTimeout_AsPermanentOrTransient_And_RespectsCallerCancel()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"push-timeout-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        await using var db = new AppDbContext(opts);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var userId = Guid.NewGuid();
        var device = new NotificationDevice
        {
            UserId = userId,
            DeviceType = DeviceType.WebPush,
            PushEndpoint = "https://fcm.googleapis.com/fcm/send/timeout",
            PublicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
            AuthKey = "tBHItJI5svbpez7KI4CCXg",
            IsActive = true,
            CreatedAt = clock.GetUtcNow(),
        };
        db.NotificationDevices.Add(device);
        await db.SaveChangesAsync();

        var dp = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test");
        var vapid = PushKeyProvider.GenerateVapidKeys();
        var webPushOpts = Options.Create(new WebPushOptions { PublicKey = vapid.PublicKey, PrivateKey = vapid.PrivateKey });
        var keyProvider = new PushKeyProvider(db, dp, webPushOpts, clock, NullLogger<PushKeyProvider>.Instance);
        var msg = DueNotificationProcessor.CreateTest(userId, "en", NotificationChannel.WebPush, clock.GetUtcNow());
        var payload = NotificationPayload.Deserialize(msg.Payload);

        // 1. ArgumentException (wrong key byte length) -> permanent failure.
        var argChannel = new WebPushNotificationChannel(
            db, keyProvider, new ThrowingSender(new ArgumentException("Invalid P256DH key length")), webPushOpts, clock, NullLogger<WebPushNotificationChannel>.Instance);
        var argResults = new List<ChannelDeliveryResult>();
        await foreach (var r in argChannel.DeliverAsync(msg, payload, new HashSet<Guid>(), CancellationToken.None))
            argResults.Add(r);
        argResults.Should().ContainSingle(r => !r.IsTransientFailure && r.Status == DeliveryStatus.Failed);

        // 2. TaskCanceledException when caller CancellationToken is NOT cancelled (15s HttpClient.Timeout) -> transient failure.
        var timeoutChannel = new WebPushNotificationChannel(
            db, keyProvider, new ThrowingSender(new TaskCanceledException("HttpClient 15s timeout")), webPushOpts, clock, NullLogger<WebPushNotificationChannel>.Instance);
        var timeoutResults = new List<ChannelDeliveryResult>();
        await foreach (var r in timeoutChannel.DeliverAsync(msg, payload, new HashSet<Guid>(), CancellationToken.None))
            timeoutResults.Add(r);
        timeoutResults.Should().ContainSingle(r => r.IsTransientFailure && r.Status == DeliveryStatus.Failed);

        // 3. OperationCanceledException when caller CancellationToken IS cancelled -> propagates.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelAct = async () =>
        {
            await foreach (var _ in timeoutChannel.DeliverAsync(msg, payload, new HashSet<Guid>(), cts.Token)) { }
        };
        await cancelAct.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void NotificationComposer_SafeTruncate_NeverSplitsSurrogatePairs()
    {
        var now = new DateTimeOffset(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);
        // Suffix " — S01E01" is 9 chars; maxShowLen = 500 - 9 - 1 = 490.
        // Put 489 ASCII chars + a 2-char surrogate-pair emoji ("🎉") so index 489 is a high surrogate!
        var title = new string('B', 489) + "🎉" + "Suffix";
        var show = new Show { Title = title, ShowType = ShowType.Tv };
        var ep = new Episode { ShowId = show.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep" };
        var rel = EpisodeRelease.Create(ep.Id, "US", now, true, ProviderKind.Tvmaze, Confidence.High, now);

        var payload = NotificationComposer.Compose(NotificationType.Aired, "en", show, ep, rel, TimeZoneInfo.Utc, null);

        payload.Title.Length.Should().BeLessThanOrEqualTo(NotificationComposer.MaxTitleLength);
        payload.Title.Should().NotContain("\uD83C");
        payload.Title.ToCharArray().Any(char.IsSurrogate).Should().BeFalse();
        payload.Title.Should().EndWith("… — S01E01");
    }

    [Theory]
    [InlineData("America/New_York", 2026, 11, 1, 5, 15, 22, 0, 1, 30, 5, 30)]
    [InlineData("America/New_York", 2026, 11, 1, 6, 15, 22, 0, 1, 30, 6, 30)]
    [InlineData("Europe/London", 2026, 10, 25, 1, 15, 23, 0, 1, 30, 1, 30)]
    public void QuietHours_DeferToEnd_Handles_DstFallBack_Without_Returning_Past_Instant(
        string ianaId,
        int year, int month, int day, int utcHour, int utcMinute,
        int qhStartH, int qhStartM, int qhEndH, int qhEndM,
        int expectedEndUtcHour, int expectedEndUtcMinute)
    {
        var tz = TimeZones.FindOrUtc(ianaId);
        var utc = new DateTimeOffset(year, month, day, utcHour, utcMinute, 0, TimeSpan.Zero);
        var qh = new QuietHours(new TimeOnly(qhStartH, qhStartM), new TimeOnly(qhEndH, qhEndM));

        var deferred = qh.DeferToEnd(utc, tz);

        deferred.Should().BeAfter(utc, "DeferToEnd must never return an instant in the past during DST fall-back");
        deferred.Should().Be(new DateTimeOffset(year, month, day, expectedEndUtcHour, expectedEndUtcMinute, 0, TimeSpan.Zero));
    }

    [Fact]
    public void QuietHours_DeferToEnd_Handles_DstSpringForward_Gap()
    {
        var tz = TimeZones.FindOrUtc("America/New_York");
        // 2026-03-08 02:00 jumps to 03:00 EDT (UTC-4). At 06:30 UTC it is 01:30 EST (inside 22:00-02:30).
        // 02:30 local is inside the spring-forward gap -> ToUtc advances to 03:00 EDT = 07:00 UTC.
        var utc = new DateTimeOffset(2026, 3, 8, 6, 30, 0, TimeSpan.Zero);
        var qh = new QuietHours(new TimeOnly(22, 0), new TimeOnly(2, 30));

        var deferred = qh.DeferToEnd(utc, tz);

        deferred.Should().BeAfter(utc);
        deferred.Should().Be(new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero));
    }

    private sealed class StaticJsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class ThrowingSender(Exception exception) : IWebPushSender
    {
        public Task<HttpStatusCode> SendAsync(NotificationDevice device, string jsonPayload, string topic, VapidAuthentication vapid, CancellationToken ct) =>
            throw exception;
    }

    private sealed class ThrowingFormatSender : IWebPushSender
    {
        public Task<HttpStatusCode> SendAsync(NotificationDevice device, string jsonPayload, string topic, VapidAuthentication vapid, CancellationToken ct) =>
            throw new FormatException("Invalid base64url key");
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "EpisodeAlert.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
