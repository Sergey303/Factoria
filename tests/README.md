# Factoria tests

This repository keeps application contract tests separate from the storage engine.
Use **Polar.DB 3.1.1** as declared by `Factograph.Data`; do not test historical
Polar.DB binary-file compatibility here.

## Layout

- `tests/Factograph.Data.Tests/`: xUnit tests that exercise **IFDataService**
  with isolated Fog/config/ontology files. Tests do not inspect Polar.DB files.
- `tests/RRAdapter.Integration/`: existing dependency-light console smoke
  suite for the adapter, large synthetic data sets, and controlled process stops.
- `Factoria.Tests.sln`: xUnit projects, the RRAdapter console runner and their production dependencies.

The contract fixture creates a unique directory in the system temporary folder,
containing a writable Fog, minimal ontology, configuration, and fresh `rr:`
storage. Each test owns and deletes only its own directory. No production
cassette paths are referenced.

## Browser E2E (SypBlazor)

A real Chromium/Playwright browser test, using an isolated synthetic Fog and
an isolated RRAdapter database, is documented in
[SypBlazor.E2E/README.md](SypBlazor.E2E/README.md).
Run it on `rdc-project` with:

```sh
bash tests/SypBlazor.E2E/run.sh
```

The browser run is intentionally separate from the xUnit and RRAdapter
suite and does not access production cassette files.

## Run locally

With the .NET 10 SDK and runtime:

```sh
dotnet test Factoria.Tests.sln -c Release
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release
```

The console project is not a VSTest project: `dotnet test Factoria.Tests.sln`
discovers xUnit contracts; run the RRAdapter executable separately.

The solution targets .NET 10; no .NET 8 runtime or roll-forward is required.

For extended RRAdapter regression:

```sh
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- stage3-all 12000
```

## CI cadence

- `.github/workflows/rradapter-integration.yml`: xUnit contracts + RRAdapter
  smoke on PRs and relevant pushes to `main`.
- `.github/workflows/factoria-extended.yml`: extended 12,000-record process
  stop/reopen suite nightly or by manual workflow dispatch.

## Boundary of responsibility

This suite tests the Factoria behavior of the public `IFDataService` interface:
CRUD, Fog persistence, visible search/index results, owner authorization, and
safe rejection of unsupported incremental `substitute`.

It intentionally does **not** test Polar.DB internal file corruption, checkpoint
formats, or migration from Polar.DB 2.1.0 to 3.1.1.

Current fixture uses the `rr:` implementation because its existing integration
baseline is established. Tests themselves use `IFDataService`. A second backend
should get its own fixture configuration and run the same contract assertions
where it supports the same contract; unsupported capabilities must be explicitly
documented, not silently skipped.

## Fault-injection and interrupted-write recovery

The IFDataService suite exercises Factoria's public service contract, using
temporary Fog/config/journal files and no Polar.DB physical-file access.

Verified cases:
- Failed Fog publication leaves the original document and the cached source
  intact; a later successful write does not replay the failed change.
- An unsuccessful publication does not consume the generated Fog ID counter.
- If the journal is unavailable at open time, the operation fails before
  changing Fog or the adapter's visible state.
- Before publishing Fog, Factoria writes and flushes a
  `.fog-index-pending` intent marker. Once the adapter update and journal
  append complete, the marker is removed.
- A service restart with a pending marker rebuilds adapter state from the
  authoritative Fog source; after success the marker is removed. If the Fog
  cannot be parsed, startup fails and the marker remains for retry.
- A second operation in the same service first rebuilds from Fog and invalidates
  cached XML if a previous operation failed.
- An exclusive `.fog-writer.lock` handle rejects competing service writes
  while the first writer is active.

Fog publication writes and flushes a temporary file in the destination
directory before replacing the old Fog. The intent marker is a recovery flag,
not a distributed transaction. Index rebuilding uses the public adapter API,
not Polar.DB on-disk internals.

**Remaining limitations and required next tests:**
- Journal append can still fail after Fog and adapter publication, leaving the
  journal incomplete. The pending marker repairs derived adapter state, **not**
  missing journal entries. Decide whether the log is authoritative or merely
  diagnostic before asserting a three-way atomic commit.
- A single exclusive writer lease prevents *overlapping* writes but does not
  guarantee cache coherence across two already-open independent services.
- No guaranteed atomicity across all files for power loss, directory-entry
  durability, or cancellation at every instruction boundary.
- Actual killed-child-process checkpoints between publication stages, full
  incremental `substitute`, and HTTP application tests are not yet covered.
- Recovery rebuilds only from valid Fog; it does not attempt to recover
  corrupted Polar.DB physical files (owned by Polar.DB tests).

Passing this suite therefore establishes recovery for the tested interrupted
application write scenarios, not an arbitrary crash-proof multi-file transaction.

## Multiple active services and journal semantics

