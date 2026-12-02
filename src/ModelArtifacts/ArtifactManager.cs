using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ModelArtifacts;

public sealed class ArtifactManager : IDisposable
{
    private const string CandidateLeasesDirectoryName = "candidate-leases";
    private readonly IModelArtifactSource source;
    private readonly ArtifactManagerOptions options;
    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly string cacheIdentity;
    private readonly ConcurrentDictionary<CacheLease, byte> leases = new();
    private int disposed;

    public ArtifactManager(IModelArtifactSource source, ArtifactManagerOptions? options = null, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        this.source = source;
        this.options = options ?? new ArtifactManagerOptions();
        this.options.Validate();
        this.httpClient = httpClient ?? ArtifactHttp.CreateClient();
        ownsHttpClient = httpClient is null;
        cacheIdentity = BuildCacheIdentity(source, this.options.CacheKey);
    }

    public async Task<ArtifactCandidate> ResolveCandidateAsync(bool forceRemoteCheck = false, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (source.SourceKind == "local-directory")
            return await CreateLocalCandidateAsync(await source.ResolveAsync(httpClient, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

        var cacheRoot = GetCacheRoot();
        await using var cacheLock = await AcquireLockAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
        CleanupStaging(cacheRoot);
        CleanupStaleLeases(cacheRoot);
        var current = await TryLoadCurrentAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
        if (!forceRemoteCheck && current is not null && options.UpdatePolicy is ArtifactUpdatePolicy.Never or ArtifactUpdatePolicy.Manual)
            return CreateCandidate(current, false, false, cacheRoot);

        ResolvedArtifactSet remote;
        try
        {
            using var timeout = CreateTimeout(options.SourceResolutionTimeout, cancellationToken);
            remote = await source.ResolveAsync(httpClient, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (current is not null && !cancellationToken.IsCancellationRequested)
        {
            Report("offline-fallback", "Source resolution failed; using the verified current snapshot.", ex);
            return CreateCandidate(current, false, true, cacheRoot);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not ArtifactException)
        {
            throw new ArtifactSourceException("Unable to resolve the artifact source.", ex);
        }

        cancellationToken.ThrowIfCancellationRequested();
        ValidateResolvedAssets(remote);
        if (current is not null && string.Equals(current.SourceRevision, remote.Revision, StringComparison.Ordinal))
            return CreateCandidate(current, false, false, cacheRoot);
        try
        {
            var snapshot = await DownloadCandidateAsync(cacheRoot, remote, cancellationToken).ConfigureAwait(false);
            return CreateCandidate(snapshot, true, false, cacheRoot);
        }
        catch (ArtifactDownloadException ex) when (ex.IsTransient && current is not null && options.FallbackOnTransientDownloadFailure && !cancellationToken.IsCancellationRequested)
        {
            Report("offline-fallback", "Artifact transfer failed transiently; using the verified current snapshot.", ex);
            return CreateCandidate(current, false, true, cacheRoot);
        }
    }

    public Task<ArtifactCandidate> RefreshAsync(CancellationToken cancellationToken = default) => ResolveCandidateAsync(true, cancellationToken);

    /// <summary>Returns current metadata. Use AcquireCurrentAsync when files must survive concurrent cleanup.</summary>
    public async Task<ArtifactSnapshot?> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (source.SourceKind == "local-directory")
        {
            using var candidate = await ResolveCandidateAsync(false, cancellationToken).ConfigureAwait(false);
            return candidate.Snapshot;
        }
        var cacheRoot = GetCacheRoot();
        if (!Directory.Exists(cacheRoot)) return null;
        await using var cacheLock = await AcquireLockAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
        return await TryLoadCurrentAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Leases the current snapshot without resolving the remote source.</summary>
    public async Task<ArtifactSnapshotLease?> AcquireCurrentAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (source.SourceKind == "local-directory")
        {
            using var candidate = await ResolveCandidateAsync(false, cancellationToken).ConfigureAwait(false);
            return new ArtifactSnapshotLease(candidate.Snapshot, null);
        }
        var cacheRoot = GetCacheRoot();
        if (!Directory.Exists(cacheRoot)) return null;
        await using var cacheLock = await AcquireLockAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
        var current = await TryLoadCurrentAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
        return current is null ? null : new ArtifactSnapshotLease(current, CreateLease(cacheRoot, current.DirectoryPath));
    }

    /// <summary>Retains the candidate's exact snapshot independently of promotion. Acquire before promotion and release after readers drain.</summary>
    public async Task<ArtifactSnapshotLease> AcquireSnapshotLeaseAsync(ArtifactCandidate candidate, CancellationToken cancellationToken = default)
    {
        ValidateCandidate(candidate);
        if (candidate.CacheRoot is null) return new ArtifactSnapshotLease(candidate.Snapshot, null);
        await using var cacheLock = await AcquireLockAsync(candidate.CacheRoot, cancellationToken).ConfigureAwait(false);
        if (!Directory.Exists(candidate.Snapshot.DirectoryPath)) throw new ArtifactException("Snapshot directory no longer exists.");
        return new ArtifactSnapshotLease(candidate.Snapshot, CreateLease(candidate.CacheRoot, candidate.Snapshot.DirectoryPath));
    }

    public async Task PromoteAsync(ArtifactCandidate candidate, bool cleanupObsoleteSnapshots = true, CancellationToken cancellationToken = default)
    {
        ValidateCandidate(candidate);
        if (!candidate.RequiresPromotion || candidate.CacheRoot is null) { candidate.Complete(); return; }
        var cacheRoot = candidate.CacheRoot;
        await using var cacheLock = await AcquireLockAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
        // A repeated operation may have completed while this call waited for the cache lock.
        if (!candidate.RequiresPromotion) return;
        var files = await ReadAndValidateSnapshotAsync(candidate.Snapshot, ArtifactCacheValidation.Fingerprint, cancellationToken).ConfigureAwait(false);
        var relative = Path.GetRelativePath(Path.Combine(cacheRoot, "snapshots"), candidate.Snapshot.DirectoryPath);
        _ = ArtifactPathSafety.EnsureContained(Path.Combine(cacheRoot, "snapshots"), relative);
        var record = new CurrentCacheRecord(relative, candidate.Snapshot.ArtifactSetId, source.SourceKind, source.SourceIdentity,
            candidate.Snapshot.SourceRevision, candidate.Snapshot.ArtifactFingerprint, cacheIdentity, candidate.Snapshot.AssetPaths.ToArray(), files);
        var currentPath = Path.Combine(cacheRoot, "current.json");
        var tempPath = currentPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(record, ArtifactJsonContext.Default.CurrentCacheRecord), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            File.Move(tempPath, currentPath, overwrite: true); // Commit point. No subsequent best-effort work reports activation failure.
        }
        finally { DeleteFileBestEffort(tempPath); }
        candidate.Complete();
        if (cleanupObsoleteSnapshots)
        {
            try { await DeleteOtherSnapshotsBestEffortAsync(cacheRoot, candidate.Snapshot.DirectoryPath, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) { Report("cleanup", "Promotion committed; obsolete snapshot cleanup did not finish.", ex); }
        }
    }

    public async Task DiscardAsync(ArtifactCandidate candidate, CancellationToken cancellationToken = default)
    {
        ValidateCandidate(candidate);
        if (!candidate.RequiresPromotion || candidate.CacheRoot is null) { candidate.Complete(); return; }
        var cacheRoot = candidate.CacheRoot;
        await using var cacheLock = await AcquireLockAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
        if (!candidate.RequiresPromotion) return;
        var record = await TryReadCurrentRecordAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
        var currentPath = record is null ? null : ArtifactPathSafety.EnsureContained(Path.Combine(cacheRoot, "snapshots"), record.DirectoryName);
        // Inspect the activation pointer even if its file contents no longer pass integrity checks.
        if (currentPath is not null && PathsEqual(currentPath, candidate.Snapshot.DirectoryPath)) { candidate.Complete(); return; }
        candidate.Complete();
        if (!HasLiveLease(cacheRoot, candidate.Snapshot.DirectoryPath) && Directory.Exists(candidate.Snapshot.DirectoryPath))
            await DeleteDirectoryWithRetriesAsync(candidate.Snapshot.DirectoryPath, cancellationToken, false).ConfigureAwait(false);
    }

    public async Task CleanupAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (source.SourceKind == "local-directory") return;
        var cacheRoot = GetCacheRoot();
        if (!Directory.Exists(cacheRoot)) return;
        await using var cacheLock = await AcquireLockAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
        CleanupStaging(cacheRoot);
        CleanupStaleLeases(cacheRoot);
        var record = await TryReadCurrentRecordAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
        var active = record is null ? null : ArtifactPathSafety.EnsureContained(Path.Combine(cacheRoot, "snapshots"), record.DirectoryName);
        await DeleteOtherSnapshotsBestEffortAsync(cacheRoot, active, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        foreach (var lease in leases.Keys) lease.Dispose();
        if (ownsHttpClient) httpClient.Dispose();
    }

    private ArtifactCandidate CreateCandidate(ArtifactSnapshot snapshot, bool promote, bool fallback, string? cacheRoot)
    {
        ThrowIfDisposed();
        return new ArtifactCandidate(snapshot, promote, fallback, cacheRoot, cacheIdentity,
            cacheRoot is null ? null : CreateLease(cacheRoot, snapshot.DirectoryPath));
    }

    private async Task<ArtifactCandidate> CreateLocalCandidateAsync(ResolvedArtifactSet resolved, CancellationToken cancellationToken)
    {
        var directory = Path.GetFullPath(resolved.LocalDirectory ?? throw new ArtifactSourceException("Local source did not provide a directory."));
        var paths = ValidateAssetPaths(resolved.Assets.Select(asset => asset.Path));
        var files = await HashFilesAsync(directory, paths, cancellationToken).ConfigureAwait(false);
        var snapshot = new ArtifactSnapshot(resolved.ArtifactSetId, source.SourceKind, source.SourceIdentity, resolved.Revision,
            Fingerprint(files), directory, paths, false, files);
        return CreateCandidate(snapshot, false, false, null);
    }

    private async Task<ArtifactSnapshot> DownloadCandidateAsync(string cacheRoot, ResolvedArtifactSet remote, CancellationToken cancellationToken)
    {
        var stagingRoot = Path.Combine(cacheRoot, "staging", Guid.NewGuid().ToString("N"));
        string? finalDirectory = null;
        Directory.CreateDirectory(stagingRoot);
        try
        {
            var normalized = remote.Assets.Select(a => a with { Path = ArtifactPathSafety.ValidateRelativePath(a.Path) }).ToArray();
            var files = new ConcurrentBag<ArtifactFileRecord>();
            await Parallel.ForEachAsync(normalized, new ParallelOptions { MaxDegreeOfParallelism = options.MaxConcurrentDownloads, CancellationToken = cancellationToken }, async (asset, token) =>
            {
                var destination = ArtifactPathSafety.EnsureContained(stagingRoot, asset.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                files.Add(await DownloadAssetAsync(asset, destination, token).ConfigureAwait(false));
            }).ConfigureAwait(false);
            var records = files.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
            var fingerprint = Fingerprint(records);
            var snapshotsRoot = Path.Combine(cacheRoot, "snapshots");
            Directory.CreateDirectory(snapshotsRoot);
            finalDirectory = Path.Combine(snapshotsRoot, $"{ArtifactPathSafety.Sanitize(remote.Revision)}-{fingerprint[..12]}-{Guid.NewGuid():N}");
            Directory.Move(stagingRoot, finalDirectory);
            return new ArtifactSnapshot(remote.ArtifactSetId, source.SourceKind, source.SourceIdentity, remote.Revision,
                fingerprint, finalDirectory, records.Select(f => f.Path).ToArray(), true, records);
        }
        catch
        {
            DeleteDirectoryBestEffort(stagingRoot);
            if (finalDirectory is not null) DeleteDirectoryBestEffort(finalDirectory);
            throw;
        }
    }

    private async Task<ArtifactFileRecord> DownloadAssetAsync(ArtifactAsset asset, string destination, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var partial = destination + "." + Guid.NewGuid().ToString("N") + ".partial";
            TimeSpan? retryDelay = null;
            try
            {
                using var timeout = CreateTimeout(options.DownloadTimeout, cancellationToken);
                using var response = await ArtifactHttp.GetAsync(httpClient, asset.Uri, source.ApplyDownloadHeaders, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if (IsTransient(response.StatusCode)) retryDelay = GetRetryDelay(response, attempt);
                    throw new ArtifactDownloadException($"Downloading '{asset.Path}' returned HTTP {(int)response.StatusCode}.", null, IsTransient(response.StatusCode));
                }
                long length = 0;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                try
                {
                    await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    await using var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
                    int read;
                    while ((read = await input.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false)) != 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                        hash.AppendData(buffer.AsSpan(0, read));
                        length = checked(length + read);
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
                if (asset.Size is { } size && length != size)
                    throw new ArtifactDownloadException($"Downloaded '{asset.Path}' is {length} bytes; expected {size}.");
                var digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(asset.Sha256) && !digest.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new ArtifactDownloadException($"SHA-256 mismatch for '{asset.Path}'.");
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(partial, destination, overwrite: false);
                return new ArtifactFileRecord(asset.Path, length, digest);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsTransientTransferFailure(ex))
            {
                if (attempt >= options.DownloadRetries)
                    throw new ArtifactDownloadException($"Transient download failure for '{asset.Path}' after {attempt} attempt(s).", ex, true);
                await DelayAsync(retryDelay ?? TimeSpan.FromSeconds(attempt), cancellationToken).ConfigureAwait(false);
            }
            finally { DeleteFileBestEffort(partial); }
        }
    }

    private static bool IsTransientTransferFailure(Exception ex) => ex is HttpRequestException or IOException or OperationCanceledException || ex is ArtifactDownloadException { IsTransient: true };

    private async Task<CurrentCacheRecord?> TryReadCurrentRecordAsync(string cacheRoot, CancellationToken cancellationToken)
    {
        var path = Path.Combine(cacheRoot, "current.json");
        if (!File.Exists(path)) return null;
        try
        {
            var record = JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false), ArtifactJsonContext.Default.CurrentCacheRecord);
            if (record is null || !string.Equals(record.CacheIdentity, cacheIdentity, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(record.ArtifactSetId) || string.IsNullOrWhiteSpace(record.SourceRevision) ||
                string.IsNullOrWhiteSpace(record.Fingerprint) || record.AssetPaths is null || record.AssetPaths.Length == 0)
                throw new ArtifactException("Current cache metadata is incomplete or belongs to a different source.");
            _ = ArtifactPathSafety.EnsureContained(Path.Combine(cacheRoot, "snapshots"), record.DirectoryName);
            _ = ValidateAssetPaths(record.AssetPaths);
            return record;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArtifactException or ArgumentException)
        {
            Report("cache-invalid", "Current cache metadata is unusable.", ex);
            return null;
        }
    }

    private async Task<ArtifactSnapshot?> TryLoadCurrentAsync(string cacheRoot, CancellationToken cancellationToken)
    {
        var record = await TryReadCurrentRecordAsync(cacheRoot, cancellationToken).ConfigureAwait(false);
        if (record is null) return null;
        try
        {
            var directory = ArtifactPathSafety.EnsureContained(Path.Combine(cacheRoot, "snapshots"), record.DirectoryName);
            var snapshot = new ArtifactSnapshot(record.ArtifactSetId, record.SourceKind, record.SourceIdentity, record.SourceRevision,
                record.Fingerprint, directory, record.AssetPaths, true, record.Files);
            var files = await ReadAndValidateSnapshotAsync(snapshot, options.CacheValidation, cancellationToken).ConfigureAwait(false);
            return new ArtifactSnapshot(record.ArtifactSetId, record.SourceKind, record.SourceIdentity, record.SourceRevision,
                record.Fingerprint, directory, record.AssetPaths, true, files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArtifactException or ArgumentException)
        {
            Report("cache-invalid", "Current snapshot files failed validation; reacquisition is required.", ex);
            return null;
        }
    }

    private static async Task<ArtifactFileRecord[]> ReadAndValidateSnapshotAsync(ArtifactSnapshot snapshot, ArtifactCacheValidation validation, CancellationToken cancellationToken)
    {
        var paths = ValidateAssetPaths(snapshot.AssetPaths);
        var files = snapshot.Files;
        if (validation == ArtifactCacheValidation.ExistenceAndSize && files is not null && files.Count == paths.Length)
        {
            if (files.Any(f => f is null || string.IsNullOrWhiteSpace(f.Path) || f.Length < 0 ||
                f.Sha256 is null || f.Sha256.Length != 64 || !f.Sha256.All(Uri.IsHexDigit)))
                throw new ArtifactException("Current file integrity metadata is invalid.");
            var records = files.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
            if (!records.Select(f => f.Path).SequenceEqual(paths, StringComparer.Ordinal) ||
                !Fingerprint(records).Equals(snapshot.ArtifactFingerprint, StringComparison.OrdinalIgnoreCase))
                throw new ArtifactException("Current file integrity metadata is invalid.");
            foreach (var file in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var info = new FileInfo(ArtifactPathSafety.EnsureContained(snapshot.DirectoryPath, file.Path));
                if (!info.Exists || info.Length != file.Length) throw new ArtifactException("Current snapshot contains a missing or resized file.");
            }
            return records;
        }
        // Legacy current.json records have no per-file metadata. Always hash them once per read until rewritten.
        var actual = await HashFilesAsync(snapshot.DirectoryPath, paths, cancellationToken).ConfigureAwait(false);
        if (!Fingerprint(actual).Equals(snapshot.ArtifactFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new ArtifactException("Current snapshot fingerprint does not match its file contents.");
        return actual;
    }

    private string GetCacheRoot()
    {
        var root = string.IsNullOrWhiteSpace(options.CacheDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModelArtifacts.NET", "artifacts")
            : Path.GetFullPath(options.CacheDirectory);
        var label = ArtifactPathSafety.Sanitize(options.CacheKey ?? $"{source.SourceKind}-{source.SourceIdentity}-{source.CacheVariant}");
        return Path.Combine(root, $"{label}-{cacheIdentity[..12]}");
    }

    private async Task<FileStream> AcquireLockAsync(string cacheRoot, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(cacheRoot);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            try { return new FileStream(Path.Combine(cacheRoot, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { await DelayAsync(options.LockRetryDelay, cancellationToken).ConfigureAwait(false); await Task.Yield(); }
        }
    }

    private CacheLease CreateLease(string cacheRoot, string snapshotDirectory)
    {
        ThrowIfDisposed();
        var folder = Path.Combine(cacheRoot, CandidateLeasesDirectoryName, Path.GetFileName(snapshotDirectory));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".lease");
        var lease = new CacheLease(new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None), path, released => leases.TryRemove(released, out _));
        leases.TryAdd(lease, 0);
        if (Volatile.Read(ref disposed) != 0) { lease.Dispose(); ThrowIfDisposed(); }
        return lease;
    }

    private static bool IsLiveLease(string path)
    {
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            DeleteFileBestEffort(path);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private static bool HasLiveLease(string cacheRoot, string snapshotDirectory)
    {
        var root = Path.Combine(cacheRoot, CandidateLeasesDirectoryName);
        var name = Path.GetFileName(snapshotDirectory);
        var legacy = Path.Combine(root, name + ".lease");
        if (File.Exists(legacy) && IsLiveLease(legacy)) return true;
        var folder = Path.Combine(root, name);
        return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.lease").Any(IsLiveLease);
    }

    private void CleanupStaleLeases(string cacheRoot)
    {
        var root = Path.Combine(cacheRoot, CandidateLeasesDirectoryName);
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateFiles(root, "*.lease", SearchOption.AllDirectories)) _ = IsLiveLease(file);
        foreach (var directory in Directory.EnumerateDirectories(root))
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) DeleteDirectoryBestEffort(directory);
    }

    private void CleanupStaging(string cacheRoot)
    {
        var staging = Path.Combine(cacheRoot, "staging");
        if (!Directory.Exists(staging)) return;
        foreach (var directory in Directory.EnumerateDirectories(staging)) DeleteDirectoryBestEffort(directory);
    }

    private async Task DeleteOtherSnapshotsBestEffortAsync(string cacheRoot, string? activeDirectory, CancellationToken cancellationToken)
    {
        var root = Path.Combine(cacheRoot, "snapshots");
        if (!Directory.Exists(root)) return;
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((activeDirectory is not null && PathsEqual(directory, activeDirectory)) || HasLiveLease(cacheRoot, directory)) continue;
            await DeleteDirectoryWithRetriesAsync(directory, cancellationToken, true).ConfigureAwait(false);
        }
    }

    private async Task DeleteDirectoryWithRetriesAsync(string directory, CancellationToken cancellationToken, bool swallowFinalFailure)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!Directory.Exists(directory)) return;
                if (options.DeleteDirectoryOverride is not null) await options.DeleteDirectoryOverride(directory, cancellationToken).ConfigureAwait(false);
                else Directory.Delete(directory, true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= options.LockedFileDeleteRetries)
                {
                    if (!swallowFinalFailure) throw;
                    Report("cleanup", "Obsolete snapshot could not be deleted.", ex);
                    return;
                }
                await DelayAsync(options.LockedFileDeleteRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void DeleteDirectoryBestEffort(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void DeleteFileBestEffort(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => options.DelayOverride?.Invoke(delay, cancellationToken) ?? Task.Delay(delay, cancellationToken);
    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
    private void Report(string operation, string message, Exception? error = null)
    {
        try { options.Diagnostics?.Invoke(new ArtifactDiagnostic(operation, message, error)); }
        catch { /* Diagnostics must never change a committed activation or fallback outcome. */ }
    }
    private static CancellationTokenSource CreateTimeout(TimeSpan timeout, CancellationToken token)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        linked.CancelAfter(timeout);
        return linked;
    }
    private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta) return delta;
        if (response.Headers.RetryAfter?.Date is { } date && date > DateTimeOffset.UtcNow) return date - DateTimeOffset.UtcNow;
        return TimeSpan.FromSeconds(attempt);
    }
    private static bool IsTransient(HttpStatusCode statusCode) => (int)statusCode is 408 or 429 or 500 or 502 or 503 or 504;
    private static string BuildCacheIdentity(IModelArtifactSource source, string? key) => ArtifactPathSafety.StableHash(string.Join("\n", source.SourceKind, source.SourceIdentity, source.CacheVariant, key ?? string.Empty));
    private static bool PathsEqual(string left, string right) => ArtifactPathSafety.PathComparer.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)));

    private static void ValidateResolvedAssets(ResolvedArtifactSet remote)
    {
        if (string.IsNullOrWhiteSpace(remote.ArtifactSetId) || string.IsNullOrWhiteSpace(remote.Revision) || remote.Assets is null || remote.Assets.Count == 0)
            throw new ArtifactSourceException("Resolved artifact set must contain an ID, revision, and assets.");
        _ = ValidateAssetPaths(remote.Assets.Select(asset => asset.Path));
        foreach (var asset in remote.Assets)
        {
            ArtifactHttp.ValidateUri(asset.Uri);
            if (asset.Size < 0) throw new ArtifactSourceException("Artifact sizes must not be negative.");
        }
    }

    private static string[] ValidateAssetPaths(IEnumerable<string> paths)
    {
        var unique = new HashSet<string>(ArtifactPathSafety.PathComparer);
        foreach (var path in paths)
        {
            var normalized = ArtifactPathSafety.ValidateRelativePath(path);
            if (!unique.Add(normalized)) throw new ArtifactSourceException($"Artifact set contains duplicate destination '{path}'.");
        }
        if (unique.Count == 0) throw new ArtifactSourceException("Artifact set contains no files.");
        foreach (var path in unique)
        {
            var slash = path.IndexOf('/');
            while (slash >= 0)
            {
                if (unique.Contains(path[..slash])) throw new ArtifactSourceException("Artifact paths cannot use the same destination as both a file and directory.");
                slash = path.IndexOf('/', slash + 1);
            }
        }
        return unique.Order(StringComparer.Ordinal).ToArray();
    }

    private static async Task<ArtifactFileRecord[]> HashFilesAsync(string directory, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var records = new List<ArtifactFileRecord>(paths.Count);
        foreach (var path in paths)
        {
            var full = ArtifactPathSafety.EnsureContained(directory, path);
            await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
            var length = stream.Length;
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
            if (stream.Length != length) throw new ArtifactException("Artifact file length changed during validation.");
            records.Add(new ArtifactFileRecord(path, length, hash));
        }
        return records.ToArray();
    }

    private static string Fingerprint(IEnumerable<ArtifactFileRecord> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files.OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(file.Path));
            hash.AppendData([0]);
            hash.AppendData(Convert.FromHexString(file.Sha256));
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private void ValidateCandidate(ArtifactCandidate candidate)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(candidate);
        if (!string.Equals(candidate.CacheIdentity, cacheIdentity, StringComparison.Ordinal) ||
            (candidate.CacheRoot is not null && !PathsEqual(candidate.CacheRoot, GetCacheRoot())))
            throw new ArtifactException("Candidate belongs to a different artifact manager/cache identity or directory.");
    }
}

internal sealed record ArtifactFileRecord(string Path, long Length, string Sha256);
internal sealed record CurrentCacheRecord(string DirectoryName, string ArtifactSetId, string SourceKind, string SourceIdentity,
    string SourceRevision, string Fingerprint, string CacheIdentity, string[] AssetPaths, ArtifactFileRecord[]? Files = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = false)]
[JsonSerializable(typeof(CurrentCacheRecord))]
[JsonSerializable(typeof(HuggingFaceApiModel))]
[JsonSerializable(typeof(HttpManifestDto))]
internal sealed partial class ArtifactJsonContext : JsonSerializerContext;
