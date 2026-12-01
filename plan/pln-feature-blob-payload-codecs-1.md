---
goal: 'Encode and decode typed blob payloads on the server'
version: '1.0'
date_created: '2026-12-01'
last_updated: '2026-12-01'
owner: 'bITdevKit maintainers'
status: 'Planned'
tags: ['feature', 'storage', 'blobs', 'codecs', 'http']
---

# Introduction

![Status: Planned](https://img.shields.io/badge/status-Planned-blue)

Add server-side codec selection to Blob Storage HTTP uploads and downloads. An upload with `payloadType=timeseries` can accept JSON. An upload with `payloadType=measurements` can accept CSV. The payload type selects the server-side storage codec. The host registers the HTTP representation for each payload type, and downloads return that same format. The same decoded representation is available from the content API, dashboard download, and blob permalink.

The in-process follow-up adds `BlobPayloadService.UploadValueAsync` for writes that share the HTTP upload's private marker and admission. `DownloadValueAsync<T>` uses the private marker to resolve the exact codec for marked blobs and public codec properties for unmarked blobs.

## 1. Requirements & Constraints

- **REQ-001** — Accept the optional `payloadType` query parameter on both `POST /{storeName}/blobs` and `PUT /{storeName}/blobs`. Register each alias once with `WithPayloadType<T, TRepresentation>` inside `AddBlobStorage`. Every named blob client accepts each registered alias. Use ordinal, case-insensitive alias matching. Accept 1–64 ASCII letters, digits, or hyphens, beginning with a letter. Return `400` for blank, repeated, malformed, or unknown values.
- **REQ-002** — A payload registration declares a value contract, one HTTP media type for requests and downloads, and a representation adapter for reading and writing that format. Match the request media type case-insensitively after parsing it and separating its parameters. Return `415` for a missing or mismatched media type on typed uploads. Let the representation adapter validate supported parameters and input. For documented JSON and CSV examples, use UTF-8 input and output and accept an omitted charset or explicit UTF-8. Return `400` for invalid payload data.
- **REQ-003** — Use the active `IValueCodec<T>` writer for new typed uploads. Commit its stable format ID and positive version plus the canonical payload type in the existing private provider-backed `TransformMetadata` as part of the content write. Use keys `bdk_payload_type`, `bdk_payload_codec_id`, and `bdk_payload_codec_version`. Metadata-only mutations preserve the marker. Ordinary PUT writes a fresh blob representation and clears the marker atomically. Preserve create-only and `If-Match` semantics on typed writes.
- **REQ-004** — All three download handlers use the exact reader recorded on the blob, then write the registered HTTP representation. Return an attachment using the existing route's filename convention and the media type registered for the upload representation. Ignore the `Accept` header for representation selection on all three routes. An upload accepted as CSV downloads as CSV. Preserve the API ETag from the downloaded blob. Use a single download result for content and its marker. A partial marker, unknown alias, missing exact reader, decode failure, representation write failure, or decoded output over the limit returns a `500` problem with a generic client-facing message before committing a response. Keep each payload alias and its historical readers registered while blobs reference them.
- **REQ-005** — Unmarked blobs use the ordinary streaming path. Public `codec_id` and `codec_version` properties have their existing application-defined meaning. Keep storage-provider schemas and raw `IBlobStoreClient` semantics. A server-side blob copy or move preserves the marker with the encoded payload. Public blob metadata continues to describe the blob client representation, including encoded length and hash for typed content, while HTTP download metadata describes the returned representation. Serve dashboard previews of ordinary blobs with the existing checks. Return `415` for typed previews with a message directing the user to Download.
- **REQ-006** — Default `BlobStoreOptions.MaxBlobSize` to `ByteSize.Megabytes(250)`, equal to 262,144,000 bytes. Treat it as a per-blob limit shared by containers in that named store. Bound typed request bytes, staged codec output, stored bytes through existing provider checks, and decoded HTTP response bytes. Test the actual bytes read even when the request lacks `Content-Length`. Return `413` for an upload over the limit before a content mutation. Preserve lower host and ingress limits. Explicit `null` remains available when the host registers no payload types. Reject a null limit on any named client when the host configures a payload type.
- **SEC-001** — Resolve contracts, adapters, and codecs only from host registrations. Public headers and property edits cannot set the private marker. Keep authorization, feature gates, and existing error mapping for non-codec failures on each route. Log failures through existing route logging without recording request bodies or encoded or decoded values.
- **CON-001** — Put representation and codec orchestration in Application Storage. Keep HTTP parsing, status mapping, and response writing in Presentation Web Storage. Preserve cancellation and dispose all temporary files, readers, and response streams on success, failure, and cancellation. Do not send an attachment before typed decoding and representation writing have completed.
- **CON-002** — Use the repository SDK and package versions. Use the existing value-codec registry, property bags, blob pipeline, bounded stream utilities, and temporary leases. Add no package dependencies. Keep JSON and byte-preserving CSV implementations in tests and fictional documentation examples. Applications supply their production codecs and representation adapters.

## 2. Implementation Steps

### Implementation Phase 1

- GOAL-001 — The application layer can resolve permitted payload aliases, encode them with a registered writer, and prepare a version-correct decoded representation with bounded I/O.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-001 | Set `BlobStoreOptions.MaxBlobSize` to `ByteSize.Megabytes(250)` by default. Expose the configured limit through both paths in `BlobStorageBuilderContext.cs` and `BlobStoreClientRegistration.cs`. Reject unlimited clients when global payload types are registered, including clients registered by an earlier call to `AddBlobStorage`. Keep the existing provider limit checks in place. | | |
| TASK-002 | Add `src/Application.Storage/Blobs/Payloads/IBlobPayloadRepresentation.cs` for `IBlobPayloadRepresentation<T>`. Declare `MediaType`, `ReadAsync(Stream, string charset, CancellationToken)` returning `ValueTask<Result<T>>`, and `WriteAsync(T, Stream, CancellationToken)` returning `ValueTask<Result>`. The adapter leaves streams open and writes the configured response representation. Add `BlobPayloadRegistration.cs` in the same folder. Implement `BlobStorageOptions.WithPayloadType<T, TRepresentation>(string payloadType)` and register its adapters through `AddBlobStorage` with an ordinal case-insensitive alias lookup. Reject duplicate aliases and invalid media types in DI configuration. Resolve the writer as `IValueCodec<T>` and the reader with `ValueCodecRegistry.TryGet<T>(new ValueCodecFormat(id, version), ...)`. Keep adapter resolution in the current request scope. Register the scoped `BlobPayloadService` in `AddBlobStorage` in `src/Application.Storage/Blobs/BlobStorageServiceCollectionExtensions.cs` so HTTP routes can resolve it even when the host has zero payload types. | | |
| TASK-003 | After TASK-001 and TASK-002, add `src/Application.Storage/Blobs/Payloads/BlobPayloadService.cs` with `UploadAsync`, `PrepareDownloadAsync`, and `HasPayloadMarker(BlobInfo)`. Upload accepts the existing `BlobUpload` envelope and resolved representation. Copy the request to a temporary lease using `StreamHelper.CopyAsync` with `MaximumBytes` set to the effective limit. Rewind it before invoking the representation adapter. Check a declared oversized `Content-Length` before copying in the HTTP adapter. Encode to a bounded, seekable temporary file, rewind, then invoke the existing client with all upload fields and the private marker. Store the codec bytes with binary content type. Download accepts one `BlobDownload`. Detect any of the three private keys as marker presence, validate the complete marker, and use the exact reader. Give codecs a bounded seekable input when required by their capabilities. Write the HTTP representation into a bounded temporary lease and rewind before returning it with its media type and original `BlobInfo`. Return ordinary downloads through the same preparation contract by transferring the original stream and ownership. Use distinct result errors for invalid input, exceeded limits, and decode/configuration failures. In `src/Application.Storage/Blobs/Transfers/BlobTransferStorageExtensions.cs`, copy only the three codec marker keys into the new upload when transferring the returned encoded content. The target pipeline manages its own compression and encryption metadata. | | |

### Implementation Phase 2

- GOAL-002 — The upload API and all three download routes use the application service, with ordinary routes and error contracts verified. Depends on Phase 1.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-004 | In `src/Presentation.Web.Storage/Blobs/BlobStorageMaintenanceEndpoints.cs`, extend `Map` and `UploadAsync` for REQ-001 through REQ-003. Validate alias and media type before reading the body. Map client input failures to `400`, media type failures to `415`, size failures to `413`, and writer/configuration failures to `500` ProblemDetails. Use the existing ordinary path when the query parameter is absent. Preserve the existing metadata response, Location, ETag, expiration, Dimensions, and properties. Update route metadata and descriptions for the typed path. | | |
| TASK-005 | Add `src/Presentation.Web.Storage/Blobs/BlobPayloadDownloadResult.cs` as the shared HTTP adapter for prepared downloads. Prepare typed responses before setting success headers. Transfer the prepared stream's ownership to the response and dispose it after completion or aborted writes. In `BlobStorageReadEndpoints.cs` use the helper in `DownloadAsync`. In `Dashboard/DashboardEndpoints.cs` use it in `DownloadBlobAsync`. Guard `PreviewBlobAsync` at both metadata checks so a concurrent typed replacement cannot return encoded bytes. In `../Permalinks/StoragePermalinkEndpoints.cs` relative to the Blobs directory, use it in `DownloadBlobAsync` after existing permalink resolution. Preserve each route's authorization, filename, and response headers. Include preparation failures in existing permalink failure metrics. Leave its document and file handlers outside this task. | | |

### Implementation Phase 3

- GOAL-003 — Verify the behavior at the HTTP boundary and document how to configure it. Depends on Phase 2.

| Task | Description | Completed | Date |
|------|-------------|-----------|------|
| TASK-006 | Add `tests/Application.UnitTests/Storage/Blobs/BlobPayloadServiceTests.cs` for the application behaviors in TEST-001 and TEST-003 through TEST-005. Add `tests/Presentation.UnitTests/Web/Storage/BlobPayloadCodecEndpointsTests.cs` using the existing TestServer setup from `BlobStorageMutationEndpointsTests.cs` and `BlobStorageDashboardTests.cs`. Exercise all HTTP cases in TEST-002 through TEST-007 using in-memory blob and permalink providers and host-registered fixtures. Keep existing test cases and run the complete blob storage HTTP fixture set. | | |
| TASK-007 | Update `docs/features-storage-blobs.md` under Routes and request semantics, Dashboard, and Store with a versioned codec and compression. Document registration, the distinction between ordinary and typed uploads, exact-version reader retention, the three download routes, typed-preview behavior, the 250 MB default, and transport ceilings. Use fictional `timeseries` with JSON and `measurements` with CSV. Document that the payload type selects the storage codec and the registered HTTP format is fixed in both directions. Preserve the existing in-process codec example. | | |
| TASK-008 | After TASK-006 and TASK-007, run the three commands in Section 6 sequentially from the repository root. Check that the listed test cases are discovered and pass. Review public C# declarations for XML documentation with examples, then run `git diff --check`. | | |

## 3. Alternatives

- **ALT-001** — Inferring a codec from MIME type would give every JSON or CSV upload to the same contract. The explicit alias lets each store support multiple contracts that share a media type.
- **ALT-002** — Public codec properties can be edited independently of content. Private transform metadata ties the codec to the same write as the payload.
- **ALT-003** — Changing the default blob client to decode every read would change the stream and metadata seen by existing in-process callers. A shared application service lets each HTTP route request the user-facing representation.

## 4. Dependencies

- **DEP-001** — `src/Common.Serialization/Codecs/IValueCodec.cs`, `ValueCodecsBuilder.cs`, and `ValueCodecRegistry.cs` provide typed writers and exact-version readers.
- **DEP-002** — `src/Application.Storage/Blobs/Models/BlobStoredModelMapper.cs` and the existing providers already pass private transform metadata alongside content. Compression and encryption remain in the regular blob pipeline.
- **DEP-003** — `src/Common.Utilities/IO/TemporaryFileHelper.cs`, `src/Common.Utilities/IO/TemporaryFileLease.cs`, `src/Common.Utilities/Streams/StreamHelper.cs`, and `src/Common.Utilities/Streams/LimitedWriteStream.cs` support bounded staging and cleanup.
- **DEP-004** — The existing Presentation Web Storage route groups and the configured .NET SDK in `global.json` supply the hosting and test environment.

## 5. Files

- **FILE-001** — Modify `src/Application.Storage/Blobs/Models/BlobStoreOptions.cs`, `src/Application.Storage/Blobs/BlobStorageBuilderContext.cs`, and `src/Application.Storage/Blobs/BlobStoreClientRegistration.cs`, `src/Application.Storage/Blobs/BlobStorageServiceCollectionExtensions.cs`, and `src/Application.Storage/Blobs/Transfers/BlobTransferStorageExtensions.cs`.
- **FILE-002** — Add `IBlobPayloadRepresentation.cs`, `BlobPayloadRegistration.cs`, and `BlobPayloadService.cs` under `src/Application.Storage/Blobs/Payloads/`.
- **FILE-003** — Add `src/Presentation.Web.Storage/Blobs/BlobPayloadDownloadResult.cs`. Modify `src/Presentation.Web.Storage/Blobs/BlobStorageMaintenanceEndpoints.cs`, `src/Presentation.Web.Storage/Blobs/BlobStorageReadEndpoints.cs`, `src/Presentation.Web.Storage/Blobs/Dashboard/DashboardEndpoints.cs`, and `src/Presentation.Web.Storage/Permalinks/StoragePermalinkEndpoints.cs`.
- **FILE-004** — Add `tests/Application.UnitTests/Storage/Blobs/BlobPayloadServiceTests.cs` and `tests/Presentation.UnitTests/Web/Storage/BlobPayloadCodecEndpointsTests.cs`. Update `docs/features-storage-blobs.md`.

## 6. Testing

- **TEST-001** — Assert the default is 262,144,000 bytes. Verify named-store overrides, duplicate registration rejection, and the typed-store requirement for a finite maximum.
- **TEST-002** — POST a JSON time series and assert the stored blob client stream contains the codec's binary representation. GET from the content route and compare decoded values and media type. POST byte-preserving CSV with `payloadType=measurements` and `Content-Type: text/csv`. Include quoted delimiters, newlines within quotes, CRLF line endings, and UTF-8 text. Download on the content, dashboard, and permalink routes with `Accept: application/json`. Assert each returns `200`, `Content-Type: text/csv`, the expected attachment name, and the original CSV bytes.
- **TEST-003** — Exercise typed PUT with a matching ETag and assert that stale ETags and duplicate POSTs leave the blob unchanged. Apply metadata and Dimensions updates where supported and verify the marker still drives decoding. Verify an untyped PUT removes the marker and returns ordinary content. Verify legacy public codec properties cannot trigger decoding. Copy and move an encoded blob between named stores, then check the target downloads as the original representation.
- **TEST-004** — Upload using V1, switch the writer to V2 with both readers registered, and read both blobs successfully. In a separate host setup with only V2 registered, verify a V1 download returns `500` before any attachment body. Repeat with a malformed marker and a corrupt codec stream. Verify the registered alias works across stores with different size limits.
- **TEST-005** — Verify below-limit, exact-limit, and over-limit input, including a request without a declared length and codec output that exceeds the limit. Assert `413` and no mutation for oversized uploads. Verify decoded JSON or CSV output that exceeds the limit produces a problem response with no attachment bytes. Exercise cancellation and assert all temporary leases are released.
- **TEST-006** — Verify unknown, blank, and repeated aliases, malformed payload data, and wrong or absent media type. Check `400` and `415` as defined in the requirements. Verify these failures preserve an existing blob and ETag.
- **TEST-007** — Verify ordinary preview still works, typed preview returns `415`, and existing authorization, missing-blob responses, and permalink behavior for other resource types pass their current tests.

```bash
dotnet test tests/Application.UnitTests/Application.UnitTests.csproj --filter 'FullyQualifiedName~Storage.Blob'
dotnet test tests/Presentation.UnitTests/Presentation.UnitTests.csproj --filter 'FullyQualifiedName~Web.Blob|FullyQualifiedName~StoragePermalink|FullyQualifiedName~StorageDimensionsEndpointsTests|FullyQualifiedName~StorageEndpointOptInTests'
dotnet build bITdevKit.slnx
```

## 7. Risks & Assumptions

- **RISK-001** — A codec or representation may materialize a value larger than its encoded bytes. Adapters and codecs are trusted application code and must enforce their own value-shape limits, such as a maximum point count. Stage byte streams under the effective store limit and propagate request cancellation.
- **RISK-002** — A deployment that removes a stored format reader makes affected typed blobs unavailable through HTTP. Keep readers for every live stored version. A missing reader produces the defined problem response.
- **RISK-003** — The new store default also applies to ordinary uploads. Update the documented configuration so hosts with larger ordinary blobs can raise the limit or explicitly use `null` when the host registers no payload types. Reverse proxies and host request-body configuration may enforce lower limits.
- **ASSUMPTION-001** — Each alias has one HTTP representation shared by upload and download. An application can register distinct aliases for different contracts that share the same media type.
- **ASSUMPTION-002** — Byte-preserving CSV and model-based CSV have different public contracts. The plan tests byte-preserving CSV. A model-based CSV representation can apply its writer's quoting and formatting.
- **ASSUMPTION-003** — The first version prepares full typed downloads on temporary storage. Deployment capacity planning for those files is separate from the per-blob byte limit.

## 8. Related Specifications / Further Reading

- [Blob Storage API routes](../docs/features-storage-blobs.md#routes-and-request-semantics)
- [Versioned codecs and compression](../docs/features-storage-blobs.md#store-with-a-versioned-codec-and-compression)
- [Common Serialization codec registrations](../docs/common-serialization.md#register-versioned-codec-readers)
- [ADR-0014 for Minimal API and DTO boundaries](../docs/adr/0014-minimal-api-endpoints-dto-exposure.md)
