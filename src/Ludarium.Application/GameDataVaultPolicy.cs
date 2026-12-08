using Ludarium.Domain;

namespace Ludarium.Application;

public static class GameDataVaultPolicy
{
    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".com", ".scr", ".msi", ".bat", ".cmd", ".ps1", ".psm1",
        ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".sh", ".appimage"
    };

    public static GameDataEntryInput Normalize(GameDataEntryInput input)
    {
        if (!Enum.IsDefined(input.Kind)) throw new ArgumentException("Game-data kind is not supported.", nameof(input));
        return new(input.Kind,
            CleanRequired(input.Name, "Vault entry name", 120),
            Clean(input.Emulator, "Emulator", 80),
            Clean(input.Device, "Device", 80),
            Clean(input.Notes, "Notes", 1000));
    }

    public static GameDataMetadataInput Normalize(GameDataMetadataInput input) => new(
        CleanRequired(input.Name, "Vault entry name", 120),
        Clean(input.Emulator, "Emulator", 80),
        Clean(input.Device, "Device", 80),
        Clean(input.Notes, "Notes", 1000));

    public static string ValidateFileName(string fileName)
    {
        var cleaned = CleanRequired(fileName, "Filename", 160);
        if (cleaned.IndexOfAny(['/', '\\']) >= 0 || cleaned.Any(char.IsControl))
            throw new ArgumentException("Filename must be a single safe file name.", nameof(fileName));
        if (cleaned is "." or "..") throw new ArgumentException("Filename is not valid.", nameof(fileName));
        if (ExecutableExtensions.Contains(Path.GetExtension(cleaned)))
            throw new ArgumentException("Executable and script files are not accepted by the game-data vault.", nameof(fileName));
        return cleaned;
    }

    private static string CleanRequired(string? value, string label, int maximum) =>
        Clean(value, label, maximum) ?? throw new ArgumentException($"{label} is required.");

    private static string? Clean(string? value, string label, int maximum)
    {
        var cleaned = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (cleaned?.Length > maximum) throw new ArgumentException($"{label} cannot exceed {maximum} characters.");
        return cleaned;
    }
}
