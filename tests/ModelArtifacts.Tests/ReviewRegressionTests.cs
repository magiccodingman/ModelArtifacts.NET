using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Runtime.InteropServices;
using ModelArtifacts.Native;
using Xunit;

namespace ModelArtifacts.Tests;

public sealed class ReviewRegressionTests
{
    [Fact]
    public async Task HuggingFace_uses_revision_path_and_concrete_download_sha()
    {
        using var temp = new Temp();
        var urls = new List<string>();
        using var client = Client(req =>
        {
            urls.Add(req.RequestUri!.AbsoluteUri);
            return req.RequestUri.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal)
                ? Json("""{"sha":"concrete-sha","siblings":[{"rfilename":"a.bin","lfs":{"size":3,"sha256":"ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"}}]}""")
                : Bytes("abc");
        });
        using var manager = new ArtifactManager(new HuggingFaceArtifactSource("org/repo", ArtifactSelection.Explicit("runtime", "a.bin"), "refs/pr/7"), new() { CacheDirectory = temp.Path }, client);
        using var candidate = await manager.ResolveCandidateAsync();
        Assert.Equal("https://huggingface.co/api/models/org/repo/revision/refs%2Fpr%2F7?blobs=true", urls[0]);
        Assert.Contains("/resolve/concrete-sha/a.bin?download=true", urls[1]);
        Assert.Equal("concrete-sha", candidate.Snapshot.SourceRevision);
    }

    [Fact]
    public async Task HuggingFace_missing_revision_is_not_silently_main()
    {
        using var temp = new Temp();
        using var client = Client(req => req.RequestUri!.AbsolutePath.EndsWith("/revision/missing", StringComparison.Ordinal)
            ? new(HttpStatusCode.NotFound) : throw new InvalidOperationException("Incorrect revision API route"));
        using var manager = new ArtifactManager(new HuggingFaceArtifactSource("org/repo", ArtifactSelection.All(), "missing"), new() { CacheDirectory = temp.Path }, client);
        await Assert.ThrowsAsync<ArtifactSourceException>(() => manager.ResolveCandidateAsync());
    }

    [Theory]
    [InlineData(ArtifactUpdatePolicy.Manual)]
    [InlineData(ArtifactUpdatePolicy.Never)]
    public async Task Requested_refs_do_not_reuse_each_others_current(ArtifactUpdatePolicy policy)
    {
        using var temp = new Temp();
        using var client = Client(req => req.RequestUri!.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal)
            ? Json($$"""{"sha":"{{req.RequestUri.AbsolutePath.Split('/')[^1]}}","siblings":[{"rfilename":"a.bin"}]}""") : Bytes("abc"));
        using var first = new ArtifactManager(new HuggingFaceArtifactSource("org/repo", ArtifactSelection.All(), "one"), new() { CacheDirectory = temp.Path, UpdatePolicy = policy }, client);
        using var second = new ArtifactManager(new HuggingFaceArtifactSource("org/repo", ArtifactSelection.All(), "two"), new() { CacheDirectory = temp.Path, UpdatePolicy = policy }, client);
        using var a = await first.ResolveCandidateAsync();
        await first.PromoteAsync(a);
        using var b = await second.ResolveCandidateAsync();
        Assert.Equal("two", b.Snapshot.SourceRevision);
        Assert.NotEqual(a.CacheRoot, b.CacheRoot);
    }

    [Fact]
    public async Task Cancellation_during_post_commit_cleanup_does_not_report_activation_failure_or_allow_discard()
    {
        using var temp = new Temp();
        using var cancel = new CancellationTokenSource();
        var source = new Source();
        var fail = false;
        var diagnostics = new List<string>();
        var options = new ArtifactManagerOptions { CacheDirectory = temp.Path, LockedFileDeleteRetries = 1, Diagnostics = d => diagnostics.Add(d.Operation) };
        options.DeleteDirectoryOverride = (path, _) => { if (fail) { cancel.Cancel(); throw new IOException("old snapshot locked"); } Directory.Delete(path, true); return Task.CompletedTask; };
        using var client = Client(_ => Bytes("abc"));
        using var manager = new ArtifactManager(source, options, client);
        using var first = await manager.ResolveCandidateAsync();
        await manager.PromoteAsync(first, false);
        source.Revision = "r2";
        using var second = await manager.RefreshAsync();
        fail = true;
        await manager.PromoteAsync(second, true, cancel.Token);
        Assert.False(second.RequiresPromotion);
        await manager.DiscardAsync(second);
        Assert.Equal("r2", (await manager.GetCurrentAsync())!.SourceRevision);
        Assert.True(File.Exists(second.Snapshot.GetAssetPath("a.bin")));
        Assert.Contains("cleanup", diagnostics);
    }

    [Fact]
    public async Task Cancellation_before_commit_and_candidate_mutation_preserve_previous_current()
    {
        using var temp = new Temp();
        var source = new Source();
        using var manager = Manager(temp, source);
        using var first = await manager.ResolveCandidateAsync();
        await manager.PromoteAsync(first, false);
        source.Revision = "r2";
        using var second = await manager.RefreshAsync();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.PromoteAsync(second, cancellationToken: cancel.Token));
        Assert.Equal("r1", (await manager.GetCurrentAsync())!.SourceRevision);
        await File.WriteAllTextAsync(second.Snapshot.GetAssetPath("a.bin"), "xyz");
        await Assert.ThrowsAsync<ArtifactException>(() => manager.PromoteAsync(second));
        Assert.Equal("r1", (await manager.GetCurrentAsync())!.SourceRevision);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("truncate")]
    [InlineData("same-size")]
    public async Task Invalid_current_is_reacquired_at_same_remote_revision(string damage)
    {
        using var temp = new Temp();
        var source = new Source();
        using var manager = Manager(temp, source);
        using var first = await manager.ResolveCandidateAsync();
        await manager.PromoteAsync(first);
        if (damage == "delete") File.Delete(first.Snapshot.GetAssetPath("a.bin"));
        else await File.WriteAllTextAsync(first.Snapshot.GetAssetPath("a.bin"), damage == "truncate" ? "a" : "xyz");
        Assert.Null(await manager.GetCurrentAsync());
        using var repaired = await manager.RefreshAsync();
        Assert.True(repaired.RequiresPromotion);
        Assert.NotEqual(first.Snapshot.DirectoryPath, repaired.Snapshot.DirectoryPath);
        Assert.Equal("abc", await File.ReadAllTextAsync(repaired.Snapshot.GetAssetPath("a.bin")));
        Assert.Equal(first.Snapshot.ArtifactFingerprint, repaired.Snapshot.ArtifactFingerprint);
    }

    [Fact]
    public async Task Damaged_cache_is_not_returned_during_source_outage()
    {
        using var temp = new Temp();
        var source = new Source();
        using var manager = Manager(temp, source);
        using var first = await manager.ResolveCandidateAsync();
        await manager.PromoteAsync(first);
        File.Delete(first.Snapshot.GetAssetPath("a.bin"));
        source.Error = new HttpRequestException("offline");
        await Assert.ThrowsAsync<ArtifactSourceException>(() => manager.RefreshAsync());
    }

    [Fact]
    public async Task Explicit_size_policy_checks_missing_files_and_sizes_but_documents_same_size_tradeoff()
    {
        using var temp = new Temp();
        using var client = Client(_ => Bytes("abc"));
        using var manager = new ArtifactManager(new Source(), new() { CacheDirectory = temp.Path, CacheValidation = ArtifactCacheValidation.ExistenceAndSize }, client);
        using var first = await manager.ResolveCandidateAsync();
        await manager.PromoteAsync(first);
        await File.WriteAllTextAsync(first.Snapshot.GetAssetPath("a.bin"), "xyz");
        Assert.NotNull(await manager.GetCurrentAsync());
        await File.WriteAllTextAsync(first.Snapshot.GetAssetPath("a.bin"), "x");
        Assert.Null(await manager.GetCurrentAsync());
    }

    [Theory]
    [InlineData("null-record")]
    [InlineData("null-hash")]
    [InlineData("non-hex")]
    [InlineData("wrong-digest")]
    [InlineData("null-path")]
    public async Task Size_policy_rejects_corrupt_file_metadata_without_crashing(string corruption)
    {
        using var temp = new Temp();
        using var client = Client(_ => Bytes("abc"));
        using var manager = new ArtifactManager(new Source(), new() { CacheDirectory = temp.Path, CacheValidation = ArtifactCacheValidation.ExistenceAndSize }, client);
        using var first = await manager.ResolveCandidateAsync();
        await manager.PromoteAsync(first);
        var path = Path.Combine(first.CacheRoot!, "current.json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        if (corruption == "null-record") json["files"]![0] = null;
        else if (corruption == "null-hash") json["files"]![0]!["sha256"] = null;
        else if (corruption == "null-path") json["files"]![0]!["path"] = null;
        else json["files"]![0]!["sha256"] = new string(corruption == "non-hex" ? 'z' : 'f', 64);
        await File.WriteAllTextAsync(path, json.ToJsonString());
        Assert.Null(await manager.GetCurrentAsync());
        using var repair = await manager.RefreshAsync();
        Assert.True(repair.RequiresPromotion);
    }

    [Fact]
    public async Task Snapshot_lookup_rejects_dangling_symbolic_link()
    {
        if (OperatingSystem.IsWindows()) return; // Creating symlinks requires privileges not guaranteed on Windows runners.
        using var temp = new Temp();
        using var manager = Manager(temp, new Source());
        using var candidate = await manager.ResolveCandidateAsync();
        File.CreateSymbolicLink(Path.Combine(candidate.Snapshot.DirectoryPath, "dangling.bin"), Path.Combine(temp.Path, "missing-outside.bin"));
        Assert.Throws<ArtifactDownloadException>(() => candidate.Snapshot.GetAssetPath("dangling.bin"));
        Assert.False(File.Exists(Path.Combine(temp.Path, "missing-outside.bin")));
    }

    [Fact]
    public async Task Independent_generation_lease_survives_promotion_until_reader_releases_it()
    {
        using var temp = new Temp();
        var source = new Source();
        using var manager = Manager(temp, source);
        using var first = await manager.ResolveCandidateAsync();
        using var generation = await manager.AcquireSnapshotLeaseAsync(first);
        await manager.PromoteAsync(first);
        source.Revision = "r2";
        using var second = await manager.RefreshAsync();
        await manager.PromoteAsync(second);
        Assert.True(File.Exists(generation.Snapshot.GetAssetPath("a.bin")));
        generation.Dispose();
        await manager.CleanupAsync();
        Assert.False(Directory.Exists(first.Snapshot.DirectoryPath));
    }

    [Fact]
    public async Task Reused_current_candidate_and_explicit_current_lease_protect_validation_readers()
    {
        using var temp = new Temp();
        var source = new Source();
        using var manager = Manager(temp, source);
        using var first = await manager.ResolveCandidateAsync();
        await manager.PromoteAsync(first);
        using var reused = await manager.ResolveCandidateAsync();
        using var read = await manager.AcquireCurrentAsync();
        Assert.NotNull(read);
        source.Revision = "r2";
        using var next = await manager.RefreshAsync();
        await manager.PromoteAsync(next);
        reused.Dispose();
        await manager.CleanupAsync();
        Assert.True(Directory.Exists(first.Snapshot.DirectoryPath));
        read.Dispose();
        await manager.CleanupAsync();
        Assert.False(Directory.Exists(first.Snapshot.DirectoryPath));
    }

    [Fact]
    public async Task Abandoned_candidate_can_be_reclaimed_without_a_current_snapshot()
    {
        using var temp = new Temp();
        ArtifactCandidate abandoned;
        using (var first = Manager(temp, new Source())) abandoned = await first.ResolveCandidateAsync();
        using var second = Manager(temp, new Source());
        await second.CleanupAsync();
        Assert.False(Directory.Exists(abandoned.Snapshot.DirectoryPath));
    }

    [Fact]
    public async Task Live_cross_process_lease_is_preserved_and_killed_owner_is_reclaimed()
    {
        using var temp = new Temp();
        var signal = Path.Combine(temp.Path, "ready.txt");
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var fixture = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../ModelArtifacts.LeaseFixture/bin", configuration, "net10.0/ModelArtifacts.LeaseFixture.dll"));
        Assert.True(File.Exists(fixture), fixture);
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? Path.GetFullPath(Path.Combine(
            RuntimeEnvironment.GetRuntimeDirectory(), "../../../", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var start = new ProcessStartInfo(host) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        start.ArgumentList.Add(fixture); start.ArgumentList.Add(temp.Path); start.ArgumentList.Add(signal);
        using var child = Process.Start(start)!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!File.Exists(signal))
            {
                if (child.HasExited) throw new InvalidOperationException(await child.StandardError.ReadToEndAsync(timeout.Token));
                await Task.Delay(20, timeout.Token);
            }
            var snapshot = await File.ReadAllTextAsync(signal, timeout.Token);
            using var manager = Manager(temp, new Source { Kind = "lease-fixture", Identity = "shared" });
            await manager.CleanupAsync(timeout.Token);
            Assert.True(Directory.Exists(snapshot));
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(timeout.Token);
            await manager.CleanupAsync(timeout.Token);
            Assert.False(Directory.Exists(snapshot));
        }
        finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
    }

    [Theory]
    [InlineData("\\tmp\\outside.bin")]
    [InlineData("/tmp/outside.bin")]
    [InlineData("./a.bin")]
    [InlineData("a//b.bin")]
    [InlineData("a/../b.bin")]
    [InlineData("a.bin:stream")]
    [InlineData("CON.txt")]
    [InlineData("a.bin.")]
    public async Task Noncanonical_paths_are_rejected_before_network_and_by_snapshot_lookup(string path)
    {
        using var temp = new Temp();
        var source = new Source();
        var requests = 0;
        using var client = Client(_ => { requests++; return Bytes("abc"); });
        using var manager = new ArtifactManager(source, new() { CacheDirectory = temp.Path }, client);
        using var good = await manager.ResolveCandidateAsync();
        Assert.Throws<ArtifactDownloadException>(() => good.Snapshot.GetAssetPath(path));
        source.Assets = [new(path, new Uri("https://example.test/unsafe"))];
        var before = requests;
        await Assert.ThrowsAsync<ArtifactDownloadException>(() => manager.ResolveCandidateAsync());
        Assert.Equal(before, requests);
    }

    [Fact]
    public async Task Duplicate_and_file_directory_aliases_fail_before_download()
    {
        using var temp = new Temp();
        var source = new Source { Assets = [new("a\\b.bin", new("https://example.test/one")), new("a/b.bin", new("https://example.test/two"))] };
        using var client = Client(_ => throw new InvalidOperationException("Must reject before HTTP"));
        using var manager = new ArtifactManager(source, new() { CacheDirectory = temp.Path }, client);
        await Assert.ThrowsAsync<ArtifactSourceException>(() => manager.ResolveCandidateAsync());
        source.Assets = [new("a", new("https://example.test/one")), new("a/b.bin", new("https://example.test/two"))];
        await Assert.ThrowsAsync<ArtifactSourceException>(() => manager.ResolveCandidateAsync());
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            source.Assets = [new("a.bin", new("https://example.test/one")), new("A.bin", new("https://example.test/two"))];
            await Assert.ThrowsAsync<ArtifactSourceException>(() => manager.ResolveCandidateAsync());
        }
    }

    [Fact]
    public async Task Partial_suffix_asset_and_parallel_stream_hashes_preserve_every_file()
    {
        using var temp = new Temp();
        var source = new Source { Assets = [new("a.bin", new("https://example.test/one"), 3, Hash("one")), new("a.bin.partial", new("https://example.test/two"), 3, Hash("two"))] };
        using var client = Client(req => Bytes(req.RequestUri!.AbsolutePath.Trim('/')));
        using var manager = new ArtifactManager(source, new() { CacheDirectory = temp.Path, MaxConcurrentDownloads = 2 }, client);
        using var candidate = await manager.ResolveCandidateAsync();
        Assert.Equal("one", await File.ReadAllTextAsync(candidate.Snapshot.GetAssetPath("a.bin")));
        Assert.Equal("two", await File.ReadAllTextAsync(candidate.Snapshot.GetAssetPath("a.bin.partial")));
        using var local = new ArtifactManager(new LocalDirectoryArtifactSource(candidate.Snapshot.DirectoryPath));
        using var independentlyHashed = await local.ResolveCandidateAsync();
        Assert.Equal(independentlyHashed.Snapshot.ArtifactFingerprint, candidate.Snapshot.ArtifactFingerprint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manifest_headers_follow_explicit_origin_policy_on_initial_requests_and_redirects(bool allowCdn)
    {
        using var temp = new Temp();
        var seen = new List<(string Host, bool Secret)>();
        using var client = Client(req =>
        {
            var uri = req.RequestUri!;
            seen.Add((uri.Host, req.Headers.Contains("X-Api-Key")));
            if (uri.AbsolutePath == "/manifest.json") return Json("""{"artifactSetId":"x","revision":"1","assets":[{"path":"a.bin","url":"https://private.test/redirect"}]}""");
            if (uri.AbsolutePath == "/redirect") { var redirect = new HttpResponseMessage(HttpStatusCode.Redirect); redirect.Headers.Location = new("https://cdn.test/file"); return redirect; }
            return Bytes("abc");
        });
        var source = new HttpManifestArtifactSource(new("https://private.test/manifest.json"), headers: new Dictionary<string, string> { ["X-Api-Key"] = "synthetic" }, trustedDownloadOrigins: allowCdn ? [new Uri("https://cdn.test")] : null);
        using var manager = new ArtifactManager(source, new() { CacheDirectory = temp.Path }, client);
        using var candidate = await manager.ResolveCandidateAsync();
        Assert.Equal(new[] { ("private.test", true), ("private.test", true), ("cdn.test", allowCdn) }, seen);
    }

    [Fact]
    public async Task Redirect_downgrade_is_rejected_before_insecure_request()
    {
        using var temp = new Temp();
        var calls = 0;
        using var client = Client(_ => { calls++; var r = new HttpResponseMessage(HttpStatusCode.Redirect); r.Headers.Location = new("http://private.test/insecure"); return r; });
        using var manager = new ArtifactManager(new HttpManifestArtifactSource(new("https://private.test/manifest.json")), new() { CacheDirectory = temp.Path }, client);
        await Assert.ThrowsAsync<ArtifactSourceException>(() => manager.ResolveCandidateAsync());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Transient_download_falls_back_but_integrity_failure_and_caller_cancellation_do_not()
    {
        using var temp = new Temp();
        var source = new Source();
        var failure = false;
        using var client = Client(_ => failure ? new(HttpStatusCode.ServiceUnavailable) : Bytes("abc"));
        using var manager = new ArtifactManager(source, new() { CacheDirectory = temp.Path, DownloadRetries = 1 }, client);
        using var first = await manager.ResolveCandidateAsync(); await manager.PromoteAsync(first);
        source.Revision = "r2"; failure = true;
        using var fallback = await manager.RefreshAsync();
        Assert.True(fallback.IsOfflineFallback);
        Assert.Equal("r1", fallback.Snapshot.SourceRevision);
        failure = false; source.Assets = [new("a.bin", new("https://example.test/a.bin"), 99)];
        await Assert.ThrowsAsync<ArtifactDownloadException>(() => manager.RefreshAsync());
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.RefreshAsync(cancel.Token));
    }

    [Fact]
    public async Task Full_body_timeout_finishes_and_does_not_activate_partial_bytes()
    {
        using var temp = new Temp();
        using var client = Client(_ => new(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) });
        using var manager = new ArtifactManager(new Source(), new() { CacheDirectory = temp.Path, DownloadRetries = 1, DownloadTimeout = TimeSpan.FromMilliseconds(50) }, client);
        var error = await Assert.ThrowsAsync<ArtifactDownloadException>(() => manager.ResolveCandidateAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(error.IsTransient);
        Assert.Null(await manager.GetCurrentAsync());
        Assert.Empty(Directory.EnumerateFiles(temp.Path, "*.partial", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Native_destroy_releases_owned_candidates_and_stale_add_cannot_leak()
    {
        using var temp = new Temp();
        using var manager = Manager(temp, new Source());
        var handle = NativeRuntime.AddManager(manager);
        var candidate = await manager.ResolveCandidateAsync();
        var candidateHandle = NativeRuntime.AddCandidate(handle, candidate);
        NativeRuntime.RemoveManager(handle).Dispose();
        Assert.Throws<InvalidHandleException>(() => NativeRuntime.GetCandidate(candidateHandle));
        Assert.False(candidate.RequiresPromotion);
        using var other = Manager(temp, new Source());
        var late = await other.ResolveCandidateAsync();
        Assert.Throws<InvalidHandleException>(() => NativeRuntime.AddCandidate(handle, late));
        Assert.False(late.RequiresPromotion);
        await other.CleanupAsync();
        Assert.False(Directory.Exists(late.Snapshot.DirectoryPath));
    }

    private static ArtifactManager Manager(Temp temp, Source source) => new(source, new() { CacheDirectory = temp.Path }, Client(_ => Bytes("abc")));
    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> response) => new(new Handler(response));
    private static HttpResponseMessage Bytes(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value) };
    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(response(request));
    }
    private sealed class Source : IModelArtifactSource
    {
        public string Kind = "review-tests";
        public string Identity = "shared";
        public string Revision = "r1";
        public Exception? Error;
        public IReadOnlyList<ArtifactAsset> Assets = [new("a.bin", new("https://example.test/a.bin"))];
        public string SourceKind => Kind;
        public string SourceIdentity => Identity;
        public string CacheVariant => "one";
        public Task<ResolvedArtifactSet> ResolveAsync(HttpClient client, CancellationToken token) => Error is null
            ? Task.FromResult(new ResolvedArtifactSet("test", Revision, Assets)) : Task.FromException<ResolvedArtifactSet>(Error);
    }
    private sealed class Temp : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ModelArtifacts.Regression", Guid.NewGuid().ToString("N"));
        public Temp() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); return 0; }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
