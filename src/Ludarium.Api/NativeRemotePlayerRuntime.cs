using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ludarium.Application;
using Yarp.ReverseProxy.Forwarder;

namespace Ludarium.Api;

/// <summary>
/// The transport every isolated native remote player shares: configuration, capability-scoped
/// sessions, the authenticated exact-title control client and the certificate-pinned proxy.
/// </summary>
/// <remarks>
/// This used to exist once per emulator. That is how the live Eden display fix never reached
/// Dolphin, and it is why adding 3DS, Xbox, Wii U or Vita meant copying a vertical slice. A player
/// is now described by <see cref="NativeRemotePlayer"/> and everything below is shared.
/// </remarks>
public sealed record NativeRemotePlayerSessionDescriptor(Guid Id, Guid GameId, string Player, string Emulator,
    string? Platform, string LaunchUrl, string? ExternalUrl, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt,
    bool ExactGameLaunch, string SaveMode);

public sealed record NativeRemotePlayerSessionTicket(NativeRemotePlayerSessionDescriptor Session, string Token);

public sealed class NativeRemotePlayerCapacityException(NativeRemotePlayer player)
    : Exception($"The isolated {player.Emulator} player is already in use.");

public sealed class NativeRemotePlayerControlException(NativeRemotePlayer player)
    : Exception($"The isolated {player.Emulator} controller rejected the requested operation.");

public sealed class NativeRemotePlayerProxyOptions
{
    public NativeRemotePlayer Player { get; }
    public Uri? Destination { get; }
    public Uri? ExternalPlayer { get; }
    public Uri? PublicOrigin { get; }
    public string? Username { get; }
    public string? Password { get; }
    public byte[]? CertificateSha256 { get; }
    public int PublicPort { get; }

    public bool Configured => Destination is not null && !string.IsNullOrWhiteSpace(Username) &&
        !string.IsNullOrWhiteSpace(Password) && CertificateSha256 is { Length: 32 } &&
        PublicPort is > 0 and <= 65535;

    public NativeRemotePlayerProxyOptions(NativeRemotePlayer player, Uri? destination, Uri? externalPlayer,
        string? username, string? password, int? publicPort = null, string? certificateSha256 = null,
        Uri? publicOrigin = null)
    {
        Player = player;
        // Only the sidecar's own internal name is ever a valid destination: the proxy must never be
        // pointed at an arbitrary host by configuration.
        Destination = destination is { Scheme: "https", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0, AbsolutePath: "/" } &&
            string.Equals(destination.Host, player.ProxyHost, StringComparison.OrdinalIgnoreCase) ? destination : null;
        ExternalPlayer = externalPlayer is { UserInfo.Length: 0 } && externalPlayer.Scheme is "http" or "https"
            ? externalPlayer : null;
        PublicOrigin = publicOrigin is { Scheme: "https", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0, AbsolutePath: "/" }
            ? publicOrigin : null;
        Username = string.IsNullOrWhiteSpace(username) ? null : username;
        Password = string.IsNullOrWhiteSpace(password) ? null : password;
        PublicPort = publicPort ?? player.DefaultPublicPort;
        CertificateSha256 = ParseSha256(certificateSha256);
    }

    public static NativeRemotePlayerProxyOptions FromEnvironment(NativeRemotePlayer player)
    {
        string? Value(string name) => Environment.GetEnvironmentVariable($"{player.EnvironmentPrefix}_{name}");
        _ = Uri.TryCreate(Value("PROXY_URL"), UriKind.Absolute, out var destination);
        _ = Uri.TryCreate(Value("PLAYER_URL"), UriKind.Absolute, out var external);
        _ = Uri.TryCreate(Value("EMBED_ORIGIN"), UriKind.Absolute, out var origin);
        var port = int.TryParse(Value("EMBED_PORT"), out var parsed) ? parsed : player.DefaultPublicPort;
        return new(player, destination, external, Value("PROXY_USERNAME"), Value("PROXY_PASSWORD"), port,
            Value("PROXY_CERT_SHA256"), origin);
    }

