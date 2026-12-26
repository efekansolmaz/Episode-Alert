using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Common;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Domain.Services;
using EpisodeAlert.Infrastructure;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers.AniList;
using EpisodeAlert.Infrastructure.Providers.TvMaze;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.UnitTests;

public sealed class ReminderPlannerTests
{
    private static readonly TimeZoneInfo Istanbul = TimeZones.FindOrUtc("Europe/Istanbul"); // UTC+3 year-round
    private static readonly TimeZoneInfo NewYork = TimeZones.FindOrUtc("America/New_York"); // EDT -> EST on first Sunday of Nov

    [Fact]
    public void Plans_SubDay_And_WholeDay_Offsets_Correctly()
    {
        var now = new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);
        var release = new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero); // Friday 21:00 Istanbul
        var rules = new[]
        {
            new ReminderRuleSpec(Guid.NewGuid(), 1440, NotificationChannel.InApp), // 24h before
            new ReminderRuleSpec(Guid.NewGuid(), 120, NotificationChannel.WebPush), // 2h before
            new ReminderRuleSpec(Guid.NewGuid(), 15, NotificationChannel.InApp),   // 15m before
        };

        var plan = ReminderPlanner.Plan(release, isTimeKnown: true, rules, Istanbul, quietHours: null, now);

        plan.Planned.Should().HaveCount(3);
        plan.Skipped.Should().BeEmpty();
        plan.Planned[0].DueAtUtc.Should().Be(new DateTimeOffset(2026, 11, 19, 18, 0, 0, TimeSpan.Zero));
        plan.Planned[1].DueAtUtc.Should().Be(new DateTimeOffset(2026, 11, 20, 16, 0, 0, TimeSpan.Zero));
        plan.Planned[2].DueAtUtc.Should().Be(new DateTimeOffset(2026, 11, 20, 17, 45, 0, TimeSpan.Zero));
    }

    [Fact]
    public void WholeDay_Offset_Preserves_Local_WallClock_Across_Dst_Boundary()
    {
        // In New York, Nov 1 2026 is DST fall-back (EDT UTC-4 -> EST UTC-5).
        // Release on Nov 2 2026 at 20:00 EST (Nov 3 01:00 UTC).
        // 3 days before in local wall-clock time is Oct 30 2026 at 20:00 EDT (Oct 31 00:00 UTC).
        var now = new DateTimeOffset(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);
        var release = TimeZones.ToUtc(new DateTime(2026, 11, 2, 20, 0, 0), NewYork);
        var rule = new ReminderRuleSpec(Guid.NewGuid(), 3 * 1440, NotificationChannel.InApp);

        var plan = ReminderPlanner.Plan(release, isTimeKnown: true, [rule], NewYork, quietHours: null, now);

        plan.Planned.Should().ContainSingle();
        var localDue = TimeZones.ToLocal(plan.Planned[0].DueAtUtc, NewYork);
        localDue.Hour.Should().Be(20);
        localDue.Day.Should().Be(30);
    }

    [Fact]
    public void DateOnly_Release_Skips_SubDay_Rules_And_Plans_WholeDay_At_0900_Local()
    {
        var now = new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);
        var release = EpisodeRelease.Normalize(new DateTimeOffset(2026, 11, 22, 0, 0, 0, TimeSpan.Zero), isTimeKnown: false);
        var wholeDay = new ReminderRuleSpec(Guid.NewGuid(), 1440, NotificationChannel.InApp);
        var subDay = new ReminderRuleSpec(Guid.NewGuid(), 120, NotificationChannel.InApp);

        var plan = ReminderPlanner.Plan(release, isTimeKnown: false, [wholeDay, subDay], Istanbul, quietHours: null, now);

        plan.Planned.Should().ContainSingle();
        TimeZones.ToLocal(plan.Planned[0].DueAtUtc, Istanbul).Should().Be(new DateTime(2026, 11, 21, 9, 0, 0));
        plan.Skipped.Should().ContainSingle(s => s.RuleId == subDay.RuleId && s.Reason == "time_unknown");
    }

    [Fact]
    public void QuietHours_Shifts_Due_Time_Before_Window_When_In_Future_Or_After_Window_Otherwise()
    {
        var quiet = new QuietHours(new TimeOnly(22, 0), new TimeOnly(8, 0));
        // Release at 03:00 Istanbul (00:00 UTC) on Nov 20; 2h before is 01:00 Istanbul (inside quiet hours 22:00-08:00).
        var release = TimeZones.ToUtc(new DateTime(2026, 11, 20, 3, 0, 0), Istanbul);
        var rule = new ReminderRuleSpec(Guid.NewGuid(), 120, NotificationChannel.InApp);

        // When now is 18:00 local on Nov 19 (before 21:59), reminder shifts to 21:59 local on Nov 19.
        var earlyNow = TimeZones.ToUtc(new DateTime(2026, 11, 19, 18, 0, 0), Istanbul);
        var plan1 = ReminderPlanner.Plan(release, true, [rule], Istanbul, quiet, earlyNow);
        plan1.Planned.Should().ContainSingle();
        plan1.Planned[0].AdjustedForQuietHours.Should().BeTrue();
        TimeZones.ToLocal(plan1.Planned[0].DueAtUtc, Istanbul).Should().Be(new DateTime(2026, 11, 19, 21, 59, 0));

        // When now is already 23:00 local on Nov 19 (inside quiet hours) and release is at 03:00 (before window end 08:00), it is skipped.
        var lateNow = TimeZones.ToUtc(new DateTime(2026, 11, 19, 23, 0, 0), Istanbul);
        var plan2 = ReminderPlanner.Plan(release, true, [rule], Istanbul, quiet, lateNow);
        plan2.Planned.Should().BeEmpty();
        plan2.Skipped.Should().ContainSingle(s => s.Reason == "quiet_hours");
    }

    [Fact]
    public void Never_Plans_Reminders_For_Past_Due_Or_Past_Release()
    {
        var now = new DateTimeOffset(2026, 11, 20, 17, 0, 0, TimeSpan.Zero);
        var release = new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero);
        var rule2h = new ReminderRuleSpec(Guid.NewGuid(), 120, NotificationChannel.InApp);

        var plan = ReminderPlanner.Plan(release, true, [rule2h], Istanbul, null, now);
        plan.Planned.Should().BeEmpty();
        plan.Skipped.Should().ContainSingle(s => s.Reason == "due_passed");
    }
}

