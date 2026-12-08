using Ludarium.Domain;

namespace Ludarium.Application;

public static class FirmwarePolicy
{
    private static readonly Dictionary<string, FirmwareRequirement> Requirements = new(StringComparer.OrdinalIgnoreCase)
    {
        ["psx/bios"] = Requirement("psx", "bios", FirmwareAssetKind.Bios, "PlayStation BIOS",
            "Release-qualified browser runtime; personal BIOS optional", true, 4L * 1024 * 1024, ".bin", ".rom"),
        ["ps2/bios"] = Requirement("ps2", "bios", FirmwareAssetKind.Bios, "PlayStation 2 BIOS",
            "Play!.js browser runtime uses its built-in HLE BIOS; retained for future native compatibility", false,
            16L * 1024 * 1024, ".bin", ".rom"),
        ["switch/prod-keys"] = Requirement("switch", "prod-keys", FirmwareAssetKind.KeySet, "Switch production keys",
            "Provisioned to the isolated Eden runtime when its optional deployment profile is enabled", false, 4L * 1024 * 1024, ".keys", ".txt"),
        ["switch/title-keys"] = Requirement("switch", "title-keys", FirmwareAssetKind.KeySet, "Switch title keys",
            "Provisioned to the isolated Eden runtime when its optional deployment profile is enabled", false, 4L * 1024 * 1024, ".keys", ".txt"),
        ["switch2/prod-keys"] = Requirement("switch2", "prod-keys", FirmwareAssetKind.KeySet, "Switch 2 production keys",
            "Provisioned to the isolated Eglantine runtime when its optional deployment profile is enabled", false, 4L * 1024 * 1024, ".keys", ".txt"),
        ["switch2/title-keys"] = Requirement("switch2", "title-keys", FirmwareAssetKind.KeySet, "Switch 2 title keys",
            "Provisioned to the isolated Eglantine runtime when its optional deployment profile is enabled", false, 4L * 1024 * 1024, ".keys", ".txt")
    };

    public static IReadOnlyList<FirmwareRequirement> Describe() => Requirements.Values
        .OrderBy(value => value.Platform, StringComparer.Ordinal).ThenBy(value => value.Slot, StringComparer.Ordinal).ToArray();

    public static FirmwareRequirement Get(string platform, string slot)
    {
        var key = $"{Normalize(platform)}/{Normalize(slot)}";
        return Requirements.TryGetValue(key, out var requirement)
            ? requirement
            : throw new FirmwareValidationException("This firmware slot is not allowlisted by Ludarium.");
    }

    public static string ValidateFileName(FirmwareRequirement requirement, string fileName)
    {
        var safe = Path.GetFileName(fileName?.Trim());
        if (string.IsNullOrWhiteSpace(safe) || safe.Length > 180 || safe.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new FirmwareValidationException("A safe firmware file name is required.");
        if (!requirement.Extensions.Contains(Path.GetExtension(safe)))
            throw new FirmwareValidationException($"{requirement.Label} accepts only {string.Join(", ", requirement.Extensions.Order())} files.");
        return safe;
    }

    private static string Normalize(string value) => value.Trim().ToLowerInvariant();
    private static FirmwareRequirement Requirement(string platform, string slot, FirmwareAssetKind kind,
        string label, string runtimeState, bool browserDelivery, long maximumBytes, params string[] extensions) =>
        new(platform, slot, kind, label, runtimeState, browserDelivery, maximumBytes,
            new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase));
}

public sealed class FirmwareValidationException(string message) : Exception(message);
public sealed class FirmwareIntegrityException(string message) : Exception(message);
