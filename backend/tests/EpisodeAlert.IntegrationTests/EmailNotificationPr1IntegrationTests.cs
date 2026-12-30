using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EpisodeAlert.API.Common;
using EpisodeAlert.Application.Abstractions;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Notifications;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Domain.Enums;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EpisodeAlert.IntegrationTests;

public sealed class EmailNotificationPr1IntegrationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string PreviousMigrationId = "20261225171406_AddUserStreamingServices";
    private const string CurrentMigrationId = "20261229123000_AddEmailNotificationSupport";
    private const string Password = "Str0ngPass!23";

    private static readonly string[] ExpectedAddedColumns =
    [
        "email_consent_updated_at",
        "email_delivery_suppressed_at",
        "email_delivery_suppression_cleared_at",
        "email_delivery_suppression_reason",
        "email_failure_count",
        "email_last_accepted_message_created_at",
        "email_last_delivered_at",
        "email_last_permanent_failure_at",
        "email_unsubscribed_at",
    ];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new SnakeCaseEnumJsonConverterFactory() },
    };

    private void RequireRealPostgres()
    {
        postgres.ConnectionString.StartsWith("InMemory:", StringComparison.OrdinalIgnoreCase)
            .Should().BeFalse("PostgreSQL 17 container is required for PR 1 email notification integration tests.");
    }

    [Fact]
    public async Task Migration_UpPreservesExistingRows_EnforcesCheckConstraint_AndDownRevertsOnlyNewSchema()
    {
        var isolatedCs = await CreateIsolatedDatabaseAsync();
        try
        {
            await using var db = CreateDbContext(isolatedCs);
            var migrator = db.Database.GetInfrastructure().GetRequiredService<IMigrator>();

            // 1. Start at previous migration and insert pre-existing user + notification_preferences row.
            await migrator.MigrateAsync(PreviousMigrationId);
            var userId = Guid.CreateVersion7();
            var prefsId = Guid.CreateVersion7();
            var now = new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);

            await using (var conn = new NpgsqlConnection(isolatedCs))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO users (
                        id, display_name, created_at, updated_at, user_name, normalized_user_name,
                        email, normalized_email, email_confirmed, security_stamp, concurrency_stamp,
                        phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count
                    ) VALUES (
                        @uid, 'Legacy User', @now, @now, 'legacy@example.com', 'LEGACY@EXAMPLE.COM',
                        'legacy@example.com', 'LEGACY@EXAMPLE.COM', FALSE, 'stamp', 'conc',
                        FALSE, FALSE, TRUE, 0
                    );
                    INSERT INTO notification_preferences (
                        id, user_id, enabled, preferred_channels, aired_notifications_enabled, release_change_notifications_enabled
                    ) VALUES (
                        @pid, @uid, TRUE, ARRAY['in_app']::text[], TRUE, TRUE
                    );
                    """;
                cmd.Parameters.AddWithValue("uid", userId);
                cmd.Parameters.AddWithValue("pid", prefsId);
                cmd.Parameters.AddWithValue("now", now);
                await cmd.ExecuteNonQueryAsync();
            }

            // 2. Migrate Up to AddEmailNotificationSupport and verify model snapshot matches with zero pending changes.
            await migrator.MigrateAsync(CurrentMigrationId);
            db.Database.HasPendingModelChanges().Should().BeFalse();

            var columnsAfterUp = await QueryColumnsAsync(isolatedCs, "notification_preferences");
            columnsAfterUp.Should().Contain(ExpectedAddedColumns);

            var constraintsAfterUp = await QueryCheckConstraintsAsync(isolatedCs, "notification_preferences");
            constraintsAfterUp.Should().Contain("ck_notification_preferences_email_failure_count");

            // 3. Existing row preserved with exact defaults.
            var existing = await db.NotificationPreferences.AsNoTracking().SingleAsync(p => p.UserId == userId);
            existing.Id.Should().Be(prefsId);
            existing.Enabled.Should().BeTrue();
            existing.PreferredChannels.Should().Equal(NotificationChannel.InApp);
            existing.EmailFailureCount.Should().Be(0);
            existing.EmailUnsubscribedAt.Should().BeNull();
            existing.EmailConsentUpdatedAt.Should().BeNull();
            existing.EmailDeliverySuppressedAt.Should().BeNull();
            existing.EmailDeliverySuppressionReason.Should().BeNull();
            existing.EmailDeliverySuppressionClearedAt.Should().BeNull();
            existing.EmailLastPermanentFailureAt.Should().BeNull();
            existing.EmailLastAcceptedMessageCreatedAt.Should().BeNull();
            existing.EmailLastDeliveredAt.Should().BeNull();

            // 4. Check constraint rejects negative email_failure_count.
            await using (var conn = new NpgsqlConnection(isolatedCs))
            {
                await conn.OpenAsync();
                await using var badCmd = conn.CreateCommand();
                badCmd.CommandText = "UPDATE notification_preferences SET email_failure_count = -1 WHERE id = @pid";
                badCmd.Parameters.AddWithValue("pid", prefsId);
                var act = async () => await badCmd.ExecuteNonQueryAsync();
                (await act.Should().ThrowAsync<PostgresException>()).Which.ConstraintName
                    .Should().Be("ck_notification_preferences_email_failure_count");
            }

            // 5. Persist all 9 fields and NotificationChannel.Email round-trips cleanly.
            // Save A: initial bounce, acceptance, and unsubscribe (suppression-cleared still null).
            var tracked = await db.NotificationPreferences.SingleAsync(p => p.Id == prefsId);
            tracked.PreferredChannels = [NotificationChannel.InApp, NotificationChannel.Email];
            tracked.RecordEmailConsentUpdated(now);
            tracked.RecordRecipientPermanentBounce(now.AddMinutes(5), 1, now.AddMinutes(6));
            tracked.RecordEmailAccepted(now.AddMinutes(7), now.AddMinutes(8));
            tracked.MarkEmailUnsubscribed(now.AddMinutes(9));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var reloaded = await db.NotificationPreferences.AsNoTracking().SingleAsync(p => p.Id == prefsId);
            reloaded.PreferredChannels.Should().Equal(NotificationChannel.InApp, NotificationChannel.Email);
            reloaded.EmailFailureCount.Should().Be(1);
            reloaded.EmailDeliverySuppressedAt.Should().Be(now.AddMinutes(6));
            reloaded.EmailDeliverySuppressionReason.Should().Be(NotificationPreferences.ReasonPermanentBounce);
            reloaded.EmailDeliverySuppressionClearedAt.Should().BeNull();
            reloaded.EmailLastPermanentFailureAt.Should().Be(now.AddMinutes(5));
            reloaded.EmailLastAcceptedMessageCreatedAt.Should().Be(now.AddMinutes(7));
            reloaded.EmailLastDeliveredAt.Should().Be(now.AddMinutes(8));
            reloaded.EmailUnsubscribedAt.Should().Be(now.AddMinutes(9));
            reloaded.EmailConsentUpdatedAt.Should().Be(now.AddMinutes(9));

            // Save B: explicitly clear delivery suppression; timestamp persists in UTC and stays distinct from consent/unsubscribe.
            var clearedAt = now.AddMinutes(12);
            var trackedAfterUnsub = await db.NotificationPreferences.SingleAsync(p => p.Id == prefsId);
            trackedAfterUnsub.ClearEmailDeliverySuppression(clearedAt);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var reloadedCleared = await db.NotificationPreferences.AsNoTracking().SingleAsync(p => p.Id == prefsId);
            reloadedCleared.PreferredChannels.Should().Equal(NotificationChannel.InApp, NotificationChannel.Email);
            reloadedCleared.EmailFailureCount.Should().Be(0);
            reloadedCleared.EmailDeliverySuppressedAt.Should().BeNull();
            reloadedCleared.EmailDeliverySuppressionReason.Should().BeNull();
            reloadedCleared.EmailDeliverySuppressionClearedAt.Should().Be(clearedAt);
            reloadedCleared.EmailDeliverySuppressionClearedAt!.Value.Offset.Should().Be(TimeSpan.Zero);
            reloadedCleared.EmailUnsubscribedAt.Should().Be(now.AddMinutes(9));
            reloadedCleared.EmailUnsubscribedAt!.Value.Offset.Should().Be(TimeSpan.Zero);
            reloadedCleared.EmailConsentUpdatedAt.Should().Be(now.AddMinutes(9));
            reloadedCleared.EmailConsentUpdatedAt!.Value.Offset.Should().Be(TimeSpan.Zero);
            reloadedCleared.EmailLastPermanentFailureAt.Should().Be(now.AddMinutes(5));
            reloadedCleared.EmailLastPermanentFailureAt!.Value.Offset.Should().Be(TimeSpan.Zero);
            reloadedCleared.EmailLastAcceptedMessageCreatedAt.Should().Be(now.AddMinutes(7));
            reloadedCleared.EmailLastAcceptedMessageCreatedAt!.Value.Offset.Should().Be(TimeSpan.Zero);
            reloadedCleared.EmailLastDeliveredAt.Should().Be(now.AddMinutes(8));
            reloadedCleared.EmailLastDeliveredAt!.Value.Offset.Should().Be(TimeSpan.Zero);

            // Save C: post-clear permanent bounce populates all 9 fields simultaneously with exact UTC persistence.
            var trackedAfterClear = await db.NotificationPreferences.SingleAsync(p => p.Id == prefsId);
            trackedAfterClear.RecordRecipientPermanentBounce(now.AddMinutes(15), 1, now.AddMinutes(16));
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var reloadedAllNonNull = await db.NotificationPreferences.AsNoTracking().SingleAsync(p => p.Id == prefsId);
            reloadedAllNonNull.PreferredChannels.Should().Equal(NotificationChannel.InApp, NotificationChannel.Email);
            reloadedAllNonNull.EmailFailureCount.Should().Be(1);
            reloadedAllNonNull.EmailDeliverySuppressedAt.Should().Be(now.AddMinutes(16));
            reloadedAllNonNull.EmailDeliverySuppressedAt!.Value.Offset.Should().Be(TimeSpan.Zero);
            reloadedAllNonNull.EmailDeliverySuppressionReason.Should().Be(NotificationPreferences.ReasonPermanentBounce);
            reloadedAllNonNull.EmailDeliverySuppressionClearedAt.Should().Be(clearedAt);
            reloadedAllNonNull.EmailDeliverySuppressionClearedAt!.Value.Offset.Should().Be(TimeSpan.Zero);
            reloadedAllNonNull.EmailLastPermanentFailureAt.Should().Be(now.AddMinutes(15));
            reloadedAllNonNull.EmailLastPermanentFailureAt!.Value.Offset.Should().Be(TimeSpan.Zero);
            reloadedAllNonNull.EmailLastAcceptedMessageCreatedAt.Should().Be(now.AddMinutes(7));
            reloadedAllNonNull.EmailLastAcceptedMessageCreatedAt!.Value.Offset.Should().Be(TimeSpan.Zero);
            reloadedAllNonNull.EmailLastDeliveredAt.Should().Be(now.AddMinutes(8));
            reloadedAllNonNull.EmailLastDeliveredAt!.Value.Offset.Should().Be(TimeSpan.Zero);
            reloadedAllNonNull.EmailUnsubscribedAt.Should().Be(now.AddMinutes(9));
            reloadedAllNonNull.EmailUnsubscribedAt!.Value.Offset.Should().Be(TimeSpan.Zero);
            reloadedAllNonNull.EmailConsentUpdatedAt.Should().Be(now.AddMinutes(9));
            reloadedAllNonNull.EmailConsentUpdatedAt!.Value.Offset.Should().Be(TimeSpan.Zero);

            // 6. Verify UserInfo.EmailConfirmed projection maps false then true.
            var infoBefore = await db.UserInfos.SingleAsync(u => u.Id == userId);
            infoBefore.EmailConfirmed.Should().BeFalse();

            await db.Users.Where(u => u.Id == userId)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, true));
            var infoAfter = await db.UserInfos.SingleAsync(u => u.Id == userId);
            infoAfter.EmailConfirmed.Should().BeTrue();

            // 7. Migrate Down cleanly removes ONLY the check constraint and 9 columns; row survives.
            await migrator.MigrateAsync(PreviousMigrationId);
            var columnsAfterDown = await QueryColumnsAsync(isolatedCs, "notification_preferences");
            columnsAfterDown.Should().NotContain(ExpectedAddedColumns);
            columnsAfterDown.Should().Contain(["id", "user_id", "enabled", "preferred_channels"]);

            var constraintsAfterDown = await QueryCheckConstraintsAsync(isolatedCs, "notification_preferences");
            constraintsAfterDown.Should().NotContain("ck_notification_preferences_email_failure_count");

            await using (var conn = new NpgsqlConnection(isolatedCs))
            {
                await conn.OpenAsync();
                await using var countCmd = conn.CreateCommand();
                countCmd.CommandText = "SELECT COUNT(*) FROM notification_preferences WHERE id = @pid";
                countCmd.Parameters.AddWithValue("pid", prefsId);
                ((long)(await countCmd.ExecuteScalarAsync())!).Should().Be(1);
            }

            // 8. Re-apply Up migration cleanly.
            await migrator.MigrateAsync(CurrentMigrationId);
            (await QueryColumnsAsync(isolatedCs, "notification_preferences")).Should().Contain(ExpectedAddedColumns);
            db.Database.HasPendingModelChanges().Should().BeFalse();
        }
        finally
        {
            await DropIsolatedDatabaseAsync(isolatedCs);
        }
    }

    [Fact]
    public async Task ApiStartup_EmailConfirmed_ValidatorGuard_AndForgotPasswordIsolation()
    {
        RequireRealPostgres();
        var overrides = new Dictionary<string, string?>
        {
            ["Notifications:Email:Enabled"] = "false",
            ["Smtp:Host"] = "bad host!",
            ["Smtp:Port"] = "99999",
            ["Smtp:User"] = "only-user",
        };

        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, overrides);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        // Notification email config reports invalid cleanly without crashing startup or leaking values.
        using (var scope = factory.Services.CreateScope())
        {
            var cfg = scope.ServiceProvider.GetRequiredService<IEmailNotificationConfig>();
            cfg.Enabled.Should().BeFalse();
            cfg.ConfigurationStatus.Should().Be(SmtpConfigurationStatus.InvalidConfiguration);
            cfg.IsConfigured.Should().BeFalse();
            cfg.CanDeliver.Should().BeFalse();
            cfg.AvailabilityReason.Should().Be("feature_disabled");
        }

        // Register returns emailConfirmed: false.
        var email = $"pr1-{Guid.NewGuid():N}@example.com";
        var regResp = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(
            email, Password, "PR1 User", "en", "UTC", "US"), Json);
        regResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var auth = (await regResp.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        auth.User.EmailConfirmed.Should().BeFalse();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);

        // GET /api/users/me returns emailConfirmed: false.
        var profile = (await client.GetFromJsonAsync<UserProfileDto>("/api/users/me", Json))!;
        profile.EmailConfirmed.Should().BeFalse();

        // PR 3 unlocked "email" channel: in Testing environment (RequireVerifiedEmail=false),
        // saving Email rules and preferences succeeds safely even when SMTP is invalid and Enabled = false.
        var emailRuleResp = await client.PostAsJsonAsync("/api/notifications/rules",
            new ReminderRuleRequest(60, true, NotificationChannel.Email), Json);
        emailRuleResp.StatusCode.Should().Be(HttpStatusCode.Created);

        var emailPrefsResp = await client.PutAsJsonAsync("/api/notifications/preferences",
            new NotificationPreferencesDto(true, [NotificationChannel.InApp, NotificationChannel.Email], true, true, false, "22:00", "08:00"), Json);
        emailPrefsResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Existing InApp and WebPush channels remain accepted.
        var okRuleResp = await client.PostAsJsonAsync("/api/notifications/rules",
            new ReminderRuleRequest(120, true, NotificationChannel.WebPush), Json);
        okRuleResp.StatusCode.Should().Be(HttpStatusCode.Created);

        var okPrefsResp = await client.PutAsJsonAsync("/api/notifications/preferences",
            new NotificationPreferencesDto(true, [NotificationChannel.InApp, NotificationChannel.WebPush], true, true, false, "22:00", "08:00"), Json);
        okPrefsResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Existing password-reset endpoint remains unaffected by Notifications:Email:Enabled = false.
        var forgotResp = await client.PostAsJsonAsync("/api/auth/forgot-password", new ForgotPasswordRequest(email), Json);
        forgotResp.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task ApiStartup_DedicatedNotificationSmtp_InvalidDedicatedDoesNotFallbackOrAffectPasswordResetSmtp()
    {
        RequireRealPostgres();
        var overrides = new Dictionary<string, string?>
        {
            ["Smtp:Host"] = "smtp.legacy.example.com",
            ["Smtp:Port"] = "587",
            ["Smtp:User"] = "legacy-user",
            ["Smtp:Password"] = "legacy-pass",
            ["Smtp:From"] = "Legacy <legacy@example.com>",
            ["Notifications:Email:Enabled"] = "true",
            ["Notifications:Email:Smtp:Port"] = "invalid-port",
        };

        await using var factory = new EpisodeAlertApiFactory(postgres.ConnectionString, overrides);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        using (var scope = factory.Services.CreateScope())
        {
            var cfg = scope.ServiceProvider.GetRequiredService<IEmailNotificationConfig>();
            cfg.Enabled.Should().BeTrue();
            cfg.ConfigurationStatus.Should().Be(SmtpConfigurationStatus.InvalidConfiguration);
            cfg.IsConfigured.Should().BeFalse();
            cfg.CanDeliver.Should().BeFalse();
            cfg.AvailabilityReason.Should().Be("smtp_invalid_configuration");

            var authSmtp = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<EpisodeAlert.Infrastructure.Auth.SmtpOptions>>().Value;
            authSmtp.Host.Should().Be("smtp.legacy.example.com");
            authSmtp.Port.Should().Be(587);
            authSmtp.User.Should().Be("legacy-user");
            authSmtp.Password.Should().Be("legacy-pass");
        }

        // API started cleanly and password-reset remains responsive.
        var health = await client.GetAsync("/health/live");
        health.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<string> CreateIsolatedDatabaseAsync()
    {
        RequireRealPostgres();
        var dbName = $"ea_pr1_email_{Guid.NewGuid():N}";
        var adminBuilder = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "postgres" };
        await using (var conn = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE \"{dbName}\"";
            await cmd.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = dbName }.ConnectionString;
    }

    private async Task DropIsolatedDatabaseAsync(string connectionString)
    {
        var targetBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        var dbName = targetBuilder.Database;
        if (string.IsNullOrWhiteSpace(dbName) || !dbName.StartsWith("ea_pr1_email_", StringComparison.Ordinal))
        {
            return;
        }

        NpgsqlConnection.ClearPool(new NpgsqlConnection(connectionString));
        var adminBuilder = new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = "postgres" };
        await using var conn = new NpgsqlConnection(adminBuilder.ConnectionString);
        await conn.OpenAsync();
        await using (var terminateCmd = conn.CreateCommand())
        {
            terminateCmd.CommandText = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @db AND pid <> pg_backend_pid()";
            terminateCmd.Parameters.AddWithValue("db", dbName);
            await terminateCmd.ExecuteNonQueryAsync();
        }
        await using (var dropCmd = conn.CreateCommand())
        {
            dropCmd.CommandText = $"DROP DATABASE IF EXISTS \"{dbName}\"";
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    private static AppDbContext CreateDbContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history"))
            .UseSnakeCaseNamingConvention()
            .Options;
        return new AppDbContext(options);
    }

    private static async Task<List<string>> QueryColumnsAsync(string connectionString, string tableName)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT column_name
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = @table
            ORDER BY column_name
            """;
        cmd.Parameters.AddWithValue("table", tableName);
        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(reader.GetString(0));
        }
        return list;
    }

    private static async Task<List<string>> QueryCheckConstraintsAsync(string connectionString, string tableName)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT con.conname
            FROM pg_constraint con
            INNER JOIN pg_class rel ON rel.oid = con.conrelid
            INNER JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
            WHERE nsp.nspname = 'public' AND rel.relname = @table AND con.contype = 'c'
            ORDER BY con.conname
            """;
        cmd.Parameters.AddWithValue("table", tableName);
        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            list.Add(reader.GetString(0));
        }
        return list;
    }
}