`FDataService` now publishes a `.fog-commit-generation` token after an
accepted write (and after successful interrupted-write recovery). Public read
and write methods compare their startup token with the published version.
An older service **fails closed** with `InvalidOperationException`; callers
must dispose/close it and create a fresh `FDataService`. The exclusive
`.fog-writer.lock` serializes writes; the generation check prevents sequential
writers from silently clobbering newer Fog data.

The token detects operations committed **through this Factoria service**. It
does not track manual edits to Fog files, external writers, or the exact moment
between Fog publication and token publication. A pending marker still governs
recovery after that interval. An already materialized lazy enumeration is not
a transactional snapshot.

`logfile_put.txt` is currently **append-only diagnostic history**: there is no
replay or journal-reading code in `Factograph.Data`. Its file handle is
preflight-opened and a failed append can still leave Fog/index committed while
the diagnostic history lacks an entry. The unresolved contract decision is
whether this must become a durable audit trail; do not treat it as one yet.

## Stage 4: real killed-process recovery through FDataService

Run separately (or via the scheduled/dispatch extended workflow):

```sh
dotnet run --project tests/RRAdapter.Integration/RRAdapter.Integration.csproj -c Release -- stage4-all
```

Three isolated child processes are killed at internal, no-op-in-production
checkpoints: `after-fog`, `after-index` and `after-journal`. For each,
the parent reopens `FDataService` and checks the Fog source, pending marker,
primary key, words, inverse links, journal content at that particular stage,
marker cleanup, and a second reopen. Each case gets its own uniquely named
temporary directory. It does not inspect, corrupt, or manipulate Polar.DB
physical files.

Internal checkpoints are accessible only to the test assembly using
`InternalsVisibleTo`; production calls incur a null callback. The test
supervisor kills the child process, not the database engine, and never points
at real cassette directories.

**Scope limitation:** tests deliberately stop at a known post-stage boundary,
not at arbitrary bytes of a file write, system power loss, or concurrent
external writers. A commit published to Fog but killed before journal append
may be recoverable from Fog while absent from diagnostic `logfile_put.txt`.
There is no guarantee of durable, complete audit history.

## Stage 5 and Stage 6: concurrency and multi-Fog semantics

`tests/Factograph.Data.Tests/Stage5Stage6ContractTests.cs` contains
deterministic public-interface checks:

- Stage 5 holds the writer at `after-fog` or `after-index`, then
  verifies that reads cannot access partially published state. Active
  writers make readers fail fast with `IOException` rather than block.
- `UpdateItem` now takes one exclusive writer lease **before** reading the
  old record and retains it through publication. Concurrent updates fail
  fast instead of silently overwriting each other's changes. A partial
  update also preserves existing `rdf:resource` direct references.
- Stage 6 uses two writable Fog files with different owners and
  cross-source links, plus one cassette fixture containing a writable
  current Fog and a read-loaded `originals/2026` Fog.
- Cross-source deletion, inverse links, source-specific ownership and
  reopening are checked. A seeded model of 75 create/update/delete
  operations checks public reads, search indexes, and Fog persistence
  periodically across service reopenings.

All test sources live under unique temporary directories; nothing reads
production cassettes or inspects Polar.DB physical files.

**Known limits:** `IFDataService.GetAdapter()` exposes the lower-level
adapter directly, so calls that bypass the service do not participate in
this Factoria-level read/write lease. Previously obtained lazy enumerations
or composite methods making several separate service calls are not
transactional snapshots. Reader and writer access on an already-open
service can fail fast; callers should handle that result and retry or
reopen as appropriate. These tests establish the stated interface behavior,
not support for arbitrary concurrent direct-adapter access.

## Web API HTTP and Blazor application checks

`tests/FactographWebApi.Tests/` uses
`Microsoft.AspNetCore.Mvc.Testing` to boot the actual minimal API pipeline
with an isolated real `FDataService`. The tests assert the XML search and
portrait response and a **503 Service Unavailable** when the backing service
is blocked by an active writer or its generation is stale.

Run:

```sh
dotnet test tests/FactographWebApi.Tests/FactographWebApi.Tests.csproj -c Release
dotnet build src/SypBlazor/SypBlazor.csproj -c Release
```

The fast GitHub workflow runs both, along with the existing service and
RRAdapter tests. The API uses its web root to resolve the
case-sensitive `Ontology.xml` and config rather than assuming the current
working directory.

`src/SypBlazor/Pages/Index.razor` displays an explicit warning when a save
is blocked or the service instance is stale. Existing edits are not claimed
to have been saved on such failures.

**Remaining limitations:** no browser-driven Blazor hand test or bUnit test
for those UI warnings; `SypBlazor`'s other write entry points and
`DocsController` multi-operation actions may need a larger refactor for
request-level transactional behavior. Application-level retries must not
blindly repeat a write that could already have been published.
