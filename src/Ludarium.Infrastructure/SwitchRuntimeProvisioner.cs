using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

/// <summary>
/// Copies only verified, operator-uploaded keys into the app-owned configuration of the Switch-family
/// player they belong to: Switch keys to Eden, Switch 2 keys to Eglantine (ADR 0099).
/// </summary>
public sealed class SwitchRuntimeProvisioner(string? configuredRoot, string? configuredSwitch2Root = null)
{
    private readonly string? root = NormalizeRoot(configuredRoot, "LUDARIUM_SWITCH_KEYS_ROOT");
    private readonly string? switch2Root = NormalizeRoot(configuredSwitch2Root, "LUDARIUM_SWITCH2_KEYS_ROOT");

    public bool Configured => root is not null;

    public bool ConfiguredFor(string platform) => RootFor(platform) is not null;

    private string? RootFor(string platform) => platform.ToLowerInvariant() switch
    {
        "switch" => root,
        "switch2" => switch2Root,
        _ => null
    };

    public async Task ProvisionAsync(FirmwareAsset asset, FirmwareVaultFileStore vault, CancellationToken ct)
    {
        var fileName = RuntimeFileName(asset.Slot);
        var root = RootFor(asset.Platform);
        if (root is null || fileName is null) return;
        var content = await vault.OpenAsync(asset, ct)
            ?? throw new FirmwareIntegrityException("The selected Switch key file is missing from the firmware vault.");
        await using var input = content.Content;
        Directory.CreateDirectory(root);
        var destination = Path.Combine(root, fileName);
        var temporary = Path.Combine(root, $".{fileName}.{Guid.NewGuid():N}.uploading");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                RestrictToOwner(temporary);
                await input.CopyToAsync(output, ct);
                await output.FlushAsync(ct);
            }
            File.Move(temporary, destination, true);
            RestrictToOwner(destination);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void Remove(FirmwareAsset asset)
    {
        var fileName = RuntimeFileName(asset.Slot);
        var root = RootFor(asset.Platform);
        if (root is null || fileName is null) return;
        var path = Path.Combine(root, fileName);
        if (File.Exists(path)) File.Delete(path);
    }

    private static string? RuntimeFileName(string slot)
    {
        return slot.ToLowerInvariant() switch
        {
            "prod-keys" => "prod.keys",
            "title-keys" => "title.keys",
            _ => null
        };
    }

    private static string? NormalizeRoot(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Path.IsPathFullyQualified(value))
            throw new InvalidOperationException($"{name} must be an absolute app-owned path.");
        return Path.GetFullPath(value);
    }

    private static void RestrictToOwner(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
