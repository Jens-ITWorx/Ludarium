using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Ludarium.Application;

/// <summary>One signed-in browser. Only the SHA-256 of its key is ever stored (ADR 0093).</summary>
public sealed record AdminSession(Guid Id, string TokenHash, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, bool Remembered);

public interface IAdminAuthStore
{
    Task<string?> GetAdminPasswordHashAsync(CancellationToken cancellationToken);
    /// <summary>Stores the hash, deletes every session and records the audit event, as one transaction.</summary>
    Task SetAdminPasswordAsync(string passwordHash, string actor, CancellationToken cancellationToken);
    /// <summary>
    /// Stores the session only while <paramref name="passwordHash"/> is still the stored hash, and reports whether it did.
    /// A sign-in that was verified against a password replaced in the meantime must not outlive that change.
    /// </summary>
    Task<bool> CreateAdminSessionAsync(AdminSession session, string passwordHash, CancellationToken cancellationToken);
    /// <summary>The unexpired session with this key hash, if any.</summary>
    Task<AdminSession?> FindAdminSessionAsync(string tokenHash, DateTimeOffset now, CancellationToken cancellationToken);
    Task<IReadOnlyList<AdminSession>> ListAdminSessionsAsync(DateTimeOffset now, CancellationToken cancellationToken);
    Task<bool> DeleteAdminSessionAsync(string tokenHash, CancellationToken cancellationToken);
    /// <summary>Deletes every session and records the audit event. Returns how many were ended.</summary>
    Task<int> DeleteAllAdminSessionsAsync(string actor, CancellationToken cancellationToken);
    Task RecordAdminAuthEventAsync(string action, string actor, CancellationToken cancellationToken);
}

public static class AdminPasswordPolicy
{
    public const int MinimumLength = 12;
    public const int MaximumLength = 256;
    private static readonly string[] Placeholders = ["password", "wachtwoord", "ludarium", "changeme", "change-me", "qwerty", "123456"];

    /// <summary>Why this password cannot be used, or null when it can.</summary>
    public static string? Problem(string? password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < MinimumLength)
            return $"Choose a password of at least {MinimumLength} characters.";
        if (password.Length > MaximumLength) return $"Choose a password of at most {MaximumLength} characters.";
        if (Placeholders.Any(word => password.Contains(word, StringComparison.OrdinalIgnoreCase)))
            return "Choose a password without an obvious word such as \"password\" or \"ludarium\".";
        return null;
    }
}

/// <summary>PBKDF2-HMAC-SHA256, encoded with its own parameters: <c>pbkdf2-sha256$iterations$salt$key</c>.</summary>
public static class AdminPasswordHasher
{
    private const string Scheme = "pbkdf2-sha256";
    private const int Iterations = 600_000;
    private const int SaltBytes = 16;
    private const int KeyBytes = 32;
    // A stored hash is trusted input, but a corrupted row must not turn one sign-in into minutes of work.
    private const int MaximumIterations = 10_000_000;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeyBytes);
        return $"{Scheme}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    public static bool Verify(string password, string? stored)
    {
        var parts = stored?.Split('$');
        if (parts is not { Length: 4 } || parts[0] != Scheme ||
            !int.TryParse(parts[1], out var iterations) || iterations is < 1 or > MaximumIterations) return false;
        var salt = new byte[SaltBytes * 4];
        var expected = new byte[KeyBytes * 4];
        if (!Convert.TryFromBase64String(parts[2], salt, out var saltLength) || saltLength == 0 ||
            !Convert.TryFromBase64String(parts[3], expected, out var keyLength) || keyLength == 0) return false;
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt.AsSpan(0, saltLength), iterations, HashAlgorithmName.SHA256, keyLength);
        return CryptographicOperations.FixedTimeEquals(actual, expected.AsSpan(0, keyLength));
    }
}

public static class AdminSessionToken
{
    public const string Prefix = "lds_";

    public static string Create() =>
        Prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static bool LooksLikeSession(string? bearer) =>
        bearer is { Length: > 4 and <= 128 } && bearer.StartsWith(Prefix, StringComparison.Ordinal);
}

public enum AdminLoginOutcome { Success, WrongPassword, NotConfigured, Locked }

public sealed record AdminLoginResult(AdminLoginOutcome Outcome, string? Token = null, DateTimeOffset? ExpiresAt = null, TimeSpan? RetryAfter = null);

