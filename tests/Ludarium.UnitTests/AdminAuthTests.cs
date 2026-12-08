using Ludarium.Application;

namespace Ludarium.UnitTests;

/// <summary>Password policy, hashing, sessions and lockout of the administrator sign-in (ADR 0093).</summary>
public sealed class AdminAuthTests
{
    private const string Password = "four quiet grey herons";
    private static readonly CancellationToken None = CancellationToken.None;

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 12, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class MemoryStore : IAdminAuthStore
    {
        public string? Hash;
        public readonly List<AdminSession> Sessions = [];
        public readonly List<string> Events = [];
        public int Lookups;
        /// <summary>Runs after a lookup has read its row and before it answers: the window a revocation can land in.</summary>
        public Func<Task>? AfterFind;
        /// <summary>Runs after the password was verified and before the session is stored.</summary>
        public Action? BeforeCreate;

        public Task<string?> GetAdminPasswordHashAsync(CancellationToken ct) => Task.FromResult(Hash);
        public Task SetAdminPasswordAsync(string passwordHash, string actor, CancellationToken ct)
        {
            Hash = passwordHash; Sessions.Clear(); Events.Add("AdminPasswordSet");
            return Task.CompletedTask;
        }
        public Task<bool> CreateAdminSessionAsync(AdminSession session, string passwordHash, CancellationToken ct)
        {
            BeforeCreate?.Invoke();
            if (!string.Equals(Hash, passwordHash, StringComparison.Ordinal)) return Task.FromResult(false);
            Sessions.Add(session);
            return Task.FromResult(true);
        }
        public async Task<AdminSession?> FindAdminSessionAsync(string tokenHash, DateTimeOffset now, CancellationToken ct)
        {
            Lookups++;
            var found = Sessions.FirstOrDefault(session => session.TokenHash == tokenHash && session.ExpiresAt > now);
            if (AfterFind is { } hook) { AfterFind = null; await hook(); }
            return found;
        }
        public Task<IReadOnlyList<AdminSession>> ListAdminSessionsAsync(DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AdminSession>>(Sessions.Where(session => session.ExpiresAt > now).ToList());
        public Task<bool> DeleteAdminSessionAsync(string tokenHash, CancellationToken ct) =>
            Task.FromResult(Sessions.RemoveAll(session => session.TokenHash == tokenHash) > 0);
        public Task<int> DeleteAllAdminSessionsAsync(string actor, CancellationToken ct)
        {
            var count = Sessions.Count; Sessions.Clear(); Events.Add("AdminSessionsRevoked");
            return Task.FromResult(count);
        }
        public Task RecordAdminAuthEventAsync(string action, string actor, CancellationToken ct) { Events.Add(action); return Task.CompletedTask; }
    }

    private static (AdminAuthService Service, MemoryStore Store, ManualTime Time) Create(bool withPassword = true)
    {
        var store = new MemoryStore { Hash = withPassword ? AdminPasswordHasher.Hash(Password) : null };
        var time = new ManualTime();
        return (new AdminAuthService(store, time), store, time);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("elevenchars")]
    [InlineData("            ")]
    [InlineData("my-Password-2026")]
    [InlineData("ludarium-forever-1")]
    public void WeakOrPlaceholderPasswordsAreRefused(string? password) =>
        Assert.NotNull(AdminPasswordPolicy.Problem(password));

    [Fact]
    public void ATwelveCharacterPasswordIsAccepted() => Assert.Null(AdminPasswordPolicy.Problem("twelve-chars"));

    [Fact]
    public void APasswordLongerThanTheLimitIsRefused() =>
        Assert.NotNull(AdminPasswordPolicy.Problem(new string('k', AdminPasswordPolicy.MaximumLength + 1)));

    [Fact]
    public void AHashVerifiesItsOwnPasswordAndNoOther()
    {
        var hash = AdminPasswordHasher.Hash(Password);
        Assert.StartsWith("pbkdf2-sha256$600000$", hash, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, hash, StringComparison.Ordinal);
        Assert.True(AdminPasswordHasher.Verify(Password, hash));
        Assert.False(AdminPasswordHasher.Verify(Password + "x", hash));
    }

    [Fact]
    public void TheSamePasswordHashesDifferentlyEachTime() =>
        Assert.NotEqual(AdminPasswordHasher.Hash(Password), AdminPasswordHasher.Hash(Password));

    [Theory]
    [InlineData("")]
    [InlineData("not-a-hash")]
    [InlineData("pbkdf2-sha256$abc$AAAA$AAAA")]
    [InlineData("pbkdf2-sha256$600000$not base64$AAAA")]
    [InlineData("argon2id$600000$AAAA$AAAA")]
    public void AMalformedStoredHashVerifiesNothing(string stored) =>
        Assert.False(AdminPasswordHasher.Verify(Password, stored));

    [Fact]
    public void SessionTokensAreLongUniqueAndStoredOnlyAsAHash()
    {
        var first = AdminSessionToken.Create();
        var second = AdminSessionToken.Create();
        Assert.StartsWith(AdminSessionToken.Prefix, first, StringComparison.Ordinal);
        Assert.True(first.Length >= AdminSessionToken.Prefix.Length + 43);
        Assert.NotEqual(first, second);
        Assert.Equal(64, AdminSessionToken.Hash(first).Length);
        Assert.Equal(AdminSessionToken.Hash(first), AdminSessionToken.Hash(first));
        Assert.DoesNotContain(first[4..], AdminSessionToken.Hash(first), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAConfiguredPasswordNobodySignsIn()
    {
        var (service, store, _) = Create(withPassword: false);
        var result = await service.LoginAsync(Password, remember: false, None);
        Assert.Equal(AdminLoginOutcome.NotConfigured, result.Outcome);
        Assert.Null(result.Token);
        Assert.Empty(store.Sessions);
        Assert.False(await service.HasPasswordAsync(None));
    }

    [Fact]
    public async Task TheRightPasswordIssuesASessionThatAuthorizes()
    {
        var (service, store, _) = Create();
        var result = await service.LoginAsync(Password, remember: false, None);
        Assert.Equal(AdminLoginOutcome.Success, result.Outcome);
        Assert.NotNull(await service.AuthorizeSessionAsync(result.Token, None));
        Assert.Equal(AdminSessionToken.Hash(result.Token!), Assert.Single(store.Sessions).TokenHash);
        Assert.Contains("AdminLoginSucceeded", store.Events);
    }

    [Fact]
    public async Task AWrongPasswordIssuesNothing()
    {
        var (service, store, _) = Create();
        var result = await service.LoginAsync(Password + "?", remember: true, None);
        Assert.Equal(AdminLoginOutcome.WrongPassword, result.Outcome);
        Assert.Null(result.Token);
        Assert.Empty(store.Sessions);
    }

    [Fact]
    public async Task TenWrongPasswordsCloseLoginForFifteenMinutesEvenForTheRightOne()
    {
        var (service, store, time) = Create();
        for (var attempt = 0; attempt < AdminAuthService.FailuresBeforeLockout; attempt++)
            Assert.Equal(AdminLoginOutcome.WrongPassword, (await service.LoginAsync("wrong-password-x", false, None)).Outcome);

        var locked = await service.LoginAsync(Password, false, None);
        Assert.Equal(AdminLoginOutcome.Locked, locked.Outcome);
        Assert.Null(locked.Token);
        Assert.InRange(locked.RetryAfter!.Value, TimeSpan.FromMinutes(14), AdminAuthService.LockoutDuration);
        Assert.Single(store.Events, action => action == "AdminLoginLocked");

        time.Now += AdminAuthService.LockoutDuration - TimeSpan.FromSeconds(1);
        Assert.Equal(AdminLoginOutcome.Locked, (await service.LoginAsync(Password, false, None)).Outcome);
        time.Now += TimeSpan.FromSeconds(2);
        Assert.Equal(AdminLoginOutcome.Success, (await service.LoginAsync(Password, false, None)).Outcome);
    }

    [Fact]
    public async Task ASuccessfulSignInResetsTheFailureCount()
    {
        var (service, _, _) = Create();
        for (var attempt = 0; attempt < AdminAuthService.FailuresBeforeLockout - 1; attempt++)
            await service.LoginAsync("wrong-password-x", false, None);
        Assert.Equal(AdminLoginOutcome.Success, (await service.LoginAsync(Password, false, None)).Outcome);
        for (var attempt = 0; attempt < AdminAuthService.FailuresBeforeLockout - 1; attempt++)
            Assert.Equal(AdminLoginOutcome.WrongPassword, (await service.LoginAsync("wrong-password-x", false, None)).Outcome);
    }

    [Theory]
    [InlineData(true, 30 * 24)]
    [InlineData(false, 12)]
    public async Task ASessionLastsThirtyDaysWhenRememberedAndTwelveHoursOtherwise(bool remember, int hours)
    {
        var (service, _, time) = Create();
        var result = await service.LoginAsync(Password, remember, None);
        Assert.Equal(time.Now.AddHours(hours), result.ExpiresAt);

        time.Now = time.Now.AddHours(hours).AddMinutes(1);
        Assert.Null(await service.AuthorizeSessionAsync(result.Token, None));
    }

    [Fact]
    public async Task SigningOutEndsOnlyThatSession()
    {
        var (service, _, _) = Create();
        var phone = (await service.LoginAsync(Password, true, None)).Token!;
        var laptop = (await service.LoginAsync(Password, true, None)).Token!;
        Assert.NotNull(await service.AuthorizeSessionAsync(phone, None));

        await service.LogoutAsync(phone, None);

        Assert.Null(await service.AuthorizeSessionAsync(phone, None));
        Assert.NotNull(await service.AuthorizeSessionAsync(laptop, None));
    }

    [Fact]
    public async Task SigningOutEverywhereEndsEverySession()
    {
        var (service, _, _) = Create();
        var phone = (await service.LoginAsync(Password, true, None)).Token!;
        Assert.NotNull(await service.AuthorizeSessionAsync(phone, None));
        Assert.Equal(1, await service.RevokeAllAsync("local-admin", None));
        Assert.Null(await service.AuthorizeSessionAsync(phone, None));
    }

    [Fact]
    public async Task SettingAPasswordEndsEverySessionAndTheNewPasswordWorks()
    {
        var (service, store, _) = Create();
        var session = (await service.LoginAsync(Password, true, None)).Token!;
        Assert.NotNull(await service.AuthorizeSessionAsync(session, None));

        Assert.Null(await service.SetPasswordAsync("a-brand-new-secret-77", currentPassword: null, requireCurrent: false, "local-admin", None));

        Assert.Null(await service.AuthorizeSessionAsync(session, None));
        Assert.Equal(AdminLoginOutcome.WrongPassword, (await service.LoginAsync(Password, false, None)).Outcome);
        Assert.Equal(AdminLoginOutcome.Success, (await service.LoginAsync("a-brand-new-secret-77", false, None)).Outcome);
        Assert.Contains("AdminPasswordSet", store.Events);
    }

    [Fact]
    public async Task AChangeFromASessionMustRepeatTheCurrentPassword()
    {
        var (service, store, _) = Create();
        var before = store.Hash;
        Assert.NotNull(await service.SetPasswordAsync("a-brand-new-secret-77", currentPassword: null, requireCurrent: true, "local-admin", None));
        Assert.NotNull(await service.SetPasswordAsync("a-brand-new-secret-77", currentPassword: "not-the-current-one", requireCurrent: true, "local-admin", None));
        Assert.Equal(before, store.Hash);
        Assert.Null(await service.SetPasswordAsync("a-brand-new-secret-77", Password, requireCurrent: true, "local-admin", None));
        Assert.NotEqual(before, store.Hash);
    }

    [Fact]
    public async Task AWeakNewPasswordIsRefusedAndChangesNothing()
    {
        var (service, store, _) = Create();
        var before = store.Hash;
        Assert.NotNull(await service.SetPasswordAsync("short", null, requireCurrent: false, "local-admin", None));
        Assert.Equal(before, store.Hash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    public async Task ABearerThatIsNotASessionKeyNeverReachesTheStore(string? bearer)
    {
        var (service, store, _) = Create();
        Assert.Null(await service.AuthorizeSessionAsync(bearer, None));
        Assert.Equal(0, store.Lookups);
    }

    [Fact]
    public async Task WrongCurrentPasswordsFromASessionCountTowardsTheSameLockout()
    {
        var (service, store, _) = Create();
        var before = store.Hash;
        for (var attempt = 0; attempt < AdminAuthService.FailuresBeforeLockout; attempt++)
            Assert.NotNull(await service.SetPasswordAsync("a-brand-new-secret-77", "wrong-current-one", requireCurrent: true, "local-admin", None));

        // Locked: the right current password no longer changes anything, and password sign-in is paused too.
        Assert.NotNull(await service.SetPasswordAsync("a-brand-new-secret-77", Password, requireCurrent: true, "local-admin", None));
        Assert.Equal(before, store.Hash);
        Assert.Equal(AdminLoginOutcome.Locked, (await service.LoginAsync(Password, false, None)).Outcome);
        Assert.Single(store.Events, action => action == "AdminLoginLocked");

        // The administrator token is the way back in: it sets a password without the current one, locked or not.
        Assert.Null(await service.SetPasswordAsync("a-brand-new-secret-77", null, requireCurrent: false, "local-admin", None));
    }

    [Fact]
    public async Task ALockedPasswordAlsoRefusesAChangeFromASession()
    {
        var (service, store, _) = Create();
        var before = store.Hash;
        for (var attempt = 0; attempt < AdminAuthService.FailuresBeforeLockout; attempt++)
            await service.LoginAsync("wrong-password-x", false, None);
        Assert.NotNull(await service.SetPasswordAsync("a-brand-new-secret-77", Password, requireCurrent: true, "local-admin", None));
        Assert.Equal(before, store.Hash);
    }

    [Fact]
    public async Task ASignOutThatLandsDuringALookupIsNotUndoneByTheCache()
    {
        var (service, store, _) = Create();
        var session = (await service.LoginAsync(Password, true, None)).Token!;
        store.AfterFind = () => service.LogoutAsync(session, None);
        await service.AuthorizeSessionAsync(session, None);
        Assert.Null(await service.AuthorizeSessionAsync(session, None));
    }

    [Fact]
    public async Task SigningOutEverywhereDuringALookupIsNotUndoneByTheCache()
    {
        var (service, store, _) = Create();
        var session = (await service.LoginAsync(Password, true, None)).Token!;
        store.AfterFind = async () => await service.RevokeAllAsync("local-admin", None);
        await service.AuthorizeSessionAsync(session, None);
        Assert.Null(await service.AuthorizeSessionAsync(session, None));
    }

    [Fact]
    public async Task ASignInThatWasVerifiedAgainstAReplacedPasswordIssuesNothing()
    {
        var (service, store, _) = Create();
        store.BeforeCreate = () => store.Hash = AdminPasswordHasher.Hash("a-brand-new-secret-77");
        var result = await service.LoginAsync(Password, true, None);
        Assert.Equal(AdminLoginOutcome.WrongPassword, result.Outcome);
        Assert.Null(result.Token);
        Assert.Empty(store.Sessions);
        Assert.DoesNotContain("AdminLoginSucceeded", store.Events);
    }

    [Fact]
    public async Task RepeatedRequestsOfOneSessionAreAnsweredFromTheCache()
    {
        var (service, store, time) = Create();
        var session = (await service.LoginAsync(Password, true, None)).Token!;
        for (var request = 0; request < 5; request++) Assert.NotNull(await service.AuthorizeSessionAsync(session, None));
        Assert.Equal(1, store.Lookups);

        time.Now += AdminAuthService.CacheDuration + TimeSpan.FromSeconds(1);
        Assert.NotNull(await service.AuthorizeSessionAsync(session, None));
        Assert.Equal(2, store.Lookups);
    }
}
