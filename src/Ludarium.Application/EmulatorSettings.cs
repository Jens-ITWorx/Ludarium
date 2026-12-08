namespace Ludarium.Application;

public sealed record EmulatorOptionValue(string Value, string Label);

public sealed record EmulatorOption(string Key, string Label, string Help, IReadOnlyList<EmulatorOptionValue> Values);

/// <summary>What is stored for one scope. Version 0 means nothing has been saved yet.</summary>
public sealed record EmulatorSettingValues(IReadOnlyDictionary<string, string> Values, long Version);

public sealed record EmulatorPlatformSettings(string Platform, string Emulator, bool Configurable,
    IReadOnlyDictionary<string, string> Values, long Version);

public sealed record EmulatorSettingsOverview(IReadOnlyList<EmulatorOption> Options, IReadOnlyList<EmulatorPlatformSettings> Platforms);

public sealed record GameEmulatorSettings(Guid GameId, string? Platform, bool Configurable,
    IReadOnlyDictionary<string, string> Values, IReadOnlyDictionary<string, string> Inherited, long Version);

public sealed record UpdateEmulatorSettings(Dictionary<string, string> Values, long ExpectedVersion);

public sealed record PlaySessionSettings(IReadOnlyDictionary<string, string> Options);

public interface IEmulatorSettingsStore
{
    Task<IReadOnlyDictionary<string, EmulatorSettingValues>> ListPlatformEmulatorSettingsAsync(CancellationToken cancellationToken);
    Task<EmulatorSettingValues> SavePlatformEmulatorSettingsAsync(string platform, IReadOnlyDictionary<string, string> values,
        long expectedVersion, string actor, CancellationToken cancellationToken);
    Task<EmulatorSettingValues> GetGameEmulatorSettingsAsync(Guid gameId, CancellationToken cancellationToken);
    Task<EmulatorSettingValues> SaveGameEmulatorSettingsAsync(Guid gameId, IReadOnlyDictionary<string, string> values,
        long expectedVersion, string actor, CancellationToken cancellationToken);
}

/// <summary>
/// The settings Ludarium may hand to the EmulatorJS player. Each one is a fixed list of values the
/// player's own menu offers, so a stored value can never become free text that reaches a core.
/// </summary>
public static class EmulatorSettingsPolicy
{
    private static EmulatorOptionValue[] Plain(params string[] values) =>
        values.Select(value => new EmulatorOptionValue(value, value)).ToArray();

    private static readonly EmulatorOptionValue[] Switch = [new("enabled", "On"), new("disabled", "Off")];
    private static readonly EmulatorOptionValue[] Ratios = Plain("1.5", "2.0", "3.0", "4.0", "5.0", "8.0");

    public static IReadOnlyList<EmulatorOption> Options { get; } =
    [
        new("shader", "Screen filter", "How the picture is drawn. CRT filters imitate an old television.",
        [
            new("disabled", "None"), new("crt-easymode.glslp", "CRT easymode"), new("crt-geom.glslp", "CRT geom"),
            new("crt-zfast", "CRT zfast"), new("2xScaleHQ.glslp", "2xScaleHQ"), new("4xScaleHQ.glslp", "4xScaleHQ"),
            new("bicubic", "Bicubic"), new("sabr", "SABR")
        ]),
        new("vsync", "VSync", "Matches the picture to the display, which can add a little input delay.", Switch),
        new("rewindEnabled", "Rewind", "Lets you step back through play. Uses more memory, so turn it off for heavy games.", Switch),
        new("rewind-granularity", "Rewind step", "Frames between rewind points; a higher value uses less memory.",
            Plain("1", "3", "6", "12", "25", "50", "100")),
        new("ff-ratio", "Fast-forward speed", "How many times faster fast-forward runs.", Ratios),
        new("sm-ratio", "Slow-motion speed", "How many times slower slow motion runs.", Ratios),
        new("save-save-interval", "Automatic save", "How often the game's own save is stored in Ludarium.",
        [
            new("0", "Off"), new("30", "30 seconds"), new("60", "1 minute"), new("300", "5 minutes"),
            new("600", "10 minutes"), new("900", "15 minutes"), new("1800", "30 minutes")
        ])
    ];

    /// <summary>Play!.js and N64Wasm are Ludarium's own players and have no such menu.</summary>
    public static bool IsConfigurable(string? platform) =>
        BrowserPlayPolicy.GetPlatform(platform) is { Core: not "playjs" and not "n64wasm" };

    /// <summary>The reason these values may not be saved, or null when all of them are allowed.</summary>
    public static string? Validate(IReadOnlyDictionary<string, string> values)
    {
        foreach (var (key, value) in values)
        {
            var option = Options.FirstOrDefault(item => item.Key == key);
            if (option is null) return $"'{key}' is not an emulator setting Ludarium manages.";
            if (option.Values.All(item => item.Value != value)) return $"'{value}' is not an allowed value for {option.Label}.";
        }
        return null;
    }

    /// <summary>The values to play with: the game's own over the platform's, with anything no longer allowed left out.</summary>
    public static IReadOnlyDictionary<string, string> Effective(IReadOnlyDictionary<string, string> platform,
        IReadOnlyDictionary<string, string> game)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var option in Options)
        {
            var value = game.TryGetValue(option.Key, out var own) ? own : platform.GetValueOrDefault(option.Key);
            if (value is not null && option.Values.Any(item => item.Value == value)) merged[option.Key] = value;
        }
        return merged;
    }
}