    public string BuildLaunchUrl(HttpRequest request)
    {
        if (!Configured) throw new InvalidOperationException($"The embedded {Player.Emulator} player is not configured.");
        if (PublicOrigin is not null)
        {
            if (!IsChildHost(PublicOrigin.Host, request.Host.Host))
                throw new InvalidOperationException($"The {Player.Emulator} player origin must be a subdomain of the Ludarium request host.");
            return new Uri(PublicOrigin, Player.ProxyPath + "/").ToString();
        }
        return new UriBuilder(request.Scheme, request.Host.Host, PublicPort, Player.ProxyPath + "/").Uri.ToString();
    }

    public string? BuildExternalUrl(HttpRequest request) =>
        PublicOrigin is null ? ExternalPlayer?.ToString() : BuildLaunchUrl(request);

    public string? CookieDomain(HttpRequest request) => PublicOrigin is null ? null :
        IsChildHost(PublicOrigin.Host, request.Host.Host) ? request.Host.Host :
        throw new InvalidOperationException($"The {Player.Emulator} player origin must be a subdomain of the Ludarium request host.");

    public bool AcceptsProxyRequest(HttpRequest request) => PublicOrigin is null ||
        string.Equals(request.Host.Host, PublicOrigin.Host, StringComparison.OrdinalIgnoreCase);

    public bool SecureCookies(HttpRequest request) =>
        request.IsHttps || PublicOrigin?.Scheme == Uri.UriSchemeHttps;

    private static bool IsChildHost(string child, string parent) =>
        child.EndsWith('.' + parent, StringComparison.OrdinalIgnoreCase);

    private static byte[]? ParseSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length != 64) return null;
        try { return Convert.FromHexString(value); }
        catch (FormatException) { return null; }
    }
}