public sealed class ReleaseStateAndVerificationTests
{
    [Fact]
    public void Moving_Schedule_Later_Marks_Release_Delayed()
    {
        var now = new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);
        var initial = new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero);
        var release = EpisodeRelease.Create(Guid.NewGuid(), "TR", initial, true, ProviderKind.Tvmaze, Confidence.High, now);

        var change = release.ApplyObservation(initial.AddHours(24), true, now);

        change.Kind.Should().Be(ReleaseChangeKind.Delayed);
        release.Status.Should().Be(ReleaseStatus.Delayed);
    }

    [Fact]
    public void AniList_Verification_Requires_PostAir_Evidence()
    {
        var now = new DateTimeOffset(2026, 11, 20, 19, 0, 0, TimeSpan.Zero);
        var scheduled = new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero);
        var release = EpisodeRelease.Create(Guid.NewGuid(), "JP", scheduled, true, ProviderKind.Anilist, Confidence.High, now.AddDays(-2));

        var withoutEvidence = new VerificationEvidence(true, scheduled, true, HasPostAirEvidence: false, RuntimeMinutes: 24);
        ReleaseVerificationPolicy.Evaluate(release, withoutEvidence, now).Outcome.Should().Be(VerificationOutcome.NoChange);

        var withEvidence = withoutEvidence with { HasPostAirEvidence = true };
        var decision = ReleaseVerificationPolicy.Evaluate(release, withEvidence, now);
        decision.Outcome.Should().Be(VerificationOutcome.Confirm);
        decision.Confidence.Should().Be(Confidence.High);
    }

    [Fact]
    public void TvMaze_Verification_Waits_For_Runtime_Plus_Grace_And_Detects_Removed_Episodes()
    {
        var scheduled = new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero);
        var release = EpisodeRelease.Create(Guid.NewGuid(), "US", scheduled, true, ProviderKind.Tvmaze, Confidence.High, scheduled.AddDays(-3));

        var tooEarly = scheduled.AddMinutes(45); // runtime 45 + 30 grace = 75 min required
        var ev = new VerificationEvidence(true, scheduled, true, false, 45);
        ReleaseVerificationPolicy.Evaluate(release, ev, tooEarly).Outcome.Should().Be(VerificationOutcome.NotYetDue);

        var afterWindow = scheduled.AddMinutes(80);
        ReleaseVerificationPolicy.Evaluate(release, ev, afterWindow).Outcome.Should().Be(VerificationOutcome.Confirm);

        var removed = new VerificationEvidence(EpisodeStillListed: false, null, false, false, 45);
        ReleaseVerificationPolicy.Evaluate(release, removed, afterWindow).Outcome.Should().Be(VerificationOutcome.MarkUnknown);
    }
}

public sealed class RegionResolverAndDeduplicationTests
{
    [Fact]
    public void Resolves_Primary_Then_Worldwide_Then_Additional_Then_Original()
    {
        var now = DateTimeOffset.UtcNow;
        var epId = Guid.NewGuid();
        var jp = EpisodeRelease.Create(epId, "JP", now.AddHours(1), true, ProviderKind.Anilist, Confidence.High, now);
        var us = EpisodeRelease.Create(epId, "US", now.AddHours(5), true, ProviderKind.Tvmaze, Confidence.High, now);
        var ww = EpisodeRelease.Create(epId, "WW", now.AddHours(3), true, ProviderKind.Tvmaze, Confidence.High, now);
        var tr = EpisodeRelease.Create(epId, "TR", now.AddHours(4), true, ProviderKind.Tvmaze, Confidence.High, now);

        ReleaseRegionResolver.Resolve([jp, us, ww, tr], "TR", ["US"])!.CountryCode.Should().Be("TR");
        ReleaseRegionResolver.Resolve([jp, us, ww], "TR", ["US"])!.CountryCode.Should().Be("WW");
        ReleaseRegionResolver.Resolve([jp, us], "TR", ["US"])!.CountryCode.Should().Be("US");
        ReleaseRegionResolver.Resolve([jp, us], "TR", [])!.CountryCode.Should().Be("JP");
        ReleaseRegionResolver.Resolve([jp, us], "TR", [], includeOriginal: false).Should().BeNull();
    }

