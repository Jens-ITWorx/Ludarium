using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Npgsql;

namespace Ludarium.Infrastructure;

/// <summary>One verified catalog backup in the backup directory.</summary>
public sealed record DatabaseBackup(string Name, long Size, DateTimeOffset CreatedAt, string? Sha256);

/// <summary>The backup directory as the API reports it.</summary>
public sealed record DatabaseBackupInventory(bool Enabled, string? Directory, IReadOnlyList<DatabaseBackup> Items);

/// <summary>
/// Writes, verifies and prunes <c>pg_dump</c> custom-format backups of the catalog database.
/// </summary>
/// <remarks>
/// A backup is written to a <c>.partial</c> file, accepted only when <c>pg_restore --list</c> can read
/// it, then renamed into place with owner-only permissions and a <c>.sha256</c> sidecar. Pruning only
/// ever touches files this service named; anything else in the directory is left alone. The database
/// password reaches <c>pg_dump</c> through its environment, never its command line.
/// </remarks>
public sealed partial class DatabaseBackupService(string connectionString, string? directory, string toolDirectory = "")
{
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromMinutes(30);

    /// <summary>Whether a backup directory is configured (<c>LUDARIUM_BACKUP_PATH</c>).</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(directory);

    public DatabaseBackupInventory List()
    {
        if (!Enabled || !Directory.Exists(directory)) return new(Enabled, directory, []);
        var items = Directory.EnumerateFiles(directory!, "*.dump")
            .Select(path => (Path: path, Created: CreatedAt(Path.GetFileName(path))))
            .Where(item => item.Created is not null)
            .OrderByDescending(item => item.Created)
            .Select(item => new DatabaseBackup(Path.GetFileName(item.Path), new FileInfo(item.Path).Length, item.Created!.Value, ReadChecksum(item.Path)))
            .ToArray();
        return new(true, directory, items);
    }

    /// <summary>Write a verified backup and keep only the newest <paramref name="keep"/> of them.</summary>
    public async Task<DatabaseBackup> CreateAsync(int keep, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!Enabled) throw new InvalidOperationException("No backup directory is configured. Set LUDARIUM_BACKUP_PATH to a mounted, writable directory.");
        Directory.CreateDirectory(directory!);
        var name = $"ludarium-{now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}.dump";
        var target = Path.Combine(directory!, name);
        var partial = target + ".partial";
        var database = new NpgsqlConnectionStringBuilder(connectionString);
        try
        {
            await RunAsync("pg_dump", ["--format=custom", "--no-password", "--host", database.Host ?? "127.0.0.1",
                "--port", database.Port.ToString(CultureInfo.InvariantCulture), "--username", database.Username ?? "ludarium",
                "--file", partial, database.Database ?? "ludarium"], database.Password, cancellationToken);
            if (new FileInfo(partial).Length == 0) throw new InvalidOperationException("pg_dump produced an empty backup.");
            await RunAsync("pg_restore", ["--list", partial], null, cancellationToken);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(partial, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            string checksum;
            await using (var stream = File.OpenRead(partial))
                checksum = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
            File.Move(partial, target);
            await File.WriteAllTextAsync(target + ".sha256", $"{checksum}  {name}\n", cancellationToken);
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
        Prune(keep);
        return new(name, new FileInfo(target).Length, now, ReadChecksum(target));
    }

    /// <summary>Delete all but the newest <paramref name="keep"/> backups this service wrote.</summary>
    public int Prune(int keep)
    {
        if (!Enabled || !Directory.Exists(directory)) return 0;
        var stale = List().Items.Skip(Math.Max(1, keep)).ToArray();
        foreach (var backup in stale)
        {
            var path = Path.Combine(directory!, backup.Name);
            File.Delete(path);
            if (File.Exists(path + ".sha256")) File.Delete(path + ".sha256");
        }
        return stale.Length;
    }

    /// <summary>When a backup named by this service was taken, or null for any other file name.</summary>
    public static DateTimeOffset? CreatedAt(string fileName)
    {
        var match = BackupName().Match(fileName);
        return match.Success && DateTimeOffset.TryParseExact(match.Groups[1].Value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created) ? created : null;
    }

    private static string? ReadChecksum(string path)
    {
        var sidecar = path + ".sha256";
        if (!File.Exists(sidecar)) return null;
        var text = File.ReadAllText(sidecar).Trim();
        return text.Length >= 64 ? text[..64] : null;
    }

    private async Task RunAsync(string tool, IReadOnlyList<string> arguments, string? password, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(string.IsNullOrEmpty(toolDirectory) ? tool : Path.Combine(toolDirectory, tool))
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (password is not null) start.Environment["PGPASSWORD"] = password;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} could not be started.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ToolTimeout);
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        await output;
        var message = (await error).Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{tool} failed with exit code {process.ExitCode}: {(message.Length > 500 ? message[..500] : message)}");
    }

    [GeneratedRegex(@"^ludarium-(\d{8}T\d{6}Z)\.dump$")]
    private static partial Regex BackupName();
}