public sealed class NativeRemotePlayerSessionStore
{
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);
    public static readonly TimeSpan ReconnectGracePeriod = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<Guid, Entry> sessions = new();
    private readonly object gate = new();
    private readonly TimeProvider timeProvider;
    private readonly string? statePath;

    public NativeRemotePlayer Player { get; }
    public string CookieName => Player.CookieName;
    public string ProxyPath => Player.ProxyPath;
    public bool PersistenceEnabled => statePath is not null;

    public NativeRemotePlayerSessionStore(NativeRemotePlayer player, TimeProvider timeProvider,
        string? persistenceRoot = null)
    {
        Player = player;
        this.timeProvider = timeProvider;
        persistenceRoot = ResolvePersistenceRoot(persistenceRoot);
        if (persistenceRoot is null) return;

        var root = Path.GetFullPath(persistenceRoot);
        Directory.CreateDirectory(root);
        statePath = Path.Combine(root, $"{player.Key}.json");
        LoadPersistedState();
    }

    public NativeRemotePlayerSessionTicket Create(Guid gameId, string launchUrl, string? externalUrl,
        string? platform = null, bool exactGameLaunch = true, bool reclaimDisconnected = false)
    {
        lock (gate)
        {
            RemoveExpiredCore();
            var now = timeProvider.GetUtcNow();
            if (reclaimDisconnected)
            {
                foreach (var (id, entry) in sessions)
                    if (entry.Connections == 0 && now - entry.DisconnectedAt >= ReconnectGracePeriod)
                        sessions.TryRemove(id, out _);
            }
            if (sessions.Count >= Player.MaximumSessions) throw new NativeRemotePlayerCapacityException(Player);
            var token = Base64Url(RandomNumberGenerator.GetBytes(32));
            var descriptor = new NativeRemotePlayerSessionDescriptor(Guid.NewGuid(), gameId, Player.Key,
                Player.Emulator, platform, launchUrl, externalUrl, now, now.Add(SessionLifetime),
                exactGameLaunch, Player.SaveMode);
            sessions[descriptor.Id] = new Entry(descriptor, SHA256.HashData(Encoding.UTF8.GetBytes(token)), now);
            PersistCore();
            return new(descriptor, token);
        }
    }

    public bool Authorizes(string? token) => Authorize(token, connect: false) is not null;

    public Guid? OpenConnection(string? token) => Authorize(token, connect: true);

    private Guid? Authorize(string? token, bool connect)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var supplied = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        lock (gate)
        {
            if (RemoveExpiredCore()) PersistCore();
            foreach (var entry in sessions.Values)
                if (CryptographicOperations.FixedTimeEquals(supplied, entry.TokenHash))
                {
                    if (connect) entry.Connections++;
                    return entry.Descriptor.Id;
                }
        }
        return null;
    }

    public void CloseConnection(Guid id)
    {
        lock (gate)
        {
            if (!sessions.TryGetValue(id, out var entry) || entry.Connections == 0) return;
            entry.Connections--;
            if (entry.Connections == 0) entry.DisconnectedAt = timeProvider.GetUtcNow();
        }
    }

    public NativeRemotePlayerSessionDescriptor? Get(Guid id)
    {
        lock (gate)
        {
            if (RemoveExpiredCore()) PersistCore();
            return sessions.TryGetValue(id, out var entry) ? entry.Descriptor : null;
        }
    }

    public bool? IsConnected(Guid id)
    {
        lock (gate)
        {
            if (RemoveExpiredCore()) PersistCore();
            return sessions.TryGetValue(id, out var entry) ? entry.Connections > 0 : null;
        }
    }

    public bool End(Guid id)
    {
        lock (gate)
        {
            var removed = sessions.TryRemove(id, out _);
            if (removed) PersistCore();
            return removed;
        }
    }

    /// <summary>True while any capability this store issued is still live.</summary>
    public bool HasActiveSession
    {
        get
        {
            lock (gate)
            {
                if (RemoveExpiredCore()) PersistCore();
                return !sessions.IsEmpty;
            }
        }
    }

    public CookieOptions Cookie(DateTimeOffset expires, bool secure, string? domain = null) => new()
    {
        HttpOnly = true,
        IsEssential = true,
        Path = ProxyPath,
        SameSite = SameSiteMode.Strict,
        Secure = secure,
        Domain = domain,
        Expires = expires
    };

    public CookieOptions ExpiredCookie(bool secure, string? domain = null) =>
        Cookie(DateTimeOffset.UnixEpoch, secure, domain);

    private static string? ResolvePersistenceRoot(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        configured = Environment.GetEnvironmentVariable("LUDARIUM_NATIVE_SESSION_STATE_ROOT");
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        return Directory.Exists("/app/data") ? "/app/data/native-player-sessions" : null;
    }

    private bool RemoveExpiredCore()
    {
        var removed = false;
        var now = timeProvider.GetUtcNow();
        foreach (var entry in sessions)
            if (entry.Value.Descriptor.ExpiresAt <= now && sessions.TryRemove(entry.Key, out _))
                removed = true;
        return removed;
    }

    private void LoadPersistedState()
    {
        if (statePath is null || !File.Exists(statePath)) return;
        try
        {
            var persisted = JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(statePath));
            if (persisted is null || persisted.Version != 1) return;
            var now = timeProvider.GetUtcNow();
            foreach (var entry in persisted.Sessions)
            {
                if (entry.Descriptor.Player.Equals(Player.Key, StringComparison.OrdinalIgnoreCase) &&
                    entry.Descriptor.ExpiresAt > now && entry.TokenHash is { Length: 32 })
                    sessions[entry.Descriptor.Id] = new(entry.Descriptor, entry.TokenHash, now);
            }
            // Rewrite once so expired or malformed records disappear deterministically.
            PersistCore();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Invalid state must never grant access. Keep the corrupt file as evidence and start with
            // an empty authorization set; a later valid session replaces it atomically.
            sessions.Clear();
        }
    }

    private void PersistCore()
    {
        if (statePath is null) return;
        var state = new PersistedState(1, sessions.Values
            .Select(entry => new PersistedEntry(entry.Descriptor, entry.TokenHash))
            .OrderBy(entry => entry.Descriptor.CreatedAt)
            .ToArray());
        var temporary = $"{statePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state);
                stream.Flush(true);
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, statePath, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class Entry(NativeRemotePlayerSessionDescriptor descriptor, byte[] tokenHash, DateTimeOffset now)
    {
        public NativeRemotePlayerSessionDescriptor Descriptor { get; } = descriptor;
        public byte[] TokenHash { get; } = tokenHash;
        public DateTimeOffset DisconnectedAt { get; set; } = now;
        public int Connections { get; set; }
    }
    internal sealed record PersistedEntry(NativeRemotePlayerSessionDescriptor Descriptor, byte[] TokenHash);
    internal sealed record PersistedState(int Version, IReadOnlyList<PersistedEntry> Sessions);
}

