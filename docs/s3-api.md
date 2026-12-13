# Using ps-ps as an S3 endpoint

ps-ps speaks enough of the S3 API that ordinary S3 tools — rclone, the AWS CLI, Cyberduck, the AWS SDKs —
can read and write your files without knowing anything about partitions. This page is the practical side of
that: how to point a tool at the server, what works, and what does not.

The authoritative behaviour is `docs/FUNCTIONAL_SPEC.md` §14; this page is the short version for people who
just want their tool to connect.

---

## 1. The mental model

| S3 | ps-ps |
|---|---|
| Bucket | A top-level folder (a "volume"). `photos` ⇔ `/photos`. |
| Key | The path below it, with no leading slash. `2025/a.jpg` ⇔ `/photos/2025/a.jpg`. |
| Region | There is only one. Any region name is accepted; use `us-east-1`. |
| Storage class | Always `STANDARD`. |
| Account | There is exactly one owner, called `psps`. |

Bucket names must satisfy the real S3 bucket-name rules — 3–63 characters, lower case, digits, hyphens and
dots, no leading or trailing hyphen — and a handful of names are reserved for the server's own routes
(`v1`, `s`, `health`, …). A name that breaks the rules is `InvalidBucketName` when you try to create it, and
`NoSuchBucket` everywhere else.

Files are stored on the providers **as they are**, mirroring the same tree under a `ps-ps/` folder. Nothing
is renamed to an opaque id and nothing is encrypted, so you can always go and look at them with the
provider's own web UI.

---

## 2. Credentials

S3 credentials are separate from the REST API keys. Mint one with the CLI:

```
psps auth s3 create --name laptop --scope rw
```

```
s3 credential 'laptop' (s3_01J…, rw) created.
Access key id: PSPSEXAMPLEACCESSKEY
Secret access key: EXAMPLESECRETKEYDONOTUSE0000000000000000
Store the secret now; it is not shown again.
```

The secret is shown once and is never recoverable — mint a new credential if you lose it.

- `--scope ro` can read (`GET`, `HEAD`, all the listings) and nothing else.
- `--scope rw` can also write and delete.
- There is no S3 equivalent of the `admin` scope; administration is REST-only.

`psps auth s3 list` shows what exists, `psps auth s3 revoke` removes one. A revoked credential stops working
immediately.

Requests are authenticated with **AWS Signature Version 4**, in either the header form or the query
(pre-signed) form. SigV2 is not supported; a tool old enough to need it will not work.

---

## 3. Addressing: path-style vs virtual-hosted

**Path-style** (`https://psps.example.com/photos/2025/a.jpg`) always works and needs no DNS. Use it unless
you have a reason not to. Most tools call this "force path style".

**Virtual-hosted style** (`https://photos.psps.example.com/2025/a.jpg`) works only when the server is told
what its base name is:

```
psps config set s3.virtualHostBase s3.example.com
```

You also need a wildcard DNS record (`*.s3.example.com`) and, over HTTPS, a wildcard certificate. With the
base set, `photos.s3.example.com` addresses the bucket `photos`; the base on its own
(`s3.example.com`) and any dotted label (`a.b.s3.example.com`) address no bucket and are read path-style.

---

## 4. Pointing tools at it

Throughout, replace `https://psps.example.com` with your own `server.publicUrl`, and the key and secret with
your own.

### rclone

```
rclone config create ps s3 \
  provider=Other \
  endpoint=https://psps.example.com \
  region=us-east-1 \
  access_key_id=PSPSEXAMPLEACCESSKEY \
  secret_access_key=EXAMPLESECRETKEYDONOTUSE0000000000000000 \
  force_path_style=true
```

Then the usual:

```
rclone lsd ps:                       # buckets
rclone copy ./pictures ps:photos     # upload
rclone sync ./pictures ps:photos     # mirror
rclone check ./pictures ps:photos    # verify
```

rclone stores its own modification time in `x-amz-meta-mtime` and compares it on the next run, so a second
`sync` of unchanged files transfers nothing.

