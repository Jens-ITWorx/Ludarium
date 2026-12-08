using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

/// <summary>Copies only verified, operator-uploaded Switch keys into app-owned Eden configuration.</summary>
public sealed class SwitchRuntimeProvisioner(string? configuredRoot)
{
    private readonly string? root = NormalizeRoot(configuredRoot);

    public bool Configured => root is not null;

    public async Task ProvisionAsync(FirmwareAsset asset, FirmwareVaultFileStore vault, CancellationToken ct)
    {
        var fileName = RuntimeFileName(asset.Platform, asset.Slot);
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
        var fileName = RuntimeFileName(asset.Platform, asset.Slot);
        if (root is null || fileName is null) return;
        var path = Path.Combine(root, fileName);
        if (File.Exists(path)) File.Delete(path);
    }

    private static string? RuntimeFileName(string platform, string slot)
    {
        if (!platform.Equals("switch", StringComparison.OrdinalIgnoreCase)) return null;
        return slot.ToLowerInvariant() switch
        {
            "prod-keys" => "prod.keys",
            "title-keys" => "title.keys",
            _ => null
        };
    }

    private static string? NormalizeRoot(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Path.IsPathFullyQualified(value))
            throw new InvalidOperationException("LUDARIUM_SWITCH_KEYS_ROOT must be an absolute app-owned path.");
        return Path.GetFullPath(value);
    }

    private static void RestrictToOwner(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
