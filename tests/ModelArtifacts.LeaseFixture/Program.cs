using System.Net;
using ModelArtifacts;

if (args.Length != 2) throw new ArgumentException("Expected cache directory and readiness file.");
using var client = new HttpClient(new Handler());
using var manager = new ArtifactManager(new Source(), new() { CacheDirectory = args[0] }, client);
using var candidate = await manager.ResolveCandidateAsync();
await File.WriteAllTextAsync(args[1] + ".tmp", candidate.Snapshot.DirectoryPath);
File.Move(args[1] + ".tmp", args[1]);
await Task.Delay(Timeout.InfiniteTimeSpan); // The test kills this process without managed cleanup.

sealed class Source : IModelArtifactSource
{
    public string SourceKind => "lease-fixture";
    public string SourceIdentity => "shared";
    public string CacheVariant => "one";
    public Task<ResolvedArtifactSet> ResolveAsync(HttpClient client, CancellationToken token) =>
        Task.FromResult(new ResolvedArtifactSet("lease-test", "r1", [new("a.bin", new Uri("https://example.test/a.bin"))]));
}
sealed class Handler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("abc") });
}
