# Remote extraction: architecture, configuration and testing

This document covers the remote-extraction work: SAF/RSAF documents, direct HTTPS input, crash-safe resume and concurrent extraction. It describes what was built, how to test it, the measured results, and the limitations that remain.

## Summary of the problem

On Android, a 36.78 GiB PKG read through a remote document provider extracted at 45–225 KiB/s, while the network delivered about 20 MiB/s. Three things combined to cause this:

1. **The read buffer was too small and was discarded on every seek.** The input was a 256 KiB `BufferedStream`. Any backwards or long seek threw the buffer away, so every 64 KiB PFSC sector or 4 KiB XTS sector that was not adjacent cost a new provider round trip.
2. **Files were extracted in alphabetical order.** That order has no relation to where the data sits inside the PKG. With ~95 % of files under 1 MiB, almost every file meant a seek to a different region of the package.
3. **Only one file was extracted at a time on Android.** Parallel file extraction required an OS file handle with `pread`, which provider streams don't have.

Resume was all-or-nothing: one differing or half-written file aborted the whole run. Files were also written straight to their final names, so a crash left truncated files that looked complete.

## What changed

### Bounded, seek-aware buffering (`OrbisExtract.Core`)

| Component | File | Role |
|---|---|---|
| `IPositionalReader` | `src/OrbisExtract.Core/IO/PositionalReader.cs` | Thread-safe random-access reads; no shared stream position. Implementations: `FileHandleReader` (pread), `LockedStreamReader` (serialized seek+read), `WindowedReadStream`. |
| `BlockCache` | `src/OrbisExtract.Core/IO/BlockCache.cs` | Aligned blocks, LRU eviction, deduplicated in-flight fetches, a fixed worker pool that serves demand reads before prefetches, adaptive sequential read-ahead that cancels abandoned speculation, a shared `MemoryBudget`, and statistics. |
| `AdaptiveBlockCache` | `src/OrbisExtract.Core/IO/AdaptiveBlockCache.cs` | Sends sequential streams to large blocks and isolated random reads to 256 KiB blocks, so random access does not download whole 4 MiB blocks. |
| `WindowedReadStream` | `src/OrbisExtract.Core/WindowedReadStream.cs` | Seekable read-only `Stream` built on the caches. Replaces the old `BufferedStream`. Does not own its source unless `OwnsSource = true`. |

Defaults:

| Setting | Provider (SAF) | HTTP |
|---|---|---|
| Block size | 4 MiB | 4 MiB |
| Cache capacity | 8 blocks (32 MiB) | 32 blocks (`MaxBufferedBytes` 128 MiB) |
| Prefetch window | 8 MiB | 32 MiB |
| Fetch workers | 1 (the provider stream is serialized) | 4 |
| Random-access blocks | 16 × 256 KiB | 16 × 256 KiB |
| Global budget | 128 MiB, shared by every cache in a batch (`PackageInput.SharedBudget`) | same |

Memory is bounded by the cache capacity, plus at most one temporary overflow block per concurrent reader. It never grows with package size. If the shared budget is exhausted, a cache reuses its own blocks; it always keeps at least one block so it can make progress.

### Direct HTTPS input (`src/OrbisExtract.Core/Remote/HttpRangeFetcher.cs`)

- Accepts HTTPS URLs only. Plain HTTP is allowed only through an explicit option that the tests use.
- Opens with a `Range: bytes=0-0` probe. The response must be `206` with a valid `Content-Range`; it supplies the total length, `ETag` and `Last-Modified`.
- Every range request is validated:
  - The status must be `206`. A `200` full-body response is rejected without reading its body.
  - `Content-Range` must exactly match the requested range.
  - The total length must not change.
  - `Content-Length` and the body byte count must match.
- **Object-change detection.** `If-Range` with a strong ETag (or `Last-Modified`) makes a replaced object answer `200`, which is rejected. ETag and Last-Modified mismatches raise `RemoteObjectChangedException`.
- **Connection reuse.** Uses a `SocketsHttpHandler` with pooled keep-alive connections and `MaxConnectionsPerServer = workers + 1`.
- **Cancellation and timeouts.** Each request has its own timeout (30 s). Cancelled prefetches release their connections.
- **Retries.** Up to 5 retries with exponential backoff and full jitter. `Retry-After` (seconds or date) is honored and capped at 2 minutes. Statuses 408, 425, 429 and 5xx, plus connection drops and timeouts, are treated as transient.
- **No secrets in logs or checkpoints.** `UrlRedactor` removes user info, query strings and fragments, so SAS or presigned-URL signatures never appear. The full URL lives only in memory.
- **Batches.** Several URLs, one per line, join the normal batch planner, mixed with local files.

