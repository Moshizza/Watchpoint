# FIL — File Store

| | |
|---|---|
| Spec id | FIL |
| Projects | `src/service/Watchpoint.Files` |
| Milestone | M5 |
| Tasks | T5.03 |
| Event id range | 2300–2349 (Files/Scheduling range; SCH uses 2350–2399) |
| Design docs | [System architecture §2](../../docs/architecture/system-architecture.md#2-data-stores-and-what-lives-where), [Data storage](../../docs/modules/data-storage.md) |

## 1. Purpose and scope

One place for **binary files** used by modules: synoptic plans and images (SYN), symbols,
alarm snapshots and video export clips (VID), report outputs (RPT), event/audit exports (EVT,
AUD), integration packages uploaded through the API (IRT), client update packages (DEP),
attachments to alarms and notes, diagnostics bundles.

- Content-addressed blob storage (SHA-256) on the local disk with a **replication interface**
  (implemented in M9 by CLU).
- File metadata, **references** from owning entities, garbage collection, retention, quotas per
  category.
- Upload (simple and resumable chunked), download (range, ETag), short-lived signed URLs for
  browsers, validation and scanning hooks.

Not in scope: databases (STO), the event log (PIP), package cache folders (IRT keeps its own
unpacked cache, but uploaded `.wpkg` files go through FIL first).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, HST (paths), STO (`wp_files` metadata), SEC (URL signing key), AUD (downloads of sensitive categories), API (endpoints, jobs) | SYN, VID, RPT, EVT/AUD exports, IRT uploads, DEP, ALM attachments, HLT diagnostics, CLU (replication) |

## 3. Layout

Log event ids: 2300–2349 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Files/
├── Contracts/
│   ├── FileId.cs, FileInfo.cs, FileCategory.cs, FileRef.cs, IFileStore.cs, IFileReferences.cs
│   ├── IFileValidator.cs, IFileScanner.cs, IFileReplicator.cs, IFileTransport.cs
│   └── FileErrors.cs
├── Internal/
│   ├── Blobs/LocalBlobStore.cs (content-addressed), BlobPath.cs
│   ├── FileStore.cs, Uploads/UploadSessionService.cs, Signing/UrlSigner.cs
│   ├── Gc/FileGarbageCollector.cs, Retention/FileRetentionJob.cs, Quotas/QuotaService.cs
│   ├── Scanning/ClamdScanner.cs (optional), NoopScanner.cs
│   ├── Validation/ContentSniffer.cs, ImageValidator.cs, SvgSanitizer.cs (own allow-list sanitiser, §6.4), PdfValidator.cs
│   └── Storage/FilesDbContext.cs
├── FilesModule.cs
└── FilesLog.cs
```

## 4. Contracts

```csharp
public readonly record struct FileId(Guid Value);   // UUIDv7, Kernel typed id pattern

public sealed record FileCategory(string Code /* "synoptic.plan" */, string OwnerModule, long MaxFileBytes,
    IReadOnlySet<string> AllowedContentTypes, TimeSpan? DefaultRetention /* null = while referenced */,
    bool Sensitive /* downloads audited, signed URLs ≤ 60 s */, bool Replicated /* default true */, long? QuotaBytes);

public sealed record FileInfo(FileId Id, string Name, string ContentType, long Size, string Sha256, FileCategory Category,
    UserId? CreatedBy, string? CreatedByModule, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt,
    IReadOnlyDictionary<string, string> Metadata /* width/height for images, pages for PDF, ≤ 20 entries */, FileState State);
public enum FileState { Pending /* uploading or scanning */, Available, Quarantined, Deleted }

public interface IFileStore
{
    Task<Result<FileInfo>> PutAsync(NewFile file, Stream content, CancellationToken ct);           // validates, scans, stores
    Task<Result<FileInfo>> GetInfoAsync(FileId id, CancellationToken ct);
    Task<Result<FileContent>> OpenAsync(FileId id, ByteRange? range, CancellationToken ct);       // stream + info
    Task<Result> DeleteAsync(FileId id, string reason, CancellationToken ct);                      // soft delete; refs must be gone or force
    Task<Result<FileInfo>> CopyAsync(FileId id, FileCategory target, string? newName, CancellationToken ct);  // dedup: same blob
    // Signed URLs: IFileUrls.CreateSignedUrlAsync (§6.2)
    Task<IReadOnlyList<FileInfo>> ListAsync(string category, CancellationToken ct);   // available files, newest first; a module
                                                                                    // gives a caller only those they may read
}
public sealed record NewFile(string Name, string? ContentType, FileCategory Category, UserId? CreatedBy, string? CreatedByModule,
    TimeSpan? Retention = null, IReadOnlyDictionary<string, string>? Metadata = null, FileRef? InitialReference = null, bool Generated = false,
    string? ExpectedSha256 = null /* other content is refused: files.upload.hash_mismatch */);

public sealed record FileRef(FileId File, string OwnerModule, string EntityType, Guid EntityId, string? Role /* "background", "snapshot" */);

public interface IFileReferences
{
    Task AddAsync(FileRef reference, CancellationToken ct);
    Task RemoveAsync(FileRef reference, CancellationToken ct);
    Task ReplaceForEntityAsync(string ownerModule, string entityType, Guid entityId, IReadOnlyList<FileRef> references,
        DbConnection? connection, DbTransaction? transaction, CancellationToken ct);   // used inside CFG publish transactions
    Task<IReadOnlyList<FileRef>> GetAsync(FileId file, CancellationToken ct);
}

// Files that come with something of a module, e.g. a configuration bundle of another site (CFG §10.1). Stored with PutAsync.
public interface IFileTransfer
{
    ValueTask<bool> CanImportAsync(string category, ICurrentUser user, CancellationToken ct);   // the category's policy (§6.1)
    Task<Result<string>> CheckAsync(NewFile file, Stream content, CancellationToken ct);        // every check of PutAsync but the quota; keeps nothing;
                                                                                                // the SHA-256 of what would be kept (after cleaning)
    Task<FileInfo?> FindSameAsync(string category, string sha256, FileId? preferred, ICurrentUser user, CancellationToken ct);
    Task<Result> HoldAsync(FileId id, CancellationToken ct);                                    // the grace of an unused file (§7) starts again
}

public interface IFileValidator { IReadOnlySet<string> ContentTypes { get; } string? Category => null; /* only this category, before the others */
    ValueTask<Result<ValidatedFile>> ValidateAsync(Stream content, NewFile file, CancellationToken ct); }
// ValidatedFile(Stream? Replacement, IReadOnlyDictionary<string,string> Metadata); ScanResult(ScanVerdict Verdict, string? Detail)
public interface IFileScanner { ValueTask<ScanResult> ScanAsync(Stream content, CancellationToken ct); }  // Clean | Infected(name) | Error
public interface IFileReplicator                                   // §8; single node: NoopReplicator
{
    ValueTask OnStoredAsync(FileInfo file, CancellationToken ct);  // tells the other nodes
    ValueTask<Stream?> FetchMissingAsync(string sha256, CancellationToken ct);  // blob absent locally → get from a peer
}
```

Contract rules:

- `IFileReferences.AddAsync`, `RemoveAsync` and `ReplaceForEntityAsync` return `Task<Result>`: a file that does not exist or
  is deleted cannot be referenced (`files.file.not_found`), and a refused replacement changes nothing.
- `IFileTransfer.FindSameAsync` finds an available file of the category with the same content **among those the user may read**
  (the preferred id first, then the newest; not one whose content is lost on this node). So it tells nobody that others have it.
- An opened `FileContent.Stream` can seek within the part that was asked for.
- `NewFile.Category` and `CopyAsync` take the category **code**.
- `IFileUrls.CreateSignedUrlAsync(FileId id, ICurrentUser user, TimeSpan lifetime, string? disposition, ct)` runs the
  category's `CanRead` for that user before it signs. `DeleteAsync` has no force: a referenced file is not deleted.
- The name is the last segment of what the client sent (either separator), display only. Paths on disk are built from a
  UUID or a computed SHA-256 only.
- Nothing tells a user that the same content was already stored: an upload is read, written and renamed over the blob
  whether or not it exists (`FindSameAsync` looks only at files the user may read anyway), and quotas count every file row, not the distinct blobs.
- `IFileReplicator` does not throw from `OnStoredAsync`: the file is already stored.

Categories are registered by modules at start-up (phase `Catalogue`) — a file can only be
stored in a registered category. v1 categories:

| Code | Owner | Max size | Content types | Retention | Sensitive |
|---|---|---|---|---|---|
| `synoptic.plan` | SYN | 50 MB | image/png, image/jpeg, image/svg+xml, application/pdf | while referenced | no |
| `synoptic.symbol` | SYN | 1 MB | image/svg+xml, image/png | while referenced | no |
| `synoptic.tiles` | SYN (generated) | 1 GB | application/octet-stream (`*.wptiles`) | while referenced | no |
| `video.snapshot` | VID | 5 MB | image/jpeg, image/png | `Video:SnapshotRetention` (90 days); that of an alarm goes with the alarm (ALM §7.5) | yes |
| `video.export` | VID | 4 GB | video/mp4, application/zip | 30 days | yes |
| `report.output` | RPT | 200 MB | application/pdf, xlsx, text/csv, text/html | 90 days | yes |
| `export.events`, `export.audit` | EVT, AUD | 2 GB | text/csv, xlsx | 7 days | yes |
| `alarm.attachment` | ALM | 20 MB | image/png, image/jpeg, application/pdf | with the alarm history retention (ALM §7.5) | yes |
| `integration.package` | IRT | 500 MB | application/vnd.watchpoint.package (`.wpkg`) | 1 day (IRT moves it to the package folder) | no |
| `client.update` | DEP | 1 GB | application/octet-stream | while referenced | no |
| `diagnostics.bundle` | HLT | 2 GB | application/zip | 7 days | yes |
| `config.import` | CFG | 2 GB (10 GB for all of them) | application/zip (configuration bundles with files, CFG §10.1) | 1 day | no |

## 5. Storage

- Blobs at `Paths:Files` (default `<Data>/files/`) as `blobs/<aa>/<bb>/<sha256>` (first two
  byte pairs as folders). Written to `tmp/<uuid>` first, fsync, hash verified, atomic rename.
  Identical content is stored once (reference counting by metadata rows).
- Metadata in `wp_files` (§9). A blob is deleted when no `files` row with state ≠ Deleted points
  to it and the GC grace period passed.
- Writers and the garbage collector of all nodes serialise on a row per (node, sha256) in `wp_files.blobs`; an upload
  renames the blob and inserts the file row under that lock. A crash leaves at most a file in `tmp/` (removed at start) or
  a blob without a row (removed by the collector after the grace period). The blob folders are flushed after the rename.
- Integrity (§7): a weekly job re-hashes a sample (1 % or 10 GB, whichever smaller) of blobs; mismatch →
  `files.integrity.mismatch` health warning, file quarantined, replicator asked for a good copy
  (M9).
- Disk space: before accepting uploads, free space must stay above `Files:MinFreeBytes`
  (default 5 GB) → `files.disk.full` (503-like Unavailable). The reserve is for the database and NATS on the same volume;
  an upload stops as soon as it would use it.

## 6. Upload and download

### 6.1 API

| Method and path | Permission | Description |
|---|---|---|
| `POST /api/v1/files?category=` (multipart, single part ≤ 100 MB) | per category (owner module decides: e.g. `config.synoptics.edit` for plans) | Simple upload → `FileInfo` |
| `POST /api/v1/files/uploads` `{ name, category, size, sha256? }` | same | Create resumable session (24 h) → `{ uploadId, chunkSize: 8 MiB }` |
| `PUT /api/v1/files/uploads/{id}` with `Content-Range: bytes a-b/total` | same | Upload a chunk (idempotent per range) |
| `GET /api/v1/files/uploads/{id}` | same | Received ranges (resume) |
| `POST /api/v1/files/uploads/{id}/complete` | same | Verify sha256, validate, scan → `FileInfo` (job for > 500 MB) |
| `GET /api/v1/files/{id}` | category view permission | Metadata |
| `GET /api/v1/files/{id}/content` | same, or valid signature | Download; `Range` supported (206), `ETag: "<sha256>"`, `If-None-Match` (304), `Content-Disposition` attachment by default, `inline` only for images/PDF in allowed categories; `X-Content-Type-Options: nosniff`; SVG served with `Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'` |
| `POST /api/v1/files/{id}/ticket` | same | An address that downloads the file once (§6.6) |
| `DELETE /api/v1/files/uploads/{id}` | the session's user | Cancel: the session, its bytes and its quota reservation go. 409 `files.upload.completing` while a completion runs; a finished session is only forgotten, its file stays |
| `DELETE /api/v1/files/{id}` | owner module rule | Soft delete (refused if referenced: `files.file.referenced`) |

Permission checks are delegated: each category registers an `IFileAccessPolicy` (`CanUpload`,
`CanRead(file, references, user)`, `CanDelete`, and `CanImport` for a file that comes with something else, which is `CanUpload` unless the category says otherwise) — e.g. VID checks `video.export` + device scope of the clip. The policy is
asked about the file **and the entities that reference it** (an upload names its target entity), not only about a general
permission. A policy may refuse an upload of somebody who may send with a reason of its own (`RefuseUpload`, e.g. too many
files). A category without a policy refuses everyone. A user without the right gets `files.file.not_found` (404), as for
a file that does not exist. PDF and SVG are served as attachments.

Upload rules:

- The simple upload takes `?category=` and optionally `ownerModule`, `entityType`, `entityId`, `role`: the entity the file is
  for, given to `CanUpload` and added as the first reference. A resumable session takes them in its body, with an optional
  `contentType`. The policy is asked before a byte of the body is read, and again at completion.
- A body over the category's limit (100 MB at most for a simple upload) → 413 `api.request.too_large`. Multipart is read part
  by part; only the first part is taken.
- A session belongs to its user (others get `files.upload.not_found`) and to its node. It reserves its size in the quota for
  24 h; a user has at most 20 (`files.upload.too_many`). A chunk is exactly its `Content-Range` (≤ 8 MiB) or does not count.
- `complete` needs every byte (`files.upload.incomplete`). A full disk, a full quota or an absent scanner keeps the session;
  a wrong hash or refused content ends it. While one completion runs, another answers 409 `files.upload.completing`. After a
  success the session stays until it expires, with `fileId` (reserving nothing), and `complete` asked again answers the same
  file: for a client that lost the answer.

Download rules: every answer carries `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer` and
`Content-Security-Policy: default-src 'none'; sandbox` (SVG adds `style-src 'unsafe-inline'`). Only PNG and JPEG are shown
`inline`, when asked; everything else is an attachment. `Cache-Control` is `private, no-cache`, `private, no-store` for
sensitive categories. One range is served; several get the whole file. Downloads of a sensitive category are audited
(`files.downloaded`), with the user of the session or of the signed address: one record per user, file and 5 minutes on a
node, whatever the ranges asked. While the node cannot confirm sessions or rights (IDN §6.2, RGT §11.1) the content is refused with
that error (503), to a session and to a signed address alike.

### 6.2 Signed URLs

`/api/v1/files/{id}/content?exp=&u=&disposition=&kid=&sig=`: `sig` = base64url(HMAC-SHA256(key, "kid v1 fileId exp userId
disposition", one per line)). The key is 32 random bytes in the secret vault, one per calendar month (`kid` = `yyyyMM`); the
previous month's is still accepted. Lifetime ≤ 15 min, ≤ 60 s for sensitive categories (longer requests are cut). A wrong
signature or another file → 403 `files.url.invalid_signature`; past `exp` → 403 `files.url.expired`. Used by clients for
`<img>` tags (plans, snapshots). E-mails (NOT, RPT) never carry signed URLs: they attach the file or link to the web client
page, which requests a signed URL with the user's own session.

### 6.3 Validation and scanning

1. Size ≤ category max; declared content type in allowed set.
2. A type that needs a category validator (SVG, PDF) is refused (`files.content.type_not_allowed`) while no validator for it
   is installed. Without a declared type, the magic bytes decide. Text types must be UTF-8 with no control characters.
   `ContentSniffer`: magic bytes must match the declared type (PNG, JPEG, PDF, ZIP/XLSX, MP4,
   SVG/XML, JSON, CSV text) → mismatch `files.content.type_mismatch`.
3. Validator of the content type (`IFileValidator`); a refusal is `files.content.invalid` with the argument `check`.
   - PNG and JPEG: header only, sides 1 to 30,000 px (`dimensions`), width × height ≤ 400 MP (`pixels`); metadata `width`,
     `height`.
   - SVG: sanitised (§6.4).
   - PDF: §6.5. Not run on a file marked `NewFile.Generated`, which Watchpoint wrote itself.
   - Tile archives (`synoptic.tiles`) that were not made here: SYN's own validator (SYN §6), `check` = `tiles`.
   - Packages: deferred to the IRT signature check.
4. Scanner (`Files:Scanner = none | clamd`, `clamd` = ClamAV daemon over TCP INSTREAM, free and external), on the bytes as
   uploaded. Infected → `files.content.infected`, a row in state Quarantined that records name, sender, hash and threat
   (**the content is not kept**), audit `files.quarantined`. Such a row cannot be opened, copied or referenced and does not
   count against a quota. Scanner error or timeout → `Files:ScannerFailurePolicy` (`reject`, the default:
   `files.scanner.unavailable`; `accept`); generated files are always kept. clamd refuses files over its `StreamMaxLength`
   (25 MB by default), which is such an error: raise it to the largest category that users upload.

Names with Unicode direction overrides or isolates (U+202A–202E, U+2066–2069) are refused: they can show a false extension.
Right-to-left names (Arabic) are not affected.

### 6.4 SVG sanitiser

A new document is built from an allow-list; anything else is left out with all it contains. The input is read with DTDs
prohibited and no resolver, at most 200,000 elements and 200 levels (`limits`, `xml`, `root`).

- Elements: `svg, g, defs, symbol, use, path, rect, circle, ellipse, line, polyline, polygon, text, tspan, title, desc,
  linearGradient, radialGradient, stop, clipPath, mask, pattern, image, style`.
- Attributes: geometry and presentation only, plus `id`, `class`, `style`, `xml:space`, `xml:lang`.
- `href`: `#id` on `use`, `pattern` and gradients; on `image` only a PNG or JPEG `data:` URI within the image limits.
- CSS (attributes, `style` element): no escape, comment, at-rule or `javascript:`; only listed functions; `url()` only `#id`.
- `use` expanded to what a renderer draws: at most 1,000,000 elements and no cycle (`expansion`).

The sanitised SVG is what is stored (original discarded); metadata `sanitised=true` and `removed=<count>`.

### 6.5 PDF check

No PDF library: a strict check that refuses what it cannot read, so some legitimate PDFs are refused.

- At most 64 MB (`size`), with `%%EOF` and `startxref` (`structure`).
- Names `JavaScript`, `Rendition`, `RichMediaExecute`, `OnInstantiate` (every way to a script; not `JS`, which turns up by
  chance in image data), `Launch`, `XFA`, `Encrypt` (`#xx` escapes undone) anywhere in the file or in any stream that
  inflates (`javascript`, `launch`, `xfa`, `encrypted`); so are the encodings `LZW`, `ASCII85`, `ASCIIHex`, `RunLength`,
  `Crypt` (`filter`).
- `/Filter` is Flate, one image codec, or Flate then an image codec, never indirect; object streams take no `DecodeParms`
  (`filter`).
- Inflated data at most 30 × the file size (at least 8 MB, at most 256 MB) over at most 10,000 streams (`inflate_limit`,
  `structure`).

It is not a full parser: an object hidden inside the data of another stream and rearranged by a predictor is not seen. PDFs are
served as attachments only.

### 6.6 Download tickets (T6.06g)

For a file that a browser writes to the disk by itself, however large it is: it cannot send a token, and the page would need the whole file in its memory. `POST /api/v1/files/{id}/ticket` (whoever
may read the file) → `{ url, expiresAt }`, with `?ticket=` 256 random bits, of which the node keeps a hash in its memory.

- It begins **one** download within 30 s, of this file, from the network address that asked. The session and the right are asked again, as they are now: the ticket keeps who
  asked, never what they were allowed. A request that is refused does not use it up. Without a good ticket the answer is `files.url.invalid_signature`, whether there is such a file or not.
- **After a cut** the same address goes on with a `Range` that does not begin at 0, until 10 min after the last byte; session, right and address are asked again each time. From the beginning it needs a new
  ticket (`files.url.invalid_signature`; too late: `files.url.expired`).
- Always an attachment. The audit and `no-store` are those of every download (§6.1). The ticket stands in no log.
- A person has at most 20; the oldest that sends nothing makes room. When 20 are being sent: `files.download.too_many`.
- Only the node that gave it knows it. When that node is gone the download fails, and the next press of the button asks the node the page is on then.
- Open: attachments of alarms and reports still go through the memory of the page; they come this way where a file can be large.
- A download that runs is not ended when the right goes meanwhile, as one with a token is not.

## 7. References, GC and retention

- Files created with `InitialReference` or referenced later; configuration documents (SYN
  synoptics) call `ReplaceForEntityAsync` inside their CFG publish transaction, so references
  follow published configuration exactly (drafts reference files as `draft` owner entries that are
  replaced at publish or dropped on discard).
- **Store identity**: a random id in `<Paths:Files>/store-id` and in `wp_files.stores` (per node), written together when the
  node has no blob and no file row. Collection, purge, sweep and integrity check run only while both agree; otherwise nothing
  is removed or changed, one error is logged (2335) and health shows it. A fresh or wrong database and a disk that is not
  mounted are caught this way. To accept the directory as it is, set `Files:AdoptStore` to the value the log names
  (`<id on disk>:<id in the database>`) and restart; a new id is written, so the setting adopts nothing a second time.
- **GC** (hourly, on any node; each removal locks the row that references and uploads lock, then looks again):
  - soft delete: files with no retention and no reference, stored and last released more than `Files:UnreferencedGrace`
    (default 24 h, at least 1 h) ago. Files the integrity check quarantined are kept.
  - purge: rows soft-deleted 7 days ago are removed by any node, also those of a node that is gone. When no file that is not deleted has the same
    content, the same transaction writes an **order** for every node that has or had it (`blobs.purge_at`, the time from which it is due).
  - orders: each node carries out its own at its next pass, also one that was away for weeks, and looks again under the lock of the blob: content that a file has
    again stays. An order that is still open after 2 h is shown in health with the name of the node (`files.purges.<id>`): Ok for a node that is away; a
    warning for a removed one, whose disk still has the files, until its removal is acknowledged.
    The erasure of a person's files (HIS §12) is to use these orders, with a due time of now; it comes with the task that needs it.
  - unknown content: a blob with no row at all, not even a deleted one, and no order (a crash between rename and row; a database that is older than the disk). It is **never
    removed at once**: 7 days after this node first found it unknown (`blobs.unknown_since`), whatever its own age, so that a restored backup can be completed
    before. Health says how many and from when they go (`files.unknown`, warning; 2342). Content that got a file or is gone meanwhile is forgotten. More than
    1,000 that are due and more than 10 % of the blobs are not removed (2336, health) unless `Files:AllowLargeSweep` is `true`.
- **Retention**: files with `ExpiresAt` passed are soft-deleted even if referenced (the reference becomes dangling; owners
  handle missing files — e.g. an alarm snapshot shows "expired").
- A soft-deleted file cannot be referenced again. A configuration module that can roll back to an earlier version keeps a
  reference for every version it can return to.
- Quotas: per category `QuotaBytes` (site settings) → uploads refused `files.quota.exceeded`; usage exposed in HLT through
  `IFileStatistics`.
- Integrity (weekly, everything this node has, also copies): 1 % of the bytes, at most 10 GB, at least one blob. A blob with another hash is
  read a second time, then asked from another node. When only a node that does not run now has a copy, the damaged blob is set aside
  (`<sha256>.damaged`, so that nobody reads it; under the lock of the blob, and not when the good copy came meanwhile) and counts as an integrity issue until the copy comes. Only when **no node of the cluster** has a
  copy, its files are quarantined (2330, health error) and the content is kept until they are deleted; a removed node does not count, and while the
  members are not known nothing is quarantined. A blob that is **absent** or cannot be read counts as an integrity issue but
  changes no file: reading answers `files.blob.missing`, the check looks for it each time, and the file works when it is back.

## 8. Copies on every node

In a cluster every node has its own copy of every file, so that a file is still there when the node that took it is gone. The database says which
files exist and which node has which content (`blobs.stored_at`); each node compares that with what it has and gets what it lacks. `IFileTransport` (CLU §10) only carries content between the nodes; what is on the way can be lost at any time. A single node has no
transport and copies nothing (`NoopReplicator`; a lost blob → `files.blob.missing`, health error).

1. A node **asks** for content it lacks (`blobs.wanted_at`), when a running node has it and there is room for it on its disk.
2. One of the running nodes that have it **sends** it. Whose turn it is changes every minute, so a node that cannot send holds nobody up. A node that finds
   its own content lost or damaged while it sends takes it back from the way and asks for it like any other.
3. Whoever asked **keeps** it: written to `tmp`, hashed, flushed, and renamed under the lock of the blob only when the SHA-256 is right and the file still
   exists. A crash in between leaves nothing that looks like a file. Content that is not right is taken off the way and sent again.
4. What nobody asks for any more is **taken off the way**.

- **How often**: at news of a stored file and every 30 s (after a failure to reach the others 1 s, doubling up to 30 s; when they answer again it tells them) a node looks at the files of the last 2 minutes; news that come during a look become one more look. All
  files are looked at every 10 minutes, and when a node comes or goes: 2,000 files in one question, from the newest to the oldest, waiting while 200 contents are asked for (new
  files may add 200 more). So no question grows with the number of files. Measured with 500,000 files on 3 nodes (PostgreSQL 17 in a container): a look at news 8 to 10 ms,
  whether nothing, 1,000 or all files are missing; a look at all files 7 to 11 s in 251 steps, its slowest question 79 ms; the count for health 1.4 ms.
- **What is copied**: available files up to 1 GB, and larger ones when somebody reads them (below), not in a category with `Replicated: false`. Never content that is quarantined, failed its integrity check or
  is deleted, not even when another file with the same content is good. An upload has no file before it was checked, so it is not copied either.
- **Order**: what somebody wants to read now, then new files before old ones.
- **Rate**: a node reads for copies at most `Files:CopyBytesPerSecond`, sending and receiving together, on a connection of its own.
- **In pieces**: content over 64 MB comes in pieces of 64 MB, one after the other, each under the name `<sha256>.<number>`, so that even the smallest bucket (CLU §10)
  carries any file and small files go in between. Who asks says which piece is next (`blobs.wanted_piece`) and writes it behind the ones before (`<Files>/pieces/<sha256>`): what came
  survives a restart, and another node can send the rest. A piece of another length comes again. After the last one all of it is hashed; when that is wrong, it starts again and says so
  (`blobs.came_wrong`), and every node reads all of its own content before it sends a piece of it (what was good counts for an hour), so that the damaged one is found. Pieces
  that nobody asks for any more go with the next GC. While nodes of an earlier version run, content over 64 MB waits for the end of the update.
- **Disk**: a node stops asking when a copy would touch the reserve (`Files:MinFreeBytes`) and says so in health (`fileCopiesDiskFull`); it goes on by itself when
  there is room.
- **Reading** a file whose copy is not there yet asks for it first and waits up to 10 s, then `files.blob.elsewhere` (503, args `node`); it comes all the same, and
  the next question finds it. Content that no running node has is answered at once.
- **What was there before** (a node that joins a cluster, an update) counts as a copy once it was read and its hash was right. When the directory of a node is
  another one (§7), its copies are looked at anew.
- **Health** (HLT §5): the files that running nodes lack (`files.replicationBacklog`), as each node counted them at its last look at all files (`stores.copies_missing`, at
  most 10 minutes old, 1 minute while copies arrive), and per node `node.<id>.fileCopies`, a warning when it takes none: disk, or
  the nodes could not reach each other for 5 minutes (`fileCopiesUnreachable`). `files.alone`: a warning with the number of files
  that at most one node of the cluster has, 10 minutes after they were stored; not for files that are not copied or over 1 GB. Counted with the missing ones, 2,000 files
  in a question (42 ms with the 500,000 files above).
- **Files over 1 GB** are copied only to a node on which somebody reads them. The first reader gets `files.blob.elsewhere` after 10 s, like for any file that is not there yet; the copy comes all
  the same, waits when the node that has it goes away, and stays. A file for which the disk has no room is not asked for and stops no other copy. The node that stored such a file
  asks for it by itself when it loses it. Health says how many are on one node only, without a warning (`files.large`).

Upload sessions stay on the node that took them: another one answers `files.blob.elsewhere` for their chunks.

## 9. Data (`wp_files`)

| Table | Columns |
|---|---|
| `files` | id, name, content_type, size, sha256 char(64), category, created_by, created_by_module, created_at, expires_at, metadata jsonb, state smallint, deleted_at, released_at, integrity_failed, node_id, revision (row lock) — index sha256, (category, created_at), expires_at |
| `blobs` | node_id, sha256, revision, stored_at (the node has it, verified), wanted_at (it asks for it; the latest first), wanted_piece and came_wrong (§8, in pieces), purge_at (the order to remove it, due from then on), unknown_since (found without a file) — PK (node_id, sha256); the lock of a blob; index wanted_at, purge_at, unknown_since, each where not null |
| `stores` | node_id (PK), store_id |
| `category_usage` | category (PK), revision; the lock under which a quota is checked |
| `file_refs` | file_id, owner_module, entity_type, entity_id, role — PK (file_id, owner_module, entity_type, entity_id, role); index (owner_module, entity_type, entity_id) |
| `upload_sessions` | id, name, category, size, sha256, created_by, created_at, expires_at, received jsonb (ranges), tmp_path |

## 10. Settings, errors

| Key | Default |
|---|---|
| `Paths:Files` | `<Data>/files` |
| `Files:MinFreeBytes` | 5 GB |
| `Files:CopyBytesPerSecond` | 20971520 (20 MB), at least 1 MB; the most a node reads for copies in a second (§8) |
| `Files:UnreferencedGrace` | 24 h |
| `Files:AdoptStore` | — (the value error 2335 names) |
| `Files:AllowLargeSweep` | false |
| `Files:Scanner` / `ScannerAddress` / `ScannerFailurePolicy` | none / `localhost:3310` / reject |
| `Files:Quotas:<category>` | per category table |

Errors: `files.file.not_found`, `files.file.referenced`, `files.category.unknown`,
`files.size.too_large`, `files.content.type_not_allowed`, `files.content.type_mismatch`,
`files.content.invalid` (validator), `files.content.infected`, `files.scanner.unavailable`, `files.quota.exceeded`,
`files.disk.full`, `files.upload.not_found`, `files.upload.range_invalid`,
`files.upload.completing`, `files.upload.incomplete`, `files.upload.too_many`, `files.upload.hash_mismatch`, `files.download.too_many`, `files.url.invalid_signature`, `files.url.expired`,
`files.content.range_invalid`, `files.blob.missing`, `files.blob.elsewhere`.

## 11. Observability

| EventId | Level | Message |
|---|---|---|
| 2300 | Debug | File {FileId} stored ({Category}, {Size} bytes) |
| 2301 | Warning | Upload rejected: {Reason} |
| 2310 | Warning | File {FileId} quarantined: {Threat} |
| 2311 | Warning | The scanner failed: {Reason} |
| 2320 | Information | GC: {Deleted} files soft-deleted, {Purged} purged, {Freed} bytes freed |
| 2321 | Information | File {FileId} deleted: {Reason} |
| 2330 | Error | Blob integrity mismatch for {Sha256} |
| 2331 | Error | Disk free space below minimum |
| 2332 | Error | The blob of file {FileId} is missing |
| 2333 | Information | Removed {Count} unfinished uploads |
| 2334 | Error | File collection or integrity check failed |
| 2335 | Error | The file directory {Directory} does not belong to this database … set Files:AdoptStore to {Value} |
| 2336 | Error | {Orphans} of {Total} blobs have no file in the database: they are kept |
| 2337 | Warning | Content {Sha256} could not be {What} for a copy, tried again |
| 2338 | Warning | Content {Sha256} is not on this disk any more, or is damaged: it is fetched from another node |
| 2339 | Debug | The other nodes cannot be reached for file copies |
| 2340 | Error | This node takes no more copies of files: the free disk space is at the reserve |
| 2341 | Error | Copying files failed, tried again |
| 2342 | Warning | {Count} contents in the file directory belong to no file in the database: they are removed after {Until} |
| 2343 | Warning | Content {Sha256} could not be removed, tried again |

Metrics: `watchpoint.files.bytes` (gauge per category), `watchpoint.files.uploads` (counter,
result), `watchpoint.files.downloads` (counter, category).

## 12. Tests

| Id | Layer | Test |
|---|---|---|
| FIL-U-001 | U | Put: write tmp, fsync, hash, atomic rename; dedup of identical content |
| FIL-U-002 | U | Category registration; unknown category refused |
| FIL-U-003 | U | Size and content type limits |
| FIL-U-004 | U | Content sniffing for each supported type; mismatch refused |
| FIL-U-005 | U | Image validator dimensions and decompression-bomb guard |
| FIL-U-006 | U | SVG sanitiser: removes script, on*, foreignObject, external href, javascript: URLs, CSS url()/@import; keeps allowed geometry; DTD/XXE prohibited (OWASP test vectors) |
| FIL-U-007 | U | PDF validator rejects JavaScript/launch actions |
| FIL-U-008 | U | Scanner: infected → quarantined + audit; error policy reject/accept |
| FIL-U-009 | U | Resumable upload: ranges idempotent, resume listing, completion hash check, expiry |
| FIL-U-010 | U | Download ranges (206), ETag/304, disposition rules, nosniff, SVG CSP header |
| FIL-U-011 | U | Signed URL creation/verification, expiry, key rotation overlap, sensitive lifetime cap |
| FIL-U-012 | U | Access policy delegation per category |
| FIL-U-013 | U | References add/remove/replace within a transaction (rollback leaves refs unchanged) |
| FIL-U-014 | U | GC: unreferenced after grace soft-deleted; shared blobs kept; purge after 7 days |
| FIL-U-015 | U | Retention expiry deletes even if referenced |
| FIL-U-016 | U | Quotas per category |
| FIL-U-017 | U | Disk free space guard |
| FIL-U-018 | U | Integrity sampling detects tampered blob → quarantine + health |
| FIL-U-019 | U | Copy reuses blob |
| FIL-U-020 | U | Missing blob → replicator fetch (fake) / blob.missing with Noop |
| FIL-I-001 | I | Upload 200 MB resumable with interruption and resume over HTTP; the body is streamed to disk and a range in the middle is right |
| FIL-I-002 | I | Concurrent identical uploads deduplicated without corruption |
| FIL-I-003 | I | Crash during write leaves no partial blob (tmp cleaned at start) |
| FIL-I-004 | I | `clamd` scanner against a fake speaking INSTREAM: infected upload refused and recorded as quarantined (no real scanner in CI) |
| FIL-I-005 | I | CFG publish with SYN-like references then rollback: references follow versions |

## 13. Tasks

| Task | Sections | Tests |
|---|---|---|
| T5.03 | all | FIL-U-001…FIL-U-020, FIL-I-001…FIL-I-005 |