/// <summary>
/// Password sign-in for the single administrator. Holds the lockout counter and a short session cache in
/// memory, which is enough because Ludarium runs one API process (ADR 0093).
/// </summary>
public sealed class AdminAuthService(IAdminAuthStore store, TimeProvider time) : IDisposable
{
    public const int FailuresBeforeLockout = 10;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RememberedLifetime = TimeSpan.FromDays(30);
    public static readonly TimeSpan TabLifetime = TimeSpan.FromHours(12);
    public static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);
    private const string Actor = "local-admin";

    private enum PasswordCheck { Correct, Wrong, Locked }

    // An entry counts only while its generation is the current one, so a lookup that read its row just
    // before a revocation cannot bring the session back by caching it afterwards.
    private readonly ConcurrentDictionary<string, (AdminSession Session, DateTimeOffset Until, long Generation)> cache = new(StringComparer.Ordinal);
    private long generation;
    // One password guess at a time: the lock check, the comparison and the count are one step, wherever the guess comes from.
    private readonly SemaphoreSlim guesses = new(1, 1);
    private int failures;
    private DateTimeOffset lockedUntil;

    public void Dispose() => guesses.Dispose();

    public async Task<bool> HasPasswordAsync(CancellationToken cancellationToken) =>
        await store.GetAdminPasswordHashAsync(cancellationToken) is not null;

    public async Task<AdminLoginResult> LoginAsync(string? password, bool remember, CancellationToken cancellationToken)
    {
        var hash = await store.GetAdminPasswordHashAsync(cancellationToken);
        if (hash is null) return new(AdminLoginOutcome.NotConfigured);
        var (check, retryAfter) = await CheckPasswordAsync(password, hash, cancellationToken);
        if (check == PasswordCheck.Locked) return new(AdminLoginOutcome.Locked, RetryAfter: retryAfter);
        if (check == PasswordCheck.Wrong) return new(AdminLoginOutcome.WrongPassword);
        var now = time.GetUtcNow();
        var token = AdminSessionToken.Create();
        var session = new AdminSession(Guid.NewGuid(), AdminSessionToken.Hash(token), now,
            now + (remember ? RememberedLifetime : TabLifetime), remember);
        // The password was replaced while this sign-in was being verified: the old one no longer opens anything.
        if (!await store.CreateAdminSessionAsync(session, hash, cancellationToken)) return new(AdminLoginOutcome.WrongPassword);
        await store.RecordAdminAuthEventAsync("AdminLoginSucceeded", Actor, cancellationToken);
        return new(AdminLoginOutcome.Success, token, session.ExpiresAt);
    }

    /// <summary>
    /// Compares one guess with the stored hash. Every caller shares the counter and the lockout, so the
    /// current-password check of a change is no softer place to guess than the sign-in itself.
    /// </summary>
    private async Task<(PasswordCheck Check, TimeSpan? RetryAfter)> CheckPasswordAsync(string? password, string? hash,
        CancellationToken cancellationToken)
    {
        bool lockedNow;
        await guesses.WaitAsync(cancellationToken);
        try
        {
            var now = time.GetUtcNow();
            if (lockedUntil > now) return (PasswordCheck.Locked, lockedUntil - now);
            if (password is { Length: > 0 and <= AdminPasswordPolicy.MaximumLength } && AdminPasswordHasher.Verify(password, hash))
            {
                failures = 0;
                return (PasswordCheck.Correct, null);
            }
            lockedNow = ++failures >= FailuresBeforeLockout;
            if (lockedNow)
            {
                failures = 0;
                lockedUntil = now + LockoutDuration;
            }
        }
        finally
        {
            guesses.Release();
        }
        if (lockedNow) await store.RecordAdminAuthEventAsync("AdminLoginLocked", Actor, cancellationToken);
        return (PasswordCheck.Wrong, null);
    }

    /// <summary>The session this Bearer value belongs to. Anything that is not a session key is answered without a lookup.</summary>
    public async Task<AdminSession?> AuthorizeSessionAsync(string? bearer, CancellationToken cancellationToken)
    {
        if (!AdminSessionToken.LooksLikeSession(bearer)) return null;
        var now = time.GetUtcNow();
        var hash = AdminSessionToken.Hash(bearer!);
        var current = Interlocked.Read(ref generation);
        if (cache.TryGetValue(hash, out var cached) && cached.Generation == current && cached.Until > now && cached.Session.ExpiresAt > now)
            return cached.Session;
        cache.TryRemove(hash, out _);
        var session = await store.FindAdminSessionAsync(hash, now, cancellationToken);
        if (session is null) return null;
        if (cache.Count > 256) cache.Clear();
        cache[hash] = (session, now + CacheDuration, current);
        return session;
    }

    public async Task LogoutAsync(string sessionToken, CancellationToken cancellationToken)
    {
        var hash = AdminSessionToken.Hash(sessionToken);
        await store.DeleteAdminSessionAsync(hash, cancellationToken);
        Interlocked.Increment(ref generation);
        cache.TryRemove(hash, out _);
    }

    public async Task<int> RevokeAllAsync(string actor, CancellationToken cancellationToken)
    {
        var ended = await store.DeleteAllAdminSessionsAsync(actor, cancellationToken);
        Interlocked.Increment(ref generation);
        cache.Clear();
        return ended;
    }

    public Task<IReadOnlyList<AdminSession>> ListSessionsAsync(CancellationToken cancellationToken) =>
        store.ListAdminSessionsAsync(time.GetUtcNow(), cancellationToken);

    /// <summary>
    /// Sets the password and ends every session. Returns why it was refused, or null when it was set.
    /// A change made from a session repeats the current password; one made with the administrator token
    /// does not, which is the recovery path for a forgotten password.
    /// </summary>
    public async Task<string?> SetPasswordAsync(string? newPassword, string? currentPassword, bool requireCurrent, string actor,
        CancellationToken cancellationToken)
    {
        if (AdminPasswordPolicy.Problem(newPassword) is { } problem) return problem;
        if (requireCurrent)
        {
            var hash = await store.GetAdminPasswordHashAsync(cancellationToken);
            var (check, _) = await CheckPasswordAsync(currentPassword, hash, cancellationToken);
            if (check == PasswordCheck.Locked)
                return "Too many wrong passwords. The password is paused for a while; the administrator token still works.";
            if (check == PasswordCheck.Wrong) return "The current password is not correct.";
        }
        await store.SetAdminPasswordAsync(AdminPasswordHasher.Hash(newPassword!), actor, cancellationToken);
        Interlocked.Increment(ref generation);
        cache.Clear();
        return null;
    }
}
