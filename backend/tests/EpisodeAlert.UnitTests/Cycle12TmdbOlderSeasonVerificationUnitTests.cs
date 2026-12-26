using System.Net;
using System.Text;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Features;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Application.Features.Shows;
using EpisodeAlert.Application.Providers;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers;
using EpisodeAlert.Infrastructure.Providers.Tmdb;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace EpisodeAlert.UnitTests;

public sealed class Cycle12TmdbOlderSeasonVerificationUnitTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"ep_c12h4_{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static string BuildMultiSeasonShowJson(int tmdbId, params int[] seasonNumbers)
    {
        var seasonsJson = string.Join(",", seasonNumbers.Select(s => $$$"""{"season_number":{{{s}}},"name":"Season {{{s}}}"}"""));
        return $$$"""
            {
              "id": {{{tmdbId}}},
              "name": "Long Running Show",
              "status": "Returning Series",
              "in_production": true,
              "origin_country": ["US"],
              "genres": [],
              "networks": [{"name": "HBO"}],
              "seasons": [{{{seasonsJson}}}]
            }
            """;
    }

    private static string BuildSeasonJson(int seasonNumber, params (int EpisodeNumber, string AirDate, int VoteCount)[] episodes)
    {
        var episodesJson = string.Join(",", episodes.Select(e =>
            $$$"""{"season_number":{{{seasonNumber}}},"episode_number":{{{e.EpisodeNumber}}},"name":"S{{{seasonNumber}}}E{{{e.EpisodeNumber}}}","air_date":"{{{e.AirDate}}}","runtime":50,"vote_count":{{{e.VoteCount}}}}"""));
        return $$$"""{"season_number":{{{seasonNumber}}},"episodes":[{{{episodesJson}}}]}""";
    }

    private static (TmdbProvider Provider, MemoryCache Cache) CreateTmdbProvider(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 256 });
        var http = new HttpClient(new ScriptedHttpHandler(handler)) { BaseAddress = new Uri("https://api.themoviedb.org/3/") };
        var tmdb = new TmdbProvider(http, cache, Options.Create(new TmdbOptions { ApiKey = "test-key" }), NullLogger<TmdbProvider>.Instance);
        return (tmdb, cache);
    }

    private static ProviderRegistry CreateRegistry(ITmdbProvider tmdb)
    {
        var tvMaze = Substitute.For<ITvMazeProvider>();
        tvMaze.Kind.Returns(ProviderKind.Tvmaze);
        tvMaze.IsConfigured.Returns(false);

        var aniList = Substitute.For<IAniListProvider>();
        aniList.Kind.Returns(ProviderKind.Anilist);
        aniList.IsConfigured.Returns(false);

        return new ProviderRegistry(tvMaze, tmdb, aniList);
    }

    private static (Show Show, List<EpisodeRelease> Releases) SeedFollowedTmdbShow(
        AppDbContext db,
        Guid userId,
        string tmdbId,
        DateTimeOffset now,
        params (int SeasonNumber, int EpisodeNumber, string AirDate)[] items)
    {
        var show = new Show
        {
            Title = $"TMDB Show {tmdbId}",
            ShowType = ShowType.Tv,
            OriginCountry = "US",
            CreatedAt = now.AddYears(-5),
            UpdatedAt = now.AddDays(-3),
        };
        show.AddExternalId(ProviderKind.Tmdb, tmdbId);

        var seasons = new Dictionary<int, Season>();
        var releases = new List<EpisodeRelease>();
        foreach (var (seasonNum, epNum, airDateText) in items)
        {
            if (!seasons.TryGetValue(seasonNum, out var season))
            {
                season = new Season { ShowId = show.Id, SeasonNumber = seasonNum, Name = $"Season {seasonNum}" };
                seasons[seasonNum] = season;
                show.Seasons.Add(season);
            }

            var airDate = DateOnly.Parse(airDateText);
            var scheduledAt = new DateTimeOffset(airDate.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
            var ep = new Episode
            {
                ShowId = show.Id,
                SeasonId = season.Id,
                SeasonNumber = seasonNum,
                EpisodeNumber = epNum,
                Name = $"Ep {epNum}",
                Runtime = 50,
            };
            var rel = EpisodeRelease.Create(ep.Id, "US", scheduledAt, isTimeKnown: false, ProviderKind.Tmdb, Confidence.Low, now.AddDays(-5));
            ep.Releases.Add(rel);
            show.Episodes.Add(ep);
            releases.Add(rel);
        }

        db.Shows.Add(show);
        db.UserShows.Add(new UserShow
        {
            UserId = userId,
            ShowId = show.Id,
            TrackingStatus = TrackingStatus.Watching,
            AddedAt = now.AddDays(-30),
        });

        return (show, releases);
    }

    [Fact]
    public async Task VerifyDueAsync_OlderSeasonEpisodesListedInTmdb_VerifyWithoutFalseUnknown()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var requestedPaths = new List<string>();
        var (tmdb, cache) = CreateTmdbProvider((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            requestedPaths.Add(path);

            if (path.EndsWith("/tv/500", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildMultiSeasonShowJson(500, 1, 2, 3, 4, 5, 6, 7, 8)));
            }

            if (path.EndsWith("/season/1", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildSeasonJson(
                    1,
                    (1, "2026-12-01", 42),
                    (2, "2026-12-10", 0))));
            }

            foreach (var latestSeason in new[] { 4, 5, 6, 7, 8 })
            {
                if (path.EndsWith($"/season/{latestSeason}", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonResponse(BuildSeasonJson(latestSeason, (1, "2026-12-12", 10))));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var _cache = cache;

        var (_, releases) = SeedFollowedTmdbShow(
            db,
            userId,
            "500",
            now,
            (1, 1, "2026-12-01"), // vote_count = 42 -> AiredConfirmed
            (1, 2, "2026-12-10")); // vote_count = 0 -> Scheduled (not Unknown!)
        await db.SaveChangesAsync();

        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var verifier = new ReleaseVerificationService(db, CreateRegistry(tmdb), notifier, clock, NullLogger<ReleaseVerificationService>.Instance);

        var processed = await verifier.VerifyDueAsync(50, CancellationToken.None);
        processed.Should().Be(2);

        var rel1 = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases[0].Id);
        var rel2 = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases[1].Id);
        rel1.Status.Should().Be(ReleaseStatus.AiredConfirmed);
        rel2.Status.Should().Be(ReleaseStatus.Scheduled);
        rel2.LastVerifiedAt.Should().Be(now);
        requestedPaths.Count(p => p.EndsWith("/season/1", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task VerifyDueAsync_OlderSeasonGenuinelyAbsentEpisodes_FollowMissingEpisodePolicy()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var requestedPaths = new List<string>();
        var (tmdb, cache) = CreateTmdbProvider((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            requestedPaths.Add(path);

            // Show 501: Season 1 exists in tv.Seasons, but Episode 2 is missing from /season/1.
            if (path.EndsWith("/tv/501", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildMultiSeasonShowJson(501, 1, 2, 3, 4, 5, 6, 7)));
            }
            if (path.EndsWith("/tv/501/season/1", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildSeasonJson(1, (1, "2026-12-01", 12))));
            }
            if (path.StartsWith("/3/tv/501/season/", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildSeasonJson(7, (1, "2026-12-12", 5))));
            }

            // Show 502: Season 1 exists in tv.Seasons, but /season/1 returns 404 NotFound.
            if (path.EndsWith("/tv/502", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildMultiSeasonShowJson(502, 1, 2, 3, 4, 5, 6, 7)));
            }
            if (path.EndsWith("/tv/502/season/1", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (path.StartsWith("/3/tv/502/season/", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildSeasonJson(7, (1, "2026-12-12", 5))));
            }

            // Show 503: Season 1 was removed from tv.Seasons altogether -> no /season/1 call needed, mark Unknown.
            if (path.EndsWith("/tv/503", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildMultiSeasonShowJson(503, 2, 3, 4, 5, 6, 7)));
            }
            if (path.StartsWith("/3/tv/503/season/", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildSeasonJson(7, (1, "2026-12-12", 5))));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var _cache = cache;

        var (_, releases501) = SeedFollowedTmdbShow(db, userId, "501", now, (1, 2, "2026-12-01"));
        var (_, releases502) = SeedFollowedTmdbShow(db, userId, "502", now, (1, 1, "2026-12-01"));
        var (_, releases503) = SeedFollowedTmdbShow(db, userId, "503", now, (1, 1, "2026-12-01"));
        await db.SaveChangesAsync();

        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var verifier = new ReleaseVerificationService(db, CreateRegistry(tmdb), notifier, clock, NullLogger<ReleaseVerificationService>.Instance);

        var processed = await verifier.VerifyDueAsync(50, CancellationToken.None);
        processed.Should().Be(3);

        (await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases501[0].Id)).Status.Should().Be(ReleaseStatus.Unknown);
        (await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases502[0].Id)).Status.Should().Be(ReleaseStatus.Unknown);
        (await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases503[0].Id)).Status.Should().Be(ReleaseStatus.Unknown);
        requestedPaths.Should().NotContain(p => p.EndsWith("/tv/503/season/1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VerifyDueAsync_LatestFiveSeasons_PreserveExistingBehaviorWithoutDuplicateSeasonRequests()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var season8Requests = 0;
        var (tmdb, cache) = CreateTmdbProvider((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tv/504", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildMultiSeasonShowJson(504, 1, 2, 3, 4, 5, 6, 7, 8)));
            }

            if (path.EndsWith("/season/8", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref season8Requests);
                return Task.FromResult(JsonResponse(BuildSeasonJson(8, (1, "2026-12-01", 19))));
            }

            foreach (var latest in new[] { 4, 5, 6, 7 })
            {
                if (path.EndsWith($"/season/{latest}", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonResponse(BuildSeasonJson(latest, (1, "2026-12-01", 5))));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var _cache = cache;

        var (_, releases) = SeedFollowedTmdbShow(
            db,
            userId,
            "504",
            now,
            (8, 1, "2026-12-01"),
            (8, 2, "2026-12-01"));
        await db.SaveChangesAsync();

        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var verifier = new ReleaseVerificationService(db, CreateRegistry(tmdb), notifier, clock, NullLogger<ReleaseVerificationService>.Instance);

        var processed = await verifier.VerifyDueAsync(50, CancellationToken.None);
        processed.Should().Be(2);

        (await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases[0].Id)).Status.Should().Be(ReleaseStatus.AiredConfirmed);
        (await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases[1].Id)).Status.Should().Be(ReleaseStatus.Unknown);
        season8Requests.Should().Be(1, "Season 8 is within the latest five seasons already fetched by GetShowDetailsAsync");
    }

    [Fact]
    public async Task VerifyDueAsync_TransientOrMalformedOlderSeasonFailures_DoNotMarkUnknown()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var (tmdb, cache) = CreateTmdbProvider((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tv/505", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildMultiSeasonShowJson(505, 1, 2, 3, 4, 5, 6, 7, 8)));
            }

            if (path.EndsWith("/season/1", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            if (path.EndsWith("/season/2", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("""{"season_number":2}"""));
            }
            if (path.EndsWith("/season/3", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("null"));
            }
            if (path.EndsWith("/season/8", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildSeasonJson(8, (1, "2026-12-01", 8))));
            }

            foreach (var latest in new[] { 4, 5, 6, 7 })
            {
                if (path.EndsWith($"/season/{latest}", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonResponse(BuildSeasonJson(latest, (1, "2026-12-01", 1))));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var _cache = cache;

        var (_, releases) = SeedFollowedTmdbShow(
            db,
            userId,
            "505",
            now,
            (1, 1, "2026-12-01"), // 503 ServiceUnavailable
            (2, 1, "2026-12-01"), // malformed {} missing episodes array
            (3, 1, "2026-12-01"), // malformed literal null JSON
            (8, 1, "2026-12-01")); // latest season still confirms
        await db.SaveChangesAsync();

        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var verifier = new ReleaseVerificationService(db, CreateRegistry(tmdb), notifier, clock, NullLogger<ReleaseVerificationService>.Instance);

        var processed = await verifier.VerifyDueAsync(50, CancellationToken.None);
        processed.Should().Be(1);

        var s1 = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases[0].Id);
        var s2 = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases[1].Id);
        var s3 = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases[2].Id);
        var s8 = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases[3].Id);

        s1.Status.Should().Be(ReleaseStatus.Scheduled);
        s1.LastVerifiedAt.Should().BeNull();
        s2.Status.Should().Be(ReleaseStatus.Scheduled);
        s2.LastVerifiedAt.Should().BeNull();
        s3.Status.Should().Be(ReleaseStatus.Scheduled);
        s3.LastVerifiedAt.Should().BeNull();
        s8.Status.Should().Be(ReleaseStatus.AiredConfirmed);
    }

    [Fact]
    public async Task VerifyDueAsync_MultipleDueEpisodesInSameOlderSeason_DeduplicatesSeasonRequestAndBypassesStaleCache()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var season1Updated = false;
        var season1Requests = 0;
        var (tmdb, cache) = CreateTmdbProvider((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tv/506", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildMultiSeasonShowJson(506, 1, 2, 3, 4, 5, 6, 7, 8)));
            }

            if (path.EndsWith("/season/1", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref season1Requests);
                return Task.FromResult(JsonResponse(season1Updated
                    ? BuildSeasonJson(1, (1, "2026-12-01", 11), (2, "2026-12-02", 22), (3, "2026-12-03", 33))
                    : BuildSeasonJson(1, (1, "2026-12-01", 0), (2, "2026-12-02", 0), (3, "2026-12-03", 0))));
            }

            foreach (var latest in new[] { 4, 5, 6, 7, 8 })
            {
                if (path.EndsWith($"/season/{latest}", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonResponse(BuildSeasonJson(latest, (1, "2026-12-01", 1))));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var _cache = cache;

        // Warm both details and season-1 caches with stale zero-vote data.
        _ = await tmdb.GetShowDetailsAsync("506", CancellationToken.None);
        var warmedSeason1 = await tmdb.GetSeasonEpisodesAsync("506", 1, "US", "HBO", "running", CancellationToken.None);
        warmedSeason1!.Should().OnlyContain(e => !e.HasPostAirEvidence);
        season1Requests.Should().Be(1);

        season1Updated = true;
        var (_, releases) = SeedFollowedTmdbShow(
            db,
            userId,
            "506",
            now,
            (1, 1, "2026-12-01"),
            (1, 2, "2026-12-02"),
            (1, 3, "2026-12-03"));
        await db.SaveChangesAsync();

        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var verifier = new ReleaseVerificationService(db, CreateRegistry(tmdb), notifier, clock, NullLogger<ReleaseVerificationService>.Instance);

        var processed = await verifier.VerifyDueAsync(50, CancellationToken.None);
        processed.Should().Be(3);

        // Exactly one additional /season/1 request for all three episodes (total 2 including initial warmup).
        season1Requests.Should().Be(2);
        foreach (var r in releases)
        {
            (await db.EpisodeReleases.AsNoTracking().FirstAsync(x => x.Id == r.Id))
                .Status.Should().Be(ReleaseStatus.AiredConfirmed);
        }
    }

    [Fact]
    public async Task VerifyDueAsync_CancellationDuringOlderSeasonPrefetch_PropagatesOperationCanceledException()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();
        using var cts = new CancellationTokenSource();

        var (tmdb, cache) = CreateTmdbProvider((req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tv/507", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildMultiSeasonShowJson(507, 1, 2, 3, 4, 5, 6, 7)));
            }

            if (path.EndsWith("/season/1", StringComparison.Ordinal))
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
            }

            foreach (var latest in new[] { 3, 4, 5, 6, 7 })
            {
                if (path.EndsWith($"/season/{latest}", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonResponse(BuildSeasonJson(latest, (1, "2026-12-01", 1))));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var _cache = cache;

        var (_, releases) = SeedFollowedTmdbShow(db, userId, "507", now, (1, 1, "2026-12-01"));
        await db.SaveChangesAsync();

        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var verifier = new ReleaseVerificationService(db, CreateRegistry(tmdb), notifier, clock, NullLogger<ReleaseVerificationService>.Instance);

        await FluentActions.Awaiting(() => verifier.VerifyDueAsync(50, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        var persisted = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases[0].Id);
        persisted.Status.Should().Be(ReleaseStatus.Scheduled);
        persisted.LastVerifiedAt.Should().BeNull();
    }

    [Fact]
    public async Task TmdbProvider_MalformedPayloads_DoNotPoisonCacheOrMarkUnknown()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var returnMalformedShow = true;
        var returnMalformedSeason = true;
        var (tmdb, cache) = CreateTmdbProvider((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tv/508", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(returnMalformedShow
                    ? "{}"
                    : BuildMultiSeasonShowJson(508, 1, 2, 3, 4, 5, 6)));
            }

            if (path.EndsWith("/tv/508/season/1", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(returnMalformedSeason
                    ? """{"season_number":1}"""
                    : BuildSeasonJson(1, (1, "2026-12-01", 9))));
            }

            foreach (var latest in new[] { 2, 3, 4, 5, 6 })
            {
                if (path.EndsWith($"/season/{latest}", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonResponse(BuildSeasonJson(latest, (1, "2026-12-01", 3))));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var _cache = cache;

        var (_, releases) = SeedFollowedTmdbShow(db, userId, "508", now, (1, 1, "2026-12-01"));
        await db.SaveChangesAsync();

        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var verifier = new ReleaseVerificationService(db, CreateRegistry(tmdb), notifier, clock, NullLogger<ReleaseVerificationService>.Instance);

        // 1. Malformed /tv/508 ({}) must not mark releases Unknown or poison cache.
        var processed = await verifier.VerifyDueAsync(50, CancellationToken.None);
        processed.Should().Be(0);
        (await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases[0].Id))
            .Status.Should().Be(ReleaseStatus.Scheduled);

        // Recover /tv/508 while /season/1 returns malformed {}; non-bypass callers must not get cached poison either.
        returnMalformedShow = false;
        (await tmdb.GetShowDetailsAsync("508", CancellationToken.None)).Should().NotBeNull();
        await FluentActions.Awaiting(() => tmdb.GetSeasonEpisodesAsync("508", 1, "US", "HBO", "running", CancellationToken.None))
            .Should().ThrowAsync<ProviderUnavailableException>();

        returnMalformedSeason = false;
        var recoveredSeason = await tmdb.GetSeasonEpisodesAsync("508", 1, "US", "HBO", "running", CancellationToken.None);
        recoveredSeason.Should().ContainSingle(e => e.SeasonNumber == 1 && e.EpisodeNumber == 1 && e.HasPostAirEvidence);

        // Verification now succeeds cleanly on retry.
        processed = await verifier.VerifyDueAsync(50, CancellationToken.None);
        processed.Should().Be(1);
        (await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == releases[0].Id))
            .Status.Should().Be(ReleaseStatus.AiredConfirmed);
    }

    [Fact]
    public async Task VerifyDueAsync_SpecialsAndNonUsOlderSeasonReschedule_UseMatchedCountryAndSeasonEndpoint()
    {
        await using var db = CreateInMemoryDb();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var userId = Guid.NewGuid();

        var (tmdb, cache) = CreateTmdbProvider((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tv/509", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(
                    """
                    {
                      "id": 509,
                      "name": "UK Anthology",
                      "status": "Returning Series",
                      "in_production": true,
                      "origin_country": ["GB"],
                      "genres": [],
                      "networks": [{"name": "BBC One"}],
                      "seasons": [
                        {"season_number":0,"name":"Specials"},
                        {"season_number":1,"name":"S1"},
                        {"season_number":2,"name":"S2"},
                        {"season_number":3,"name":"S3"},
                        {"season_number":4,"name":"S4"},
                        {"season_number":5,"name":"S5"},
                        {"season_number":6,"name":"S6"}
                      ]
                    }
                    """));
            }

            if (path.EndsWith("/season/0", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildSeasonJson(0, (1, "2026-12-01", 15))));
            }
            if (path.EndsWith("/season/1", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(BuildSeasonJson(1, (1, "2026-12-20", 0))));
            }

            foreach (var latest in new[] { 2, 3, 4, 5, 6 })
            {
                if (path.EndsWith($"/season/{latest}", StringComparison.Ordinal))
                {
                    return Task.FromResult(JsonResponse(BuildSeasonJson(latest, (1, "2026-12-01", 1))));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var _cache = cache;

        var show = new Show
        {
            Title = "UK Anthology",
            ShowType = ShowType.Tv,
            OriginCountry = "GB",
            CreatedAt = now.AddYears(-3),
            UpdatedAt = now.AddDays(-5),
        };
        show.AddExternalId(ProviderKind.Tmdb, "509");

        var s0 = new Season { ShowId = show.Id, SeasonNumber = 0, Name = "Specials" };
        var ep0 = new Episode { ShowId = show.Id, SeasonId = s0.Id, SeasonNumber = 0, EpisodeNumber = 1, Name = "Special 1", Runtime = 60 };
        var rel0 = EpisodeRelease.Create(ep0.Id, "GB", new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero), false, ProviderKind.Tmdb, Confidence.Low, now.AddDays(-5));
        ep0.Releases.Add(rel0);

        var s1 = new Season { ShowId = show.Id, SeasonNumber = 1, Name = "Season 1" };
        var ep1 = new Episode { ShowId = show.Id, SeasonId = s1.Id, SeasonNumber = 1, EpisodeNumber = 1, Name = "Ep 1", Runtime = 50 };
        var rel1 = EpisodeRelease.Create(ep1.Id, "GB", new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero), false, ProviderKind.Tmdb, Confidence.Low, now.AddDays(-5));
        ep1.Releases.Add(rel1);

        show.Seasons.AddRange([s0, s1]);
        show.Episodes.AddRange([ep0, ep1]);
        db.Shows.Add(show);
        db.UserShows.Add(new UserShow { UserId = userId, ShowId = show.Id, TrackingStatus = TrackingStatus.Watching, AddedAt = now.AddDays(-10) });
        await db.SaveChangesAsync();

        var notifier = new ReleaseEventNotifier(db, new UserContextLoader(db), clock, NullLogger<ReleaseEventNotifier>.Instance);
        var verifier = new ReleaseVerificationService(db, CreateRegistry(tmdb), notifier, clock, NullLogger<ReleaseVerificationService>.Instance);

        var processed = await verifier.VerifyDueAsync(50, CancellationToken.None);
        processed.Should().Be(2);

        var special = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == rel0.Id);
        var rescheduled = await db.EpisodeReleases.AsNoTracking().FirstAsync(r => r.Id == rel1.Id);
        special.Status.Should().Be(ReleaseStatus.AiredConfirmed);
        rescheduled.Status.Should().Be(ReleaseStatus.Delayed);
        rescheduled.ScheduledAtUtc.Should().Be(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
    }

    private sealed class ScriptedHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
