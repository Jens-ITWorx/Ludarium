using System.Text;
using System.Text.Json;
using Ludarium.Domain;

namespace Ludarium.Application;

public sealed record BrowserGameDataBinding(Guid ArtifactId, long ArtifactVersion, string Core,
    string? ArtifactSha256);

public static class BrowserGameDataPolicy
{
    public const string SourceType = "BrowserPlayerV1";
    public static IReadOnlyList<string> AutomaticRestoreCores { get; } = Array.AsReadOnly([
        "fceumm",
        "gambatte",
        "melonds",
        "mgba",
        "snes9x",
        "ppsspp",
        "pcsx_rearmed",
        "n64wasm",
        "genesis_plus_gx"
    ]);

    public static bool SupportsAutomaticRestore(string? core) =>
        core is not null && AutomaticRestoreCores.Contains(core, StringComparer.OrdinalIgnoreCase);

    public static Guid StableEntryId(Guid gameId, string core, GameDataKind kind)
    {
        if (gameId == Guid.Empty || string.IsNullOrWhiteSpace(core))
            throw new ArgumentException("A game and emulator core are required for browser game data.");
        var input = Encoding.UTF8.GetBytes($"ludarium-browser-data:{gameId:D}:{core.Trim().ToLowerInvariant()}:{kind}");
        var hash = System.Security.Cryptography.SHA256.HashData(input);
        return new Guid(hash.AsSpan(0, 16));
    }

    public static string EncodeBinding(Guid artifactId, long artifactVersion, string core, string? artifactSha256)
    {
        if (!SupportsAutomaticRestore(core))
            throw new ArgumentException("Automatic restore is not fixture-verified for this core.", nameof(core));
        if (artifactId == Guid.Empty || artifactVersion < 1)
            throw new ArgumentException("A versioned artifact identity is required for automatic restore.");
        var binding = new BrowserGameDataBinding(artifactId, artifactVersion, core,
            NormalizeSha256(artifactSha256));
        return Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(binding));
    }

    public static bool Matches(string? sourceType, string? sourceId, BrowserPlaySession session,
        Artifact artifact)
    {
        if (!string.Equals(sourceType, SourceType, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(sourceId) ||
            sourceId.Length > 2048 || !SupportsAutomaticRestore(session.Core)) return false;
        try
        {
            var binding = JsonSerializer.Deserialize<BrowserGameDataBinding>(Convert.FromBase64String(sourceId));
            if (binding is null || binding.ArtifactId != session.ArtifactId || binding.ArtifactId != artifact.Id ||
                binding.ArtifactVersion != artifact.Version ||
                !string.Equals(binding.Core, session.Core, StringComparison.OrdinalIgnoreCase)) return false;
            var expectedSha = NormalizeSha256(binding.ArtifactSha256);
            if (binding.ArtifactSha256 is not null && expectedSha is null) return false;
            return expectedSha is null || expectedSha.Equals(NormalizeSha256(artifact.Sha256), StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return false;
        }
    }

    private static string? NormalizeSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim().ToLowerInvariant();
        return normalized.Length == 64 && normalized.All(Uri.IsHexDigit) ? normalized : null;
    }
}
