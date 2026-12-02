# HTTP artifact manifest

The HTTP manifest format is generic and model-format agnostic.

```json
{
  "artifactSetId": "my-runtime-assets",
  "revision": "sha-or-version",
  "assets": [
    "relative/path.bin",
    {
      "path": "weights/file.bin",
      "url": "https://cdn.example.com/file.bin",
      "size": 1234,
      "sha256": "..."
    }
  ]
}
```

`artifactSetId` identifies the logical artifact set. `modelId` is accepted as a compatibility alias. `revision` should change whenever the source's selected managed contents change.

String assets resolve relative to the manifest URI. Object assets may use relative or absolute URLs and optional transfer-integrity metadata.

Asset paths are always treated as paths inside a staging/snapshot root. Rooted paths and traversal (`..`) are rejected.

Paths use one canonical slash-separated form. Dot/empty segments, Windows alternate
data stream/device names and trailing dots/spaces are rejected before download.
Equivalent destination aliases or file/directory collisions are not allowed.

Configured headers apply only to the manifest origin by default. To permit a trusted
CDN to receive them, pass `trustedDownloadOrigins: [new Uri("https://cdn.example.com")]`
to `HttpManifestArtifactSource`. Credentials are not added to other origins. HTTPS
redirects may not downgrade to HTTP. With an injected HttpClient, its handler must
disable automatic redirects and sensitive DefaultRequestHeaders must not be used;
those transport behaviors cannot be overridden by an artifact source.