/// <summary>Live state reported by a sidecar's own control endpoint.</summary>
public sealed record NativeRemotePlayerRuntimeStatus(bool Reachable, bool Running, string? SaveMode,
    bool SaveDataSupported = false);

public sealed class NativeRemotePlayerControlClient
{
    private readonly HttpClient client;
    private readonly string? token;
    private readonly TimeProvider time;
    private readonly Lock probeGate = new();
    private NativeRemotePlayerRuntimeStatus? cachedStatus;
    private DateTimeOffset cachedAt = DateTimeOffset.MinValue;

    /// <summary>How long a live probe result is reused, so capability reads stay cheap.</summary>
    public static readonly TimeSpan HealthCacheLifetime = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A readiness probe must never hold up a catalog page. A sidecar that accepts the connection but
    /// does not answer would otherwise stall every capability read for the full control timeout.
    /// </summary>
    public static readonly TimeSpan HealthProbeTimeout = TimeSpan.FromSeconds(2);

    public NativeRemotePlayer Player { get; }
    public IReadOnlyDictionary<string, string> CatalogPrefixes { get; }
    public string? QualifiedFixtureSha256 { get; }

    public bool Configured =>
        client.BaseAddress is { Scheme: "http", AbsolutePath: "/" } address &&
        string.Equals(address.Host, Player.ControlHost, StringComparison.OrdinalIgnoreCase) &&
        token is not null && (!Player.RequiresFixtureDigest || QualifiedFixtureSha256 is not null);

    public NativeRemotePlayerControlClient(NativeRemotePlayer player, HttpClient client, string? token,
        IReadOnlyDictionary<string, string> catalogPrefixes, string? fixtureSha256 = null,
        TimeProvider? timeProvider = null)
    {
        Player = player;
        this.client = client;
        this.token = string.IsNullOrWhiteSpace(token) ? null : token;
        this.time = timeProvider ?? TimeProvider.System;
        CatalogPrefixes = catalogPrefixes;
        QualifiedFixtureSha256 = IsValidSha256(fixtureSha256) ? fixtureSha256!.ToLowerInvariant() : null;
    }

