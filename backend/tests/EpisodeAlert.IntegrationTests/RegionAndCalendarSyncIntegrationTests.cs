using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Enums;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;

namespace EpisodeAlert.IntegrationTests;

public sealed class RegionAndCalendarSyncIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    [Fact]
    public async Task GetMe_UpdatePreferences_And_UpdateRegions_KeepPrimaryRegionDefaultCountryAndCalendarSynchronized_OnPostgres()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, new Dictionary<string, string?>
        {
            ["RateLimiting:AuthPermitPerMinute"] = "100",
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var email = $"region-sync-{Guid.NewGuid():N}@example.com";
        var regRes = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(email, "Str0ngPass!23", "Region User", "en", "UTC", "US"),
            Json);
        regRes.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await regRes.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        // 1. GET /api/users/me works cleanly against real PostgreSQL 17.
        var meRes = await client.GetAsync("/api/users/me");
        meRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var me = (await meRes.Content.ReadFromJsonAsync<UserProfileDto>(Json))!;
        me.Preferences.DefaultCountryCode.Should().Be("US");
        me.Regions.Should().ContainSingle(r => r.CountryCode == "US" && r.IsPrimary);

        // 2. Updating Primary region via PUT /api/users/me/regions updates DefaultCountryCode and GET /api/calendar default country.
        var updateRegionsRes = await client.PutAsJsonAsync(
            "/api/users/me/regions",
            new UpdateRegionsRequest("TR", ["GB"]),
            Json);
        updateRegionsRes.StatusCode.Should().Be(HttpStatusCode.OK);

        var meAfterRegions = (await client.GetFromJsonAsync<UserProfileDto>("/api/users/me", Json))!;
        meAfterRegions.Preferences.DefaultCountryCode.Should().Be("TR");
        meAfterRegions.Regions.Should().ContainSingle(r => r.IsPrimary && r.CountryCode == "TR");
        meAfterRegions.Regions.Should().ContainSingle(r => !r.IsPrimary && r.CountryCode == "GB");

        var calAfterRegions = (await client.GetFromJsonAsync<CalendarResponse>("/api/calendar", Json))!;
        calAfterRegions.Country.Should().Be("TR");

        // 3. Updating DefaultCountryCode via PUT /api/users/me/preferences promotes that country as Primary region
        //    (without violating partial unique index ix_user_regions_user_id_primary) and updates calendar default.
        var updatePrefsRes = await client.PutAsJsonAsync(
            "/api/users/me/preferences",
            new PreferencesDto("en", "Europe/Berlin", "DE", ThemePreference.Light, false, "22:00", "08:00"),
            Json);
        updatePrefsRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var updatedProfile = (await updatePrefsRes.Content.ReadFromJsonAsync<UserProfileDto>(Json))!;

        updatedProfile.Preferences.DefaultCountryCode.Should().Be("DE");
        updatedProfile.Preferences.TimeZone.Should().Be("Europe/Berlin");
        updatedProfile.Regions.Should().ContainSingle(r => r.IsPrimary && r.CountryCode == "DE");
        updatedProfile.Regions.Should().Contain(r => !r.IsPrimary && r.CountryCode == "TR");
        updatedProfile.Regions.Should().Contain(r => !r.IsPrimary && r.CountryCode == "GB");

        // Promoting an existing non-primary region ("GB") also demotes "DE" cleanly without unique index collision.
        var promoteExistingRes = await client.PutAsJsonAsync(
            "/api/users/me/preferences",
            new PreferencesDto("en", "UTC", "GB", ThemePreference.Light, false, "22:00", "08:00"),
            Json);
        promoteExistingRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var promotedProfile = (await promoteExistingRes.Content.ReadFromJsonAsync<UserProfileDto>(Json))!;
        promotedProfile.Regions.Should().ContainSingle(r => r.IsPrimary && r.CountryCode == "GB");

        var calAfterPromote = (await client.GetFromJsonAsync<CalendarResponse>("/api/calendar", Json))!;
        calAfterPromote.Country.Should().Be("GB");
        calAfterPromote.TimeZone.Should().Be("UTC");
    }
}
