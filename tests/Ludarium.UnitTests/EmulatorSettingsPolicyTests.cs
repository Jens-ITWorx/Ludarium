using Ludarium.Application;

namespace Ludarium.UnitTests;

public sealed class EmulatorSettingsPolicyTests
{
    private static Dictionary<string, string> Values(params (string Key, string Value)[] items) =>
        items.ToDictionary(item => item.Key, item => item.Value);

    [Fact]
    public void OnlyListedSettingsAndValuesCanBeSaved()
    {
        Assert.Null(EmulatorSettingsPolicy.Validate(Values(("rewindEnabled", "disabled"), ("shader", "crt-zfast"))));
        Assert.NotNull(EmulatorSettingsPolicy.Validate(Values(("save-state-location", "download"))));
        Assert.NotNull(EmulatorSettingsPolicy.Validate(Values(("shader", "../../evil.glslp"))));
    }

    [Fact]
    public void TheGameWinsOverThePlatformSettingBySetting()
    {
        var effective = EmulatorSettingsPolicy.Effective(
            Values(("rewindEnabled", "disabled"), ("ff-ratio", "2.0")), Values(("rewindEnabled", "enabled")));

        Assert.Equal("enabled", effective["rewindEnabled"]);
        Assert.Equal("2.0", effective["ff-ratio"]);
    }

    [Fact]
    public void AStoredValueNoLongerAllowedIsLeftOut()
    {
        Assert.Empty(EmulatorSettingsPolicy.Effective(Values(("shader", "removed-filter"), ("gone", "x")), Values()));
    }

    [Theory]
    [InlineData("snes", true)]
    [InlineData("psx", true)]
    [InlineData("ps2", false)]
    [InlineData("n64", false)]
    [InlineData("wii", false)]
    [InlineData(null, false)]
    public void OnlyTheEmulatorJsPlayerHasTheseSettings(string? platform, bool expected) =>
        Assert.Equal(expected, EmulatorSettingsPolicy.IsConfigurable(platform));
}