    public static NativeRemotePlayerControlClient FromEnvironment(NativeRemotePlayer player)
    {
        string? Value(string name) => Environment.GetEnvironmentVariable($"{player.EnvironmentPrefix}_{name}");
        _ = Uri.TryCreate(Value("CONTROL_URL"), UriKind.Absolute, out var address);
        var prefixes = player.Platforms.ToDictionary(
            platform => platform,
            platform => Value(CatalogPrefixVariable(player, platform)) ?? $"roms/{platform}",
            StringComparer.OrdinalIgnoreCase);
        return new(player, new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) },
            Value("CONTROL_TOKEN"), prefixes, Value("FIXTURE_SHA256"));
    }

    /// <summary>
    /// A single-platform player keeps the flat variable it already ships with; a multi-platform
    /// player names its platform, matching the deployed Dolphin configuration.
    /// </summary>
    public static string CatalogPrefixVariable(NativeRemotePlayer player, string platform) =>
        player.Platforms.Count == 1 ? "CATALOG_PREFIX" : $"{platform.ToUpperInvariant()}_CATALOG_PREFIX";

    public static bool IsValidSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public string CatalogPrefix(string platform) => CatalogPrefixes.TryGetValue(platform, out var prefix)
        ? prefix
        : throw new InvalidOperationException($"No catalog prefix is configured for {platform}.");

    public Task LaunchAsync(string path, CancellationToken ct) => SendAsync("v1/launch", new { path }, ct);

    public Task ActionAsync(string action, CancellationToken ct) => SendAsync("v1/action", new { action }, ct);

    /// <summary>Best-effort stop used when a player session ends, so no title outlives its capability.</summary>
    public async Task<bool> TryStopAsync(CancellationToken ct)
    {
        if (!Configured) return false;
        try { await ActionAsync("stop", ct); return true; }
        catch (NativeRemotePlayerControlException) { return false; }
        catch (HttpRequestException) { return false; }
        catch (TaskCanceledException) { return false; }
    }

    /// <summary>
    /// Ask the sidecar whether it is actually alive. Configuration alone only proves an operator
    /// intended a runtime; it does not prove the container is up, so a capability that claims
    /// availability must be backed by a recent live answer.
    /// </summary>
    public async Task<NativeRemotePlayerRuntimeStatus> GetStatusAsync(CancellationToken ct)
    {
        if (!Configured) return new(false, false, null);
        var now = time.GetUtcNow();
        lock (probeGate)
            if (cachedStatus is not null && now - cachedAt < HealthCacheLifetime) return cachedStatus;

        NativeRemotePlayerRuntimeStatus status;
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(HealthProbeTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "v1/status");
            request.Headers.Add("X-Ludarium-Control-Token", token);
            using var response = await client.SendAsync(request, probe.Token);
            status = response.IsSuccessStatusCode
                ? Parse(await response.Content.ReadAsStringAsync(probe.Token))
                : new(false, false, null);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException)
        {
            // A caller-cancelled request must not be cached as an unreachable runtime.
            if (ct.IsCancellationRequested) throw;
            status = new(false, false, null);
        }

        lock (probeGate)
        {
            cachedStatus = status;
            cachedAt = now;
        }
        return status;

        static NativeRemotePlayerRuntimeStatus Parse(string body)
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var running = root.TryGetProperty("running", out var value) && value.ValueKind == JsonValueKind.True;
            var saveMode = root.TryGetProperty("saveMode", out var mode) ? mode.GetString() : null;
            var saveData = root.TryGetProperty("saveData", out var data) && data.ValueKind == JsonValueKind.True;
            return new(true, running, saveMode, saveData);
        }
    }

    /// <summary>
    /// Read the sidecar's current app-owned save directory as one bounded archive.
    /// </summary>
    /// <remarks>
    /// Native player saves live inside the sidecar's own volume, which the Ludarium container cannot
    /// read. Moving them over the existing authenticated control channel is what lets them become
    /// versioned, SHA-256 evidenced vault revisions like browser saves, instead of an opaque blob
    /// with no export and no restore point.
    /// </remarks>
    public async Task<Stream?> DownloadSaveDataAsync(CancellationToken ct)
    {
        if (!Configured) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/save-data");
        request.Headers.Add("X-Ludarium-Control-Token", token);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            return null;
        }
        return await response.Content.ReadAsStreamAsync(ct);
    }

    /// <summary>Push a stored revision back into the sidecar's save directory.</summary>
    public async Task<bool> UploadSaveDataAsync(Stream content, long length, CancellationToken ct)
    {
        if (!Configured) return false;
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/save-data")
        { Content = new StreamContent(content) };
        request.Content.Headers.ContentLength = length;
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/gzip");
        request.Headers.Add("X-Ludarium-Control-Token", token);
        using var response = await client.SendAsync(request, ct);
        return response.IsSuccessStatusCode;
    }

    private async Task SendAsync(string path, object body, CancellationToken ct)
    {
        if (!Configured) throw new InvalidOperationException($"The isolated {Player.Emulator} controller is not configured.");
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Ludarium-Control-Token", token);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new NativeRemotePlayerControlException(Player);
    }
}

public sealed class NativeRemotePlayerForwarder : IDisposable
{
    private static readonly ForwarderRequestConfig RequestConfig = new() { ActivityTimeout = TimeSpan.FromHours(12) };
    private readonly IHttpForwarder forwarder;
    private readonly HttpMessageInvoker client;
    private readonly Transformer transformer;

