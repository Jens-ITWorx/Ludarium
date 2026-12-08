using Ludarium.Application;

namespace Ludarium.UnitTests;

public sealed class EmulatorUpdatePolicyTests
{
    private const string Report = """
        {"checkedAt":"2026-11-19T10:00:00+00:00","pullRequests":true,"components":[
          {"key":"eden","installed":"sha256:aa","latest":"v0.2.1-ls37","updateAvailable":true,"canApply":true},
          {"key":"playjs","installed":"d44b","latest":null,"updateAvailable":false,"canApply":true,"error":"rate limited"}]}
        """;

    [Fact]
    public void ReadsWhatTheUpdaterFoundPerEmulator()
    {
        var overview = EmulatorUpdatePolicy.Read(Report, new Dictionary<string, string>(), new HashSet<string>());

        Assert.True(overview.Checked);
        Assert.True(overview.PullRequests);
        Assert.Equal("2026-11-19T10:00:00+00:00", overview.CheckedAt);
        Assert.Equal("v0.2.1-ls37", overview.Components["eden"].Latest);
        Assert.True(overview.Components["eden"].UpdateAvailable);
        Assert.Equal("rate limited", overview.Components["playjs"].Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"components":"nope"}""")]
    public void AMissingOrBrokenReportReadsAsNotChecked(string? report)
    {
        var overview = EmulatorUpdatePolicy.Read(report, new Dictionary<string, string>(), new HashSet<string>());

        Assert.False(overview.Checked);
        Assert.False(overview.PullRequests);
        Assert.Empty(overview.Components);
    }

    [Fact]
    public void IgnoresComponentsItDoesNotKnowAndValuesThatAreNotPlainText()
    {
        const string report = """
            {"checkedAt":"2026-11-19T10:00:00+00:00","pullRequests":true,"components":[
              {"key":"<script>","latest":"x","updateAvailable":true},
              {"key":"dolphin","latest":"2609b-ls90<img src=x>","updateAvailable":"yes"}]}
            """;

        var overview = EmulatorUpdatePolicy.Read(report, new Dictionary<string, string>(), new HashSet<string>());

        Assert.False(overview.Components.ContainsKey("<script>"));
        Assert.Null(overview.Components["dolphin"].Latest);
        Assert.False(overview.Components["dolphin"].UpdateAvailable);
    }

    [Fact]
    public void ShowsTheOutcomeOfARequestAndOnlyLinksToAWebAddress()
    {
        var results = new Dictionary<string, string>
        {
            ["eden"] = """{"state":"opened","pullRequest":"http://gitea.test:3000/Jens/Ludarium/pulls/49","finishedAt":"2026-11-19T11:00:00+00:00"}""",
            ["dolphin"] = """{"state":"opened","pullRequest":"javascript:alert(1)"}""",
        };

        var overview = EmulatorUpdatePolicy.Read(Report, results, new HashSet<string> { "playjs" });

        Assert.Equal("opened", overview.Components["eden"].Request!.State);
        Assert.Equal("http://gitea.test:3000/Jens/Ludarium/pulls/49", overview.Components["eden"].Request!.PullRequest);
        Assert.Null(overview.Components["dolphin"].Request!.PullRequest);
        Assert.Equal("requested", overview.Components["playjs"].Request!.State);
    }

    [Theory]
    [InlineData("eden", true)]
    [InlineData("emulatorjs", true)]
    [InlineData("../etc", false)]
    [InlineData("EDEN", false)]
    [InlineData("snes9x", false)]
    public void OnlyListedEmulatorsCanBeRequested(string key, bool allowed) =>
        Assert.Equal(allowed, EmulatorUpdatePolicy.CanRequest(key));
}