If your uploads start getting `SlowDown` responses, add `--s3-upload-concurrency 1`; see §8.

### AWS CLI v2

```
aws configure set aws_access_key_id PSPSEXAMPLEACCESSKEY --profile psps
aws configure set aws_secret_access_key EXAMPLESECRETKEYDONOTUSE0000000000000000 --profile psps
aws configure set region us-east-1 --profile psps

aws --profile psps --endpoint-url https://psps.example.com s3 ls
aws --profile psps --endpoint-url https://psps.example.com s3 cp big.iso s3://photos/
aws --profile psps --endpoint-url https://psps.example.com s3 sync ./pictures s3://photos
```

The CLI uses path-style automatically against a custom endpoint URL.

### Cyberduck / Mountain Duck

New bookmark → **S3 (Amazon Simple Storage Service)**:

- Server: `psps.example.com`, port 443 (or your port, and untick TLS for a plain-HTTP dev server)
- Access Key ID / Secret Access Key: as above
- In *More Options*, set **Path style requests** unless you have configured `s3.virtualHostBase`

Cyberduck probes a handful of bucket configurations on connect (encryption, website, ACLs, versioning).
ps-ps answers all of them the way S3 does for a bucket that has none of those things set, so the probing is
invisible.

### AWS SDKs

Any SDK works with `ServiceURL`/`endpoint` pointed at the server, path-style forced, and any region. For the
.NET SDK:

```csharp
var config = new AmazonS3Config
{
    ServiceURL = "https://psps.example.com",
    ForcePathStyle = true,
    AuthenticationRegion = "us-east-1",
};
```

`TransferUtility` (and the equivalent high-level uploader in the other SDKs) works, including its multipart
path.

### Pre-signed URLs

Pre-signed `GET` and `PUT` URLs work exactly as they do against S3: the whole signature travels in the query
string, so the URL can be handed to anything that speaks HTTP. The expiry the SDK asks for is honoured; a
URL past its expiry is `AccessDenied`.

---

## 5. What is supported

Buckets: `ListBuckets`, `CreateBucket`, `DeleteBucket` (must be empty), `HeadBucket`, `GetBucketLocation`.

Listing: `ListObjectsV2` and the v1 `ListObjects`, with `prefix`, `delimiter`, `max-keys`,
`continuation-token`/`marker`, `start-after`, `fetch-owner` and `encoding-type`.

Objects: `GetObject` (with `Range` and the conditional headers), `HeadObject`, `PutObject`, `CopyObject`
(same or cross bucket, with `x-amz-metadata-directive`), `DeleteObject`, `DeleteObjects`.

Multipart: `CreateMultipartUpload`, `UploadPart`, `UploadPartCopy`, `ListParts`, `ListMultipartUploads`,
`CompleteMultipartUpload`, `AbortMultipartUpload`.

`UploadPartCopy` makes a part out of an object that is already stored, so a large object can be copied in
parts without passing through your machine (rclone does this for server-side copies above
`--s3-copy-cutoff`; `aws s3api upload-part-copy` does it by hand). Name the source with `x-amz-copy-source`
(`/bucket/key` or `bucket/key`, URL-encoded) and, optionally, a range with
`x-amz-copy-source-range: bytes=first-last` — both ends included, counted from 0. Without a range the whole
source object is the part.

| Situation | Answer |
|---|---|
| The source does not exist, or names a folder | `404 NoSuchKey`, naming the source |
| The source's bucket does not exist | `404 NoSuchBucket`, naming that bucket |
| The source is deleted or overwritten while the part waits behind another part of the same upload | `404 NoSuchKey` — the source is looked up again just before it is read, and nothing of it is copied |
| The range is not written `bytes=first-last` (an open end, a suffix, several ranges, `last` before `first`) | `400 InvalidArgument` |
| The range goes past the end of the source | `400 InvalidArgument`, as AWS and MinIO answer it — it is never shortened to fit |
| `x-amz-copy-source-if-match`, `-if-none-match`, `-if-modified-since` or `-if-unmodified-since` does not hold | `412 PreconditionFailed` |
| `x-amz-copy-source` carries a `versionId` other than `null` | `400 InvalidArgument` — there are no versions |
| The key is read-only (`ro`) | `403 AccessDenied` |

