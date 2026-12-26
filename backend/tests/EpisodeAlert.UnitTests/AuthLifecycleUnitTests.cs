using System.Security.Cryptography;
using System.Text;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace EpisodeAlert.UnitTests;

public sealed class AuthLifecycleUnitTests
{
    [Fact]
    public async Task DeleteAccountAsync_WrongPassword_ThrowsValidation_AndLeavesUserAndTokensIntact()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var user = CreateUser("del@example.com", "DeleteTarget", now);
        await using var db = CreateDb();
        var token = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = Hash("raw-token"),
            FamilyId = Guid.NewGuid(),
            CreatedAt = now.AddHours(-1),
            ExpiresAt = now.AddDays(30),
        };
        db.RefreshTokens.Add(token);
        await db.SaveChangesAsync();

        var userManager = CreateUserManagerMock();
        userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        userManager.CheckPasswordAsync(user, "WrongPassword!").Returns(false);

        var sut = CreateAuthService(userManager, db, now);

        var act = () => sut.DeleteAccountAsync(user.Id, "WrongPassword!", CancellationToken.None);
        var ex = (await act.Should().ThrowAsync<AppValidationException>()).Which;
        ex.Errors.Should().ContainKey("currentPassword");

        await userManager.DidNotReceive().DeleteAsync(Arg.Any<ApplicationUser>());
        var stored = await db.RefreshTokens.AsNoTracking().SingleAsync();
        stored.RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task UpdateDisplayNameAsync_WhenIdentityUpdateFails_ThrowsAppValidationException()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var user = CreateUser("name@example.com", "OldName", now);
        await using var db = CreateDb();

        var userManager = CreateUserManagerMock();
        userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        userManager.UpdateAsync(user).Returns(IdentityResult.Failed(new IdentityError
        {
            Code = "ConcurrencyFailure",
            Description = "Optimistic concurrency failure.",
        }));

        var sut = CreateAuthService(userManager, db, now);

        var act = () => sut.UpdateDisplayNameAsync(user.Id, "NewName", CancellationToken.None);
        var ex = (await act.Should().ThrowAsync<AppValidationException>()).Which;
        ex.Errors.Should().ContainKey("displayName");
        ex.Errors["displayName"].Should().Contain("Optimistic concurrency failure.");
    }

    [Fact]
    public async Task GetActiveSessionsAsync_MarksCurrentByCookieHash_ExcludesRevokedAndExpired_AndHidesHashes()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var userId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        var currentFamily = Guid.NewGuid();
        var secondaryFamily = Guid.NewGuid();
        var rawCurrentToken = "secret-raw-cookie-token";

        await using var db = CreateDb();
        db.RefreshTokens.AddRange(
            new RefreshToken
            {
                UserId = userId,
                TokenHash = Hash(rawCurrentToken),
                FamilyId = currentFamily,
                CreatedAt = now.AddDays(-2),
                ExpiresAt = now.AddDays(28),
                CreatedByIp = "203.0.113.10",
                UserAgent = "Mozilla/5.0 Chrome",
            },
            new RefreshToken
            {
                UserId = userId,
                TokenHash = Hash("secondary-token"),
                FamilyId = secondaryFamily,
                CreatedAt = now.AddDays(-1),
                ExpiresAt = now.AddDays(29),
                CreatedByIp = "198.51.100.2",
                UserAgent = "Mozilla/5.0 Firefox",
            },
            new RefreshToken
            {
                UserId = userId,
                TokenHash = Hash("revoked-token"),
                FamilyId = Guid.NewGuid(),
                CreatedAt = now.AddDays(-3),
                ExpiresAt = now.AddDays(27),
                RevokedAt = now.AddHours(-5),
                CreatedByIp = "192.0.2.1",
            },
            new RefreshToken
            {
                UserId = userId,
                TokenHash = Hash("expired-token"),
                FamilyId = Guid.NewGuid(),
                CreatedAt = now.AddDays(-35),
                ExpiresAt = now.AddMinutes(-1),
            },
            new RefreshToken
            {
                UserId = otherUserId,
                TokenHash = Hash("other-user-token"),
                FamilyId = Guid.NewGuid(),
                CreatedAt = now,
                ExpiresAt = now.AddDays(30),
            });
        await db.SaveChangesAsync();

        var sut = CreateAuthService(CreateUserManagerMock(), db, now);

        var sessions = await sut.GetActiveSessionsAsync(userId, rawCurrentToken, CancellationToken.None);

        sessions.Should().HaveCount(2);
        sessions[0].FamilyId.Should().Be(currentFamily);
        sessions[0].IsCurrent.Should().BeTrue();
        sessions[0].UserAgent.Should().Be("Mozilla/5.0 Chrome");
        sessions[0].CreatedByIp.Should().Be("203.0.113.10");

        sessions[1].FamilyId.Should().Be(secondaryFamily);
        sessions[1].IsCurrent.Should().BeFalse();
    }

    [Fact]
    public async Task RevokeSessionAsync_EnforcesOwnershipIdor_AndDetectsCurrentCookie()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var owner = Guid.NewGuid();
        var otherUser = Guid.NewGuid();
        var currentFamily = Guid.NewGuid();
        var remoteFamily = Guid.NewGuid();
        var otherUserFamily = Guid.NewGuid();
        var rawCurrent = "current-secret";

        await using var db = CreateDb();
        db.RefreshTokens.AddRange(
            new RefreshToken
            {
                UserId = owner,
                TokenHash = Hash(rawCurrent),
                FamilyId = currentFamily,
                CreatedAt = now.AddHours(-2),
                ExpiresAt = now.AddDays(10),
            },
            new RefreshToken
            {
                UserId = owner,
                TokenHash = Hash("remote-secret"),
                FamilyId = remoteFamily,
                CreatedAt = now.AddHours(-1),
                ExpiresAt = now.AddDays(10),
            },
            new RefreshToken
            {
                UserId = otherUser,
                TokenHash = Hash("someone-else"),
                FamilyId = otherUserFamily,
                CreatedAt = now,
                ExpiresAt = now.AddDays(10),
            });
        await db.SaveChangesAsync();

        var sut = CreateAuthService(CreateUserManagerMock(), db, now);

        // Cross-user revocation must fail with NotFoundException (404 IDOR defense) and leave target untouched.
        await FluentActions.Invoking(() => sut.RevokeSessionAsync(owner, otherUserFamily, rawCurrent, CancellationToken.None))
            .Should().ThrowAsync<NotFoundException>();
        (await db.RefreshTokens.FirstAsync(t => t.FamilyId == otherUserFamily)).RevokedAt.Should().BeNull();

        // Revoking non-current session returns false and revokes only that family.
        var wasCurrent1 = await sut.RevokeSessionAsync(owner, remoteFamily, rawCurrent, CancellationToken.None);
        wasCurrent1.Should().BeFalse();
        (await db.RefreshTokens.FirstAsync(t => t.FamilyId == remoteFamily)).RevokedAt.Should().Be(now);
        (await db.RefreshTokens.FirstAsync(t => t.FamilyId == currentFamily)).RevokedAt.Should().BeNull();

        // Revoking current session returns true and revokes it.
        var wasCurrent2 = await sut.RevokeSessionAsync(owner, currentFamily, rawCurrent, CancellationToken.None);
        wasCurrent2.Should().BeTrue();
        (await db.RefreshTokens.FirstAsync(t => t.FamilyId == currentFamily)).RevokedAt.Should().Be(now);
    }

    private static string Hash(string raw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

    private static AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"auth-lifecycle-{Guid.NewGuid():N}")
            .Options);

    private static ApplicationUser CreateUser(string email, string displayName, DateTimeOffset createdAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            Email = email,
            UserName = email,
            DisplayName = displayName,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
        };

    private static UserManager<ApplicationUser> CreateUserManagerMock() =>
        Substitute.For<UserManager<ApplicationUser>>(
            Substitute.For<IUserStore<ApplicationUser>>(),
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null);

    private static AuthService CreateAuthService(UserManager<ApplicationUser> userManager, AppDbContext db, DateTimeOffset now) =>
        new(
            userManager,
            db,
            Options.Create(new JwtOptions
            {
                Issuer = "episodealert-test",
                Audience = "episodealert-test",
                SigningKey = new string('k', 48),
                AccessTokenMinutes = 15,
                RefreshTokenDays = 30,
            }),
            Options.Create(new AppOptions { PublicUrl = "http://localhost:8080" }),
            Substitute.For<IEmailSender>(),
            new FakeTimeProvider(now),
            NullLogger<AuthService>.Instance);
}