### Locality-based extraction order

`OpenOrbisPkgExtractor` gives each output file a `SourceOffset`, its physical position in the PKG:

- **Inner PFS files:** the file's first block, mapped through the PFSC sector table (`PFSCReader.MapToContainerOffset`) and then through the outer image's block list (`PfsReader.File.MapToImageOffset`).
- **Outer `Sc0` files:** their outer-image offset.
- **PKG entry files (`sce_sys`):** the entry's `DataOffset`.

`ExtractionEngine.Order` sorts by that offset, using the path as a tie-breaker, so the order is deterministic. The directory structure and output bytes are identical to alphabetical extraction; the tests compare SHA-256 trees across all orders and worker counts. Update merging is unaffected: the batch planner still applies base, then updates by `APP_VER`, into one staging folder. `ExtractionOrder.Alphabetical` remains available.

### Concurrent file extraction

- **Readers are thread-safe.** `PackageSource` reads through an `IPositionalReader`, so no reader shares a stream position.
- **The decryption chain was audited for concurrency.**
  - `XtsDecryptReader` and `PFSCReader` keep no per-call shared state.
  - XTS cipher contexts now come from a thread-safe pool instead of being created on every read.
  - `PfsReader` builds its file views at construction time and is read-only afterwards.
- **A destination opts in to concurrency** through `IExtractionDestination.SupportsConcurrentWrites`. Local folders and the SAF destination do; unknown destinations fall back to one worker.
- **The worker pool is fixed and bounded.** The default is 4 workers, with a maximum of 16. Workers take files in locality order through an atomic index. Paths are unique, which is validated before writing, so two workers never write the same destination file.
- **Shared state is synchronized.** Progress counters are updated atomically and reported under one lock. SAF metadata operations are serialized by one async gate.
- **Deadlocks are avoided by design.** Readers never wait for buffer space; they use an overflow block instead. A failed write drains its pending read before the buffers are reused. Cancellation propagates through `Parallel.ForEachAsync`.

### Destination safety

**Local folders.** Each file is written to a deterministic hidden partial, `.orbisextract-<sha256(path)[..32]>.tmp`. It is renamed atomically only after these checks pass:

- every byte was written,
- the byte count matches,
- the SHA-256 of the written stream was recorded.

Junctions and symbolic links along the path are rejected. The deterministic name lets a later run find and delete a crashed run's partial without ever touching unrelated files.

**SAF (`src/OrbisExtract.App/OrbisExtract.App/Views/StorageFolderExtractionDestination.cs`).**

- Writes go to the same deterministic temporary name.
- On commit, the size reported by the provider must equal the bytes written. The file is then renamed with `DocumentsContract.RenameDocument`, and the provider's display name is checked so renamed files are detected.
- If the provider doesn't support `FLAG_SUPPORTS_RENAME`, files are written directly. The checkpoint records them as *in progress*, so after a crash the half-written file is recognized as this tool's own and is restarted.
- Directory handles and listings are cached, so each folder is enumerated at most once instead of being queried once per file.
- Handles are disposed after commit.

### Persistent checkpoints (`src/OrbisExtract.Core/Recovery/ExtractionJournal.cs`)

Checkpoints are stored under `LocalApplicationData/OrbisExtract/checkpoints/jobs/<sha256(destination)>/`, which is app-private on Android:

| File | Content | Write method |
|---|---|---|
| `header.json` | Format version, job ID, source identity, destination identity, full manifest (path and size), manifest digest, SHA-256 checksum | Written once (temp file + fsync + rename) |
| `progress.log` | One record per line: started, completed (with size and SHA-256), discarded. Each line carries its own checksum. | Appended. A torn last line is ignored and truncated on load. Flushed at least every second, and durably on pause, cancel, failure or finish. |
| `state.json` | State (Running, Paused, Cancelled, Failed, Conflicts, Completed), statistics, last error | Atomic replace |
| `locks/<sha256(destination)>.lock` | Exclusive lock per destination, held for the duration of the job | The OS releases it when the process dies, so no stale lock survives a crash. A second job in the same process is refused too. |