    public NativeRemotePlayerForwarder(IHttpForwarder forwarder, NativeRemotePlayerProxyOptions options)
    {
        this.forwarder = forwarder;
        client = new HttpMessageInvoker(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            EnableMultipleHttp2Connections = true,
            UseCookies = false,
            UseProxy = false,
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null &&
                    options.CertificateSha256 is not null &&
                    CryptographicOperations.FixedTimeEquals(
                        certificate.GetCertHash(HashAlgorithmName.SHA256), options.CertificateSha256)
            }
        });
        transformer = new(options.Username, options.Password);
    }

    public ValueTask<ForwarderError> SendAsync(HttpContext context, NativeRemotePlayerProxyOptions options) =>
        forwarder.SendAsync(context, options.Destination!.ToString(), client, RequestConfig, transformer);

    public void Dispose() => client.Dispose();

    private sealed class Transformer : HttpTransformer
    {
        private readonly AuthenticationHeaderValue authorization;

        public Transformer(string? username, string? password) => authorization = new("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));

        public override async ValueTask TransformRequestAsync(HttpContext context, HttpRequestMessage request,
            string destinationPrefix, CancellationToken ct)
        {
            await base.TransformRequestAsync(context, request, destinationPrefix, ct);
            request.Headers.Host = null;
            request.Headers.Remove("Cookie");
            request.Headers.Authorization = authorization;
        }

        public override async ValueTask<bool> TransformResponseAsync(HttpContext context,
            HttpResponseMessage? response, CancellationToken ct)
        {
            var body = await base.TransformResponseAsync(context, response, ct);
            context.Response.Headers.Remove("WWW-Authenticate");
            context.Response.Headers.Remove("X-Frame-Options");
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return body;
        }
    }
}

/// <summary>Everything one configured native remote player needs at request time.</summary>
public sealed class NativeRemotePlayerRuntime(
    NativeRemotePlayer player,
    NativeRemotePlayerProxyOptions proxy,
    NativeRemotePlayerSessionStore sessions,
    NativeRemotePlayerControlClient control,
    Func<NativeRemotePlayerProxyOptions, NativeRemotePlayerForwarder> forwarderFactory) : IDisposable
{
    private readonly Lock gate = new();
    private NativeRemotePlayerForwarder? forwarder;

    public NativeRemotePlayer Player { get; } = player;
    public NativeRemotePlayerProxyOptions Proxy { get; } = proxy;
    public NativeRemotePlayerSessionStore Sessions { get; } = sessions;
    public NativeRemotePlayerControlClient Control { get; } = control;
    public SemaphoreSlim SessionOperations { get; } = new(1);

    // A standalone URL that bypasses this proxy would make an active player appear disconnected.
    public bool CanReclaimDisconnectedSessions =>
        Player == NativeRemotePlayerRegistry.Switch2 && (Proxy.PublicOrigin is not null || Proxy.ExternalPlayer is null);

    /// <summary>Configuration is complete for both the embedded proxy and exact-title control.</summary>
    public bool Configured => Proxy.Configured && Control.Configured;

    public NativeRemotePlayerForwarder Forwarder
    {
        get
        {
            lock (gate) return forwarder ??= forwarderFactory(Proxy);
        }
    }

    public void Dispose()
    {
        forwarder?.Dispose();
        SessionOperations.Dispose();
    }
}

/// <summary>All native remote players this deployment knows about, configured or not.</summary>
public sealed class NativeRemotePlayerRuntimes(IReadOnlyList<NativeRemotePlayerRuntime> runtimes) : IDisposable
{
    public IReadOnlyList<NativeRemotePlayerRuntime> All { get; } = runtimes;

    public NativeRemotePlayerRuntime this[string key] =>
        All.FirstOrDefault(runtime => runtime.Player.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
        ?? throw new KeyNotFoundException($"No native remote player is registered for '{key}'.");

    public NativeRemotePlayerRuntime? ForPlatform(string? platform) =>
        platform is null ? null : All.FirstOrDefault(runtime => runtime.Player.Owns(platform));

    public void Dispose()
    {
        foreach (var runtime in All) runtime.Dispose();
    }
}
