using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ludarium.Application;

/// <summary>What the updater sidecar last found for one emulator, and what became of an update request.</summary>
public sealed record EmulatorUpdate(string? Latest, bool UpdateAvailable, string? Error, EmulatorUpdateRequest? Request);

public sealed record EmulatorUpdateRequest(string State, string? PullRequest, string? Message, string? At);

public sealed record EmulatorUpdateOverview(bool Configured, bool Checked, bool PullRequests, string? CheckedAt,
    IReadOnlyDictionary<string, EmulatorUpdate> Components);

/// <summary>
/// Reads the updater sidecar's files (ADR 0098). They come from another container, so every value is
/// checked for shape and plain text; anything else reads as absent rather than as an error.
/// </summary>
public static partial class EmulatorUpdatePolicy
{
    public const int MaxFileBytes = 256 * 1024;
    private static readonly HashSet<string> States = ["working", "opened", "up-to-date", "failed"];

    public static bool CanRequest(string key) => EmulatorInventory.All.Any(component => component.Key == key);

    public static EmulatorUpdateOverview Read(string? report, IReadOnlyDictionary<string, string> results,
        IReadOnlySet<string> pending, bool configured = true)
    {
        var found = new Dictionary<string, (string? Latest, bool Available, string? Error)>(StringComparer.Ordinal);
        string? checkedAt = null;
        var pullRequests = false;
        var isChecked = false;
        if (TryParse(report, out var root) && root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("components", out var components) && components.ValueKind == JsonValueKind.Array)
        {
            isChecked = true;
            checkedAt = Text(root, "checkedAt", 40);
            pullRequests = Flag(root, "pullRequests");
            foreach (var component in components.EnumerateArray())
            {
                if (component.ValueKind != JsonValueKind.Object) continue;
                var key = Text(component, "key", 32);
                if (key is null || !CanRequest(key)) continue;
                found[key] = (Text(component, "latest", 100), Flag(component, "updateAvailable"), Text(component, "error", 300));
            }
        }

        var keys = found.Keys.Concat(results.Keys).Concat(pending).Where(CanRequest).Distinct(StringComparer.Ordinal);
        var overview = new Dictionary<string, EmulatorUpdate>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            found.TryGetValue(key, out var item);
            var request = pending.Contains(key)
                ? new EmulatorUpdateRequest("requested", null, null, null)
                : results.TryGetValue(key, out var result) ? ReadResult(result) : null;
            overview[key] = new EmulatorUpdate(item.Latest, item.Available, item.Error, request);
        }

        return new EmulatorUpdateOverview(configured, isChecked, pullRequests, checkedAt, overview);
    }

    private static EmulatorUpdateRequest? ReadResult(string json)
    {
        if (!TryParse(json, out var root) || root.ValueKind != JsonValueKind.Object) return null;
        var state = Text(root, "state", 20);
        if (state is null || !States.Contains(state)) return null;
        var link = Text(root, "pullRequest", 300);
        if (link is not null && !(Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")) link = null;
        return new EmulatorUpdateRequest(state, link, Text(root, "message", 500), Text(root, "finishedAt", 40) ?? Text(root, "startedAt", 40));
    }

    private static bool TryParse(string? json, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxFileBytes) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            root = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? Text(JsonElement element, string name, int max) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text && text.Length <= max && PlainText().IsMatch(text) ? text : null;

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    // Letters, digits and the punctuation of versions, times, links and short messages; no markup.
    [GeneratedRegex(@"^[\p{L}\p{N} .,:;/_+\-=?&%#@'()!*~\[\]]+$")]
    private static partial Regex PlainText();
}