**Source identity.** It is made up of:

- the length,
- the content ID,
- the SHA-256 of the first 4 KiB of the PKG (the header, which carries the package digests),
- for HTTP, the `ETag` and `Last-Modified`.

The display name is the redacted URL or file name. Tokens are never stored; a test checks this. A checkpoint is rejected and discarded, with the reason logged, when any of these hold:

- its checksum fails,
- its format is unknown,
- it belongs to another destination,
- the source changed,
- the manifest changed.

When that happens, resume falls back to verifying existing files against the source.

### Resume states

| State | Detection | Action |
|---|---|---|
| Missing | No file | Extract |
| Verified from checkpoint | Checkpoint has size and hash; the destination file's SHA-256 matches | Skip. The source is **not** read again. |
| Verified against source | No checkpoint entry; size and SHA-256 match the package | Skip and record in the checkpoint |
| Incomplete partial | Deterministic `.tmp` partial, or a direct write recorded as started but never completed | Delete or restart that file only |
| Incorrect size | Size differs | Report a conflict. With **Repair**, re-extract and replace. |
| Incorrect hash | Same size, different content | Report a conflict. With **Repair**, re-extract and replace. |
| Unrelated file | Not in the manifest | Never touched |

Conflicts no longer abort the run. Every other file is processed first. The run then ends with `ExtractionConflictException`, which lists the conflicting paths. Existing files are replaced only when **Repair mismatching files** is checked. File size alone is never accepted as proof: a skipped file always had its SHA-256 compared.

Failures are classified by `ExtractionErrors.Classify`:

- **Cancelled:** stopped by the user.
- **Conflicts:** everything else finished; some existing files need a decision.
- **Recoverable:** network failures after retries, provider disconnects, low storage, a busy destination.
- **Permanent:** an invalid package, a changed remote object, a URL that doesn't support ranges.

Each category comes with an actionable message in the UI and the notification. Pausing writes a durable checkpoint before waiting.

### Storage and memory limits

- **Before starting**, the extractor checks that the free space covers the remaining bytes, plus a checkpoint estimate, plus `MinimumFreeSpace` (256 MiB by default). Bytes already completed in the checkpoint are subtracted.
- **During extraction**, free space is checked again before each file of 16 MiB or more, and after every 256 MiB written. Extraction stops with `InsufficientStorageException`, which is recoverable, before the reserve is crossed.
- **On SAF**, free space comes from the document provider's root (`COLUMN_AVAILABLE_BYTES`) when the provider reports it.
- **The remote package is never staged.** The temporary-file path is still used only for *non-seekable* provider streams, as before. A seekable provider or an HTTPS URL never needs it.
- **Copy buffers are rented** per worker, at most 2 × 1 MiB. Decompressed PFSC sectors are not retained beyond the read that needs them.

### Progress reporting

`ExtractionProgress` now reports:

- phase,
- total, completed, remaining, skipped and conflicting files,
- bytes expected and completed, and bytes written this session,
- source bytes read,
- smoothed (EWMA) source and output throughput, and the session-average throughput,
- ETA computed from the smoothed rate,
- cache hit rate, outstanding requests, retries,
- active workers, elapsed time.

The progress bar is driven by bytes; the file count is shown separately. Reports are throttled to one every 150 ms (configurable), and the UI refreshes every 200 ms.

### Android lifecycle

- **The job survives activity recreation.** `MainView` is a process-wide singleton held by the single-view lifetime, so job state survives activity recreation. The activity also handles orientation, size and UI-mode changes itself.
- **The foreground service (`dataSync`)** now:
  - guards `startForeground` (Android 12+ can refuse it from the background),
  - holds a partial wake lock (capped at 6 h) and a high-performance Wi-Fi lock while extracting, so remote reads continue with the screen off,
  - on Android 15's `onTimeout`, cancels through the normal path (which saves the checkpoint) and posts a notification explaining how to resume,
  - releases its locks in `onDestroy`.
- **Worker errors don't crash the process.** Unobserved task exceptions are logged and marked observed. Each package in a batch catches its own errors. Extraction runs on worker threads, never the UI thread.
- **Resources are released.** Network connections are pooled and released when the stream is disposed. Storage handles are disposed after commit or cancellation.

