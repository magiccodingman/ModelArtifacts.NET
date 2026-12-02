using System.Security.Cryptography;
using System.Text;

namespace ModelArtifacts;

public enum ArtifactUpdatePolicy
{
    OnStartup = 1,
    Manual = 2,
    Never = 3
}

public enum ArtifactCacheValidation
{
    Fingerprint = 0,
    ExistenceAndSize = 1
}

public sealed record ArtifactDiagnostic(string Operation, string Message, Exception? Error = null);

public sealed record ArtifactAsset(string Path, Uri Uri, long? Size = null, string? Sha256 = null);

public sealed record ResolvedArtifactSet(
    string ArtifactSetId,
    string Revision,
    IReadOnlyList<ArtifactAsset> Assets,
    string? LocalDirectory = null);

public interface IModelArtifactSource
{
    string SourceKind { get; }
    string SourceIdentity { get; }
    string CacheVariant { get; }
    Task<ResolvedArtifactSet> ResolveAsync(HttpClient httpClient, CancellationToken cancellationToken);
    void ApplyDownloadHeaders(HttpRequestMessage request) { }
}

public sealed class ArtifactSelection
{
    private readonly string[] patterns;
    private readonly string[] paths;
    private readonly bool selectAll;

    private ArtifactSelection(string identity, string[] paths, string[] patterns, bool selectAll)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        this.paths = paths;
        this.patterns = patterns;
        this.selectAll = selectAll;

        var definition = selectAll
            ? "all"
            : paths.Length > 0
                ? "paths\n" + string.Join('\n', paths)
                : "patterns\n" + string.Join('\n', patterns);
        Identity = $"{identity}-{ArtifactPathSafety.StableHash(definition)[..12]}";
    }

    public string Identity { get; }

    public static ArtifactSelection Explicit(string identity, params string[] paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Length == 0) throw new ArgumentException("At least one asset path is required.", nameof(paths));
        return new ArtifactSelection(identity, paths.Select(ArtifactPathSafety.ValidateRelativePath).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), [], false);
    }

    public static ArtifactSelection Patterns(string identity, params string[] patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        if (patterns.Length == 0) throw new ArgumentException("At least one asset pattern is required.", nameof(patterns));
        return new ArtifactSelection(identity, [], Normalize(patterns), false);
    }

    public static ArtifactSelection All(string identity = "all") => new(identity, [], [], true);

    internal bool Matches(string value)
    {
        var normalized = value.Replace('\\', '/');
        if (selectAll) return true;
        if (paths.Any(x => string.Equals(x, normalized, StringComparison.Ordinal))) return true;
        return patterns.Any(pattern => GlobMatch(pattern, normalized));
    }

    private static string[] Normalize(IEnumerable<string> values) => values.Select(value =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return value.Replace('\\', '/').TrimStart('/');
    }).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    private static bool GlobMatch(string pattern, string value)
    {
        var p = 0;
        var v = 0;
        var star = -1;
        var checkpoint = -1;
        while (v < value.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == value[v])) { p++; v++; continue; }
            if (p < pattern.Length && pattern[p] == '*') { star = p++; checkpoint = v; continue; }
            if (star >= 0) { p = star + 1; v = ++checkpoint; continue; }
            return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }
}

public sealed class ArtifactManagerOptions
{
    public string? CacheDirectory { get; set; }
    public string? CacheKey { get; set; }
    public ArtifactUpdatePolicy UpdatePolicy { get; set; } = ArtifactUpdatePolicy.OnStartup;
    public int DownloadRetries { get; set; } = 3;
    public TimeSpan LockRetryDelay { get; set; } = TimeSpan.FromMilliseconds(250);
    public int LockedFileDeleteRetries { get; set; } = 5;
    public TimeSpan LockedFileDeleteRetryDelay { get; set; } = TimeSpan.FromMilliseconds(200);
    public ArtifactCacheValidation CacheValidation { get; set; } = ArtifactCacheValidation.Fingerprint;
    public int MaxConcurrentDownloads { get; set; } = 1;
    public TimeSpan SourceResolutionTimeout { get; set; } = TimeSpan.FromSeconds(100);
    public TimeSpan DownloadTimeout { get; set; } = TimeSpan.FromMinutes(30);
    public bool FallbackOnTransientDownloadFailure { get; set; } = true;
    public Action<ArtifactDiagnostic>? Diagnostics { get; set; }

    internal Func<TimeSpan, CancellationToken, Task>? DelayOverride { get; set; }
    internal Func<string, CancellationToken, Task>? DeleteDirectoryOverride { get; set; }

    internal void Validate()
    {
        if (DownloadRetries < 1) throw new ArgumentOutOfRangeException(nameof(DownloadRetries));
        if (LockRetryDelay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(LockRetryDelay));
        if (LockedFileDeleteRetries < 0) throw new ArgumentOutOfRangeException(nameof(LockedFileDeleteRetries));
        if (LockedFileDeleteRetryDelay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(LockedFileDeleteRetryDelay));
        if (!Enum.IsDefined(UpdatePolicy)) throw new ArgumentOutOfRangeException(nameof(UpdatePolicy));
        if (!Enum.IsDefined(CacheValidation)) throw new ArgumentOutOfRangeException(nameof(CacheValidation));
        if (MaxConcurrentDownloads < 1) throw new ArgumentOutOfRangeException(nameof(MaxConcurrentDownloads));
        ValidateTimeout(SourceResolutionTimeout, nameof(SourceResolutionTimeout));
        ValidateTimeout(DownloadTimeout, nameof(DownloadTimeout));
    }