A copied part is an ordinary part from then on: it follows the same ordering and part-size rules as an
uploaded one (a part sent ahead of a gap is held in the same buffer, or answered `SlowDown`), and the
`ETag` in the `<CopyPartResult>` is the part's MD5 — the value `CompleteMultipartUpload` expects back. An
object assembled from copied parts is byte-for-byte, ETag-for-ETag the object you would get by uploading
the same bytes as parts. `CopyObject` uses the same `x-amz-copy-source` rules, `versionId` included, and
answers a missing source bucket the same way: `NoSuchBucket`.

A long `UploadPartCopy` sends nothing back until the whole range has moved from one provider to the other,
so the client sees a silent connection for that long. rclone copies an object above `--s3-copy-cutoff` in
parts of that size (default 4.6 GiB), so raise its `--timeout` (default 5 min) to cover moving one such part.

Tolerated no-ops, so that tools which call them do not fail:

| Operation | Answer |
|---|---|
| `GetBucketVersioning` | `200` — the empty document S3 returns for a bucket that never had versioning. Not `Suspended`: that would tell a client old versions may exist, and rclone then asks for `?versions` and gives up when it cannot have them. |
| `PutBucketVersioning` | `200`, and nothing changes. A later `GET` still reports no versioning. |
| `GetBucketAcl`, `GetObjectAcl` | `200` — full control to the single owner, `psps`. |
| `PutBucketAcl`, `PutObjectAcl` | `200`, and nothing changes. There is only one identity to grant to. |
| `GetBucketRequestPayment` | `200` — `BucketOwner`. |
| `GetBucketLogging`, `GetBucketNotification` | `200` — the empty document S3 returns. |

Tagging is real, not a no-op: `PutObjectTagging`, `GetObjectTagging` and `DeleteObjectTagging` work, as do
the bucket equivalents, and both `PutObject` and `CreateMultipartUpload` honour an `x-amz-tagging` header —
so an object keeps the tags you set on it whether or not your client decided it was big enough for a
multipart upload. Tags are kept alongside the object's metadata (at most 10 per object, key ≤ 128 and value
≤ 256 characters). They are *not* visible as `x-amz-meta-*` headers — they are their own thing, exactly as
on S3.

`GetBucketTagging` on a bucket that has no tags answers an empty `TagSet` where S3 answers `404
NoSuchTagSet` — a deliberate deviation, because every client on the conformance list treats the empty set as
"no tags" and some treat the 404 as a broken endpoint. The tag set counts against the object's 2 KiB
metadata budget (§7): a `PutObject` whose headers and tags together go over is `MetadataTooLarge`, and a
`PutObjectTagging` that would push an object over is `InvalidTag`.

On `CopyObject` the tag set follows `x-amz-tagging-directive`, which is independent of
`x-amz-metadata-directive`: without it (or with `COPY`) the copy keeps the source's tags even when the
metadata is replaced, and with `REPLACE` it takes the tags from this request's `x-amz-tagging` — or clears
them when there is none. The 2 KiB budget is checked again once those tags have been folded in, so a copy
whose metadata and tags only go over the line together is refused and nothing is written:
`MetadataTooLarge` when the metadata directive brought the overflow, `InvalidTag` when the tagging one did.
A copy onto the object's own key is legal whenever it changes something — a `REPLACE` of the metadata, of
the tags, or of both — and is then a metadata-only edit that never re-uploads the bytes.

### Directory markers

A `PUT` of a zero-length key ending in `/` creates a real folder, which is how `aws s3 cp` and Cyberduck
make one. The trailing slash is part of the name: `dir/` is the folder and `dir` is nothing, just as
`file.txt` is the file and `file.txt/` is nothing. `GET`, `HEAD` and `CopyObject` all answer `NoSuchKey` for
the wrong spelling, the same way a listing never shows it and a delete never removes it. Folders come back as `CommonPrefixes` when you list with `delimiter=/`, and additionally as
zero-byte keys ending in `/` when you use `list-type=2` with no delimiter — which is what rclone and
Cyberduck expect.

