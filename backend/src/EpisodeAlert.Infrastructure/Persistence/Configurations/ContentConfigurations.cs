using EpisodeAlert.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace EpisodeAlert.Infrastructure.Persistence.Configurations;

public sealed class ShowConfiguration : IEntityTypeConfiguration<Show>
{
    public void Configure(EntityTypeBuilder<Show> b)
    {
        b.ToTable("shows");
        b.Property(x => x.Title).HasMaxLength(500).IsRequired();
        b.Property(x => x.OriginalTitle).HasMaxLength(500);
        b.Property(x => x.Overview).HasMaxLength(10_000);
        b.Property(x => x.PosterPath).HasMaxLength(1000);
        b.Property(x => x.BackdropPath).HasMaxLength(1000);
        b.Property(x => x.Status).HasMaxLength(32);
        b.Property(x => x.OriginalLanguage).HasMaxLength(16);
        b.Property(x => x.OriginCountry).HasMaxLength(2);
        b.Property(x => x.Network).HasMaxLength(200);
        b.PrimitiveCollection(x => x.Genres);
        b.HasIndex(x => x.Title).HasMethod("gin").HasOperators("gin_trgm_ops");
        b.HasIndex(x => x.ShowType);
        b.HasIndex(x => x.LastSyncedAt);
        b.HasMany(x => x.ExternalIds).WithOne(x => x.Show).HasForeignKey(x => x.ShowId).OnDelete(DeleteBehavior.Cascade);
        b.HasMany(x => x.Seasons).WithOne(x => x.Show).HasForeignKey(x => x.ShowId).OnDelete(DeleteBehavior.Cascade);
        b.HasMany(x => x.Episodes).WithOne(x => x.Show).HasForeignKey(x => x.ShowId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ShowExternalIdConfiguration : IEntityTypeConfiguration<ShowExternalId>
{
    public void Configure(EntityTypeBuilder<ShowExternalId> b)
    {
        b.ToTable("show_external_ids");
        b.Property(x => x.ExternalId).HasMaxLength(64).IsRequired();
        b.HasIndex(x => new { x.Provider, x.ExternalId }).IsUnique();
        b.HasIndex(x => x.ShowId);
    }
}

public sealed class SeasonConfiguration : IEntityTypeConfiguration<Season>
{
    public void Configure(EntityTypeBuilder<Season> b)
    {
        b.ToTable("seasons");
        b.Property(x => x.Name).HasMaxLength(500);
        b.Property(x => x.Overview).HasMaxLength(10_000);
        b.HasIndex(x => new { x.ShowId, x.SeasonNumber }).IsUnique();
        b.HasMany(x => x.Episodes).WithOne(x => x.Season).HasForeignKey(x => x.SeasonId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class EpisodeConfiguration : IEntityTypeConfiguration<Episode>
{
    public void Configure(EntityTypeBuilder<Episode> b)
    {
        b.ToTable("episodes");
        b.Property(x => x.Name).HasMaxLength(500);
        b.Property(x => x.Overview).HasMaxLength(10_000);
        b.HasIndex(x => new { x.ShowId, x.SeasonNumber, x.EpisodeNumber }).IsUnique();
        b.HasIndex(x => x.SeasonId);
        b.HasMany(x => x.Releases).WithOne(x => x.Episode).HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Cascade);
        b.HasMany(x => x.Observations).WithOne().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class EpisodeSourceObservationConfiguration : IEntityTypeConfiguration<EpisodeSourceObservation>
{
    public void Configure(EntityTypeBuilder<EpisodeSourceObservation> b)
    {
        b.ToTable("episode_source_observations");
        b.Property(x => x.SourceStatus).HasMaxLength(64);
        b.Property(x => x.RawDataReference).HasMaxLength(256);
        b.HasIndex(x => new { x.EpisodeId, x.Provider, x.ObservedAt }).IsDescending(false, false, true);
        b.HasIndex(x => x.ObservedAt);
    }
}

public sealed class EpisodeReleaseConfiguration : IEntityTypeConfiguration<EpisodeRelease>
{
    public void Configure(EntityTypeBuilder<EpisodeRelease> b)
    {
        b.ToTable("episode_releases", t => t.HasCheckConstraint("ck_episode_releases_country", "char_length(country_code) = 2"));
        b.Property(x => x.CountryCode).HasMaxLength(2).IsFixedLength().IsRequired();
        b.Property(x => x.Status);
        b.Property(x => x.Network).HasMaxLength(200);
        b.Property(x => x.VerificationNote).HasMaxLength(500);
        b.HasIndex(x => new { x.EpisodeId, x.CountryCode, x.Source }).IsUnique();
        b.HasIndex(x => new { x.CountryCode, x.ScheduledAtUtc });
        b.HasIndex(x => new { x.Status, x.ScheduledAtUtc });
        b.HasIndex(x => x.ScheduledAtUtc);
        b.HasIndex(x => new { x.LastVerifiedAt, x.ScheduledAtUtc })
            .HasDatabaseName("ix_episode_releases_verifiable_order")
            .HasFilter("status IN ('scheduled', 'delayed') AND source <> 'dev_seed'");
        b.HasIndex(x => new { x.EpisodeId, x.ScheduledAtUtc })
            .HasDatabaseName("ix_episode_releases_episode_scheduled");
        b.HasOne(x => x.StreamingPlatform).WithMany().HasForeignKey(x => x.StreamingPlatformId).OnDelete(DeleteBehavior.SetNull);
        b.Ignore(x => x.ReleaseDateUtc);
    }
}

public sealed class StreamingPlatformConfiguration : IEntityTypeConfiguration<StreamingPlatform>
{
    public void Configure(EntityTypeBuilder<StreamingPlatform> b)
    {
        b.ToTable("streaming_platforms");
        b.Property(x => x.Name).HasMaxLength(200).IsRequired();
        b.Property(x => x.NormalizedName).HasMaxLength(200).IsRequired();
        b.Property(x => x.LogoPath).HasMaxLength(1000);
        b.Property(x => x.WebsiteUrl).HasMaxLength(1000);
        b.HasIndex(x => x.NormalizedName).IsUnique();
        b.HasIndex(x => x.TmdbProviderId).IsUnique();
    }
}

public sealed class PlatformAvailabilityConfiguration : IEntityTypeConfiguration<PlatformAvailability>
{
    public void Configure(EntityTypeBuilder<PlatformAvailability> b)
    {
        b.ToTable("platform_availability");
        b.Property(x => x.CountryCode).HasMaxLength(2).IsFixedLength().IsRequired();
        b.HasIndex(x => new { x.ShowId, x.StreamingPlatformId, x.CountryCode, x.AvailabilityType }).IsUnique();
        b.HasIndex(x => new { x.CountryCode, x.StreamingPlatformId });
        b.HasIndex(x => new { x.ShowId, x.CountryCode })
            .HasDatabaseName("ix_platform_availability_show_country");
        b.HasIndex(x => new { x.ShowId, x.LastCheckedAt })
            .HasDatabaseName("ix_platform_availability_show_last_checked")
            .IsDescending(false, true);
        b.HasOne(x => x.StreamingPlatform).WithMany().HasForeignKey(x => x.StreamingPlatformId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne(x => x.Show).WithMany().HasForeignKey(x => x.ShowId).OnDelete(DeleteBehavior.Cascade);
    }
}