    [Fact]
    public void NotificationKeys_Prevent_Duplicates_For_Same_Release_Time_And_Change_When_Rescheduled()
    {
        var user = Guid.NewGuid();
        var release = Guid.NewGuid();
        var rule = Guid.NewGuid();
        var ep = Guid.NewGuid();
        var t1 = new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddHours(2);

        NotificationKeys.Reminder(user, release, rule, t1).Should().Be(NotificationKeys.Reminder(user, release, rule, t1));
        NotificationKeys.Reminder(user, release, rule, t1).Should().NotBe(NotificationKeys.Reminder(user, release, rule, t2));
        NotificationKeys.Aired(user, ep).Should().Be(NotificationKeys.Aired(user, ep));
    }
}

public sealed class ProviderNormalizationAndAuthorizationTests
{
    [Fact]
    public void TvMaze_And_AniList_Map_To_Normalized_Domain_Models_With_Stripped_Html()
    {
        var tvShow = new TvMazeShow
        {
            Id = 42,
            Name = "Galactic Relay",
            Type = "Scripted",
            Language = "English",
            Status = "Running",
            Premiered = "2026-10-01",
            Summary = "<p>A <b>bold</b> transmission.</p>",
            WebChannel = new TvMazeChannel { Id = 1, Name = "Netflix", Country = null },
            Externals = new TvMazeExternals { Imdb = "tt1234567", TheTvdb = 999 },
        };
        var summary = TvMazeProvider.MapSummary(tvShow);
        summary.ShowType.Should().Be(ShowType.Tv);
        summary.Overview.Should().Be("A bold transmission.");
        summary.CrossReferences[ProviderKind.Imdb].Should().Be("tt1234567");

        var ep = TvMazeProvider.MapEpisode(new TvMazeEpisode
        {
            Id = 100,
            Season = 1,
            Number = 2,
            Name = "Echo",
            Airdate = "2026-11-20",
            Airtime = "18:00",
            Airstamp = new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero),
            Runtime = 50,
        }, tvShow);
        ep.Release!.CountryCode.Should().Be(RegionCodes.Worldwide);
        ep.Release.PlatformName.Should().Be("Netflix");
        ep.Release.IsTimeKnown.Should().BeTrue();

        var media = new AniListMedia
        {
            Id = 21,
            IdMal = 5114,
            Status = "RELEASING",
            CountryOfOrigin = "JP",
            Title = new AniListTitle { English = "Sky Alchemist", Native = "蒼穹" },
            Description = "Line 1<br>Line 2",
        };
        var anime = AniListProvider.MapSummary(media);
        anime.ShowType.Should().Be(ShowType.Anime);
        anime.Title.Should().Be("Sky Alchemist");
        anime.OriginalTitle.Should().Be("蒼穹");
        anime.Overview.Should().Be("Line 1\nLine 2");
        anime.CrossReferences[ProviderKind.Mal].Should().Be("5114");
    }

    [Fact]
    public async Task User_Cannot_Update_Or_Delete_Another_Users_Reminder_Rule()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppDbContext(options);
        var owner = Guid.NewGuid();
        var attacker = Guid.NewGuid();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero));

        var rule = new ReminderRule { UserId = owner, OffsetMinutes = 60, NotificationChannel = NotificationChannel.InApp, CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow() };
        db.ReminderRules.Add(rule);
        await db.SaveChangesAsync();

        var currentUser = new FakeCurrentUser(attacker);
        var scheduler = new ReminderScheduler(db, new UserContextLoader(db), clock, NullLogger<ReminderScheduler>.Instance);
        var service = new NotificationSettingsService(db, currentUser, clock, scheduler, new FakePushConfig());

        await FluentActions.Invoking(() => service.UpdateRuleAsync(rule.Id, new ReminderRuleRequest(120, true, NotificationChannel.InApp), CancellationToken.None))
            .Should().ThrowAsync<NotFoundException>();
        await FluentActions.Invoking(() => service.DeleteRuleAsync(rule.Id, CancellationToken.None))
            .Should().ThrowAsync<NotFoundException>();
    }

    private sealed class FakeCurrentUser(Guid id) : ICurrentUser
    {
        public Guid? UserIdOrNull => id;
        public Guid UserId => id;
        public bool IsAuthenticated => true;
    }

    private sealed class FakePushConfig : IPushConfiguration
    {
        public Task<string?> GetPublicKeyAsync(CancellationToken ct) => Task.FromResult<string?>("BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U");
    }
}