---

## 6. What is not supported

Anything not listed above answers **`501 NotImplemented`** with a normal S3 XML error body. That includes
lifecycle rules, CORS configuration, bucket policies, replication, transfer acceleration, object lock,
`?versions`, `?torrent`, and any subresource the server does not recognise at all. Writing
one of the "tolerated" configurations above (`PUT ?logging`, say) is also `501`: accepting a configuration
and then never applying it would be worse than refusing it.

Four configurations answer **`404`** instead, with the code clients special-case as "this was never set up",
because a `501` there makes some tools report the whole endpoint as broken:

| Request | Code |
|---|---|
| `GET ?encryption` | `ServerSideEncryptionConfigurationNotFoundError` |
| `GET ?website` | `NoSuchWebsiteConfiguration` |
| `GET ?publicAccessBlock` | `NoSuchPublicAccessBlockConfiguration` |
| `GET ?ownershipControls` | `OwnershipControlsNotFoundError` |

Also absent by design: versioning, server-side encryption (files are stored as-is, ADR-0002), object lock
and retention, storage classes and restore, S3 Select, and anything that bills or meters.

---

## 7. ETags, checksums and metadata

- **ETag** follows S3's convention so that clients validate transfers correctly: for a single-shot upload it
  is the MD5 hex of the object; for a multipart upload it is `<md5-of-the-concatenated-part-md5s>-<n>`,
  computed over the parts as you sent them.
- **`x-amz-checksum-sha256`** on `PutObject` and `CompleteMultipartUpload` is verified against what actually
  arrived and reflected back. A mismatch is `BadDigest` and nothing is stored.
- **`Content-MD5`** is checked the same way — against the bytes as they arrive, before anything is committed, so a `BadDigest` leaves an object you were overwriting exactly as it was.
- **`x-amz-meta-*`** is stored on the object, 2 KiB total across all keys and values, and returned on `GET`
  and `HEAD`. Over the limit is `MetadataTooLarge`, refused before the body is read.
- **`x-amz-meta-mtime`** is special: it is honoured as the object's modification time (unix seconds, with an
  optional fraction; RFC 3339 is also accepted) *and* kept in the metadata set, because rclone compares what
  it reads back with what it wrote.
- **`x-amz-meta-psps-partition`** on `PutObject` or `CreateMultipartUpload` names the partition the object
  should land on, overriding the placement rules. Keys beginning `psps-` are reserved and never come back as
  `x-amz-meta-*` headers.
- If you send no `Content-Type`, the object gets `binary/octet-stream`, which is what S3 does.

---

## 8. Multipart uploads, `SlowDown`, and the part buffer

ps-ps never buffers a whole file. A multipart upload is forwarded to the provider part by part, and the
object's SHA-256 is computed over the parts **in order**. Parts that arrive early are held on disk, within a
budget:

```
upload.partBufferBytes    default 1 GiB
```

When a part arrives out of order and the budget is full, the answer is **`503 SlowDown`** with
`Retry-After: 1`. That is not an error you need to do anything about: every S3 client backs off and retries,
and the upload completes. If you see it constantly, either raise `upload.partBufferBytes` or lower your
client's concurrency (`rclone --s3-upload-concurrency 1`, or `ConcurrentServiceRequests = 1` in the .NET
SDK). Setting the budget to `0` enforces strictly ordered parts, which means concurrency 1.

Parts are 1–10000, at least 5 MiB each except the last, as on S3.

The `UploadId` that `CreateMultipartUpload` returns is an opaque token of letters, digits, `-` and `_`. It
always starts with a letter or a digit, so `aws s3api upload-part --upload-id <id>` works as written. (Ids
handed out before M12 could start with `-`; they still work, but the aws CLI needs `--upload-id=<id>` for
those.)

---

## 9. Errors

Every failure is an S3 XML error body with the closest standard `Code`, plus an `x-amz-request-id` header
that matches the server log line for that request. The ones worth knowing:

