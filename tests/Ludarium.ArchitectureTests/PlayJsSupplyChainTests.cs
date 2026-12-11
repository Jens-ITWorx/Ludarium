namespace Ludarium.ArchitectureTests;

public sealed class PlayJsSupplyChainTests
{
    [Fact]
    public void ProductionImagesBuildPlayJsFromOnePinnedSourceToolchain()
    {
        var root = FindRepositoryRoot();
        var standard = Stage(File.ReadAllText(Path.Combine(root, "Dockerfile")));
        var unraid = Stage(File.ReadAllText(Path.Combine(root, "Dockerfile.unraid")));

        Assert.Equal(standard, unraid);
        Assert.Contains("FROM emscripten/emsdk:4.0.1@sha256:b768192dc2511004995863f9ef910c3e22f700e24d587f0a092d65b872d3b29f AS playjs", standard, StringComparison.Ordinal);
        Assert.Contains("PLAYJS_SOURCE_COMMIT=1f27232772e484bfb79364b751b84f41f4c87481", standard, StringComparison.Ordinal);
        Assert.Contains("git fetch --depth 1 origin \"${PLAYJS_SOURCE_COMMIT}\"", standard, StringComparison.Ordinal);
        Assert.Contains("test \"$(git rev-parse HEAD)\" = \"${PLAYJS_SOURCE_COMMIT}\"", standard, StringComparison.Ordinal);
        Assert.Contains("git submodule update --init --recursive", standard, StringComparison.Ordinal);
        Assert.Contains("emcmake cmake --preset wasm-ninja", standard, StringComparison.Ordinal);
        Assert.Contains("cmake --build --preset wasm-ninja-release", standard, StringComparison.Ordinal);
        Assert.Contains("build_cmake/build/wasm-ninja/Source/ui_js/Release/Play.js", standard, StringComparison.Ordinal);
        Assert.Contains("build_cmake/build/wasm-ninja/Source/ui_js/Release/Play.wasm", standard, StringComparison.Ordinal);
        Assert.Contains("source_commit=${PLAYJS_SOURCE_COMMIT}", standard, StringComparison.Ordinal);
        Assert.Contains("emscripten_version=4.0.1", standard, StringComparison.Ordinal);
        Assert.Contains("CMAKE_SHA256=5a1133ff103c71eb5120e2cc3de922733e7d8a26a98ae716397e8676adb367bf", standard, StringComparison.Ordinal);
        Assert.Contains("echo \"${CMAKE_SHA256}  /tmp/cmake.tar.gz\" | sha256sum -c -", standard, StringComparison.Ordinal);
        Assert.DoesNotContain("playjs.purei.org", standard, StringComparison.Ordinal);
        Assert.DoesNotContain("PLAYJS_JS_SHA256", standard, StringComparison.Ordinal);
        Assert.DoesNotContain("PLAYJS_WASM_SHA256", standard, StringComparison.Ordinal);
    }

    [Fact]
    public void FullValidationRequalifiesTheSourceBuiltRuntimeInARealBrowser()
    {
        var root = FindRepositoryRoot();
        var managed = File.ReadAllText(Path.Combine(root, "deploy", "run-managed-validation.sh"));
        var qualification = File.ReadAllText(Path.Combine(root, "deploy", "run-playjs-qualification.sh"));

        Assert.Contains("sh deploy/run-playjs-qualification.sh", managed, StringComparison.Ordinal);
        Assert.Contains("6aea567889af50ead03e76249b5b669cac564735b3381f357416f28c38f69669", qualification, StringComparison.Ordinal);
        Assert.Contains("live-browserplay-ps2.mjs", qualification, StringComparison.Ordinal);
        Assert.Contains(":/library/ps2-fixture:ro", qualification, StringComparison.Ordinal);
        Assert.Contains("mcr.microsoft.com/playwright:v1.62.1-noble@sha256:dcc5531e97840b9b5e794f2814476b21571c5124a3fca2267d73041f56e7580e", qualification, StringComparison.Ordinal);
    }

    private static string Stage(string dockerfile)
    {
        const string startMarker = " AS playjs";
        const string endMarker = " AS n64wasm";
        var marker = dockerfile.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(marker >= 0, "The Play!.js build stage must be present.");
        // The stage begins at its FROM line, so the pinned toolchain image is part of the compared text.
        var start = dockerfile.LastIndexOf('\n', marker) + 1;
        var end = dockerfile.IndexOf(endMarker, marker, StringComparison.Ordinal);
        Assert.True(end > start, "The Play!.js build stage must be present.");
        return dockerfile[start..end].ReplaceLineEndings("\n");
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ludarium.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("The Ludarium repository root was not found.");
    }
}