## Building and testing

Requirements: .NET 10 SDK (the libraries and tests target `net8.0`; the Android head targets `net10.0-android`), plus the Android workload and SDK platform 36 for the APK.

```bash
# Core library, extraction engine, transport, recovery tests (uses a local HTTP server)
dotnet test OrbisExtract.sln -c Release

# Reproducible benchmark on synthetic data (writes a Markdown report)
dotnet run -c Release --project benchmarks/OrbisExtract.Benchmarks -- --out benchmark.md
#   --small N --small-max-kib N --large N --large-mib N --latency-ms N --bandwidth-mibps N --only a,b

# Android APK (arm64 only, for a quick local build)
dotnet workload install android
dotnet publish src/OrbisExtract.App/OrbisExtract.App.Android/OrbisExtract.App.Android.csproj \
  -f net10.0-android -c Release -p:RuntimeIdentifier=android-arm64 -p:AndroidPackageFormat=apk \
  -p:AndroidSdkDirectory="$ANDROID_SDK_ROOT"
```

Test coverage added (`tests/OrbisExtract.Tests`):

- **`WindowedReadStreamTests`:**
  - sequential reads, random seeks, reads across block boundaries,
  - LRU eviction and capacity, partial source reads, end of stream,
  - cancellation (per call and from the constructor token), ownership,
  - bounded memory on a 64 MiB source,
  - deduplication of concurrent reads, prefetch and cancelled speculation,
  - adaptive small and large routing, the shared budget across caches.
- **`HttpRangeTransportTests`** (with a local fault-injecting server, `TestRangeServer`):
  - valid ranges, rejection of unexpected `200`, mismatched `Content-Range`,
  - interrupted connections and `503` retries, `Retry-After`, timeouts with a retry limit,
  - ETag changes, concurrent reads with deduplication and parallel connections,
  - cancellation during prefetch and dispose, URL redaction, HTTPS enforcement.
- **`RecoveryAndConcurrencyTests`:**
  - identical output trees for 1, 4 and 8 workers with either order, over a stream source and a file source,
  - remote extraction through HTTP with bounded buffers,
  - checkpoint resume that skips verified files without reading their source,
  - restart after simulated process termination (torn journal line, leftover partial),
  - checkpoint corruption and source changes, destination locking, no secrets in checkpoints,
  - insufficient storage, unsafe and symbolic-link paths, preservation of unrelated files, progress, phase and ETA.
- **`ExtractionEngineTests`:**
  - conflicts reported instead of aborting, with repair,
  - cancellation during a file write,
  - update ordering in batches.
- **`XtsDecryptReaderTests`:** concurrent reads from pooled contexts.

### Installing the APK built by CI

1. In GitHub, open **Actions → OrbisExtract — Build all platforms**, then the run for your branch.
2. Download the `OrbisExtract-Android-APK` artifact and unzip it.
3. Copy `OrbisExtract.apk` to the phone and install it. You will need to allow installs from that source.

The workflow signs the APK with the repository secret `ANDROID_SIGNING_KEYSTORE_BASE64`. It deliberately refuses to generate a different key (`tests/check_android_updates.py` enforces this), so an installed build can always be updated. On a fork, add the same secret under **Settings → Secrets and variables → Actions**; without it, the tests still run but the signing step fails. For a local, self-signed test build, use the `dotnet publish` command above. Uninstall any differently signed build first.

### Manual test on a device

1. **Provider extraction.** Select a large PKG through the provider (for example an RSAF/rclone remote) and a destination folder. Start the extraction. The monitor shows bytes and files separately, plus throughput, ETA, source rate, cache hit rate and active workers. At the end, the log shows the request count, cache hit rate, retries and peak buffer size.
2. **Remote URL.** Paste one or more authorized HTTPS URLs, one per line, and tap **Add remote URL**. The server must support `Range` requests.
3. **Resume after a kill.** Stop the app from the system settings during extraction. Reopen it: a banner lists the interrupted job. Select the same PKG and folder, check **Resume and verify existing files**, and start again. Completed files are skipped after their hash is checked.
4. **Repair.** Corrupt or truncate one extracted file and resume. The run ends with a conflict that names the file. Check **Repair mismatching files** and resume again to replace it.

## Measured results

