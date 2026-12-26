using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using EpisodeAlert.Infrastructure.Providers.Fixtures;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace EpisodeAlert.UnitTests;

public sealed class Prod018FixtureProvidersUnitTests
{
    [Fact]
    public async Task FixtureTmdbProvider_AvailableWatchProviders_IncludesVerifiedPrimeEquivalencePerRegion()
    {
        var provider = new FixtureTmdbProvider();

        var us = await provider.GetAvailableWatchProvidersAsync("US", CancellationToken.None);
        var tr = await provider.GetAvailableWatchProvidersAsync("TR", CancellationToken.None);
        var gb = await provider.GetAvailableWatchProvidersAsync("GB", CancellationToken.None);

        us.Select(p => p.TmdbProviderId).Should().Contain([8, 15, 337, 283, 9]);
        us.Should().ContainSingle(p => p.TmdbProviderId == 9 && p.Name == "Amazon Prime Video");

        tr.Select(p => p.TmdbProviderId).Should().Contain([8, 337, 341, 283, 119]);
        tr.Should().ContainSingle(p => p.TmdbProviderId == 119 && p.Name == "Amazon Prime Video");

        gb.Select(p => p.TmdbProviderId).Should().Contain([8, 337, 283, 119]);
    }

    [Fact]
    public async Task FixtureTmdbProvider_GetWatchProviders_CoversAllMonetizationTypes_Regions_AndFallback()
    {
        var provider = new FixtureTmdbProvider();

        var chronicles = await provider.GetWatchProvidersAsync("800001", CancellationToken.None);
        chronicles.Should().ContainSingle(a => a.CountryCode == "US" && a.TmdbProviderId == 8 && a.Type == AvailabilityType.Flatrate);
        chronicles.Should().ContainSingle(a => a.CountryCode == "US" && a.TmdbProviderId == 15 && a.Type == AvailabilityType.Rent);
        chronicles.Should().ContainSingle(a => a.CountryCode == "US" && a.TmdbProviderId == 9 && a.Type == AvailabilityType.Buy);
        chronicles.Should().ContainSingle(a => a.CountryCode == "US" && a.TmdbProviderId == 300 && a.Type == AvailabilityType.Free);
        chronicles.Should().ContainSingle(a => a.CountryCode == "US" && a.TmdbProviderId == 73 && a.Type == AvailabilityType.Ads);
        chronicles.Should().ContainSingle(a => a.CountryCode == "TR" && a.TmdbProviderId == 8 && a.Type == AvailabilityType.Flatrate);
        chronicles.Should().ContainSingle(a => a.CountryCode == "TR" && a.TmdbProviderId == 119 && a.Type == AvailabilityType.Flatrate);
        chronicles.Should().ContainSingle(a => a.CountryCode == "TR" && a.TmdbProviderId == 341 && a.Type == AvailabilityType.Rent);

        var horizon = await provider.GetWatchProvidersAsync("800002", CancellationToken.None);
        horizon.Should().ContainSingle(a => a.CountryCode == "US" && a.TmdbProviderId == 15 && a.Type == AvailabilityType.Flatrate);
        horizon.Should().ContainSingle(a => a.CountryCode == "TR" && a.TmdbProviderId == 337 && a.Type == AvailabilityType.Flatrate);

        var outpost = await provider.GetWatchProvidersAsync("800003", CancellationToken.None);
        outpost.Should().ContainSingle(a => a.CountryCode == "US" && a.TmdbProviderId == 337 && a.Type == AvailabilityType.Buy);
        outpost.Should().ContainSingle(a => a.CountryCode == "TR" && a.TmdbProviderId == 341 && a.Type == AvailabilityType.Rent);

        var anime = await provider.GetWatchProvidersAsync("800004", CancellationToken.None);
        anime.Should().ContainSingle(a => a.CountryCode == "US" && a.TmdbProviderId == 283 && a.Type == AvailabilityType.Flatrate);
        anime.Should().ContainSingle(a => a.CountryCode == "TR" && a.TmdbProviderId == 283 && a.Type == AvailabilityType.Flatrate);
        anime.Should().ContainSingle(a => a.CountryCode == "TR" && a.TmdbProviderId == 8 && a.Type == AvailabilityType.Flatrate);

        var unknown = await provider.GetWatchProvidersAsync("999999", CancellationToken.None);
        unknown.Should().BeEmpty();
    }

    [Fact]
    public async Task Matcher_DoesNotCollapseOrFalselyMatchSameNameProvidersWithMissingTmdbIds()
    {
        var userId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"prod018_fixture_unit_{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);

        var savedLocal = new StreamingPlatform { Name = "StreamX", NormalizedName = "streamx-a", TmdbProviderId = null };
        var distinctSameName = new StreamingPlatform { Name = "StreamX", NormalizedName = "streamx-b", TmdbProviderId = null };
        var savedTmdbOnly = new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix-tmdb", TmdbProviderId = 8 };
        var sameNameNoTmdb = new StreamingPlatform { Name = "Netflix", NormalizedName = "netflix-local", TmdbProviderId = null };

        db.StreamingPlatforms.AddRange(savedLocal, distinctSameName, savedTmdbOnly, sameNameNoTmdb);
        db.UserStreamingServices.AddRange(
            new UserStreamingService
            {
                UserId = userId,
                PlatformKey = $"local:{savedLocal.Id:D}",
                StreamingPlatformId = savedLocal.Id,
                TmdbProviderId = null,
                DisplayName = "StreamX",
                CreatedAt = now,
            },
            new UserStreamingService
            {
                UserId = userId,
                PlatformKey = "tmdb:8",
                StreamingPlatformId = null,
                TmdbProviderId = 8,
                DisplayName = "Netflix",
                CreatedAt = now,
            });
        await db.SaveChangesAsync();

        var matcher = new UserStreamingPlatformMatcher(db);
        var resolved = await matcher.ResolveSubscribedLocalPlatformIdsAsync(userId, CancellationToken.None);

        resolved.Should().BeEquivalentTo([savedLocal.Id, savedTmdbOnly.Id]);
        resolved.Should().NotContain([distinctSameName.Id, sameNameNoTmdb.Id]);
    }
}
