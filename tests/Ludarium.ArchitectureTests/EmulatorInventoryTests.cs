using Ludarium.Application;

namespace Ludarium.ArchitectureTests;

public sealed class EmulatorInventoryTests
{
    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Dockerfile.unraid"))) directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }

    [Theory]
    [InlineData("Dockerfile")]
    [InlineData("Dockerfile.unraid")]
    public void TheListedVersionsAreTheOnesTheImageIsBuiltFrom(string dockerfile)
    {
        var text = File.ReadAllText(Path.Combine(Root(), dockerfile));

        Assert.Contains($"ARG EMULATORJS_VERSION={EmulatorInventory.EmulatorJsVersion}", text, StringComparison.Ordinal);
        Assert.Contains($"ARG PLAYJS_SOURCE_COMMIT={EmulatorInventory.PlayJsCommit}", text, StringComparison.Ordinal);
        Assert.Contains($"ARG N64WASM_COMMIT={EmulatorInventory.N64WasmCommit}", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheListedSidecarsAreTheOnesTheirImagesAreBuiltFrom()
    {
        Assert.Contains($"linuxserver/dolphin:{EmulatorInventory.DolphinImage}@", File.ReadAllText(Path.Combine(Root(), "Dockerfile.dolphin-controller")), StringComparison.Ordinal);
        Assert.Contains($"linuxserver/eden@{EmulatorInventory.EdenImage}", File.ReadAllText(Path.Combine(Root(), "Dockerfile.eden-controller")), StringComparison.Ordinal);
        Assert.Contains($"ARG EGLANTINE_VERSION={EmulatorInventory.EglantineVersion}", File.ReadAllText(Path.Combine(Root(), "Dockerfile.eglantine-controller")), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryPlayablePlatformBelongsToAListedEmulator()
    {
        var listed = EmulatorInventory.All.SelectMany(component => component.Platforms).ToHashSet(StringComparer.Ordinal);

        foreach (var platform in BrowserPlayPolicy.DescribePlatforms())
            Assert.Contains(platform.Platform, listed);
        foreach (var player in NativeRemotePlayerRegistry.All)
            foreach (var platform in player.Platforms)
                Assert.Contains(platform, listed);
        Assert.All(EmulatorInventory.All.Where(component => component.Sidecar), component =>
            Assert.Contains(NativeRemotePlayerRegistry.All, player => player.Key == component.PlayerKey));
    }

    [Fact]
    public void TheUpdateCheckCoversEveryPinnedFile()
    {
        var script = File.ReadAllText(Path.Combine(Root(), "deploy", "check_emulator_updates.py"));

        foreach (var file in new[] { "src/Ludarium.Application/EmulatorInventory.cs", "deploy/run-managed-validation.sh", "THIRD_PARTY_NOTICES.md" })
            Assert.Contains(file, script, StringComparison.Ordinal);
    }
}
