using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ludarium.Domain;

namespace Ludarium.Application;

/// <summary>A game an artifact is linked to through <c>game_artifact_links</c>.</summary>
public sealed record RomGameLink(Guid GameId, string Title);

/// <summary>A cue sheet, playlist or archive set an artifact belongs to, with the reference that named it.</summary>
public sealed record RomBundleLink(Guid BundleId, BundleKind Kind, string Role, string Reference);

/// <summary>
/// The catalog facts the organiser needs about one artifact under <c>roms/</c>. <see cref="ArchiveDescriptors"/>
/// and <see cref="ArchiveImages"/> count the game files an inspected archive holds.
/// </summary>
public sealed record RomFact(Guid ArtifactId, Guid LibraryId, string RelativePath, ArtifactState State,
    MediaType MediaType, Confidence Confidence, string? Platform, bool ManualPlatform,
    IReadOnlyList<RomGameLink> Games, IReadOnlyList<RomBundleLink> Bundles,
    int ArchiveDescriptors = 0, int ArchiveImages = 0);

/// <summary>How many catalogued files sit under <c>roms/&lt;Folder&gt;</c>; <see cref="LooseFile"/> marks a file directly in <c>roms/</c>.</summary>
public sealed record RomFolderCount(Guid LibraryId, string Folder, int Files, bool LooseFile);

/// <summary>The console folders of one platform in one library, and the one the plan uses.</summary>
public sealed record RomSlice(Guid LibraryId, string Platform, string ConsoleFolder,
    IReadOnlyList<RomFolderCount> Folders, string? FolderNote);

public sealed record RomMove(Guid ArtifactId, Guid LibraryId, string From, string To, string Platform,
    Guid GameId, string Title, string Reason);

public sealed record RomReviewFile(Guid ArtifactId, string Path);

/// <summary>A group of files the plan leaves where it is, and why.</summary>
public sealed record RomReview(Guid LibraryId, string? Platform, string Folder, Guid? GameId, string? Title,
    string Reason, int FileCount, IReadOnlyList<RomReviewFile> Files);

public sealed record RomPlatformSummary(Guid LibraryId, string Platform, string ConsoleFolder, int Files, int Moves, int Review);

public sealed record RomSlicePlan(IReadOnlyList<RomMove> Moves, IReadOnlyList<RomReview> Review, RomPlatformSummary Summary);

/// <summary>
/// The whole proposal. <see cref="Digest"/> is a SHA-256 over the canonical serialisation of the moves
/// and review entries, so a later approval can be bound to exactly this plan (ADR 0101).
/// </summary>
public sealed record RomOrganisationPlan(string Digest, IReadOnlyList<RomMove> Moves,
    IReadOnlyList<RomReview> Review, IReadOnlyList<RomPlatformSummary> Summary);

/// <summary>Read-only access to the facts the organisation plan is computed from.</summary>
public interface IRomOrganisationStore
{
    /// <summary>Files per first-level folder under <c>roms/</c>, for every library.</summary>
    Task<IReadOnlyList<RomFolderCount>> CountRomFoldersAsync(CancellationToken cancellationToken);

    /// <summary>
    /// One page of facts for the artifacts under <c>roms/&lt;folder&gt;/</c> of one library, ordered by
    /// relative path and starting after <paramref name="afterPath"/>.
    /// </summary>
    Task<IReadOnlyList<RomFact>> ListRomFactsAsync(Guid libraryId, IReadOnlyList<string> folders, string? afterPath,
        int limit, CancellationToken cancellationToken);
}

/// <summary>
/// ADR 0101 phase 1: what a tidy <c>roms/</c> tree would look like. Pure: it reads catalog facts and
/// returns a plan; it never touches a file.
/// </summary>
/// <remarks>
/// Target: <c>roms/&lt;console folder&gt;/&lt;Title&gt;/&lt;original file name&gt;</c>. Files that belong
/// together (a game folder, a cue sheet and its tracks, a playlist and its discs, a Switch base game with
/// its updates and DLC, notes and checksums beside a game) form one group; a group moves whole or not at
/// all. Anything uncertain becomes a review entry instead of a move.
/// </remarks>
public static partial class RomOrganisationPolicy
{
    public const string RomsRoot = "roms";