Command: `dotnet run -c Release --project benchmarks/OrbisExtract.Benchmarks` with the default options, run once in the development container. The numbers below are copied from that run; repeat runs vary by a few percent.

**Key observations from this run:**

- **Old vs new Android path.** The original path (`original-buffered-alphabetical`) took **92.86 s** and read **817.9 MiB** from the provider in **3,273 calls**. The windowed, locality-ordered path took **14.07 s** with 4 workers and read **256.4 MiB** in **69 calls**. That is about **6.6× faster** with **47× fewer provider calls**, and every byte of the 255 MiB package was read roughly once.
- **Ordering vs buffering.** With the same windowed stream, locality ordering versus alphabetical saves about 8 % here (14.00 s vs 15.19 s; 65 vs 104 requests). Most of the gain comes from the block cache. Ordering matters more once the package is larger relative to the cache.
- **HTTP connections.** When a single connection is capped at a quarter of the link, 4 connections cut the time from **52.31 s to 14.74 s**. When one connection can use the full link, 1 connection (14.13 s) is as fast as 4.
- **Memory.** Memory stays bounded but is not free. The cache buffers peak at the configured 32 MiB (provider) or 128 MiB (HTTP). Peak RSS above baseline rose from 164 MiB (original) to about 200 MiB (provider path) and about 320 MiB (HTTP scenarios, which also host the test server in the same process).
- **Uniform random reads.** These remain **slower** than the old 256 KiB buffer: 14.71 s vs 11.05 s. Each 64 KiB read still fetches a 256 KiB block, and some reads cross a block boundary. Before small-block routing was added, the same case took 89.5 s.
- **Output.** Every scenario produced output byte-identical to the original implementation (SHA-256 of every file).

- Package: 255.2 MiB, 3004 payload files, 156.6 MiB payload
- Small files: 3000 × 0–64 KiB; large files: 4 × 16 MiB
- Simulated source: 15 ms latency per read call/request, 20 MiB/s total bandwidth
- Runtime: .NET 8.0.34, 4 logical CPUs, Ubuntu 24.04.5 LTS

Peak RSS is measured per scenario in a separate process (Linux VmHWM, reset after loading the package into memory); it includes the runtime, the extraction pipeline and, for HTTP scenarios, the in-process test server.

| Scenario | Time (s) | Payload MiB/s | Source requests | Source MiB read | Cache hit rate | Peak RSS above baseline (MiB) | Managed allocations (MiB) | Peak cache buffers (MiB) | Avg create+commit (ms) | Output identical |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|:---:|
| `original-buffered-alphabetical` — Base-commit extractor, BufferedStream(256 KiB), alphabetical, 1 worker | 92.86 | 1.69 | 3273 | 817.9 | 0.0 % | 164.2 | 413 | 0.0 | 0.25 | yes |
| `windowed-alphabetical-1w` — WindowedReadStream, alphabetical order, 1 worker | 15.19 | 10.31 | 104 | 265.2 | 97.8 % | 200.1 | 449 | 36.0 | 0.12 | yes |
| `windowed-locality-1w` — WindowedReadStream, locality order, 1 worker | 14.00 | 11.19 | 65 | 255.4 | 98.5 % | 196.6 | 445 | 32.2 | 0.16 | yes |
| `windowed-locality-4w` — WindowedReadStream, locality order, 4 workers | 14.07 | 11.13 | 69 | 256.4 | 95.1 % | 203.2 | 451 | 33.2 | 0.57 | yes |
| `http-1conn-fullrate-locality` — HTTP ranges, 1 connection @ 20 MiB/s, locality, 4 workers | 14.13 | 11.08 | 66 | 255.7 | 95.2 % | 319.5 | 555 | 128.5 | 0.86 | yes |
| `http-1conn-limited-locality` — HTTP ranges, 1 connection @ 5 MiB/s, locality, 4 workers | 52.31 | 2.99 | 66 | 255.7 | 95.2 % | 324.1 | 555 | 128.5 | 0.37 | yes |
| `http-4conn-limited-locality` — HTTP ranges, 4 connections @ 5 MiB/s each, locality, 4 workers | 14.74 | 10.62 | 66 | 255.7 | 98.0 % | 318.4 | 554 | 128.5 | 0.62 | yes |
| `http-4conn-limited-alphabetical` — HTTP ranges, 4 connections @ 5 MiB/s each, alphabetical, 4 workers | 16.16 | 9.69 | 92 | 265.9 | 97.5 % | 325.9 | 561 | 132.0 | 0.64 | yes |

