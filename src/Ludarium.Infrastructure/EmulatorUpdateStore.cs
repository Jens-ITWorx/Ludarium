using System.Text;
using System.Text.Json;
using Ludarium.Application;

namespace Ludarium.Infrastructure;

/// <summary>
/// The folder Ludarium shares with the updater sidecar (ADR 0098): the updater writes
/// <c>report.json</c> and <c>requests/&lt;key&gt;.result.json</c>, Ludarium writes
/// <c>requests/&lt;key&gt;.json</c>. Without a configured folder the feature is off.
/// </summary>
public sealed class EmulatorUpdateStore(string? root)
{
    public bool Configured => !string.IsNullOrWhiteSpace(root) && Directory.Exists(root);

    public EmulatorUpdateOverview Read()
    {
        if (!Configured) return EmulatorUpdatePolicy.Read(null, new Dictionary<string, string>(), new HashSet<string>(), configured: false);
        var requests = Path.Combine(root!, "requests");
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        var pending = new HashSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(requests))
        {
            foreach (var file in Directory.EnumerateFiles(requests, "*.json"))
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".result.json", StringComparison.Ordinal))
                {
                    var key = name[..^".result.json".Length];
                    if (EmulatorUpdatePolicy.CanRequest(key) && ReadBounded(file) is { } text) results[key] = text;
                }
                else if (EmulatorUpdatePolicy.CanRequest(Path.GetFileNameWithoutExtension(name)))
                {
                    pending.Add(Path.GetFileNameWithoutExtension(name));
                }
            }
        }
        return EmulatorUpdatePolicy.Read(ReadBounded(Path.Combine(root!, "report.json")), results, pending);
    }

    /// <summary>Leaves a request for the updater. Returns false when the folder is not there.</summary>
    public bool Request(string key, DateTimeOffset now)
    {
        if (!EmulatorUpdatePolicy.CanRequest(key)) throw new ArgumentException("Unknown emulator.", nameof(key));
        if (!Configured) return false;
        var requests = Path.Combine(root!, "requests");
        Directory.CreateDirectory(requests);
        var target = Path.Combine(requests, $"{key}.json");
        var temporary = Path.Combine(requests, $".{key}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(temporary, JsonSerializer.Serialize(new { key, requestedAt = now.ToString("O") }), Encoding.UTF8);
        File.Move(temporary, target, overwrite: true);
        return true;
    }

    private static string? ReadBounded(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > EmulatorUpdatePolicy.MaxFileBytes) return null;
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
