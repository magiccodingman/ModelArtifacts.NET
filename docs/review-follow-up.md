# Engineering review changes and migration

This work addresses the November 30, 2026 review of commit
`1bd690f2f5e7c98f38c3793e4d96fc656a9f86bd`. It changes acquisition and cache lifetime
contracts; it does not change model/inference semantics or automatically publish a package.

## Findings and acceptance coverage

| Review item | Implemented behavior | Regression evidence |
| --- | --- | --- |
| A-01: Hugging Face ref routing | `/api/models/{repo}/revision/{escaped-ref}`; concrete SHA downloads; `blobs=true` size/LFS SHA metadata | Strict full-route assertions, encoded slash ref, nonexistent-ref failure, content hash verification |
| A-02: ref cache isolation | Requested ref participates in cache variant | Same repo/selection with two refs cannot reuse each other's current under Manual or Never |
| A-03: post-commit failure/discard | Explicit activation commit point; post-commit cleanup cannot report failed activation; completed candidates are terminal; discard checks the raw current pointer | Cancellation injected during old-file deletion; subsequent discard preserves new current; cancellation before commit preserves old current |
| A-04: cached file integrity | Full fingerprint verification by default; unusable cache reacquired even at same source revision; explicit existence/size mode | Deleted, truncated and same-size modified files; outage with invalid cache; candidate mutation before promotion |
| A-05: abandoned leases | Held OS locks, unique lease handles, stale-owner cleanup; independent long-lived reader leases; manager and candidate disposal release ownership | A separate child process is observed live, killed without Dispose, then its snapshot reclaimed; live/current/generation readers survive competing promotion |
| A-06: paths/aliases | Separator normalization before validation; one canonical relative path; containment and symlink/reparse-point checks; duplicate and file/directory collision rejection | Rooted backslash/slash, dot segments, repeated separators, ADS/device/trailing-dot paths, equivalent separators; case aliases on Windows/macOS; `.partial` filename coexistence |
| A-07: credential origins | Source headers are same-origin by default; explicit trusted CDN opt-in; manually followed redirects rescope headers and reject HTTPS downgrades | Synthetic authenticated redirect chain with/without CDN opt-in; downgrade rejected before insecure request |

The original 40 managed tests remain. New tests exercise real manager lifecycle/files,
source request routing and a real cross-process lease, using synthetic network content
to avoid external availability/model-size dependencies. Full production model quality
or inference speed is outside this package.

## Caller changes

1. **Dispose candidates.** `ArtifactCandidate` now implements `IDisposable` and owns a
   file lease during validation/loading. Promote/discard also release it. `RequiresPromotion`
   becomes false after completion/disposal; it is no longer a permanent historical flag.
   If validation throws before handing a candidate to another layer, dispose/discard it.
2. **Retain long-lived readers explicitly.** Call
   `AcquireSnapshotLeaseAsync(candidate)` before promotion and keep the returned
   `ArtifactSnapshotLease` until that exact model generation and all operations have
   drained. It remains valid after candidate promotion. `AcquireCurrentAsync` leases
   current without checking remotely. `GetCurrentAsync` returns metadata only.
   Managers must outlive their leases; manager disposal releases owned lease handles.
3. **Expect one fresh Hugging Face acquisition.** Including requested refs in cache identity
   intentionally prevents accidental reuse of an old cross-ref cache. No unsafe migration
   guesses which requested ref an old cache belonged to. Old cache directories can be
   removed administratively after old processes stop and new acquisitions are validated.
4. **Do not mix old/new writers in one cache during lease migration.** Earlier `.lease`
   files contained no live-owner information. New code treats unlocked legacy markers as
   stale. Stop older package processes before sharing those cache roots with this version.
   An explicit different CacheDirectory is another isolation option during rollout.
5. **Choose verification cost deliberately.** Full fingerprint checking is the default.
   `ExistenceAndSize` is an explicit weaker policy for immutable, separately protected
   caches and misses same-size corruption. Legacy current records without size metadata
   still receive a full hash check. Fingerprint serialization remains path + NUL + file
   SHA-256, so canonical, unchanged content retains the same artifact fingerprint.
6. **Configure HTTP clients safely.** The default manager transport has automatic
   redirects disabled. An injected `HttpClient` (or direct source ResolveAsync client)
   must likewise disable handler automatic redirects and must not set sensitive
   DefaultRequestHeaders. A library cannot inspect or undo credentials already sent by
   an arbitrary injected handler. `trustedDownloadOrigins` explicitly authorizes sending
   the manifest's configured headers to another scheme/host/port origin.
7. **Portable paths are stricter.** Dot/empty segments, Windows device/ADS names and
   trailing dots/spaces are rejected on all platforms. Case-only aliases are rejected
   on Windows and macOS (conservatively including case-sensitive macOS volumes).
   Symbolic links/reparse points beneath a snapshot root are rejected. The cache root
   remains application-owned; this is not an isolation boundary against a malicious
   local process racing filesystem mutations.

## Native ABI lifecycle

