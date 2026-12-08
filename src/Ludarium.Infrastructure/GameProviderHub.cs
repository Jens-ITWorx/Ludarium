using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

public sealed class GameProviderHub(
    IEnumerable<IGameMetadataProvider> providers,
    ILudariumStore store,
    ILibraryExperienceStore experienceStore,
    GameArtworkStore artworkStore) : IGameProviderHub
{
    private static readonly HttpClient ArtworkClient = CreateArtworkClient();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IReadOnlyList<IGameMetadataProvider> providers = providers.ToArray();

    public IReadOnlyList<ProviderDescriptor> DescribeProviders() => providers.Select(item => item.Describe()).ToArray();

    public async Task<ProviderValidationResult> ValidateAsync(string providerId, CancellationToken cancellationToken)
    {
        var provider = providers.SingleOrDefault(item => item.Describe().Id.Equals(providerId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException("Metadata provider not found.");
        var descriptor = provider.Describe();
        var now = DateTimeOffset.UtcNow;
        if (!descriptor.Configured)
            return new(descriptor.Id, descriptor.Name, "NotConfigured", false, false, false,
                descriptor.Message ?? "Provider credentials are not configured.", now);

        try
        {
            var game = new Game(DeterministicGuid("provider-validation|sonic-the-hedgehog"),
                "Sonic the Hedgehog", DateTimeOffset.UnixEpoch, Origin: GameOrigin.Manual);
            var release = new Release(DeterministicGuid("provider-validation|sonic-the-hedgehog|genesis"),
                game.Id, game.Title, "genesis", "world", null, DateTimeOffset.UnixEpoch, Origin: ReleaseOrigin.Manual);
            var result = await provider.EnrichAsync(game, release, cancellationToken);
            var matched = result is not null;
            var message = matched
                ? "Credentials, endpoint and deterministic validation lookup succeeded."
                : "Credentials and endpoint succeeded, but the deterministic validation title was not returned.";
            await SaveValidationSnapshotAsync(descriptor, matched ? "Ready" : "Degraded", message,
                matched ? now : null, now, cancellationToken);
            return new(descriptor.Id, descriptor.Name, matched ? "Ready" : "Degraded", true, true, matched,
                message, now);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is not OutOfMemoryException)
        {
            var message = $"Live validation failed: {ProviderFailureMessage(exception)}";
            await SaveValidationSnapshotAsync(descriptor, "Offline", message, null, now, cancellationToken);
            return new(descriptor.Id, descriptor.Name, "Offline", true, false, false, message, now);
        }
    }

    public async Task<ProviderHubResult> EnrichAsync(IReadOnlyList<Game> games, IReadOnlyList<Release> releases,
        CancellationToken cancellationToken, Func<int, int, Task>? progress = null)
    {
        var configured = providers.Where(item => item.Describe().Configured).ToArray();
        var byGame = releases.GroupBy(item => item.GameId).ToDictionary(group => group.Key, group => group.First());
        var matched = 0;
        var claimsAdded = 0;
        var artworkCandidates = 0;
        var achievementSnapshots = 0;
        var reviewItems = 0;
        var failed = 0;
        var providerSuccess = configured.ToDictionary(item => item.Describe().Id, _ => 0, StringComparer.Ordinal);
        var providerFailure = configured.ToDictionary(item => item.Describe().Id, _ => 0, StringComparer.Ordinal);

        for (var index = 0; index < games.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var game = games[index];
            var gameMatched = false;
            foreach (var provider in configured)
            {
                var descriptor = provider.Describe();
                try
                {
                    var result = await provider.EnrichAsync(game, byGame.GetValueOrDefault(game.Id), cancellationToken);
                    providerSuccess[descriptor.Id]++;
                    if (result is null) continue;
                    gameMatched = true;
                    var existing = await store.ListClaimsAsync("Game", game.Id, cancellationToken);
                    foreach (var field in result.Fields)
                    {
                        var value = field.Value.Trim();
                        if (value.Length == 0) continue;
                        var conflicting = existing.Where(item => item.Field.Equals(field.Field, StringComparison.OrdinalIgnoreCase)
                            && !item.Value.Equals(value, StringComparison.OrdinalIgnoreCase)).ToArray();
                        var claim = new MetadataClaim(
                            DeterministicGuid($"claim|{field.Provider}|{field.ExternalId}|{game.Id:N}|{field.Field}|{value}"),
                            "Game", game.Id, field.Field, value, "ProviderApi", $"{field.Provider}:{field.ExternalId}",
                            field.Confidence,
                            [new Evidence("metadata.provider-api", field.Field, field.Provider, field.SourceVersion,
                                field.Confidence, DateTimeOffset.UtcNow)], false, DateTimeOffset.UtcNow);
                        await store.AddClaimAsync(claim, cancellationToken);
                        claimsAdded++;
                        existing = existing.Append(claim).ToArray();
                        if (conflicting.Any(item => item.ManualLock || item.Confidence >= Confidence.High))
                        {
                            await AddConflictReviewAsync(game, field, conflicting, cancellationToken);
                            reviewItems++;
                        }
                    }

                    foreach (var candidate in result.Artwork.Take(2))
                    {
                        if (!AllowedArtworkUri(candidate, out var uri)) continue;
                        try
                        {
                            // A redirect must stay on the provider's own artwork hosts.
                            using var response = await OutboundHttp.SendAsync(ArtworkClient, uri,
                                hop => AllowedArtworkUri(candidate with { Url = hop.AbsoluteUri }, out _), cancellationToken);
                            response.EnsureSuccessStatusCode();
                            if (response.Content.Headers.ContentLength is > GameArtworkStore.MaximumBytes) continue;
                            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                            await artworkStore.SaveAsync(game.Id, input, response.Content.Headers.ContentLength,
                                cancellationToken, candidate.Provider);
                            var artwork = await artworkStore.DescribeAsync(game.Id, candidate.Provider,
                                "provider-exact-title-box-front", candidate.Confidence, cancellationToken,
                                result.Platform);
                            if (artwork is null) continue;
                            artwork = artwork with { ExternalId = candidate.ExternalId };
                            await store.UpsertGameArtworkAsync(artwork, cancellationToken);
                            artworkCandidates++;
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
                        {
                            providerFailure[descriptor.Id]++;
                        }
                    }

                    if (result.AchievementProgress is { } achievements)
                    {
                        await experienceStore.UpsertAchievementProgressAsync(achievements with { GameId = game.Id }, cancellationToken);
                        achievementSnapshots++;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
                {
                    providerFailure[descriptor.Id]++;
                    failed++;
                }
            }
            if (gameMatched) matched++;
            if (progress is not null) await progress(index + 1, games.Count);
        }

        foreach (var provider in configured)
        {
            var descriptor = provider.Describe();
            var now = DateTimeOffset.UtcNow;
            var failures = providerFailure[descriptor.Id];
            await store.UpsertProviderSnapshotAsync(new(
                DeterministicGuid($"provider|{descriptor.Id}"), descriptor.Name, "api-v1",
                failures == 0 ? "Ready" : "Degraded", null, new string('0', 64), now,
                now.AddHours(12), providerSuccess[descriptor.Id] > 0 ? now : null,
                failures == 0 ? null : $"{failures} request(s) failed; successful matches were preserved."), cancellationToken);
        }

        return new(games.Count, configured.Length, matched, claimsAdded, artworkCandidates,
            achievementSnapshots, reviewItems, failed);
    }

    private async Task AddConflictReviewAsync(Game game, MetadataFieldCandidate field,
        IReadOnlyList<MetadataClaim> conflicting, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new
        {
            gameId = game.Id,
            game.Title,
            field = field.Field,
            candidate = field.Value,
            provider = field.Provider,
            existing = conflicting.Select(item => new { item.Value, item.SourceId, item.Confidence, item.ManualLock })
        }, JsonOptions);
        var id = DeterministicGuid($"provider-conflict|{game.Id:N}|{field.Field}|{field.Provider}|{field.ExternalId}");
        await store.AddReviewAsync(new(id, "Provider metadata conflicts with an existing high-confidence or manual value.",
            Severity.Warning, ReviewState.Open, payload, DateTimeOffset.UtcNow), cancellationToken);
    }

    private Task SaveValidationSnapshotAsync(ProviderDescriptor descriptor, string state, string message,
        DateTimeOffset? successfulAt, DateTimeOffset now, CancellationToken cancellationToken) =>
        store.UpsertProviderSnapshotAsync(new(
            DeterministicGuid($"provider|{descriptor.Id}"), descriptor.Name, "api-v1", state, null,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{descriptor.Id}|{state}|{now:O}"))).ToLowerInvariant(),
            now, now.AddHours(12), successfulAt, message), cancellationToken);

    private static string ProviderFailureMessage(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: { } status } => $"provider returned HTTP {(int)status}",
        HttpRequestException => "provider endpoint could not be reached",
        TaskCanceledException => "provider request timed out",
        InvalidDataException => "provider returned an invalid response",
        JsonException => "provider returned invalid JSON",
        _ => "provider request could not be completed"
    };

    internal static bool AllowedArtworkUri(ProviderArtworkCandidate candidate, out Uri uri)
    {
        if (!Uri.TryCreate(candidate.Url, UriKind.Absolute, out uri!) || uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo)) return false;
        var allowed = candidate.Provider.ToLowerInvariant() switch
        {
            "igdb" => uri.Host.Equals("images.igdb.com", StringComparison.OrdinalIgnoreCase),
            "mobygames" => IsHostOrSubdomain(uri.Host, "mobygames.com"),
            "screenscraper" => IsHostOrSubdomain(uri.Host, "screenscraper.fr"),
            "retroachievements" => IsHostOrSubdomain(uri.Host, "retroachievements.org"),
            _ => false
        };
        return allowed;
    }

    private static bool IsHostOrSubdomain(string host, string expected) =>
        host.Equals(expected, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith('.' + expected, StringComparison.OrdinalIgnoreCase);

    private static HttpClient CreateArtworkClient() => OutboundHttp.CreateClient(TimeSpan.FromSeconds(20));

    internal static Guid DeterministicGuid(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value))[..16]);
}
