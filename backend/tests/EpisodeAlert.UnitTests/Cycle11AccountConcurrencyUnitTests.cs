using EpisodeAlert.Application.Common;
using EpisodeAlert.Application.Contracts;
using EpisodeAlert.Application.Features.Users;
using EpisodeAlert.Domain.Entities;
using EpisodeAlert.Infrastructure.Auth;
using EpisodeAlert.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;

namespace EpisodeAlert.UnitTests;

public sealed class Cycle11AccountConcurrencyUnitTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"c11-t31-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new AppDbContext(opts);
    }

    private static UserManager<ApplicationUser> CreateUserManagerMock()
    {
        var store = Substitute.For<IUserPasswordStore<ApplicationUser>>();
        return Substitute.For<UserManager<ApplicationUser>>(
            store, null!, null!, null!, null!, null!, null!, null!, null!);
    }

    private static AuthService CreateAuthService(UserManager<ApplicationUser> userManager, AppDbContext db, DateTimeOffset now)
    {
        var jwt = Options.Create(new JwtOptions
        {
            SigningKey = "cycle-11-task-3-1-unit-test-signing-key-32-chars",
        });
        var app = Options.Create(new AppOptions());
        var email = Substitute.For<IEmailSender>();
        return new AuthService(userManager, db, jwt, app, email, new FakeTimeProvider(now), NullLogger<AuthService>.Instance);
    }

    [Fact]
    public async Task AcquireUserRowLockAsync_OnInMemoryProvider_IsSafeNoOpReturningTrue()
    {
        await using var db = CreateInMemoryDb();
        (await db.AcquireUserRowLockAsync(Guid.NewGuid(), exclusive: false)).Should().BeTrue();
        (await db.AcquireUserRowLockAsync(Guid.NewGuid(), exclusive: true)).Should().BeTrue();
    }

    [Fact]
    public void IsForeignKeyViolation_ClassifiesPostgres23503Only()
    {
        using var db = CreateInMemoryDb();
        var fkEx = new DbUpdateException("fk", new PostgresException("fk violation", "ERROR", "ERROR", PostgresErrorCodes.ForeignKeyViolation));
        var uniqEx = new DbUpdateException("uniq", new PostgresException("unique violation", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation));
        var genericEx = new DbUpdateException("generic", new InvalidOperationException("other"));

        db.IsForeignKeyViolation(fkEx).Should().BeTrue();
        db.IsForeignKeyViolation(uniqEx).Should().BeFalse();
        db.IsForeignKeyViolation(genericEx).Should().BeFalse();
    }

    [Fact]
    public async Task LogoutAllAsync_WhenIdentityConcurrencyFailureOccurs_ThrowsConflictExceptionInsteadOf500()
    {
        var now = new DateTimeOffset(2026, 12, 15, 14, 0, 0, TimeSpan.Zero);
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            Email = "logoutall-race@example.com",
            UserName = "logoutall-race@example.com",
            DisplayName = "RaceUser",
            SecurityStamp = Guid.NewGuid().ToString("N"),
            CreatedAt = now,
            UpdatedAt = now,
        };
        await using var db = CreateInMemoryDb();
        var userManager = CreateUserManagerMock();
        userManager.FindByIdAsync(user.Id.ToString()).Returns(user);
        userManager.UpdateSecurityStampAsync(user).Returns(IdentityResult.Failed(new IdentityError
        {
            Code = "ConcurrencyFailure",
            Description = "Optimistic concurrency failure.",
        }));

        var sut = CreateAuthService(userManager, db, now);

        var act = () => sut.LogoutAllAsync(user.Id, CancellationToken.None);
        var ex = (await act.Should().ThrowAsync<ConflictException>()).Which;
        ex.Code.Should().Be("concurrency_conflict");
    }
}