`ma_candidate_release` is an additive ABI v1 export. It releases a candidate handle
and lease without promotion or file deletion. `ma_manager_destroy` invalidates and
releases every candidate handle owned by that manager. Resolve racing destruction
cannot leave an ownerless candidate rooted in the handle registry. Promote/discard
still consume their successful candidate handle. Updated C smoke coverage exercises
explicit release and owner destruction.

Native callers wanting a snapshot protected beyond candidate promotion should keep
model file handles/mappings alive or use a higher-level managed generation lease.
A separate native independent-reader-lease handle is not exposed by ABI v1 in this
change; that extension needs an explicit ownership/ABI design and consumer test.

## Resilience and performance follow-ups implemented

- Full-body `DownloadTimeout` (30 minutes per attempt by default) covers a stalled
  body after response headers, not just header receipt. `SourceResolutionTimeout`
  defaults to 100 seconds. Both may be adjusted or disabled with InfiniteTimeSpan;
  caller cancellation always propagates.
- Transient transfer failures may use verified current, controlled by
  `FallbackOnTransientDownloadFailure`. Integrity mismatches remain visible errors.
  Optional diagnostics report fallback, bad cache and cleanup outcomes; callback
  failures cannot change activation results.
- SHA-256 is computed while streaming to each unique partial file. The aggregate
  fingerprint reuses those per-file digests. Candidate promotion deliberately rechecks
  files after consumer validation; current-cache reads use the selected verification
  policy. No throughput speedup is claimed without representative large-file benchmarks.
- `MaxConcurrentDownloads` defaults to one and allows explicitly bounded parallel
  transfers. Canonical destination collisions are rejected before starting any transfer;
  publication remains all-or-nothing after all transfers validate.
- Managed Native AOT smoke now exercises manifest JSON, transfer/hash validation,
  current.json serialization/deserialization, promotion, leases and offline fallback,
  not only a local directory. C smoke covers new handle lifetime behavior.

## macOS Native AOT validation

The prior matrix selected `osx-x64` with the moving `macos-latest` label and an
unqualified C compiler target. The current official
[runner image inventory](https://github.com/actions/runner-images#available-images)
lists `macos-15-intel` as x64 and `macos-15` as arm64. The workflow now tests both
explicit pairs and passes `-arch x86_64` / `-arch arm64` when compiling the C consumer.
This corrects a definite architecture contract mismatch; the expired historical
job logs did not establish it as the sole cause of the old macOS failure.

## Deliberately deferred work

| Item | Why it remains separate | Next acceptance gate |
| --- | --- | --- |
| Network staging outside the global cache lock | Existing staging cleanup assumes the lock owns all staging. Shortening it safely requires owner-aware staging and conflict rules, not moving a few awaits. | Slow-update/two-process reader latency study followed by crash/conflict tests |
| Large-model download throughput tuning | This change supplies streaming hashes and a bounded concurrency knob; network/SSD characteristics determine useful defaults. | 1/5/20GB fixtures, one large file vs many sidecars; bytes read, wall time, CPU and peak RSS |
| Independent native reader-lease handle | Managed generation retention is explicit; adding native ownership requires new C consumer lifetime tests. | Native load/promote/retain/update/drain sequence across processes |
| Real-network native HTTP smoke | Managed AOT covers the shared HTTP/persistence code; C smoke remains local and deterministic. | Loopback server fixture driving HTTP manifest and failed-body paths from the published C ABI |
| Non-local filesystem lease semantics | The cache uses OS file-lock semantics; remote/object-mounted filesystems may have different guarantees. | Multi-host filesystem-specific lock and crash tests before claiming support |

This document is the follow-up inventory. None of these deferred experiments is
represented as already measured, fixed, or production-validated.

## Local validation of this change

- .NET SDK 10.0.404 / runtime 10.0.15 on Debian 13 x64.
- Full solution Release build: zero warnings and zero errors.
- Managed suite: 77 passed, zero failed, zero skipped, including the separate-process
  crash/lease recovery fixture and corrupt per-file cache metadata cases.
- Expanded local/HTTP/cache/lease/fallback smoke passed through normal managed
  `dotnet run`. This execution is not a Native AOT publication result.
- Native AOT shared-library publication was attempted with single-process MSBuild,
  explicit DOTNET_ROOT/PATH and shared compilation disabled. The local SDK could not
  create/connect its ComputeManagedAssemblies task host (MSB4216/MSB4027), before the
  C smoke could run. Cross-platform Native AOT validation remains the CI gate;
  no local native success is claimed.

The review's initial report and evidence remain historical records of the old code.
These tests assert the corrected behavior rather than reproducing the old failures.

## Linked implementation review

Embedding integration: [OnnxTextEmbeddings.NET PR #15](https://github.com/magiccodingman/OnnxTextEmbeddings.NET/pull/15). Companion infrastructure: https://github.com/magiccodingman/OnnxModelRuntime.NET/pull/5.

The embedding PR contains the original audit PDF/evidence and an explicit pinned-package integration path. Release the corrected infrastructure packages before releasing the embedding package; no merge or package publication has been performed by this review.
