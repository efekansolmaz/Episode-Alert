using System.Security.Cryptography;
using System.Text;
using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Users;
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

public sealed class AuthChangePasswordUnitTests
{
    [Fact]
    public async Task ChangePasswordAsync_OnSuccess_RevokesAllUserTokens_IssuesNewFamily_AndLeavesOtherUsersUntouched()
    {
        var now = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        var user = CreateUser("user@example.com", "Primary User", now.AddDays(-10));
        var otherUser = CreateUser("other@example.com", "Other User", now.AddDays(-10));

        await using var db = CreateDb();
        var familyA = Guid.NewGuid();
        var familyB = Guid.NewGuid();
        var priorRevokedAt = now.AddHours(-2);

        var activeTokenA = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = "HASH_A",
            FamilyId = familyA,
            CreatedAt = now.AddDays(-2),
            ExpiresAt = now.AddDays(28),
        };
        var activeTokenB = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = "HASH_B",
            FamilyId = familyB,
            CreatedAt = now.AddDays(-1),
            ExpiresAt = now.AddDays(29),
        };
        var alreadyRevokedToken = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = "HASH_OLD_REVOKED",
            FamilyId = familyA,
            CreatedAt = now.AddDays(-3),
            ExpiresAt = now.AddDays(27),
            RevokedAt = priorRevokedAt,
        };
        var otherUserToken = new RefreshToken
        {
            UserId = otherUser.Id,
            TokenHash = "HASH_OTHER",
            FamilyId = Guid.NewGuid(),
            CreatedAt = now.AddDays(-1),
            ExpiresAt = now.AddDays(29),
        };

        db.RefreshTokens.AddRange(activeTokenA, activeTokenB, alreadyRevokedToken, otherUserToken);
        await db.SaveChangesAsync();

        var userManager = CreateUserManagerMock();
        userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        userManager.ChangePasswordAsync(user, "OldPass123", "NewPass456").Returns(IdentityResult.Success);

        var sut = CreateAuthService(userManager, db, now);
        var client = new ClientInfo("127.0.0.1", "EpisodeAlertTest/1.0");

        var (refreshToken, refreshExpiresAt) = await sut.ChangePasswordAsync(
            user.Id,
            new ChangePasswordRequest("OldPass123", "NewPass456"),
            client,
            CancellationToken.None);

        refreshToken.Should().NotBeNullOrWhiteSpace();
        refreshExpiresAt.Should().Be(now.AddDays(30));

        var userTokens = await db.RefreshTokens.AsNoTracking()
            .Where(t => t.UserId == user.Id)
            .ToListAsync();

        userTokens.Should().HaveCount(4);
        userTokens.Single(t => t.Id == activeTokenA.Id).RevokedAt.Should().Be(now);
        userTokens.Single(t => t.Id == activeTokenB.Id).RevokedAt.Should().Be(now);
        userTokens.Single(t => t.Id == alreadyRevokedToken.Id).RevokedAt.Should().Be(priorRevokedAt);

        var newToken = userTokens.Single(t => t.RevokedAt is null);
        var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken)));
        newToken.TokenHash.Should().Be(expectedHash);
        newToken.FamilyId.Should().NotBe(familyA).And.NotBe(familyB);
        newToken.CreatedAt.Should().Be(now);
        newToken.ExpiresAt.Should().Be(refreshExpiresAt);
        newToken.CreatedByIp.Should().Be("127.0.0.1");
        newToken.UserAgent.Should().Be("EpisodeAlertTest/1.0");

        var persistedOther = await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.Id == otherUserToken.Id);
        persistedOther.RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task ChangePasswordAsync_WhenCurrentPasswordIsWrong_ThrowsValidationAndDoesNotRevokeTokens()
    {
        var now = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        var user = CreateUser("user@example.com", "Primary User", now.AddDays(-10));

        await using var db = CreateDb();
        var activeToken = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = "HASH_ACTIVE",
            FamilyId = Guid.NewGuid(),
            CreatedAt = now.AddDays(-1),
            ExpiresAt = now.AddDays(29),
        };
        db.RefreshTokens.Add(activeToken);
        await db.SaveChangesAsync();

        var userManager = CreateUserManagerMock();
        userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        userManager.ChangePasswordAsync(user, "WrongPass1", "NewPass456")
            .Returns(IdentityResult.Failed(new IdentityError { Code = "PasswordMismatch", Description = "Incorrect password." }));

        var sut = CreateAuthService(userManager, db, now);

        var act = () => sut.ChangePasswordAsync(
            user.Id,
            new ChangePasswordRequest("WrongPass1", "NewPass456"),
            new ClientInfo("127.0.0.1", "EpisodeAlertTest/1.0"),
            CancellationToken.None);

        var ex = (await act.Should().ThrowAsync<AppValidationException>()).Which;
        ex.Errors.Should().ContainKey("currentPassword");

        var tokens = await db.RefreshTokens.AsNoTracking().Where(t => t.UserId == user.Id).ToListAsync();
        tokens.Should().ContainSingle();
        tokens[0].Id.Should().Be(activeToken.Id);
        tokens[0].RevokedAt.Should().BeNull();
    }

    [Fact]
    public async Task ChangePasswordAsync_WhenNewPasswordFailsPolicy_ThrowsValidationAndDoesNotRevokeTokens()
    {
        var now = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
        var user = CreateUser("user@example.com", "Primary User", now.AddDays(-10));

        await using var db = CreateDb();
        var activeToken = new RefreshToken
        {
            UserId = user.Id,
            TokenHash = "HASH_ACTIVE",
            FamilyId = Guid.NewGuid(),
            CreatedAt = now.AddDays(-1),
            ExpiresAt = now.AddDays(29),
        };
        db.RefreshTokens.Add(activeToken);
        await db.SaveChangesAsync();

        var userManager = CreateUserManagerMock();
        userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        userManager.ChangePasswordAsync(user, "OldPass123", "weak")
            .Returns(IdentityResult.Failed(new IdentityError { Code = "PasswordTooShort", Description = "Passwords must be at least 8 characters." }));

        var sut = CreateAuthService(userManager, db, now);

        var act = () => sut.ChangePasswordAsync(
            user.Id,
            new ChangePasswordRequest("OldPass123", "weak"),
            new ClientInfo("127.0.0.1", "EpisodeAlertTest/1.0"),
            CancellationToken.None);

        var ex = (await act.Should().ThrowAsync<AppValidationException>()).Which;
        ex.Errors.Should().ContainKey("newPassword");

        var tokens = await db.RefreshTokens.AsNoTracking().Where(t => t.UserId == user.Id).ToListAsync();
        tokens.Should().ContainSingle();
        tokens[0].Id.Should().Be(activeToken.Id);
        tokens[0].RevokedAt.Should().BeNull();
    }

    private static AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"auth-change-pwd-{Guid.NewGuid():N}")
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