#### Read-pattern microbenchmark (400 × 64 KiB reads)

| Pattern / buffering | Time (s) | Provider calls | Provider MiB read |
|---|---:|---:|---:|
| sequential / BufferedStream-256KiB | 2.77 | 100 | 25.0 |
| sequential / WindowedReadStream-4MiBx8 | 1.56 | 8 | 28.2 |
| random-local / BufferedStream-256KiB | 10.72 | 388 | 97.0 |
| random-local / WindowedReadStream-4MiBx8 | 2.64 | 20 | 46.2 |
| random-uniform / BufferedStream-256KiB | 11.05 | 400 | 100.0 |
| random-uniform / WindowedReadStream-4MiBx8 | 14.71 | 469 | 151.0 |


### How to read these numbers

- The benchmark uses **synthetic data** and a **simulated** provider. The provider charges a fixed latency per read call plus transfer time at a fixed bandwidth, with calls serialized like a single provider stream. It is a controlled model, **not** a measurement of a Galaxy S25 Ultra or of RSAF. No on-device numbers are claimed here.
- `original-buffered-alphabetical` runs the **unmodified extractor from the base commit** (`benchmarks/OrbisExtract.Benchmarks/LegacyOpenOrbisPkgExtractor.cs`) behind the original `BufferedStream(256 KiB)`, which is the old Android path. It shares the vendored LibOrbisPkg with the new code, including the XTS context pooling, so the comparison slightly understates the improvement.
- With locality ordering, every 4 MiB block of the package is fetched exactly once (`Source requests` = package size / 4 MiB), so the simulated bandwidth becomes the limit. More workers can't beat that limit. In this model the gain from extra workers or connections appears only when a single connection is the bottleneck (`http-1conn-limited` vs `http-4conn-limited`). When one connection can fill the link, 4 connections add nothing.
- The read-pattern microbenchmark shows the worst case for a block cache: uniform random reads over a package much larger than the cache. Small-block routing keeps the windowed stream within the same order of cost as the old 256 KiB buffer instead of fetching 4 MiB per read.

## Remaining limitations

- **No on-device measurement yet.** All numbers come from the synthetic benchmark. Real RSAF/rclone performance depends on the provider's own caching and its per-call overhead.
- **A renamed temporary file can be orphaned.** If a provider changes the *temporary* file's name when it is created, and the app is killed before commit, that renamed temporary file is not recognized by the next run. It stays as a hidden orphan; it is never mistaken for a payload file.
- **Partial files restart from zero.** They are not resumed at a byte offset. PFSC/XTS decoding would have to be restarted at a sector boundary, and the partial would need its own validated hash state. Most files are small, so the restart cost is bounded by the largest file.
- **Provider-specific SAF behavior:**
  - Some document providers don't support renaming. They get the direct-write fallback, which is crash-safe through the checkpoint but not atomic.
  - Replacing an existing file on SAF (Repair) is delete-then-rename. A crash between the two leaves only the deterministic partial, which the next resume removes before re-extracting.
- **Free space isn't always known.** Providers that don't publish `COLUMN_AVAILABLE_BYTES` report unknown free space. The space check is then skipped, and a full device surfaces as a recoverable I/O error.
- **Android limits long runs.** Android 15 limits `dataSync` foreground services to about 6 hours per 24 hours. Longer jobs are stopped through the resumable path and must be resumed manually. There is no automatic resume after a process kill or reboot: the user reselects the PKG and folder. Persisted SAF URI permissions and stored URLs (which would contain tokens) were deliberately not added.
- **The checkpoint is scoped to direct output.** It applies to direct single-package output. Batch groups (base plus updates) extract into a private staging folder that is discarded on failure, so they restart from the beginning.
- **Workers and the network are configured in code.** Worker counts are configurable through `ExtractionRequest.MaxFileWorkers`, `HttpRangeOptions` and `WindowedReadStreamOptions`, but the app doesn't expose them in its UI yet. The app uses 4 file workers and 4 HTTP connections.
- **The fork needs the signing secret.** CI can produce an installable APK only when the repository has the `ANDROID_SIGNING_KEYSTORE_BASE64` secret; upstream policy forbids generating a substitute key in CI.