| Code | Status | Means |
|---|---|---|
| `NoSuchBucket` / `NoSuchKey` | 404 | It is not there. On a copy (`CopyObject`, `UploadPartCopy`) a missing source answers these too, naming the source bucket or key. |
| `InvalidBucketName` | 400 | The name breaks the bucket-name rules, or is reserved. |
| `BucketAlreadyExists` | 409 | Creating a bucket that is already there. |
| `BucketNotEmpty` | 409 | Deleting a bucket that still has something in it. |
| `InvalidAccessKeyId` / `SignatureDoesNotMatch` | 403 | Credential or signature problem. |
| `AccessDenied` | 403 | Valid credential, wrong scope — or an expired pre-signed URL. |
| `BadDigest` | 400 | The checksum you declared is not the one that arrived. |
| `MissingContentLength` | 411 | A `PUT` with no declared length. ps-ps cannot store what it cannot size. |
| `EntityTooLarge` | 400 | A part or a request body past the maximum size. |
| `SlowDown` | 503 | Back off and retry — see §8. Also answered when many writes at once keep the index busy for more than 5 seconds; the write that timed out was not applied, and retrying is safe. |
| `ServiceUnavailable` | 503 | A provider is down, or there is nowhere to put the object (the message then begins `InsufficientStorage:`). |
| `NotImplemented` | 501 | See §6. |

Error messages never contain a provider path or a secret; the detail is in the server log under the same
request id.

---

## 10. Deleting: the trash

**A delete is not permanent.** `DeleteObject`, `DeleteObjects` and overwriting an existing key all move the
previous content to the trash instead of deleting it from the provider: the object is moved into
`.psps-trash/<node-id>/` on the partition that held it, beside a small `.psps-meta.json` sidecar recording
where it came from, and the index row is kept with `state = trashed`.

From S3 the object is simply gone the moment the delete returns — a listing does not show it, a `HeadObject`
is `404 NoSuchKey`, and the key is free to be written again. There is no versioning here and no delete
marker; the trash is not an S3 concept and is not visible through this API at all.

What the trash means in practice:

- **Deleted bytes still count.** A trashed object still occupies space on its provider, so it still counts
  toward the partition's `used_bytes` and toward your provider quota until it is purged. Deleting a bucket's
  contents does not free space; purging the trash does.
- **Nothing is deleted on a schedule you did not set.** Entries are purged automatically once they are older
  than `trash.retention` (30 days by default), and on demand at any time.
- **Recovery is through the REST API**, not this one: `GET /v1/trash` lists what was deleted (newest first,
  with the original path and the reason — `delete` or `overwrite`), `POST /v1/trash/{id}/restore` puts it
  back, `DELETE /v1/trash/{id}` and `POST /v1/trash/purge {"olderThan":"P30D"}` get rid of it for good. On
  the command line that is `psps trash list|restore|delete|purge`. Listing needs a `ro` key; restoring and
  purging one named entry need `rw`; the bulk `POST /v1/trash/purge` needs **admin**, because it destroys
  entries the caller never named.
- **Destroying content outright always needs an admin key.** `DELETE /v1/files?path=...&permanent=true` skips
  the trash, and the bulk purge empties it; both are admin-only. There is no S3 spelling of either — no
  header, no query parameter — so a tool driving the S3 API can never destroy content outright, and an `rw`
  key cannot either.

So `aws s3 rm`, `aws s3 rb --force` and `rclone sync --delete` against ps-ps are recoverable for 30 days.
Treat them as a move to a recycle bin, and remember that the bin is not free: purge it when you need the
space back.

---

## 11. Known gaps

- **`rclone mount` and `s3cmd`** are listed as conformance targets in FS §14.4 but are **not covered by the
  automated test suite** — they are checked by hand. If something is off with either, it is a bug worth
  reporting rather than an intentional limitation.
- There is no versioning, so `x-amz-delete-marker` is never set and `?versions` is `501`. Deleted
  content is recoverable through the trash (§10) rather than through versions.