    private static void ValidateTimeout(TimeSpan value, string name)
    {
        if (value != Timeout.InfiniteTimeSpan && (value <= TimeSpan.Zero || value.TotalMilliseconds > uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(name);
    }
}

public sealed class ArtifactSnapshot
{
    internal ArtifactSnapshot(string artifactSetId, string sourceKind, string sourceIdentity, string sourceRevision, string artifactFingerprint, string directoryPath, IReadOnlyList<string> assetPaths, bool isManaged, IReadOnlyList<ArtifactFileRecord>? files = null)
    {
        ArtifactSetId = artifactSetId;
        SourceKind = sourceKind;
        SourceIdentity = sourceIdentity;
        SourceRevision = sourceRevision;
        ArtifactFingerprint = artifactFingerprint;
        DirectoryPath = directoryPath;
        AssetPaths = Array.AsReadOnly(assetPaths.ToArray());
        IsManaged = isManaged;
        Files = files;
    }

    public string ArtifactSetId { get; }
    public string SourceKind { get; }
    public string SourceIdentity { get; }
    public string SourceRevision { get; }
    public string ArtifactFingerprint { get; }
    public string DirectoryPath { get; }
    public IReadOnlyList<string> AssetPaths { get; }
    public bool IsManaged { get; }
    internal IReadOnlyList<ArtifactFileRecord>? Files { get; }

    public string GetAssetPath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        return ArtifactPathSafety.EnsureContained(DirectoryPath, relativePath);
    }
}

public sealed class ArtifactCandidate : IDisposable
{
    private readonly bool requiresPromotion;
    private int state;
    private CacheLease? lease;

    internal ArtifactCandidate(ArtifactSnapshot snapshot, bool requiresPromotion, bool isOfflineFallback, string? cacheRoot, string cacheIdentity, CacheLease? lease = null)
    {
        Snapshot = snapshot;
        this.requiresPromotion = requiresPromotion;
        IsOfflineFallback = isOfflineFallback;
        CacheRoot = cacheRoot;
        CacheIdentity = cacheIdentity;
        this.lease = lease;
    }

    public ArtifactSnapshot Snapshot { get; }
    public bool RequiresPromotion => requiresPromotion && Volatile.Read(ref state) == 0;
    public bool IsOfflineFallback { get; }
    internal string? CacheRoot { get; }
    internal string CacheIdentity { get; }

    internal void Complete() => Dispose();

    /// <summary>Releases validation/read protection. Does not delete or activate files.</summary>
    public void Dispose()
    {
        Interlocked.Exchange(ref state, 1);
        Interlocked.Exchange(ref lease, null)?.Dispose();
    }
}

/// <summary>Protects one exact managed snapshot from cleanup until disposed.</summary>
public sealed class ArtifactSnapshotLease : IDisposable
{
    private CacheLease? lease;
    internal ArtifactSnapshotLease(ArtifactSnapshot snapshot, CacheLease? lease)
    {
        Snapshot = snapshot;
        this.lease = lease;
    }
    public ArtifactSnapshot Snapshot { get; }
    public void Dispose() => Interlocked.Exchange(ref lease, null)?.Dispose();
}

public class ArtifactException : Exception
{
    public ArtifactException(string message) : base(message) { }
    public ArtifactException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class ArtifactSourceException : ArtifactException
{
    public ArtifactSourceException(string message) : base(message) { }
    public ArtifactSourceException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class ArtifactDownloadException : ArtifactException
{
    public ArtifactDownloadException(string message) : base(message) { }
    public ArtifactDownloadException(string message, Exception innerException) : base(message, innerException) { }
    internal ArtifactDownloadException(string message, Exception? innerException, bool isTransient)
        : base(message, innerException!) => IsTransient = isTransient;
    public bool IsTransient { get; }
}

internal static class ArtifactPathSafety
{
    internal static string ValidateRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArtifactDownloadException($"Invalid artifact path '{path}'.");
        var normalized = path.Replace('\\', '/');
        var parts = normalized.Split('/');
        if (Path.IsPathRooted(normalized) || normalized.StartsWith('/') ||
            normalized.Any(c => c < 32 || c is ':' or '<' or '>' or '"' or '|' or '?' or '*') ||
            parts.Any(x => x.Length == 0 || x is "." or ".." || x.EndsWith('.') || x.EndsWith(' ') || IsDeviceName(x)))
            throw new ArtifactDownloadException($"Invalid artifact path '{path}'.");
        return normalized;
    }

    internal static StringComparer PathComparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static string EnsureContained(string root, string relative)
    {
        var normalized = ValidateRelativePath(relative);
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var destination = Path.GetFullPath(Path.Combine(rootFull, normalized));
        var prefix = Path.EndsInDirectorySeparator(rootFull) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!destination.StartsWith(prefix, comparison))
            throw new ArtifactDownloadException($"Artifact path '{relative}' escapes its root.");
        var cursor = rootFull;
        foreach (var part in normalized.Split('/'))
        {
            cursor = Path.Combine(cursor, part);
            try
            {
                if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                    throw new ArtifactDownloadException($"Artifact path '{relative}' contains a symbolic link or reparse point.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return destination;
    }

    private static bool IsDeviceName(string value)
    {
        var stem = value.Split('.')[0];
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && stem[3] is >= '1' and <= '9');
    }

    internal static string StableHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    internal static string Sanitize(string value)
    {
        var chars = value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray();
        var result = new string(chars);
        return result.Length <= 80 ? result : result[..80];
    }
}