    /// <summary>Archive members that are a disc descriptor; several of them mean several games.</summary>
    public const string ArchiveDescriptorPattern = @"\.(cue|m3u|gdi)$";

    /// <summary>Archive members that are a game image on their own.</summary>
    public const string ArchiveImagePattern =
        @"\.(nes|sfc|smc|z64|n64|v64|gb|gbc|gba|nds|3ds|cia|md|gen|smd|32x|sms|gg|iso|chd|cso|rvz|wbfs|gcm|gcz|wia|cdi|pbp|xci|nsp|nup)$";

    /// <summary>Platforms the organiser never touches: PC games, and PS4/PS5, which Chimera organises.</summary>
    private static readonly HashSet<string> ExcludedPlatforms = new(StringComparer.OrdinalIgnoreCase) { "windows", "ps4", "ps5" };

    private static readonly HashSet<string> SidecarExtensions = new(StringComparer.OrdinalIgnoreCase) { ".nfo", ".sfv", ".txt", ".md5", ".sha1" };

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private const int MaximumFolderNameBytes = 200;
    private const int MaximumReviewFiles = 100;
    private static readonly JsonSerializerOptions CanonicalJson = new();

    [GeneratedRegex(@"\[(?<tid>[0-9A-Fa-f]{16})\]", RegexOptions.CultureInvariant)]
    private static partial Regex SwitchTitleId();

    // ---- entry points ----------------------------------------------------------------------------

    /// <summary>The whole plan from facts already in memory. The API pages through the catalog instead (<see cref="RomOrganisationPlanner"/>).</summary>
    public static RomOrganisationPlan Plan(IEnumerable<RomFact> facts, string? platform = null)
    {
        var inScope = facts.Where(InScope).DistinctBy(fact => fact.ArtifactId).ToArray();
        var (slices, folderReview) = Census(CountFolders(inScope), platform);
        var parts = slices.Select(slice => PlanSlice(slice, inScope.Where(fact => fact.LibraryId == slice.LibraryId &&
            slice.Folders.Any(folder => folder.Folder == Segments(fact.RelativePath)[1])).ToArray()));
        return Combine(parts, folderReview);
    }

