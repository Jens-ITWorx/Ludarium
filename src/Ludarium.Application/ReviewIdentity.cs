using System.Security.Cryptography;
using System.Text;

namespace Ludarium.Application;

/// <summary>
/// Deterministic identities of the review records a scan raises, and the provenance written when
/// the system — never an operator — closes one because its condition no longer holds.
/// </summary>
/// <remarks>
/// A scan derives each review id from the artifact or bundle it concerns, so a rescan finds the same
/// record instead of raising a duplicate. Automatic closure is limited to these ids: a review an
/// operator resolved or deferred is never touched, and only a review closed by the system is reopened
/// when its condition returns.
/// </remarks>
public static class ReviewIdentity
{
    /// <summary>Resolution recorded when an artifact with an unknown-content review is later classified.</summary>
    public const string SystemReclassified = "system:reclassified";

    /// <summary>Resolution recorded when an artifact with an unknown-content review leaves its library.</summary>
    public const string SystemMissing = "system:missing";

    /// <summary>Resolution recorded when an incomplete or ambiguous bundle later becomes complete.</summary>
    public const string SystemBundleComplete = "system:bundle-complete";

    /// <summary>Resolution recorded when an artifact with an unknown-content review is recognised as support content and ignored.</summary>
    public const string SystemIgnored = "system:ignored";

    /// <summary>
    /// Resolution recorded when an artifact's unknown-content question is answered by the review of
    /// the bundle it belongs to, such as a volume of an incomplete archive set.
    /// </summary>
    public const string SystemCoveredByBundle = "system:covered-by-bundle";

    /// <summary>
    /// Resolution recorded when an older, randomly identified copy of an unknown-content review is
    /// replaced by the review under the artifact's deterministic identity.
    /// </summary>
    public const string SystemSuperseded = "system:superseded";

    /// <summary>Every automatic resolution starts with this prefix; operator resolutions never do.</summary>
    public const string SystemResolutionPrefix = "system:";

    /// <summary>The audit actor recorded for automatic review transitions.</summary>
    public const string SystemActor = "system";

    public static Guid UnknownContent(Guid artifactId) => Deterministic(artifactId, string.Empty, "unknown-review");

    public static Guid IncompleteDescriptorBundle(Guid bundleId) => Deterministic(bundleId, string.Empty, "incomplete-review");

    public static Guid WindowsBundle(Guid bundleId) => Deterministic(bundleId, string.Empty, "bundle-review");

    /// <summary>The identity of the unknown-content health finding a scan raises for an artifact.</summary>
    public static Guid UnknownContentFinding(Guid artifactId) => Deterministic(artifactId, HealthRules.UnknownContentCategory, "artifact-health");

    public static Guid ArchiveSet(Guid bundleId) => Deterministic(bundleId, string.Empty, "archive-set-review");

    public static Guid ExtractedTitle(Guid bundleId) => Deterministic(bundleId, string.Empty, "extracted-title-review");

    internal static Guid Deterministic(Guid scope, string value, string kind) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{scope:N}|{kind}|{value}"))[..16]);
}
