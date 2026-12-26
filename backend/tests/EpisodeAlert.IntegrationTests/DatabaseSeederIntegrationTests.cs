using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace EpisodeAlert.IntegrationTests;

public sealed class DatabaseSeederIntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task SeedReferencePlatformsAsync_Seeds12PlatformsIdempotently_OnPostgres17()
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var db = CreateDirectDbContext();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync("TRUNCATE TABLE platform_availability, streaming_platforms CASCADE;");

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        var seeder = new DatabaseSeeder(
            db,
            Options.Create(new SeedOptions { DevData = false }),
            new StubHostEnvironment(Environments.Production),
            clock,
            NullLogger<DatabaseSeeder>.Instance);

        await seeder.SeedReferencePlatformsAsync(CancellationToken.None);
        await seeder.SeedReferencePlatformsAsync(CancellationToken.None);

        (await db.StreamingPlatforms.CountAsync()).Should().Be(12);
    }

    [Theory]
    [InlineData("Production", false)]
    [InlineData("Staging", false)]
    [InlineData("Development", true)]
    [InlineData("Testing", true)]
    [InlineData("E2E", true)]
    public async Task SeedAsync_AllowlistsDevDataOnlyInDevTestEnvironments(string environmentName, bool expectsDemoShows)
    {
        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString);
        await using var db = CreateDirectDbContext();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE platform_availability, episode_releases, episodes, seasons, show_external_ids, shows, streaming_platforms CASCADE;");

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        var seeder = new DatabaseSeeder(
            db,
            Options.Create(new SeedOptions { DevData = true }),
            new StubHostEnvironment(environmentName),
            clock,
            NullLogger<DatabaseSeeder>.Instance);

        await seeder.SeedAsync(CancellationToken.None);

        (await db.StreamingPlatforms.CountAsync()).Should().Be(12);
        var demoCount = await db.Shows.CountAsync(s => s.DataOrigin == DataOrigin.DevSeed);
        demoCount.Should().Be(expectsDemoShows ? 3 : 0);
    }

    private AppDbContext CreateDirectDbContext()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(postgres.ConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention()
            .Options;
        return new AppDbContext(opts);
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "EpisodeAlert.IntegrationTests";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
