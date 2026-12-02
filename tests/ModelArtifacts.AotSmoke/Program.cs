using ModelArtifacts;
using System.Net;
using System.Text;

var directory = Path.Combine(AppContext.BaseDirectory, "fixture");
Directory.CreateDirectory(directory);
await File.WriteAllTextAsync(Path.Combine(directory, "tiny.txt"), "tiny artifact fixture");
using var manager = new ArtifactManager(new LocalDirectoryArtifactSource(directory));
using var candidate = await manager.ResolveCandidateAsync();
if (candidate.RequiresPromotion || candidate.Snapshot.AssetPaths.Count != 1 || string.IsNullOrWhiteSpace(candidate.Snapshot.ArtifactFingerprint))
    throw new InvalidOperationException("Native AOT managed smoke failed.");

// Exercise HTTP DTOs, managed cache persistence, leased readers, and offline startup
// in the published binary rather than testing only unmanaged local directories.
var cache = Path.Combine(Path.GetTempPath(), "ModelArtifacts.AotSmoke", Guid.NewGuid().ToString("N"));
try
{
    var handler = new ManifestHandler();
    using var http = new HttpClient(handler);
    using var remote = new ArtifactManager(new HttpManifestArtifactSource(new Uri("https://smoke.test/manifest.json")), new() { CacheDirectory = cache }, http);
    using var staged = await remote.ResolveCandidateAsync();
    using var retained = await remote.AcquireSnapshotLeaseAsync(staged);
    await remote.PromoteAsync(staged);
    if (staged.RequiresPromotion || (await remote.GetCurrentAsync())?.ArtifactFingerprint != staged.Snapshot.ArtifactFingerprint)
        throw new InvalidOperationException("Native AOT promotion/current metadata failed.");
    handler.Offline = true;
    using var offline = await remote.RefreshAsync();
    if (!offline.IsOfflineFallback || await File.ReadAllTextAsync(offline.Snapshot.GetAssetPath("tiny.txt")) != "abc")
        throw new InvalidOperationException("Native AOT verified fallback failed.");
    await remote.DiscardAsync(staged);
    if (!File.Exists(retained.Snapshot.GetAssetPath("tiny.txt"))) throw new InvalidOperationException("Discard removed a promoted snapshot.");
}
finally { if (Directory.Exists(cache)) Directory.Delete(cache, true); }
Console.WriteLine("ModelArtifacts.NET Native AOT managed smoke passed: local + HTTP + cache + leases + fallback");

sealed class ManifestHandler : HttpMessageHandler
{
    public bool Offline { get; set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Offline) throw new HttpRequestException("simulated offline");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = request.RequestUri!.AbsolutePath == "/manifest.json"
                ? new StringContent("""{"artifactSetId":"aot-smoke","revision":"r1","assets":[{"path":"tiny.txt","size":3,"sha256":"ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"}]}""", Encoding.UTF8, "application/json")
                : new StringContent("abc")
        });
    }
}