    /// <summary>Files per first-level folder under <c>roms/</c>, the same census the store answers in SQL.</summary>
    public static IReadOnlyList<RomFolderCount> CountFolders(IEnumerable<RomFact> facts) => facts.Where(InScope)
        .Select(fact => (fact.LibraryId, Segments: Segments(fact.RelativePath)))
        .GroupBy(item => (item.LibraryId, Folder: item.Segments[1]))
        .Select(group => new RomFolderCount(group.Key.LibraryId, group.Key.Folder, group.Count(), group.Any(item => item.Segments.Length == 2)))
        .OrderBy(item => item.LibraryId).ThenBy(item => item.Folder, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// Splits the census into one slice per platform and library, and reports the folders the organiser
    /// leaves alone. A slice is planned on its own, so the catalog never has to be loaded at once.
    /// </summary>
    public static (IReadOnlyList<RomSlice> Slices, IReadOnlyList<RomReview> Review) Census(
        IReadOnlyList<RomFolderCount> counts, string? platform = null)
    {
        var wanted = string.IsNullOrWhiteSpace(platform) ? null : ArtifactAnalysis.CanonicalPlatform(platform.Trim().ToLowerInvariant());
        var slices = new List<RomSlice>();
        var review = new List<RomReview>();
        foreach (var library in counts.GroupBy(count => count.LibraryId).OrderBy(group => group.Key))
        {
            var loose = library.Where(count => count.LooseFile).ToArray();
            if (loose.Length > 0 && wanted is null)
                review.Add(new(library.Key, null, RomsRoot, null, null,
                    "Files directly in roms/ have no console folder; they are left alone.", loose.Sum(count => count.Files), []));
            var byPlatform = new Dictionary<string, List<RomFolderCount>>(StringComparer.Ordinal);
            foreach (var folder in library.Where(count => !count.LooseFile))
            {
                var folderPlatform = ArtifactAnalysis.PlatformOfDirectory(folder.Folder);
                if (folderPlatform is null || ExcludedPlatforms.Contains(folderPlatform))
                {
                    if (wanted is null)
                        review.Add(new(library.Key, folderPlatform, $"{RomsRoot}/{folder.Folder}", null, null,
                            folderPlatform is null ? "Not a console folder; it is left alone."
                                : folderPlatform == "windows" ? "PC games are left alone; the organiser only tidies console ROMs."
                                : "PS4 and PS5 are left alone; Chimera organises them.",
                            folder.Files, []));
                    continue;
                }
                if (!byPlatform.TryGetValue(folderPlatform, out var list)) byPlatform[folderPlatform] = list = [];
                list.Add(folder);
            }
            foreach (var (slicePlatform, folders) in byPlatform.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (wanted is not null && !string.Equals(wanted, slicePlatform, StringComparison.Ordinal)) continue;
                var ordered = folders.OrderByDescending(folder => folder.Files)
                    .ThenBy(folder => folder.Folder, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(folder => folder.Folder, StringComparer.Ordinal).ToArray();
                var chosen = ordered[0];
                var note = ordered.Length == 1 ? null
                    : $"{string.Join(" and ", ordered.Select(folder => folder.Folder))} {(ordered.Length == 2 ? "both" : "all")} hold {slicePlatform} games; {chosen.Folder} already has the most files ({chosen.Files} of {ordered.Sum(folder => folder.Files)})";
                slices.Add(new(library.Key, slicePlatform, chosen.Folder, ordered, note));
            }
        }
        return (slices, review);
    }

    /// <summary>The moves and review entries for one platform slice.</summary>
    public static RomSlicePlan PlanSlice(RomSlice slice, IReadOnlyList<RomFact> facts)
    {
        var folders = slice.Folders.Select(folder => folder.Folder).ToHashSet(StringComparer.Ordinal);
        var items = facts.Where(InScope).Where(fact => fact.LibraryId == slice.LibraryId)
            .Where(fact => Segments(fact.RelativePath) is { Length: >= 3 } segments && folders.Contains(segments[1]))
            .DistinctBy(fact => fact.ArtifactId)
            .OrderBy(fact => fact.RelativePath, StringComparer.Ordinal).ThenBy(fact => fact.ArtifactId).ToArray();
        var context = new SliceContext(slice, items);
        var units = context.BuildUnits();
        var decisions = units.Select(context.Decide).ToArray();
        context.ResolveConflicts(decisions);

        var moves = new List<RomMove>();
        var review = new List<RomReview>();
        foreach (var decision in decisions)
        {
            if (decision.ReviewReason is not null)
            {
                review.Add(context.ReviewEntry(decision));
                continue;
            }
            for (var position = 0; position < decision.Members.Length; position++)
            {
                var item = items[decision.Members[position]];
                var target = decision.Targets![position];
                if (string.Equals(item.RelativePath, target, StringComparison.Ordinal)) continue;
                moves.Add(new(item.ArtifactId, item.LibraryId, item.RelativePath, target, slice.Platform,
                    decision.Game!.GameId, decision.Game.Title, context.MoveReason(decision, decision.Members[position])));
            }
        }
        var summary = new RomPlatformSummary(slice.LibraryId, slice.Platform, slice.ConsoleFolder, items.Length, moves.Count,
            review.Sum(entry => entry.FileCount));
        return new(moves, review, summary);
    }

    /// <summary>Joins slice plans into one deterministically sorted plan with its digest.</summary>
    public static RomOrganisationPlan Combine(IEnumerable<RomSlicePlan> parts, IEnumerable<RomReview> folderReview)
    {
        var list = parts.ToArray();
        var moves = list.SelectMany(part => part.Moves)
            .OrderBy(move => move.Platform, StringComparer.Ordinal).ThenBy(move => move.LibraryId)
            .ThenBy(move => move.To, StringComparer.Ordinal).ThenBy(move => move.From, StringComparer.Ordinal)
            .ThenBy(move => move.ArtifactId).ToArray();
        var review = list.SelectMany(part => part.Review).Concat(folderReview)
            .OrderBy(entry => entry.Platform ?? string.Empty, StringComparer.Ordinal).ThenBy(entry => entry.LibraryId)
            .ThenBy(entry => entry.Folder, StringComparer.Ordinal)
            .ThenBy(entry => entry.Files.Count > 0 ? entry.Files[0].Path : string.Empty, StringComparer.Ordinal)
            .ThenBy(entry => entry.Reason, StringComparer.Ordinal).ToArray();
        var summary = list.Select(part => part.Summary)
            .OrderBy(entry => entry.Platform, StringComparer.Ordinal).ThenBy(entry => entry.LibraryId).ToArray();
        var canonical = JsonSerializer.SerializeToUtf8Bytes(new { Moves = moves, Review = review }, CanonicalJson);
        return new(Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant(), moves, review, summary);
    }

    /// <summary>
    /// A game title as a folder name that is valid on Windows and Linux: characters either refuses become
    /// spaces, whitespace collapses, leading and trailing dots and spaces go, reserved device names get a
    /// trailing underscore and the name is cut to 200 UTF-8 bytes. Unicode such as ™ or é is kept.
    /// </summary>
    public static string SafeFolderName(string title)
    {
        var builder = new StringBuilder(title.Length);
        foreach (var character in title.Normalize(NormalizationForm.FormC))
            builder.Append(character < 32 || character == 127 || "<>:\"/\\|?*".Contains(character) || char.IsWhiteSpace(character) ? ' ' : character);
        var name = Tidy(builder.ToString());
        if (Encoding.UTF8.GetByteCount(name) > MaximumFolderNameBytes)
        {
            var cut = new StringBuilder();
            var elements = StringInfo.GetTextElementEnumerator(name);
            while (elements.MoveNext() && Encoding.UTF8.GetByteCount(cut.ToString() + elements.GetTextElement()) <= MaximumFolderNameBytes)
                cut.Append(elements.GetTextElement());
            name = Tidy(cut.ToString());
        }
        if (name.Length > 0 && ReservedWindowsNames.Contains(name.Split('.')[0])) name += "_";
        return name;

        static string Tidy(string value) => MultipleSpaces().Replace(value, " ").Trim(' ', '.');
    }

    [GeneratedRegex(" {2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultipleSpaces();

    // ---- helpers -------------------------------------------------------------------------------

    private static bool InScope(RomFact fact) =>
        fact.State is ArtifactState.Present or ArtifactState.Ignored &&
        fact.RelativePath.StartsWith(RomsRoot + "/", StringComparison.Ordinal) && Segments(fact.RelativePath).Length >= 2;

    private static string[] Segments(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static bool IsSwitchFamily(string platform) => platform is "switch" or "switch2";

    private static ulong? TitleId(string path)
    {
        var match = SwitchTitleId().Match(Path.GetFileName(path));
        return match.Success && ulong.TryParse(match.Groups["tid"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    /// <summary>An application id has its low 13 bits clear; its update is +0x800 and its DLC +0x1000 and up.</summary>
    private static ulong TitleFamily(ulong titleId) => titleId & ~0x1FFFUL;

    private static bool IsBaseTitle(ulong titleId) => (titleId & 0x1FFFUL) == 0;

    private static string Sentence(IEnumerable<string> parts)
    {
        var text = string.Join("; ", parts);
        return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }

    private sealed class Decision(int[] members)
    {
        public int[] Members { get; } = members;
        public RomGameLink? Game { get; set; }
        public string? Title { get; set; }
        public string[]? Targets { get; set; }
        public string? ReviewReason { get; set; }
        public string TargetFolder => Targets![0][..Targets[0].LastIndexOf('/')];
    }

    private sealed class SliceContext(RomSlice slice, RomFact[] items)
    {
        private readonly string[][] segments = items.Select(item => Segments(item.RelativePath)).ToArray();

        private string? FolderKey(int index) => segments[index].Length >= 4 ? $"{RomsRoot}/{segments[index][1]}/{segments[index][2]}" : null;
        private bool IsLoose(int index) => segments[index].Length == 3;
        private string FileName(int index) => segments[index][^1];
        private string Extension(int index) => Path.GetExtension(FileName(index));

        private bool IsCompanion(int index)
        {
            var item = items[index];
            return item.State == ArtifactState.Ignored || SidecarExtensions.Contains(Extension(index)) ||
                item.MediaType is MediaType.Document or MediaType.SupportFile ||
                (item.MediaType == MediaType.Unknown && item.Confidence == Confidence.None);
        }

        private bool IsSwitchBase(int index) => IsSwitchFamily(slice.Platform) && TitleId(items[index].RelativePath) is { } id && IsBaseTitle(id);

        private Dictionary<string, RomGameLink[]>? folderGames;

        /// <summary>A scan links one file per game folder, so every file in the folder shares the folder's games.</summary>
        private IReadOnlyList<RomGameLink> EffectiveGames(int index)
        {
            folderGames ??= Enumerable.Range(0, items.Length).Where(i => FolderKey(i) is not null)
                .GroupBy(i => FolderKey(i)!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.SelectMany(i => items[i].Games).DistinctBy(game => game.GameId).ToArray(), StringComparer.Ordinal);
            return FolderKey(index) is { } key ? folderGames[key] : items[index].Games;
        }

        public int[][] BuildUnits()
        {
            var parent = Enumerable.Range(0, items.Length).ToArray();
            int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
            void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b); }
            void UnionBy<TKey>(IEnumerable<(int Index, TKey Key)> keyed) where TKey : notnull
            {
                var first = new Dictionary<TKey, int>();
                foreach (var (index, key) in keyed)
                    if (first.TryGetValue(key, out var other)) Union(index, other); else first[key] = index;
            }
            var all = Enumerable.Range(0, items.Length).ToArray();
            // A game folder stays one folder.
            UnionBy(all.Where(i => FolderKey(i) is not null).Select(i => (i, FolderKey(i)!)));
            // A cue sheet with its tracks, a playlist with its discs, an archive set with its volumes.
            UnionBy(all.SelectMany(i => items[i].Bundles
                .Where(bundle => bundle.Kind is BundleKind.CueBin or BundleKind.MultiDisc or BundleKind.ArchiveGroup)
                .Select(bundle => (i, bundle.BundleId))));
            // Loose files of one game go to one title folder together.
            UnionBy(all.Where(IsLoose).SelectMany(i => items[i].Games.Select(game => (i, game.GameId))));
            // Notes and checksums beside a loose game file follow it by name.
            var stems = all.Where(i => IsLoose(i) && !SidecarExtensions.Contains(Extension(i)))
                .Select(i => (i, Path.GetFileNameWithoutExtension(FileName(i)).ToUpperInvariant())).ToArray();
            var sidecars = all.Where(i => IsLoose(i) && SidecarExtensions.Contains(Extension(i)))
                .Select(i => (i, Path.GetFileNameWithoutExtension(FileName(i)).ToUpperInvariant()));
            UnionBy(stems.Concat(sidecars).OrderBy(pair => SidecarExtensions.Contains(Extension(pair.i)) ? 1 : 0).ThenBy(pair => pair.i));
            // Switch launches need the base game, its updates and DLC in one directory.
            if (IsSwitchFamily(slice.Platform))
                UnionBy(all.Select(i => (i, Id: TitleId(items[i].RelativePath))).Where(pair => pair.Id is not null)
                    .Select(pair => (pair.i, TitleFamily(pair.Id!.Value))));
            return all.GroupBy(Find).OrderBy(group => group.Key).Select(group => group.Order().ToArray()).ToArray();
        }

        public Decision Decide(int[] members)
        {
            var decision = new Decision(members);
            var primaries = members.Where(i => !IsCompanion(i)).ToArray();
            if (primaries.Length == 0)
                return Review("No game file in this group, only notes, checksums or other extra files.");
            if (First(primaries, i => !items[i].ManualPlatform && items[i].Confidence < Confidence.Medium) is { } uncertain)
                return Review($"The platform of {FileName(uncertain)} is not certain (confidence {items[uncertain].Confidence.ToString().ToLowerInvariant()}).");
            if (First(primaries, i => items[i].Platform is { } platform && !string.Equals(platform, slice.Platform, StringComparison.Ordinal)) is { } foreign)
                return Review($"{FileName(foreign)} looks like a {items[foreign].Platform} file but sits in the {segments[foreign][1]} folder.");
            if (First(primaries, i => items[i].MediaType == MediaType.Archive && GamesInArchive(items[i]) > 1) is { } archive)
                return Review($"{FileName(archive)} is an archive that holds several games.");
            var switchFiles = IsSwitchFamily(slice.Platform) ? members.Where(i => TitleId(items[i].RelativePath) is not null).ToArray() : [];
            if (switchFiles.Length > 0 && !switchFiles.Any(IsSwitchBase))
                return Review("Updates or DLC without their base game; Switch needs them beside it, so they stay where they are.");

            var anchors = new[]
            {
                primaries.Where(i => Extension(i).Equals(".m3u", StringComparison.OrdinalIgnoreCase)).ToArray(),
                primaries.Where(i => Extension(i).Equals(".cue", StringComparison.OrdinalIgnoreCase) || Extension(i).Equals(".gdi", StringComparison.OrdinalIgnoreCase)).ToArray(),
                primaries.Where(IsSwitchBase).ToArray(),
                primaries,
            };
            var games = anchors.Select(anchor => anchor.SelectMany(EffectiveGames).DistinctBy(game => game.GameId).OrderBy(game => game.GameId).ToArray())
                .FirstOrDefault(found => found.Length > 0) ?? [];
            if (games.Length == 0) return Review("No game is linked to these files yet.");
            decision.Game = games[0];
            if (games.Length > 1)
                return Review($"Holds several games ({string.Join(", ", games.Select(game => game.Title).Order(StringComparer.Ordinal))}); the organiser does not split them.");
            decision.Title = SafeFolderName(decision.Game.Title);
            if (decision.Title.Length == 0) return Review($"The title “{decision.Game.Title}” has no characters that can name a folder.");
            if (members.Any(i => items[i].Bundles.Any(bundle => bundle.Role != "descriptor" && (bundle.Reference.Contains('/') || bundle.Reference.Contains('\\')))))
                return Review("A cue sheet or playlist refers to files in a subfolder; gathering them into one folder would break it.");
            decision.Targets = members.Select(i => $"{RomsRoot}/{slice.ConsoleFolder}/{decision.Title}/{FileName(i)}").ToArray();
            if (decision.Targets.GroupBy(target => target, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1) is { } twin)
                return Review($"Two files in this group are both called {twin.Key[(twin.Key.LastIndexOf('/') + 1)..]}.");
            return decision;

            Decision Review(string reason) { decision.ReviewReason = reason; decision.Targets = null; return decision; }
        }

        private static int? First(int[] indexes, Func<int, bool> predicate)
        {
            foreach (var index in indexes) if (predicate(index)) return index;
            return null;
        }

        private static int GamesInArchive(RomFact fact) => fact.ArchiveDescriptors > 0 ? fact.ArchiveDescriptors : fact.ArchiveImages;

        /// <summary>
        /// Groups that would collide are taken out of the plan until none remain: a target another file
        /// already occupies, two files landing on one path, or two games sharing one title folder.
        /// </summary>
        public void ResolveConflicts(Decision[] decisions)
        {
            var occupied = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < items.Length; index++) occupied.TryAdd(items[index].RelativePath, index);
            while (true)
            {
                var proposed = decisions.Where(decision => decision.ReviewReason is null).ToArray();
                var landing = new Dictionary<string, HashSet<Decision>>(StringComparer.OrdinalIgnoreCase);
                foreach (var decision in proposed)
                    for (var position = 0; position < decision.Members.Length; position++)
                    {
                        var target = decision.Targets![position];
                        if (string.Equals(items[decision.Members[position]].RelativePath, target, StringComparison.Ordinal)) continue;
                        if (!landing.TryGetValue(target, out var set)) landing[target] = set = [];
                        set.Add(decision);
                    }
                var claims = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                void Claim(string folder, string claimant)
                {
                    if (!claims.TryGetValue(folder, out var set)) claims[folder] = set = new(StringComparer.Ordinal);
                    set.Add(claimant);
                }
                for (var position = 0; position < decisions.Length; position++)
                {
                    var decision = decisions[position];
                    if (decision.ReviewReason is null) Claim(decision.TargetFolder, decision.Game!.GameId.ToString());
                    else foreach (var member in decision.Members)
                        if (FolderKey(member) is { } folder) Claim(folder, $"stays:{position}");
                }
                var verdicts = new List<(Decision Decision, string Reason)>();
                foreach (var decision in proposed)
                {
                    string? reason = null;
                    for (var position = 0; position < decision.Members.Length && reason is null; position++)
                    {
                        var member = decision.Members[position];
                        var target = decision.Targets![position];
                        if (string.Equals(items[member].RelativePath, target, StringComparison.Ordinal)) continue;
                        if (occupied.TryGetValue(target, out var occupant) && occupant != member)
                            reason = $"The target {target} is already occupied by another file.";
                        else if (landing[target].Count > 1)
                            reason = $"Another file would land on the same path, {target}.";
                    }
                    if (reason is null && claims[decision.TargetFolder].Count > 1)
                        reason = $"The folder {decision.TargetFolder} would be shared with another game or with files that stay.";
                    if (reason is not null) verdicts.Add((decision, reason));
                }
                if (verdicts.Count == 0) return;
                foreach (var (decision, reason) in verdicts) { decision.ReviewReason = reason; decision.Targets = null; }
            }
        }

        public RomReview ReviewEntry(Decision decision)
        {
            var folderKeys = decision.Members.Select(FolderKey).Distinct().ToArray();
            var folder = folderKeys is [{ } single] ? single : $"{RomsRoot}/{segments[decision.Members[0]][1]}";
            return new(slice.LibraryId, slice.Platform, folder, decision.Game?.GameId, decision.Game?.Title, decision.ReviewReason!,
                decision.Members.Length, decision.Members.Take(MaximumReviewFiles)
                    .Select(member => new RomReviewFile(items[member].ArtifactId, items[member].RelativePath)).ToArray());
        }

        public string MoveReason(Decision decision, int member)
        {
            var parts = new List<string>();
            var path = segments[member];
            if (!string.Equals(path[1], slice.ConsoleFolder, StringComparison.Ordinal))
                parts.Add($"moves from {path[1]} to {slice.ConsoleFolder}" + (slice.FolderNote is null ? string.Empty : $", because {slice.FolderNote}"));
            if (IsLoose(member)) parts.Add("loose file gathered into its title folder");
            else
            {
                if (!string.Equals(path[2], decision.Title, StringComparison.Ordinal)) parts.Add($"folder “{path[2]}” takes the game title “{decision.Title}”");
                if (path.Length > 4) parts.Add("taken out of a subfolder");
            }
            var members = decision.Members;
            if (members.Length > 1)
            {
                if (members.Any(i => Extension(i).Equals(".m3u", StringComparison.OrdinalIgnoreCase))) parts.Add("moves together with its playlist and discs");
                else if (members.Any(i => Extension(i).Equals(".cue", StringComparison.OrdinalIgnoreCase))) parts.Add("moves together with its cue sheet and tracks");
                else if (members.Count(i => TitleId(items[i].RelativePath) is not null) > 1) parts.Add("base game, updates and DLC stay in one folder");
                else if (members.Any(i => items[i].Bundles.Any(bundle => bundle.Kind == BundleKind.ArchiveGroup))) parts.Add("moves together with the other volumes of its archive set");
                else if (members.All(IsLoose)) parts.Add("moves together with the files beside it");
            }
            return Sentence(parts);
        }
    }
}

/// <summary>
/// Builds the plan from the catalog one platform at a time, reading each platform in bounded pages, so
/// the whole library is never loaded at once (AGENTS.md rule 8). Read-only.
/// </summary>
public sealed class RomOrganisationPlanner(IRomOrganisationStore store, int pageSize = 1000)
{
    public async Task<RomOrganisationPlan> BuildAsync(string? platform, CancellationToken cancellationToken)
    {
        var (slices, review) = RomOrganisationPolicy.Census(await store.CountRomFoldersAsync(cancellationToken), platform);
        var parts = new List<RomSlicePlan>(slices.Count);
        foreach (var slice in slices)
        {
            var folders = slice.Folders.Select(folder => folder.Folder).ToArray();
            var facts = new List<RomFact>();
            string? after = null;
            while (true)
            {
                var page = await store.ListRomFactsAsync(slice.LibraryId, folders, after, pageSize, cancellationToken);
                facts.AddRange(page);
                if (page.Count < pageSize) break;
                after = page[^1].RelativePath;
            }
            parts.Add(RomOrganisationPolicy.PlanSlice(slice, facts));
        }
        return RomOrganisationPolicy.Combine(parts, review);
    }
}
