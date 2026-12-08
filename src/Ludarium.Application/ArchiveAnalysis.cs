using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Ludarium.Domain;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace Ludarium.Application;

public sealed record ArchiveLimits(int MaxMembers = 10_000, long MaxMetadataBytes = 4 * 1024 * 1024,
    long MaxExpandedBytes = 8L * 1024 * 1024 * 1024, decimal MaxExpansionRatio = 1_000,
    int MaxPathLength = 1_024);

public sealed record ArchiveInspection(IReadOnlyList<ArchiveMember> Members,
    IReadOnlyList<string> Findings, bool Complete);

public static class ArchiveAnalysis
{
    public static ArchiveInspection InspectSevenZip(Guid artifactId, Stream stream, ArchiveLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        limits ??= new ArchiveLimits();
        if (!stream.CanRead || !stream.CanSeek) throw new ArgumentException("7z inspection requires a readable, seekable stream.", nameof(stream));
        stream.Position = 0;
        using var archive = SevenZipArchive.OpenArchive(stream, new ReaderOptions { LeaveStreamOpen = true });
        return InspectEntries(artifactId, archive.Entries.Select(entry => new MemberHeader(
            entry.Key ?? string.Empty, entry.CompressedSize, entry.Size, entry.IsDirectory)), limits, cancellationToken);
    }

    public static ArchiveInspection InspectZip(Guid artifactId, Stream stream, ArchiveLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        limits ??= new ArchiveLimits();
        if (!stream.CanRead || !stream.CanSeek) throw new ArgumentException("ZIP inspection requires a readable, seekable stream.", nameof(stream));
        stream.Position = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        return InspectEntries(artifactId, archive.Entries.Select(entry => new MemberHeader(
            entry.FullName, entry.CompressedLength, entry.Length, entry.FullName.EndsWith('/'))), limits, cancellationToken);
    }

    private static ArchiveInspection InspectEntries(Guid artifactId, IEnumerable<MemberHeader> entries,
        ArchiveLimits limits, CancellationToken cancellationToken)
    {
        var members = new List<ArchiveMember>();
        var findings = new List<string>();
        long metadataBytes = 0;
        long expandedBytes = 0;
        long compressedBytes = 0;

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (members.Count >= limits.MaxMembers)
            {
                findings.Add($"Archive member limit of {limits.MaxMembers} was reached.");
                break;
            }

            metadataBytes = checked(metadataBytes + Encoding.UTF8.GetByteCount(entry.Path));
            if (metadataBytes > limits.MaxMetadataBytes)
            {
                findings.Add("Archive metadata exceeds the configured byte limit.");
                break;
            }
            if (entry.Path.Length > limits.MaxPathLength)
            {
                findings.Add($"Archive member path exceeds {limits.MaxPathLength} characters.");
                continue;
            }

            expandedBytes = checked(expandedBytes + entry.UncompressedSize);
            compressedBytes = checked(compressedBytes + entry.CompressedSize);
            if (expandedBytes > limits.MaxExpandedBytes)
            {
                findings.Add("Declared expanded archive size exceeds the configured limit.");
                break;
            }
            // Solid formats such as 7z may not expose a meaningful compressed size per member.
            // Apply the ratio gate only when the archive supplied that evidence; the absolute
            // expanded-size and member-count limits still bound header-only inspection.
            if (expandedBytes > 0 && compressedBytes > 0 && (decimal)expandedBytes / compressedBytes > limits.MaxExpansionRatio)
            {
                findings.Add("Declared archive expansion ratio exceeds the configured limit.");
                break;
            }

            var normalized = entry.Path.Replace('\\', '/');
            var unsafePath = IsUnsafeMemberPath(normalized);
            if (unsafePath) findings.Add("Archive contains a member path that would escape an extraction root; it was recorded but never extracted.");
            var sequence = members.Count;
            var memberId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{artifactId:N}|{sequence}|{normalized}"))[..16]);
            members.Add(new(memberId, artifactId, sequence, normalized, entry.CompressedSize, entry.UncompressedSize,
                entry.IsDirectory, unsafePath, null));
        }

        return new(members, findings.Distinct(StringComparer.Ordinal).ToArray(), findings.Count == 0);
    }

    private static bool IsUnsafeMemberPath(string path) =>
        Path.IsPathFullyQualified(path) || path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(x => x == "..");

    private sealed record MemberHeader(string Path, long CompressedSize, long UncompressedSize, bool IsDirectory);
}