public sealed class SecurityAndRemediationUnitTests
{
    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc123", true)]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/token", true)]
    [InlineData("https://wns2-par02p.notify.windows.com/w/?token=xyz", true)]
    [InlineData("http://fcm.googleapis.com/fcm/send/abc123", false)]
    [InlineData("https://localhost/push", false)]
    [InlineData("https://sub.localhost/push", false)]
    [InlineData("https://internal.local/push", false)]
    [InlineData("https://service.internal/push", false)]
    [InlineData("https://127.0.0.1/push", false)]
    [InlineData("https://10.0.0.5/push", false)]
    [InlineData("https://172.16.0.1/push", false)]
    [InlineData("https://172.31.255.254/push", false)]
    [InlineData("https://192.168.1.10/push", false)]
    [InlineData("https://169.254.169.254/latest/meta-data", false)]
    [InlineData("https://100.64.0.1/push", false)]
    [InlineData("https://[::1]/push", false)]
    [InlineData("https://[fe80::1]/push", false)]
    [InlineData("https://[fd00::1]/push", false)]
    [InlineData("https://[fd00:ec2::254]/latest/meta-data", false)]
    [InlineData("https://[::127.0.0.1]/push", false)]
    [InlineData("https://[::169.254.169.254]/push", false)]
    [InlineData("https://[64:ff9b::169.254.169.254]/push", false)]
    [InlineData("https://[64:ff9b:1::10.0.0.1]/push", false)]
    [InlineData("https://[2002:7f00:1::1]/push", false)]
    [InlineData("https://[2001:0000:4136:e378:8000:63bf:3fff:fdd2]/push", false)]
    [InlineData("https://[100::1]/push", false)]
    [InlineData("https://[3fff::1]/push", false)]
    [InlineData("https://[2607:f8b0:4005:805::200e]/fcm/send/abc", true)]
    [InlineData("https://fcm.googleapis.com:443/fcm/send/abc", true)]
    [InlineData("https://fcm.googleapis.com:6379/fcm/send/abc", false)]
    [InlineData("https://fcm.googleapis.com:8443/fcm/send/abc", false)]
    [InlineData("https://user:pass@fcm.googleapis.com/push", false)]
    public void PushEndpointSecurity_Validates_Https_And_Blocks_Loopback_Private_LinkLocal_And_Metadata_Ips(string url, bool expectedSafe)
    {
        EpisodeAlert.Application.Validation.PushEndpointSecurity.IsSafeEndpointSyntax(url).Should().Be(expectedSafe);
    }

    [Fact]
    public async Task WebPushNotificationChannel_Treats_ConnectCallback_DnsRebinding_Block_As_Permanent_Device_Deactivation()
    {
        EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ResetCacheForTesting();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppDbContext(options);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero));
        var dp = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("EpisodeAlert.Tests");
        var webPushOpts = Microsoft.Extensions.Options.Options.Create(new EpisodeAlert.Infrastructure.Notifications.WebPushOptions());
        var keys = new EpisodeAlert.Infrastructure.Notifications.PushKeyProvider(
            db, dp, webPushOpts, clock, NullLogger<EpisodeAlert.Infrastructure.Notifications.PushKeyProvider>.Instance);

        var userId = Guid.NewGuid();
        var device = new NotificationDevice
        {
            UserId = userId,
            DeviceType = DeviceType.WebPush,
            PushEndpoint = "https://rebind.example.com/push",
            PublicKey = "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
            AuthKey = "tBHItJI5svbpez7KI4CCXg",
            IsActive = true,
            CreatedAt = clock.GetUtcNow(),
        };
        db.NotificationDevices.Add(device);
        await db.SaveChangesAsync();

        var channel = new EpisodeAlert.Infrastructure.Notifications.WebPushNotificationChannel(
            db,
            keys,
            new DnsRebindingSimulatingWebPushSender(),
            webPushOpts,
            clock,
            NullLogger<EpisodeAlert.Infrastructure.Notifications.WebPushNotificationChannel>.Instance);

        var msg = new NotificationOutboxMessage
        {
            UserId = userId,
            NotificationType = NotificationType.Test,
            Channel = NotificationChannel.WebPush,
            Payload = NotificationComposer.Test("en").Serialize(),
        };
        var results = new List<ChannelDeliveryResult>();
        await foreach (var item in channel.DeliverAsync(msg, NotificationComposer.Test("en"), new HashSet<Guid>(), CancellationToken.None))
        {
            results.Add(item);
        }

        results.Should().ContainSingle();
        results[0].Status.Should().Be(DeliveryStatus.Failed);
        results[0].IsTransientFailure.Should().BeFalse();
        device.IsActive.Should().BeFalse();
    }

    [Theory]
    [InlineData("https://127.0.0.1/push")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://[::1]/push")]
    [InlineData("https://[::127.0.0.1]/push")]
    [InlineData("https://[64:ff9b::169.254.169.254]/push")]
    [InlineData("https://fcm.googleapis.com:6379/push")]
    [InlineData("https://localtest.me/push")]
    public async Task SafePushHttpHandler_With_Real_HttpClient_Blocks_Prohibited_Endpoints_And_Unwraps_Security_Exception(string endpoint)
    {
        using var handler = EpisodeAlert.Infrastructure.Notifications.HttpWebPushSender.CreateSafePushHttpHandler();
        handler.AllowAutoRedirect.Should().BeFalse();
        using var http = new HttpClient(handler);

        Exception? caught = null;
        try
        {
            await http.GetAsync(endpoint);
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        caught.Should().NotBeNull();
        var securityEx = EpisodeAlert.Infrastructure.Notifications.HttpWebPushSender.FindSecurityViolation(caught);
        securityEx.Should().NotBeNull("ConnectCallback security rejection must be unwrapped from HttpClient exception graph");
        securityEx.Should().BeOfType<EpisodeAlert.Infrastructure.Notifications.PushEndpointSecurityException>();
    }

    [Fact]
    public void FindSecurityViolation_Traverses_Nested_Aggregate_And_Inner_Exception_Chains()
    {
        var leaf = new EpisodeAlert.Infrastructure.Notifications.PushEndpointSecurityException("Blocked DNS rebinding IP.");
        var deeplyNested = new Exception(
            "outer",
            new AggregateException(
                new InvalidCastException("unrelated"),
                new HttpRequestException("http wrapper", new Exception("mid", leaf))));

        var found = EpisodeAlert.Infrastructure.Notifications.HttpWebPushSender.FindSecurityViolation(deeplyNested);
        found.Should().BeSameAs(leaf);
    }

    [Fact]
    public async Task SafePushHttpHandler_AllowAutoRedirect_False_Does_Not_Follow_Redirects()
    {
        // Verify AllowAutoRedirect=false on a real SocketsHttpHandler derived from CreateSafePushHttpHandler
        // against a local ephemeral HTTP listener that returns 302 -> http://169.254.169.254/latest/meta-data/.
        using var safeHandler = EpisodeAlert.Infrastructure.Notifications.HttpWebPushSender.CreateSafePushHttpHandler();
        safeHandler.AllowAutoRedirect.Should().BeFalse();
        safeHandler.UseCookies.Should().BeFalse();
        safeHandler.UseProxy.Should().BeFalse();

        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var redirectRequests = 0;

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            Interlocked.Increment(ref redirectRequests);
            await using var stream = client.GetStream();
            var buf = new byte[1024];
            _ = await stream.ReadAsync(buf);
            var response = System.Text.Encoding.ASCII.GetBytes(
                "HTTP/1.1 302 Found\r\nLocation: https://169.254.169.254/latest/meta-data/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response);
        });

        // Create a handler with the exact same AllowAutoRedirect=false setting pointing to the local listener.
        using var redirectProbeHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = safeHandler.AllowAutoRedirect,
            UseCookies = safeHandler.UseCookies,
            UseProxy = safeHandler.UseProxy,
        };
        using var http = new HttpClient(redirectProbeHandler);
        using var res = await http.GetAsync($"http://127.0.0.1:{port}/redirect");
        await serverTask;

        res.StatusCode.Should().Be(System.Net.HttpStatusCode.Found);
        res.Headers.Location.Should().Be(new Uri("https://169.254.169.254/latest/meta-data/"));
        redirectRequests.Should().Be(1);
    }

    [Fact]
    public async Task DataProtection_Certificates_Support_CrossInstance_Decryption_FilePath_Rotation_And_FailFast_Validation()
    {
        static (System.Security.Cryptography.X509Certificates.X509Certificate2 Cert, byte[] PfxBytes, string Base64) CreateSelfSignedPfx(string cn, string password)
        {
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var req = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                $"CN={cn}",
                rsa,
                System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
            var pfx = cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, password);
            return (cert, pfx, Convert.ToBase64String(pfx));
        }

        var (cert1, pfx1Bytes, cert1Base64) = CreateSelfSignedPfx("EpisodeAlertCertV1", "pass-v1");
        var (cert2, _, cert2Base64) = CreateSelfSignedPfx("EpisodeAlertCertV2", "pass-v2");
        using var d1 = cert1;
        using var d2 = cert2;

        var tempPfxPath = Path.Combine(Path.GetTempPath(), $"ea-dp-test-{Guid.NewGuid():N}.pfx");
        await File.WriteAllBytesAsync(tempPfxPath, pfx1Bytes);
        try
        {
            var dbName = $"dp_cert_shared_{Guid.NewGuid():N}";
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero));

            // 1. API ServiceProvider loads Cert V1 via CertificatePath and encrypts a generated VAPID private key.
            var apiCfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Default"] = $"InMemory:{dbName}",
                    ["DataProtection:CertificatePath"] = tempPfxPath,
                    ["DataProtection:CertificatePassword"] = "pass-v1",
                })
                .Build();
            var (apiPrimary, apiDecrypt) = EpisodeAlert.Infrastructure.DependencyInjection.LoadDataProtectionCertificates(apiCfg);
            apiPrimary.Should().NotBeNull();
            apiPrimary!.Thumbprint.Should().Be(cert1.Thumbprint);

            var apiServices = new ServiceCollection();
            apiServices.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
            apiServices.AddDataProtection()
                .SetApplicationName(EpisodeAlert.Infrastructure.DependencyInjection.DataProtectionApplicationName)
                .PersistKeysToDbContext<AppDbContext>()
                .ProtectKeysWithCertificate(apiPrimary)
                .UnprotectKeysWithAnyCertificate([.. apiDecrypt]);
            await using var apiSp = apiServices.BuildServiceProvider();

            EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ResetCacheForTesting();
            string apiPub, apiPriv;
            using (var scope = apiSp.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var dp = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
                var provider = new EpisodeAlert.Infrastructure.Notifications.PushKeyProvider(
                    db, dp, Microsoft.Extensions.Options.Options.Create(new EpisodeAlert.Infrastructure.Notifications.WebPushOptions()),
                    clock, NullLogger<EpisodeAlert.Infrastructure.Notifications.PushKeyProvider>.Instance,
                    apiSp.GetRequiredService<IServiceScopeFactory>());
                (apiPub, apiPriv) = await provider.GetKeysAsync(CancellationToken.None);

                var keyRows = await db.DataProtectionKeys.AsNoTracking().ToListAsync();
                keyRows.Should().ContainSingle();
                keyRows[0].Xml.Should().Contain("encryptedSecret");
                keyRows[0].Xml.Should().NotContain("Warning: the key below is in an unencrypted form");
            }

            // 2. Worker ServiceProvider (brand-new container / ServiceProvider recreation) loads Cert V1 via CertificateBase64
            // and decrypts the VAPID secret created by the API instance.
            var workerCfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Default"] = $"InMemory:{dbName}",
                    ["DataProtection:CertificateBase64"] = cert1Base64,
                    ["DataProtection:CertificatePassword"] = "pass-v1",
                })
                .Build();
            var (workerPrimary, workerDecrypt) = EpisodeAlert.Infrastructure.DependencyInjection.LoadDataProtectionCertificates(workerCfg);
            var workerServices = new ServiceCollection();
            workerServices.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
            workerServices.AddDataProtection()
                .SetApplicationName(EpisodeAlert.Infrastructure.DependencyInjection.DataProtectionApplicationName)
                .PersistKeysToDbContext<AppDbContext>()
                .ProtectKeysWithCertificate(workerPrimary!)
                .UnprotectKeysWithAnyCertificate([.. workerDecrypt]);
            await using var workerSp = workerServices.BuildServiceProvider();

            EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ResetCacheForTesting();
            using (var scope = workerSp.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var dp = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
                var provider = new EpisodeAlert.Infrastructure.Notifications.PushKeyProvider(
                    db, dp, Microsoft.Extensions.Options.Options.Create(new EpisodeAlert.Infrastructure.Notifications.WebPushOptions()),
                    clock, NullLogger<EpisodeAlert.Infrastructure.Notifications.PushKeyProvider>.Instance,
                    workerSp.GetRequiredService<IServiceScopeFactory>());
                var (workerPub, workerPriv) = await provider.GetKeysAsync(CancellationToken.None);
                workerPub.Should().Be(apiPub);
                workerPriv.Should().Be(apiPriv);
            }

            // 3. Certificate rotation: Cert V2 is now primary (CertificateBase64), Cert V1 is fallback (FallbackCertificateBase64).
            // Existing VAPID secret encrypted under Cert V1 key ring remains decryptable.
            var rotatedCfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Default"] = $"InMemory:{dbName}",
                    ["DataProtection:CertificateBase64"] = cert2Base64,
                    ["DataProtection:CertificatePassword"] = "pass-v2",
                    ["DataProtection:FallbackCertificateBase64"] = cert1Base64,
                    ["DataProtection:FallbackCertificatePassword"] = "pass-v1",
                })
                .Build();
            var (rotPrimary, rotDecrypt) = EpisodeAlert.Infrastructure.DependencyInjection.LoadDataProtectionCertificates(rotatedCfg);
            rotPrimary!.Thumbprint.Should().Be(cert2.Thumbprint);
            rotDecrypt.Should().HaveCount(2);

            var rotatedServices = new ServiceCollection();
            rotatedServices.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
            rotatedServices.AddDataProtection()
                .SetApplicationName(EpisodeAlert.Infrastructure.DependencyInjection.DataProtectionApplicationName)
                .PersistKeysToDbContext<AppDbContext>()
                .ProtectKeysWithCertificate(rotPrimary)
                .UnprotectKeysWithAnyCertificate([.. rotDecrypt]);
            await using var rotatedSp = rotatedServices.BuildServiceProvider();

            EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ResetCacheForTesting();
            using (var scope = rotatedSp.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var dp = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
                var provider = new EpisodeAlert.Infrastructure.Notifications.PushKeyProvider(
                    db, dp, Microsoft.Extensions.Options.Options.Create(new EpisodeAlert.Infrastructure.Notifications.WebPushOptions()),
                    clock, NullLogger<EpisodeAlert.Infrastructure.Notifications.PushKeyProvider>.Instance,
                    rotatedSp.GetRequiredService<IServiceScopeFactory>());
                var (rotPub, rotPriv) = await provider.GetKeysAsync(CancellationToken.None);
                rotPub.Should().Be(apiPub);
                rotPriv.Should().Be(apiPriv);
            }

            // 4. Missing file or wrong password fails fast with clear InvalidOperationException.
            var missingCfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["DataProtection:CertificatePath"] = Path.Combine(Path.GetTempPath(), "does-not-exist-ea.pfx") })
                .Build();
            FluentActions.Invoking(() => EpisodeAlert.Infrastructure.DependencyInjection.LoadDataProtectionCertificates(missingCfg))
                .Should().Throw<InvalidOperationException>().WithMessage("*not found*");

            var badPasswordCfg = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DataProtection:CertificateBase64"] = cert1Base64,
                    ["DataProtection:CertificatePassword"] = "wrong-password",
                })
                .Build();
            FluentActions.Invoking(() => EpisodeAlert.Infrastructure.DependencyInjection.LoadDataProtectionCertificates(badPasswordCfg))
                .Should().Throw<InvalidOperationException>().WithMessage("*Failed to load*");
        }
        finally
        {
            if (File.Exists(tempPfxPath))
            {
                File.Delete(tempPfxPath);
            }
        }
    }

    [Fact]
    public async Task PushKeyProvider_Handles_Concurrent_Generation_And_Detaches_Failed_Inserts_Without_Poisoning_DbContext()
    {
        EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ResetCacheForTesting();
        var dbName = $"vapid_race_{Guid.NewGuid():N}";
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 12, 0, 0, TimeSpan.Zero));
        var dp = DataProtectionProvider.Create("EpisodeAlert.RaceTests");
        var webPushOpts = Microsoft.Extensions.Options.Options.Create(new EpisodeAlert.Infrastructure.Notifications.WebPushOptions());

        // 1. Concurrent VAPID key generation across 4 tasks converges on a single keypair.
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        await using var sp = services.BuildServiceProvider();

        var tasks = Enumerable.Range(0, 4).Select(async _ =>
        {
            using var scope = sp.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var provider = new EpisodeAlert.Infrastructure.Notifications.PushKeyProvider(
                db, dp, webPushOpts, clock, NullLogger<EpisodeAlert.Infrastructure.Notifications.PushKeyProvider>.Instance,
                sp.GetRequiredService<IServiceScopeFactory>());
            return await provider.GetKeysAsync(CancellationToken.None);
        });
        var results = await Task.WhenAll(tasks);
        results.Select(r => r.PublicKey).Distinct().Should().ContainSingle();
        results.Select(r => r.PrivateKey).Distinct().Should().ContainSingle();

        // 2. Simulate DbUpdateException on the fallback shared-DbContext path: failed Added AppSecret entities must be detached
        // so a subsequent unrelated SaveChangesAsync on the same AppDbContext succeeds cleanly.
        EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ResetCacheForTesting();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"vapid_fail_{Guid.NewGuid():N}").Options;
        await using var failingDb = new FailFirstAppSecretInsertDbContext(options, dp);
        var fallbackProvider = new EpisodeAlert.Infrastructure.Notifications.PushKeyProvider(
            failingDb, dp, webPushOpts, clock, NullLogger<EpisodeAlert.Infrastructure.Notifications.PushKeyProvider>.Instance,
            scopeFactory: null);

        var (pub, priv) = await fallbackProvider.GetKeysAsync(CancellationToken.None);
        pub.Should().Be("CONCURRENT_WINNER_PUB");
        priv.Should().Be("CONCURRENT_WINNER_PRIV");

        // Verify the shared DbContext ChangeTracker is clean and an unrelated SaveChangesAsync succeeds.
        failingDb.ChangeTracker.Entries<AppSecret>().Should().BeEmpty();
        failingDb.NotificationPreferences.Add(new NotificationPreferences { UserId = Guid.NewGuid(), Enabled = true });
        var saved = await failingDb.SaveChangesAsync();
        saved.Should().Be(1);
    }

    private sealed class FailFirstAppSecretInsertDbContext(DbContextOptions<AppDbContext> options, IDataProtectionProvider dp) : AppDbContext(options)
    {
        private readonly DbContextOptions<AppDbContext> _options = options;
        private bool _simulatedRace;

        public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (!_simulatedRace && ChangeTracker.Entries<AppSecret>().Any(e => e.State == EntityState.Added))
            {
                _simulatedRace = true;
                // Simulate another instance winning the INSERT race in a separate context against the same database.
                await using var winnerDb = new AppDbContext(_options);
                var protector = dp.CreateProtector(EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ProtectorPurpose);
                winnerDb.AppSecrets.AddRange(
                    new AppSecret { Key = "vapid_public_key", Value = "CONCURRENT_WINNER_PUB", CreatedAt = DateTimeOffset.UtcNow },
                    new AppSecret { Key = "vapid_private_key", Value = EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ProtectedPrefix + protector.Protect("CONCURRENT_WINNER_PRIV"), CreatedAt = DateTimeOffset.UtcNow });
                await winnerDb.SaveChangesAsync(cancellationToken);
                throw new DbUpdateException("Simulated unique PK violation on app_secrets");
            }
            return await base.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class DnsRebindingSimulatingWebPushSender : EpisodeAlert.Infrastructure.Notifications.IWebPushSender
    {
        public Task<System.Net.HttpStatusCode> SendAsync(
            NotificationDevice device,
            string jsonPayload,
            string topic,
            Lib.Net.Http.WebPush.Authentication.VapidAuthentication vapid,
            CancellationToken ct) =>
            throw new HttpRequestException(
                "An error occurred while sending the request.",
                new EpisodeAlert.Infrastructure.Notifications.PushEndpointSecurityException("Push endpoint host 'rebind.example.com' resolved to a prohibited IP address."));
    }

    [Fact]
    public async Task PushKeyProvider_Encrypts_Generated_Vapid_PrivateKey_And_Migrates_Legacy_Plaintext_Keys()
    {
        EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ResetCacheForTesting();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppDbContext(options);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 19, 12, 0, 0, TimeSpan.Zero));
        var dp = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("EpisodeAlert.Tests");
        var webPushOpts = Microsoft.Extensions.Options.Options.Create(new EpisodeAlert.Infrastructure.Notifications.WebPushOptions());

        var provider = new EpisodeAlert.Infrastructure.Notifications.PushKeyProvider(
            db, dp, webPushOpts, clock, NullLogger<EpisodeAlert.Infrastructure.Notifications.PushKeyProvider>.Instance);

        var (pub1, priv1) = await provider.GetKeysAsync(CancellationToken.None);
        pub1.Should().NotBeNullOrWhiteSpace();
        priv1.Should().NotBeNullOrWhiteSpace();

        var storedPrivate = await db.AppSecrets.AsNoTracking().FirstAsync(s => s.Key == "vapid_private_key");
        storedPrivate.Value.Should().StartWith(EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ProtectedPrefix);
        storedPrivate.Value.Should().NotContain(priv1);

        // Simulate legacy plaintext key stored before remediation and verify in-place encryption migration without key rotation.
        EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ResetCacheForTesting();
        var trackedPrivate = await db.AppSecrets.FirstAsync(s => s.Key == "vapid_private_key");
        trackedPrivate.Value = priv1; // raw plaintext
        await db.SaveChangesAsync();

        var provider2 = new EpisodeAlert.Infrastructure.Notifications.PushKeyProvider(
            db, dp, webPushOpts, clock, NullLogger<EpisodeAlert.Infrastructure.Notifications.PushKeyProvider>.Instance);
        var (pub2, priv2) = await provider2.GetKeysAsync(CancellationToken.None);
        pub2.Should().Be(pub1);
        priv2.Should().Be(priv1);

        var migratedPrivate = await db.AppSecrets.AsNoTracking().FirstAsync(s => s.Key == "vapid_private_key");
        migratedPrivate.Value.Should().StartWith(EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ProtectedPrefix);
        migratedPrivate.Value.Should().NotBe(priv1);

        // Verify that reading an already-encrypted key does NOT prematurely call SaveChangesAsync on unrelated dirty entities in the shared DbContext.
        EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ResetCacheForTesting();
        var dirtyPref = new NotificationPreferences { UserId = Guid.NewGuid(), Enabled = true };
        db.NotificationPreferences.Add(dirtyPref);
        var provider3 = new EpisodeAlert.Infrastructure.Notifications.PushKeyProvider(
            db, dp, webPushOpts, clock, NullLogger<EpisodeAlert.Infrastructure.Notifications.PushKeyProvider>.Instance);
        var (pub3, priv3) = await provider3.GetKeysAsync(CancellationToken.None);
        pub3.Should().Be(pub1);
        priv3.Should().Be(priv1);
        db.Entry(dirtyPref).State.Should().Be(EntityState.Added, "PushKeyProvider must not flush unrelated tracked entities when no key migration occurred");

        // Verify that a missing/mismatched DataProtection key ring throws an actionable InvalidOperationException wrapping CryptographicException.
        EpisodeAlert.Infrastructure.Notifications.PushKeyProvider.ResetCacheForTesting();
        var differentDp = Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("EpisodeAlert.DifferentKeyRing");
        var providerWithWrongKeyRing = new EpisodeAlert.Infrastructure.Notifications.PushKeyProvider(
            db, differentDp, webPushOpts, clock, NullLogger<EpisodeAlert.Infrastructure.Notifications.PushKeyProvider>.Instance);
        var decryptAct = () => providerWithWrongKeyRing.GetKeysAsync(CancellationToken.None);
        await decryptAct.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*DataProtection key is missing*");
    }

    [Fact]
    public void Hangfire_LocalDashboardAuth_Enforces_Loopback_PrivateNetwork_And_Production_Token_Rules()
    {
        var devAuth = new EpisodeAlert.Worker.LocalDashboardAuth(isProduction: false, allowPrivateNetworks: false, dashboardToken: null);
        devAuth.IsAuthorized(System.Net.IPAddress.Loopback, null, null).Should().BeTrue();
        devAuth.IsAuthorized(System.Net.IPAddress.IPv6Loopback, null, null).Should().BeTrue();
        devAuth.IsAuthorized(System.Net.IPAddress.Parse("203.0.113.50"), null, null).Should().BeFalse();
        devAuth.IsAuthorized(System.Net.IPAddress.Parse("172.18.0.1"), null, null).Should().BeFalse();

        var dockerDevAuth = new EpisodeAlert.Worker.LocalDashboardAuth(isProduction: false, allowPrivateNetworks: true, dashboardToken: null);
        dockerDevAuth.IsAuthorized(System.Net.IPAddress.Parse("172.18.0.1"), null, null).Should().BeTrue();
        dockerDevAuth.IsAuthorized(System.Net.IPAddress.Parse("8.8.8.8"), null, null).Should().BeFalse();

        var prodNoToken = new EpisodeAlert.Worker.LocalDashboardAuth(isProduction: true, allowPrivateNetworks: false, dashboardToken: null);
        prodNoToken.IsAuthorized(System.Net.IPAddress.Loopback, null, null).Should().BeFalse();

        var prodWithToken = new EpisodeAlert.Worker.LocalDashboardAuth(isProduction: true, allowPrivateNetworks: false, dashboardToken: "secret-dashboard-token");
        prodWithToken.IsAuthorized(System.Net.IPAddress.Loopback, null, null).Should().BeFalse();
        prodWithToken.IsAuthorized(System.Net.IPAddress.Parse("203.0.113.50"), "wrong-token", null).Should().BeFalse();
        prodWithToken.IsAuthorized(System.Net.IPAddress.Parse("203.0.113.50"), "secret-dashboard-token", null).Should().BeTrue();
        prodWithToken.IsAuthorized(System.Net.IPAddress.Parse("203.0.113.50"), null, "Bearer secret-dashboard-token").Should().BeTrue();
    }

    [Fact]
    public async Task ProviderRateLimiterRegistry_Reuses_Limiter_By_Name_And_Disposes_Cleanly()
    {
        var registry = new EpisodeAlert.Infrastructure.Providers.ProviderRateLimiterRegistry();
        var l1 = registry.GetOrCreate("tvmaze", 4, TimeSpan.FromSeconds(1), 2);
        var l2 = registry.GetOrCreate("tvmaze", 4, TimeSpan.FromSeconds(1), 2);
        l1.Should().BeSameAs(l2);

        using (var lease = await l1.AcquireAsync(1))
        {
            lease.IsAcquired.Should().BeTrue();
        }

        await registry.DisposeAsync();
        registry.IsDisposed.Should().BeTrue();
        FluentActions.Invoking(() => registry.GetOrCreate("tvmaze", 4, TimeSpan.FromSeconds(1), 2))
            .Should().Throw<ObjectDisposedException>();
    }
}

