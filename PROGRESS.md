# Ankus — pgrx → .NET Native AOT Port: Progress Tracker

Ankus is a faithful port of pgrx to idiomatic C# and .NET Native AOT. The port
is still in progress. Passing implemented subsets does not establish full parity.

## Goal and complete scope

Implement pgrx's runtime APIs, declaration macros, extension features, native
bindings, tooling, examples and testing contracts. Preserve PostgreSQL errors,
transactions, exact values, SQL NULL, type identity, encoding and native ownership.
Consumers use ordinary C# attributes, source generation, NuGet project SDKs,
`dotnet publish` and `dotnet test`, without runtime code generation or unbounded
reflection. Higher-level custom scan providers are additional Ankus scope.

Completion requires the supported PostgreSQL 13–18 and 19 RC1 contracts on
Linux x64, Windows x64, macOS ARM64 and macOS x64, including real published
extensions, backend recovery, complete suites and release/package validation.
Ankus is released on nuget.org: 0.1.0 on 2026-10-15, servicing releases
through 0.1.7, 0.2.0 on 2026-10-17, 0.2.1 and 0.2.2 on 2026-10-18, 0.2.3 on
2026-10-19, 0.2.4 on 2026-10-20, 0.2.5 on 2026-10-22, 0.2.6 on 2026-10-22,
0.2.7 and 0.2.8 on 2026-10-24, 0.2.9 on 2026-10-25, 0.2.10 and 0.2.11 on
2026-10-26, 0.2.12 on 2026-10-27, 0.2.13, 0.2.14 and 0.2.15 on 2026-10-28,
0.2.16 and 0.2.17 on 2026-10-29, 0.2.18 on 2026-10-30, 0.2.19 and 0.2.20 on
2026-11-01, 0.2.21 on 2026-11-02, 0.2.22 on 2026-11-03, 0.2.23 on
2026-11-04, 0.2.24 on 2026-11-06, 0.2.25 on 2026-11-08, 0.2.26 on
2026-11-10, and 0.2.27 on 2026-11-11 (see remaining-work item 8).

The upstream inventory is pinned to pgrx **0.20.1**, commit
`357d7580436f0b637d81741aa68fdb1a4c3d394d`, for PostgreSQL 15 through 19, and to
**0.19.3**, commit `fc91c63ebad11784647b50ee7e265c1fd9c9924f`, for 13 and 14,
which pgrx 0.20 dropped. The 0.19.3 refresh covers every change in that
release, including expanded headers and their source-derived maintenance
command, CLI options, allocation cleanups, shared-memory lookup, reporting
interrupts and varlena safety. The 0.20.1 delta lists every change since, with
its open ports. All seven header manifests match their pinned release; matching
inputs do not complete the release audit. See:

- [Complete requirement inventory](docs/contributing/evidence/parity-requirements.md): every inventoried command, API family, test corpus and release contract remains in scope.
- [pgrx 0.20.1 refresh gates](docs/contributing/evidence/parity-requirements.md#pgrx-0201-release-delta-and-refresh-gates): all 100 commits since 0.19.3, classified, with every open port listed.
- [pgrx 0.19.3 refresh gates](docs/contributing/evidence/parity-requirements.md#pgrx-0193-release-delta-and-refresh-gates): all eleven release commits, their .NET equivalents, existing evidence and remaining acceptance.
- [Original phase plan](docs/contributing/evidence/port-history.md#phase-plan): the full implementation requirements and original milestones.
- [Implementation and acceptance history](docs/contributing/evidence/port-history.md): complete retained evidence, including failures and later corrections. Historical completion states may be superseded.
- [Extension-author documentation](docs/src/content/docs/) and [development prerequisites](docs/contributing/development.md).

## .NET support and servicing plan

Repository `global.json` selects stable SDK **10.0.400** with
`rollForward: latestFeature` and prereleases disabled. The initial extension
target is **net10.0**. Installing another SDK does not silently change an
extension's selected compiler, target framework or embedded runtime.

Extensions embed runtime and compiler host **10.0.14-ankus.1**, built from runtime
fork commit `081020a735c715386e1119b38deef62d71d93d77` on branch
`ankus/runtime-10.0.14` and paired with the 10.0.14 Native AOT framework and
compiler targets. It carries 10.0.14's fix for GHSA-p3jp-9v83-76w9, keeps
PostgreSQL's signals on the backend thread, and on Unix x64 it finds the return
address of a thread stopped in a self-recursive tail call's epilogue (see the
active work below). It replaces **10.0.13-ankus.2**
(`8f71811a04631bb8cbcb75fa7ddea5a0caadf90e`) and **10.0.13-ankus.1**
(`72c3927a21db0faa1205127265bda90fdf2874dd`), whose complete
suites passed for every supported PostgreSQL major on Linux x64, macOS ARM64,
Windows x64 and Intel macOS; see
[current acceptance](#current-complete-acceptance-evidence).
Servicing requires
immutable patched-runtime and compiler packages, matching compiler selection,
complete backend validation and extension rebuild/redeployment. Check current
upstream servicing before releasing 0.1.0.

.NET 10.0.13 shipped on 2026-10-13 with security fixes, and the servicing
update to **10.0.13-ankus.1** is complete. Microsoft builds .NET 10 from
dotnet/dotnet, whose release commit `4099f83977f4d29604a9aeb971fb0a7bc1d5f699`
took dotnet/runtime `6aa72daa24f66c01c3d7b6a32519e9d21396deec` and changes 75
more files in `src/runtime`: the release's security fixes and versions, which
reach dotnet/runtime later. The fork branch `ankus/runtime-10.0.13` therefore
merges a commit whose tree is that shipped `src/runtime` (`bc04ae377af`), on
top of the activation probe (`fcf0c5cd13e`); merge commit
`b9bc34320018070cedb42841c1ab622032f6a4d0` applied without conflicts. It
includes the upstream check that skips chaining to an ignored or default
activation handler, which fixes a hang the release rehearsal found (see below)
and which the probe exercises. The same comparison for 10.0.12 found 13 shipped
files beyond the dotnet/runtime tag (HttpListener requests, WebSocket
compression, EventPipe's diagnostic socket) that **ankus.5**, built from the
tag, lacks; 10.0.13-ankus.1 has them. CI builds the runtime from the fork and
passes its probes before the complete suites run.

The first servicing CI run (38448888187 on **84504b5**) built the runtime from
the fork on all three platforms and passed every Linux integration test, but
one generator test failed on Linux and Windows: System.Formats.Cbor 10.0.13 now
reads at most 64 nested levels, and a custom type 64 objects deep with a
`decimal` leaf is 65 levels in CBOR, because a decimal is a two-element array.
Ankus had written such values and could no longer read them back. The custom
type reader and writer now count a decimal as a level in both JSON and CBOR,
which keeps .NET's default and makes every written value readable in either
form; the guide states the limit.

The next run (38456292720 on **3efe451**) failed one build test on all three
platforms: two consumers restoring into different package folders compiled the
same binding companion twice. Their compilation keys differed only in
`Microsoft.NET.ILLink.Tasks` 10.0.13, whose copy in the runner's shared NuGet cache
came from a dnceng staging feed rather than nuget.org. The fork's runtime build
and probes had restored through the runtime repository's feeds into that shared
cache, which on behemoth then held about 150 staging copies, including
`Microsoft.NETCore.App.Runtime.linux-x64` and `Microsoft.DotNet.ILCompiler` 10.0.13
and the 10.0.12 app host, so consumer builds on the runners had used them. The test
reproduced as the runner account and not as another user. `runtime-build` now
restores into its own package folder, and the CI commands that restore for
consumers first remove staging-feed packages from the shared cache. .NET reports
`.nupkg.metadata` as hidden on Unix, so the first purge found nothing there
(**0294822**); **623a333** includes hidden files and removed 126 staging copies on
behemoth and 126 on the macOS ARM64 runner; Windows had removed 124 the run before.
CI run 38461706610 on **623a333** then passed the complete suites on
**10.0.13-ankus.1**: Linux x64 (PostgreSQL 18), macOS ARM64 (18) and Windows x64
(17). Release rehearsal 38464938810 on it then built and verified every package,
including the runtime on GitHub's hosted Intel macOS runner. After the fork moved
to `f97c4de` for patched build tasks, rehearsal
[38600378664](https://github.com/ankus-net/ankus/actions/runs/38600378664) on
**73b1a23** did the same in 23 minutes: the managed packages, the Linux x64,
Windows x64, macOS ARM64 and Intel macOS runtimes, and the verify job, with
publishing skipped as a rehearsal does.

Before the servicing update, the Linux version matrix
([38441422083](https://github.com/ankus-net/ankus/actions/runs/38441422083)) passed
**5370b64**, with the replication toolkit, on **10.0.12-ankus.5** for PostgreSQL 13,
14, 15, 16, 17 and 19. Its first PostgreSQL 15 job lost its runner: debian-dev's
container ran four version suites at once and the kernel killed the runner
service for memory. The container now has 48 GB, two of its runners take
version jobs instead of four, and the rerun passed.

| Runtime line | Evidence and remaining requirements |
| --- | --- |
| .NET 10 LTS | Patched runtime **10.0.13-ankus.1** passes complete suites for every supported PostgreSQL major on Linux x64, macOS ARM64, Windows x64 and Intel macOS. A release rehearsal on the commit to be released remains before 0.1.0. |
| .NET 11 STS | Supported since 0.2.27. The `net11.0` line (fork `8f31f8a0` on .NET 11.0.1, packages `11.0.1-ankus.1`) is selected by `Ankus.Sdk`, offered by `ankus new --framework net11.0`, and built by CI and releases. On 11.0.0 its runtime passes the fork probes on Linux x64, and the complete suite with every repository extension on `net11.0` passes for PostgreSQL 13–19 on Linux x64, macOS ARM64, Windows x64 and Intel macOS, and for 18 on Linux ARM64. |
| Later LTS/STS releases | Repeat explicit compiler/runtime/RID and packed-consumer acceptance, following upstream support lifecycles and servicing supported majors. |

See the [public support policy](docs/src/content/docs/reference/dotnet-support.md)
and [maintenance/acceptance plan](docs/contributing/dotnet-support.md). Each
declared .NET major must have actual evidence; SDK or package configuration is
not runtime support proof.
The .NET 11 plan also requires compiler memory-safety acceptance for raw calls,
globals, callbacks and checked managed APIs. Typed pointer contracts and explicit
scalar-call unsafe contexts pass the current complete .NET 10 compositions.
C#'s updated memory safety rules, a preview in .NET 11 that .NET 12 plans to
make the default, now have that acceptance for generated code and ANKUS129
([#296](https://github.com/ankus-net/ankus/issues/296)); see the active work below.
Moving `Ankus.Runtime` itself to those rules waits for .NET 12
([#295](https://github.com/ankus-net/ankus/issues/295)).

## Beyond pgrx: logical replication toolkit

Goal: Ankus must make it possible to port a logical replication extension such
as pglogical to idiomatic C#. pgrx has no counterpart for most of this: its
workers run work in scoped `transaction(|| ...)` closures, its shared memory has
a fixed compile-time size, and replication, apply and child processes are only
reachable through raw `pg_sys`. Each capability below is therefore an Ankus
addition beyond pgrx parity, documented as such in the
[pgrx migration guide](docs/src/content/docs/getting-started/from-pgrx.md) when
it lands. Raw bindings remain available for anything not covered. The
[inventory](docs/contributing/evidence/logical-replication-toolkit.md) records
what pglogical uses and the PostgreSQL 13–19 interfaces behind each capability.

| Capability | Design | Status |
| --- | --- | --- |
| Replication connection | `PgReplicationConnection`, a managed client over the libpq that PostgreSQL's own `libpqwalreceiver` loads, with the connection keys, checks and settings core's subscriber uses: connect with `connect_timeout` for each address, run SQL with rows, bind parameters and binary results, replication commands, `COPY` in and out and logical streaming with feedback, with a timeout on every call and waits on the socket and latch that cancellation, statement timeouts and worker stops end. `CopyInto` reads a remote `COPY` into a local table through in-process `BeginCopyFrom`, as table synchronization does. No extra native dependency on any platform. | Done; backend tests pass on PostgreSQL 13–19 beta 4 (Linux x64); the deadlines, parameters and `COPY` in of [#306](https://github.com/ankus-net/ankus/issues/306) are in the active work below |
| Relation writes and lookups | `PgRelationWriter` over `execReplication.c` (`ExecSimpleRelationInsert/Update/Delete`, `RelationFindReplTupleByIndex/Seq`) with executor state, indexes, constraints, triggers, privileges and row-level security handled as the apply worker does; locked lookups with a row's commit origin and timestamp for conflict handling. `PgReplicatedRow` carries values in replication's text or binary form through type input and receive functions, with defaults and unchanged values. | Done; backend tests pass on PostgreSQL 13–19 beta 4 (Linux x64) |
| Replication origins | `PgReplicationOrigin` and `PgLsn`: create, find, drop, session setup and reset, per-transaction remote commit, progress and advance over `replorigin_*`, with the checks of the `pg_replication_origin_*` SQL functions and PostgreSQL 19's renamed origin state. | Done; backend tests pass on PostgreSQL 13–19 beta 4 (Linux x64) |
| Long-lived worker transactions | `PgBackgroundWorker.RunTransaction` already keeps one transaction open across any number of receives, latch waits and changes inside its callback, with Ankus's rollback and recovery rules. A port applies each remote transaction in one callback, from its begin message to its commit. | Done; the subscriber sample applies every remote transaction this way, and its backend test passes in CI on Linux x64, macOS ARM64 and Windows x64 |
| Startup-sized shared memory | `PgLwLock<THeader, TElement>`: a header and an array whose length a `[PgModuleLoad]` method chooses, such as one slot per `max_worker_processes`, behind one lightweight lock, with copies, indexers and span callbacks under the existing guard rules. | Done; backend tests pass on PostgreSQL 13–19 beta 4 (Linux x64) |
| Error context and exit cleanup | `PgErrorContext` adds lines to errors and messages raised while it is active, including managed exceptions. `PgProcess.OnExit` runs managed callbacks at process exit through one `before_shmem_exit` callback per process. `PG_ENSURE_ERROR_CLEANUP`'s FATAL case is covered by ordinary `try`/`finally`, because Ankus unwinds managed code before reporting a FATAL raised in a backend call. | Done; context and exit-callback tests pass on PostgreSQL 13, 18 and 19 |
| Child processes | `PgChildProcess.Run` starts a program such as `pg_dump` with `posix_spawn` (Unix) or `CreateProcessW` (Windows), without .NET `Process` and its `SIGCHLD` handling, and waits on the latch so cancellation and termination stop it. | Done; backend tests pass on PostgreSQL 13, 18 and 19 (Linux x64) |
| Role and privilege checks | `PgRole` checks what a given role may do, such as the session user that called a `SECURITY DEFINER` function or the remote role an apply worker writes for: membership, inherited privileges, `SET ROLE`, table and column privileges and row-level security, through `is_member_of_role`, `has_privs_of_role`, `member_can_set_role`, `pg_class_aclcheck`, `pg_attribute_aclcheck` and `check_enable_rls` with no subtransaction ([#308](https://github.com/ankus-net/ankus/issues/308)). | Done; backend tests pass on PostgreSQL 13–19 (Linux x64) |
| Disk space | `PgFileSystem.GetSpace` reads the total, free and available bytes of the file system that holds a path, following symbolic links, junctions and mount points, with `statvfs` on Linux, `statfs` on macOS and `GetDiskFreeSpaceExW` on the volume that `GetFinalPathNameByHandleW` resolves on Windows; `GetWalDirectory` resolves the data directory's `pg_wal`. Failures are .NET exceptions ([#315](https://github.com/ankus-net/ankus/issues/315)). | Done; backend tests pass on PostgreSQL 13–19 (Linux x64) and 13, 17, 18 and 19 (Windows x64) |
| Output plugin aliases | `AnkusOutputPluginAlias` items publish a generated C library per name, such as `pglogical_output`, that loads the extension library and forwards `_PG_output_plugin_init` to its managed plugin; install and package copy it. | Done; backend tests pass on PostgreSQL 13, 18 and 19 (Linux x64) |
| Message queues and latches | `PgMessageChannel` passes messages of any size both ways between a backend and the dynamic worker it starts, over a pair of `shm_mq` queues in a dynamic shared memory segment whose mapping is pinned for the session. Sends and receives use no-wait `shm_mq` calls between latch waits, so cancellation, `statement_timeout` and termination end them; a worker gets `Terminated` instead. `SetWorker` keeps the worker's handle so a worker that stops before attaching ends the backend's waits. A receive returns `Woken` when the latch is set and no whole message is ready. `PgLatch` sets another process's latch by PID, including workers outside the process array, and waits on its own in a backend or worker. `ExtraData` passes up to 128 bytes in `bgw_extra` ([#307](https://github.com/ankus-net/ankus/issues/307)). | Done; channel tests pass on PostgreSQL 13 through 19 (Linux x64), and full suites on 18 (Linux x64, macOS ARM64) and 17 (Windows x64) |

Order: the replication connection first, tested against the test cluster
itself, then relation writes, origins and long-lived worker transactions. The
[subscriber sample](samples/Ankus.Examples.Subscriber/) proves them together: a
background worker copies a publication's tables and streams and applies the
provider's changes, with restart after an apply error; CI run 38361916466 on
**18b64d5** passed it with the rest of the full suite on Linux x64 (PostgreSQL
18), macOS ARM64 (18) and Windows x64 (17). A benchmark compares it with
built-in logical replication (see the progress entry below). Every capability
in the table now has an API, tests and a guide, and the sample applies a remote
transaction slightly faster than the built-in subscriber.

## Implementation status

This matrix summarizes current conclusions. The complete inventory linked above
defines the full scope; family-level implementation is not API-by-API completion.

| Area | Verified implementation | Remaining work |
| --- | --- | --- |
| Errors and cancellation | Sticky query cancellation/FATAL, retained raw/memory errors, fail-fast backend access and explicit rollback recovery. Transaction-completion callback failures use a fixed-buffer emergency log path without PostgreSQL diagnostic allocation; it preserves the primary error and durable outcome. Abort-time FATAL remains FATAL while irreversible FATAL is promoted to PANIC. Primary-platform full CI passes. | Retain recovery guarantees; the version/platform matrix passes on runtime 10.0.13-ankus.1. |
| Workers and shared memory | Native signal globals, lifecycle/transaction boundaries and shared memory. Idle Wait recovers repeated real cancellation; transaction waits still abort and terminal reports remain sticky. Complete primary-platform CI passes. | The API and test mappings have no open item, and the version/platform matrix passes on runtime 10.0.13-ankus.1. |
| Functions and callbacks | Scalar/array/SETOF/TABLE, triggers/events, lifecycle, native callbacks, operators/conversions and installation-schema search paths. | None; the version/platform matrix passes on runtime 10.0.13-ankus.1. |
| Aggregates and SQL graph | Static abstract aggregate capabilities, typed Requires/Before/SupportFunction references with per-contract diagnostics at the authored value, deterministic SQL provenance and extended module magic. Empty SQL dependency anchors and exact authored CR/CRLF values pass complete native acceptance. | The inventoried contracts are mapped with no open item, and the version/platform matrix passes on runtime 10.0.13-ankus.1. |
| Generator caching | Detached equatable declaration/provider/reference models, stable declaration-header locations and cached dispatcher/C/SQL artifacts across multi-declaration body edits, unrelated member insertion and unrelated file insertion. Only selected SQL files are read, with the complete path catalog retained. Editor corrections cover 117 diagnostics, each kept only when the project still compiles. | Diagnostics are specific: each of the 515 IDs covers one condition and is reported from at most three places, with no catch-all message, and the declaration audit against pgrx 0.19.3 has no open option. |
| Values and ownership | Documented scalar, array, composite, temporal, JSON, network, geometry, custom codec and raw datum contracts. Interval equality, hashing and ordering agree with PostgreSQL while retaining exact components; complete primary-platform CI passes. | The [API](docs/contributing/evidence/pgrx-api-mapping.md), unit-test, inline-test and tooling-test mappings have no open item. Refresh version/platform evidence after each .NET servicing update; it is current for 10.0.13-ankus.1. |
| Runtime performance | Owned binary PgNumeric, direct decimal coefficient encoding, constant-time fixed-width array indexing, and a measured native guard for allowlisted pure built-ins. Sets, aggregates and triggers resolve their types and metadata once per call site, and trigger rows travel as bare cells with untouched NEW cells kept; scalar settings read their native variables; type modifiers and domains use PostgreSQL's direct coercion and `domain_check`. Catalog-miss errors require actual rollback; real-resource regressions and complete primary-platform CI pass. Persistent in-backend benchmarks provide batching, transaction modes and statistical baseline comparisons. | Guard acceptance is current on every supported major. Extend that tier only where ownership proofs and measurements justify it. Never weaken error recovery to reduce overhead. |
| Native bindings | pgrx 0.19.3 inventories over each installation's headers, PostgreSQL 19 RC1 included, and target-compiler ABI checks; typed pointers and ANKUS129 make raw caller obligations explicit. Complete current primary-platform compositions pass, with focused binding checks on all seven majors. | Audited on 2026-10-14: the declaration, header, OID and SQLSTATE catalogs match pgrx `fc91c63` and PostgreSQL's 13–19 beta 4 tags in check mode, and the version/platform matrix passes on runtime 10.0.13-ankus.1. |
| Custom scans | Native providers use the selected headers' method tables through `[PgNativeCallback]`, with child plans, parameters, mark/restore and parallel state. Managed providers implement `IPgCustomScan<TState>`; the generator registers them, chains the path hook and dispatches rows, rescans, EXPLAIN properties, ordered paths, backward reads, mark/restore and parallel scans over shared memory the provider lays out. | None; the version/platform matrix passes on runtime 10.0.13-ankus.1. |
| Development CLI | Version/project selection, installation/registration, cluster lifecycle, run/connect, test/regress/bench, property forwarding, environment selection, scriptable info, package prefixes and target export with `--target-info` builds, including Intel macOS from Apple silicon. Benchmarks are measured inside PostgreSQL and retained in named comparison groups. `install --sudo`, `test --runas` and `regress --runas` follow cargo-pgrx with real-account evidence. | Run-as cases now run on every runner; the Linux PostgreSQL 16 rerun ([38115917411](https://github.com/ankus-net/ankus/actions/runs/38115917411)) has 52 skips where it had 55. Persistent clusters already retain Windows event-log diagnostics through `PostgresServerLog`. |
| .NET templates | Version-matched ordinary extension and worker templates reuse the CLI assets and pin local tools. Optional xUnit/NUnit consumers exercise managed and named backend cases, ignore reasons, worker processes and cleanup alongside default MSTest consumers; all three list backend cases with `dotnet test --list-tests` before anything is published. Complete primary-platform CI passes. | None; the version/platform matrix passes on runtime 10.0.13-ankus.1. |
| API discoverability | Idiomatic attributed declarations, documented runtime APIs, named logging helpers and typed SPI interpolation. Compiler transport helpers are isolated in Ankus.CompilerServices and hidden from IntelliSense; complete primary-platform CI passes. `PgAssert` adds MSTest's tolerance, text and count checks. | Audited on 2026-10-14: all 29 public types in `Ankus.CompilerServices` are hidden from IntelliSense, the SQL interpolation handler being the last, and the generated API reference covers every other public type. |
| Packages and release | MIT license, Brandon Williams copyright, author/repository/project metadata, package icon and deliberate SDK/runtime boundaries. | Full release gates and supported-platform packages before publishing 0.1.0. |
| Documentation and samples | Public guides, generated API pages, pgrx migration and backend-execution guidance; current status separated from historical evidence. All 37 of pgrx's examples map to runnable samples with backend integration tests. Every guide was reviewed against the code on 2026-10-11 and corrected. | Recheck guides that change after the .NET servicing update and before release. |

The custom-type alignment review found no defect: variable-length PostgreSQL
types require at least four-byte datum alignment. Managed codec payload layout
is a separate contract, verified through copying/packed-field tests. Deriving
datum alignment from a CLR carrier or adding one/two-byte alignment would be
incorrect. See [the detailed review](docs/contributing/evidence/port-history.md#custom-datum-alignment-review).

## Current complete acceptance evidence

Primary CI runs all six modules against real published Native AOT extensions.
The latest successful primary CI source is **6d446a8**, with runtime **10.0.13-ankus.1**
built from fork commit `f97c4de`.
[CI 38533123229](https://github.com/ankus-net/ankus/actions/runs/38533123229)
passes. Each platform completed all six modules with zero failures; no primary job
timed out. The macOS and Windows jobs shared their hosts with two version matrices.
The previous primary evidence, **623a333** on fork commit `b9bc343`, and
**2ab2160** with **10.0.12-ankus.5**
([CI 38315500203](https://github.com/ankus-net/ankus/actions/runs/38315500203))
follow it in the table. The Linux job took 15m48s again after the other project's work on its
host was stopped; at **8c91b6b** that work had doubled its test step. Earlier **ankus.4** evidence,
including a complete [Intel refresh](https://github.com/ankus-net/ankus/actions/runs/37460600236)
on source **e41c687**, is retained below.

| Source | Platform / PostgreSQL | Result | Duration |
| --- | --- | --- | --- |
| [Latest primary CI 38533123229](https://github.com/ankus-net/ankus/actions/runs/38533123229), **6d446a8 / 10.0.13-ankus.1 (f97c4de)** | Linux x64 / 18 | 14,990 total; 14,938 passed; 52 platform skips; zero failures | 16m20s job |
| Same CI / revision / runtime | macOS ARM64 / 18 | 14,990 total; 14,925 passed; 65 platform skips; zero failures | 24m55s job |
| Same CI / revision / runtime | Windows x64 / 17 | 14,990 total; 14,944 passed; 46 platform skips; zero failures | 23m30s job |
| [Primary CI 38461706610](https://github.com/ankus-net/ankus/actions/runs/38461706610), **623a333 / 10.0.13-ankus.1 (b9bc343)** | Linux x64 / 18 | 14,986 total; 14,934 passed; 52 platform skips; zero failures | 16m15s job |
| Same CI / revision / runtime | macOS ARM64 / 18 | 14,986 total; 14,921 passed; 65 platform skips; zero failures | 16m12s job |
| Same CI / revision / runtime | Windows x64 / 17 | 14,986 total; 14,940 passed; 46 platform skips; zero failures | 17m50s job |
| [Primary CI 38315500203](https://github.com/ankus-net/ankus/actions/runs/38315500203), **2ab2160 / ankus.5** | Linux x64 / 18 | 14,883 total; 14,831 passed; 52 platform skips; zero failures | 13m24s test step; 15m48s job |
| Same CI / revision / runtime | macOS ARM64 / 18 | 14,883 total; 14,818 passed; 65 platform skips; zero failures | 14m11s test step; 16m15s job |
| Same CI / revision / runtime | Windows x64 / 17 | 14,883 total; 14,837 passed; 46 platform skips; zero failures | 15m29s test step; 17m42s job |
| Earlier primary CI, **8c91b6b / ankus.5** | Linux x64 / 18 | 14,862 total; 14,810 passed; 52 platform skips; zero failures | 30m49s test step under host contention; 36m07s job |
| Same CI / revision / runtime | macOS ARM64 / 18 | 14,862 total; 14,797 passed; 65 platform skips; zero failures | 14m05s test step; 16m07s job |
| Same CI / revision / runtime | Windows x64 / 17 | 14,862 total; 14,816 passed; 46 platform skips; zero failures | 15m54s test step; 18m02s job |
| Local complete suites, **07923d5 / ankus.5** | Linux x64 / each of 13.23, 14.24, 15.19, 16.15, 17.11 and 19 beta 4 | 14,861 total per major; 14,809 passed; 52 platform skips; zero failures | 26–27 minutes per major |
| Earlier primary CI, **554cbb4 / ankus.5** | Linux x64 / 18 | 14,592 total; 14,540 passed; 52 platform skips; zero failures | 16m22s test step; 19m00s job |
| Same CI / revision / runtime | macOS ARM64 / 18 | 14,592 total; 14,527 passed; 65 platform skips; zero failures | 14m07s test step; 16m08s job |
| Same CI / revision / runtime | Windows x64 / 17 | 14,592 total; 14,546 passed; 46 platform skips; zero failures | 16m00s test step; 18m26s job |
| Earlier primary CI, **e0e469a / ankus.4** | Linux x64 / 18 | 13,883 total; 13,833 passed; 50 platform skips; zero failures | 11m37s test step; 13m48s job |
| Same CI / revision / runtime | macOS ARM64 / 18 | 13,883 total; 13,821 passed; 62 platform skips; zero failures | 12m03s test step; 13m44s job |
| Same CI / revision / runtime | Windows x64 / 17 | 13,883 total; 13,847 passed; 36 platform skips; zero failures | 21m50s test step; 24m04s job |
| SQL/datetime composition, parent **e41c687 / ankus.4** | Linux x64 / 18.6 | 13,337 total; 13,289 passed; 48 platform skips; zero failures | 42m46.885s tests; 43m41.597s command |
| Function-provider composition, parent **4da0bec / ankus.4** | Linux x64 / 18.6 | 13,365 total; 13,317 passed; 48 platform skips; zero failures | 42m39.165s tests; 43m46.937s command |
| Type-provider composition, parent **97842d3 / ankus.4** | Linux x64 / 18.6 | 13,411 total; 13,363 passed; 48 platform skips; zero failures | 42m39.033s tests; 43m35.244s command |
| Transaction-completion cleanup composition, parent **de27abd / ankus.4** | Linux x64 / 18.6 | 13,409 total; 13,361 passed; 48 platform skips; zero failures | 53m42.735s tests |

Normal Release, API freshness and site checks pass. Earlier source counts,
timings, rejected attempts and superseded
results remain in the [acceptance history](docs/contributing/evidence/port-history.md#superseded-active-and-primary-acceptance-detail-before-sqldatetime-acceptance-2026-10-06).
These results establish the named combinations only; the full port is still incomplete.

The first rows below use the current runtime, `10.0.13-ankus.1`. With the primary
CI above, every supported major passes on Linux x64, macOS ARM64, Windows x64 and
Intel macOS. Fork commit `f97c4de` changed only build-time tasks, so the Intel
majors that passed on `b9bc343` ran the same runtime and compiler.

| Earlier complete evidence | Platform / PostgreSQL | Result | Duration |
| --- | --- | --- | --- |
| [Scheduled versions 38561530691](https://github.com/ankus-net/ankus/actions/runs/38561530691), **6d446a8 / 10.0.13-ankus.1 (f97c4de)** | Linux x64 / each of 13–17 and 19 beta 4 | 14,990 total per major; 14,938 passed; 52 platform skips; zero failures | 26m58s–49m57s jobs, two majors per host |
| [Platform versions 38523432351](https://github.com/ankus-net/ankus/actions/runs/38523432351), **4f20a29 / same runtime** | macOS ARM64 / each of 13, 14, 16, 17 and 19 beta (assertions enabled) | 14,990 total per major; 14,921–14,925 passed; 65–69 platform skips; zero failures | 23m22s–30m22s jobs |
| Same platform-versions run / revision / runtime | Windows x64 / each of 13–16 and 19 | 14,990 total per major; 14,944 passed; 46 platform skips; zero failures | 30m28s–59m36s jobs |
| [Platform versions 38568898790](https://github.com/ankus-net/ankus/actions/runs/38568898790) and [38568893884](https://github.com/ankus-net/ankus/actions/runs/38568893884), **badb5d0 / same runtime** | macOS ARM64 / 15; Windows x64 / 18 | 14,990 total each; 14,925 and 14,944 passed; 65 and 46 platform skips; zero failures | 32m44s and 54m51s jobs |
| [Intel run 38569108147](https://github.com/ankus-net/ankus/actions/runs/38569108147), **2b1e0ec / same runtime** | macOS x64 / 19 beta | 14,990 total; 14,925 passed; 65 platform skips; zero failures | 1h29m53s job |
| [Intel run 38465047679](https://github.com/ankus-net/ankus/actions/runs/38465047679), **87afae3 / 10.0.13-ankus.1 (b9bc343)** | macOS x64 / each of 13–18 | 14,986 total per major; 14,921 passed; 65 platform skips; zero failures | 1h24m53s–1h27m36s jobs, run in turn |
| [Intel weekly 38115991171](https://github.com/ankus-net/ankus/actions/runs/38115991171), **f220a27 / ankus.5** | macOS x64 / each of 13–18 and 19 beta | 14,654 total per major; 14,589 passed; 65 platform skips; zero failures | 1h21m36s–1h24m00s jobs, run in turn |
| [Version CI 38102793609](https://github.com/ankus-net/ankus/actions/runs/38102793609), **be3fbcd / ankus.5** | Linux x64 / each of 13–17 and 19 beta 4 | 14,512 total per major; 14,457–14,460 passed; 52–55 platform skips; zero failures | 27m31s–35m27s jobs; 1h24m for three reruns sharing one host |
| [Platform versions 38109393201](https://github.com/ankus-net/ankus/actions/runs/38109393201), **660ea5e / ankus.5** | macOS ARM64 / each of 13–17 and 19 beta 4 (assertions enabled) | 14,642 total per major; 14,573–14,577 passed; 65–69 platform skips; zero failures | 25m52s–32m09s jobs |
| Same platform-versions run / revision / runtime | Windows x64 / each of 13–16 and 18 | 14,642 total per major; 14,596 passed; 46 platform skips; zero failures | 29m47s–1h00m43s jobs |
| [Intel CI 38109391178](https://github.com/ankus-net/ankus/actions/runs/38109391178), **660ea5e / ankus.5** | macOS x64 / 18.6 | 14,642 total; 14,577 passed; 65 platform skips; zero failures; run-as cases run | 1h24m04s job |

Earlier timings, outcomes, failed checks and superseded acceptance details remain
in the [evidence archive](docs/contributing/evidence/port-history.md#acceptance-table-before-spi-flow-acceptance-2026-10-05).

## Active validation and work

- Test clusters and fixtures take `pg_hba.conf` lines, serve TLS, stop and
  start again, and choose their PostgreSQL by major or `pg_config`
  ([#309](https://github.com/ankus-net/ankus/issues/309)), which worf's pull mode
  needs for a hub and its spokes. `HostBasedAuthentication` writes its lines
  after the harness's own, which accepts the superuser from `127.0.0.1` with a
  random password; initdb stores it as a SCRAM secret with
  `--auth-host=scram-sha-256`, which also sets `password_encryption` on
  PostgreSQL 13. Server processes find the password through `PGPASSFILE`, an
  owner-only libpq password file in the data directory whose one line names
  this server's address, port and superuser, so a backend still reaches its own
  server with only a database name and a connection to another server, such as
  a spoke's subscription to a hub, is offered no password. `PGPASSWORD` stays
  cleared, so child processes inherit none.
  `PostgresTestCertificateAuthority` makes a CA, a server certificate for
  `127.0.0.1` and client certificates for named roles with
  `System.Security.Cryptography`, and writes each private key readable only by
  its owner. A cluster given one copies the server key into its
  data directory as the server's account, and `InstallClientCertificateAsync`
  does the same for a client certificate its backends use. `StopAsync` takes a
  `PostgresShutdownMode`, and `StartAsync` starts the server again on the same
  data directory and port. While the server is stopped, the cluster keeps its
  port bound without listening, so connections are refused and the operating
  system gives the port to no other cluster or outgoing connection. macOS drops
  a connection attempt that reaches a bound socket that does not listen, so
  there the bound socket connects to a private loopback peer, and a hold that
  cannot bind, as when another account's closed connections linger on the
  port, keeps trying. On Linux the restarted server binds beside the hold, and
  on macOS and Windows the cluster releases it just before `pg_ctl start`. A first start or restart that
  runs out of `StartupTimeout` throws `InvalidOperationException` with the
  server log's path and text, and only the caller's token produces
  `OperationCanceledException`. A `HostBasedAuthentication` entry that ends
  with a backslash is rejected with line breaks, because from PostgreSQL 14
  such a line continues onto the next. `PostgresMajor` and `PgConfigPath` choose one
  cluster's or fixture's installation, so a run can mix majors, and a fixture
  publishes its extension for that major. Integration tests start real servers
  and check `pg_hba_file_rules` order, that a connection no line matches fails
  with 28000 and a wrong password with 28P01, that a spoke's backend connecting
  to a hub with no password in its conninfo gets libpq's "no password supplied"
  as the superuser and as a role a `password` line accepts, that the password
  file escapes a colon in the superuser's name as libpq reads it, that a
  backend's child process inherits the password file and no password, as on
  Linux does the postmaster, that verify-full accepts `127.0.0.1` and fails for
  `localhost` in Npgsql and in a backend's libpq, that a certificate logs in as
  its role while another role's, a missing one and one from another authority
  fail, that a cluster run as another account serves TLS, connects a
  subscription with a certificate and reaches itself through its password file,
  that an immediate stop keeps committed rows through crash recovery and loses
  an open transaction, that fast and smart stops restart without recovery, that
  a stopped cluster refuses connections and fails a bind without address reuse
  on its port after each shutdown mode, keeps a listener off it except on
  macOS, and serves the same port again, that a hold whose port is taken binds
  it once it is free, that rejected logins log their FATAL error with its
  SQLSTATE, that a first start and a
  restart left waiting in archive recovery on a `restore_command` fail with the
  timeout and a server log that reaches the shutdown checkpoint when a test
  clock ends their budget, that entries
  ending in a backslash are rejected, and that clusters and a fixture on another
  major report that major's `server_version_num`. On Debian 13 x64 with SDK
  10.0.405, Clang 23 and a run-as account, the 40 cluster and selection tests
  passed with PostgreSQL 13.23, 18.7 and 19.0 from PGDG, where the TLS cases
  run, and the 36 before the review fixes also passed with an 18.7 that `ankus
  init --configure-flag=--with-ssl=openssl` built from source; the mixed-major
  cases used 14.25 beside 13.23 and 19.0 beside 18.7. With the review fixes
  reverted, all four of their tests failed on 18.7: a listener took the stopped
  port, both timeouts surfaced as `TaskCanceledException`, and a rule split by a
  trailing backslash joined the next entry and the server started. Bare
  PostgreSQL servers restarted with the hold between stop and start bound their
  port in 150 of 150 restarts on 18.7 with the hold released first, and in 150
  on 18.7 and 50 on 13.23 binding beside it. One run of the cluster tests on a
  host running three other suites had a restart fail to bind its port after the
  hold was released, which led to keeping the hold through `pg_ctl start` on
  Linux; the socket that took the port was not identified. The full suite with
  18.7 ran 15,614 tests before the password file and 15,616 with it, none
  failing (exit 0; 15,556 passed and 60 skipped with it), 15,619 after the
  review fixes, of which 15,559 passed, 60 skipped and none failed (exit 0),
  and 15,640 after the macOS fixes and the merge of #311, of which 15,580
  passed, 60 skipped and none failed (exit 0), as they did again with the
  rejected-login checks. #313's first CI run (52965343045) passed all 15,614 tests on
  Linux x64 and macOS ARM64 with 18.7 and failed one on Windows x64 with 17.12,
  where PostgreSQL reports `data_directory` with forward slashes; the restart
  test now normalizes the path. The second run (52973162399) passed all three,
  and the third (53007314535), with the password file, passed all 15,616 tests
  on each: 15,555 passed and 61 skipped on Linux x64 with 18.7, 15,540 and 76
  on macOS ARM64 with 18.7, and 15,557 and 59 on Windows x64 with 17.12, with
  CodeQL reporting no findings. The fourth (53052023533), with the review
  fixes, passed all 15,619 on Linux x64 and failed 3 on macOS ARM64 and 2 on
  Windows x64. On macOS a connection to the held port timed out, because xnu
  drops a connection attempt that reaches a bound socket that does not listen.
  On both, the log at the timeout ended at the shutdown checkpoint, because
  PostgreSQL runs `restore_command` to look for a newer timeline before it logs
  that archive recovery is starting. On macOS 15.8.1 a hold connected to a
  loopback peer refused connections, failed a bind without address reuse and
  kept `bind(0)` off its port in 60,000 binds, where the port came back 3 times
  without a hold; another account's TIME_WAIT on the port failed a bind with
  address reuse and kept `bind(0)` off it, and another account could not bind
  beside the connected hold. On Linux the new hold test's last listener failed
  in 3 of 5 runs of the cluster tests: a process keeps a copy of every socket
  between fork and exec, so a hold closed while another test starts a process
  stays bound for that moment. The same sequence failed 145 of 300 times beside
  threads starting `/bin/true` and never beside port churn alone, and the tests
  now wait for the release. The fifth (53080852215), after the merge of #311,
  passed all 15,640 on Linux x64 (15,579 passed, 61 skipped) and macOS ARM64
  (15,564 and 76) and failed one on Windows x64 with 17.12, where a rejected
  certificate login reached Npgsql as a connection reset. A backend that
  rejects a login leaves its socket for process exit to close, and on Windows
  with 17.7 and 17.12 that close reset every plain connection after its error.
  A client that waited 300 ms before reading got no bytes in 80 of 80 plain and
  TLS logins on each, a TLS client that read at once lost the error in 2 of 40
  on 17.12, and Npgsql lost it in 2 of 200 TLS logins without a client
  certificate on 17.7, while the server logged every rejection. The tests now read each
  rejected login's SQLSTATE and message from the server log on every platform
  and accept the reset only on Windows. With them the cluster and selection
  tests passed on Windows x64 with 17.12, where 38 passed and 2 skipped, and
  the authentication and smart shutdown tests passed in 6 more runs there.
  CI run 53123920671 for #314, which builds on this branch, failed one `initdb`
  on macOS ARM64 with `could not create shared memory segment: No space left on
  device`. Each postmaster and `initdb` bootstrap holds one System V segment,
  macOS allows 32 by default, and the runner held 14 that earlier runs had
  left. A start that ran out of time ended `pg_ctl` and its process tree, which
  killed the starting postmaster before it could remove its segment, so each
  run of the two timeout tests left two behind. A canceled start now ends
  `pg_ctl` alone, and a stop or disposal shuts the server down. Both timeout
  tests read the postmaster and its segment from `postmaster.pid` while the
  server waits in recovery, and after disposal check that the postmaster has
  exited, that `ipcs -m` no longer lists the segment on Linux and macOS, and
  that the log ends with `database system is shut down`, which a killed
  postmaster never writes. Without the change both failed on the remaining
  segment on Linux x64 and macOS x64 (15.8.1, MacPorts) with 18.7 and on the
  missing shutdown line on Windows x64 with 17.12. With it the cluster, restart
  and port handoff tests passed on all three, 37 of 38 with the run-as case
  skipped, and left no segment. The full suite with 18.7 on Debian 13 x64 then
  ran 15,640 tests, of which 15,580 passed, 60 skipped and none failed (exit 0),
  and left no segment. Review then found that a start canceled before the
  server had written `postmaster.pid` left that server running: the stop or
  disposal after it found no server through `pg_ctl status`, which reads that
  file, and deleted the data directory while the server started. A canceled
  start now ends `pg_ctl` only once `postmaster.pid` names a postmaster that
  started no more than two seconds before `pg_ctl` did, as `pg_ctl` itself
  checks, and that differs from the file read before the start, or once
  `pg_ctl` has exited. Two tests hold a first start and a restart in an
  `include` of a FIFO, or of a named pipe on Windows, cancel them there, and
  check that the start waits, then throws `OperationCanceledException`, and
  that the postmaster exits without leaving a segment and logs its shutdown.
  Without the change both failed on Linux x64, Windows x64 and macOS x64,
  where the start returned at once. With 18.7, restarts canceled after 0 to
  200 ms left a running postmaster and a data directory that disposal could
  not delete in 8 of 28 on Windows x64, all canceled between 30 and 100 ms.
  Two more left a suspended `cmd.exe`, which `pg_ctl` creates suspended and
  had not resumed when it was ended, and which kept the test host's output
  open. On Linux x64, where the server writes the file
  within 10 ms, restarts canceled after 1 to 12 ms left the directory in 4 of
  33, between 2 and 5 ms. On macOS x64, restarts canceled after 56 to 74 ms
  left it in 1 of 45, at 58 ms. With the change none of 28 restarts on Windows
  x64, 42 on Linux x64 and 83 on macOS x64 left anything. The restart and port
  handoff tests, 20 with their data rows, passed with 13.23, 14.25, 15.20,
  16.16, 17.12, 18.7 and 19.0 on Linux x64, Windows x64 and macOS x64.
  The full suite with 18.7 on Debian 13 x64 then ran 15,642 tests, of which
  15,582 passed, 60 skipped and none failed (exit 0), and left no segment.
  Review then found that a start whose `StartupTimeout` passed while the server
  was held still returned before `postmaster.pid` existed. `pg_ctl` had the
  same timeout and exited a second or two after the start's own, and the held
  postmaster went on running where no stop could find it. PostgreSQL 13 to 19
  all write `postmaster.pid` before they create shared memory. `pg_ctl` now
  waits for `StartupTimeout` plus `ShutdownTimeout` plus 30 seconds, and the
  start waits up to `ShutdownTimeout` for the file. If it is still missing, on
  Linux and macOS the start sends `SIGSTOP` to `pg_ctl` and the processes under
  it, waits until they have stopped and checks for the file again, then kills
  them if it is still missing, or continues them for a stop or disposal if the
  server wrote it in between. On Windows, where shared memory goes with its
  last process, the start ends `pg_ctl`'s process tree. Four tests hold a
  first start and a restart past a 15 second `StartupTimeout`, releasing the
  server in two of them and never in the other two, and the first start that
  is never released also runs as another account. Each checks that the start
  throws the startup timeout and that no postmaster or segment remains.
  Without the change all four failed with 18.7 on Linux x64 and Windows x64.
  The start returned once `pg_ctl`'s own 15 seconds ran out, and the
  never-released postmasters were still running. With it the restart and port
  handoff tests and the run-as cluster test passed with 13.23, 14.25, 15.20,
  16.16, 17.12, 18.7 and 19.0 on Linux x64 (Debian 13), 26 each with the
  run-as cases, and the restart and port handoff tests passed with the same
  versions on Windows x64, 24 of 25 each with the run-as case skipped. The full
  suite with 18.7 on Debian 13 x64 then ran 15,647 tests, of which 15,587
  passed, 60 skipped and none failed (exit 0), and left no segment. CI run
  53210834549 then hung in the macOS ARM64 job until its timeout. On macOS,
  `waitid` reports a stopped child as waitable even when asked only for
  children that have exited, and .NET 10 then checks that child again and
  again and reaps no other. Once the start stopped `pg_ctl`, which the test
  host had started, every process the host ran after it waited forever. The
  restart tests reproduced it on macOS x64 (15.8.1) with 18.7 in
  `FirstStartsWhoseServerNeverWritesThePidFileEndIt`: `pg_ctl` and its
  postmaster stayed stopped, the host's signal thread spun in that check, and
  its exited children were never reaped. The start now stops only the
  processes below `pg_ctl`, once `pg_ctl` has started the postmaster, and
  `pg_ctl` exits when it sees a killed server exit. The process table reads,
  signals and `sudo` commands on that path and the wait for `pg_ctl` to exit
  each fail after a limit, and so do the restart tests' waits for a start to
  finish. Five tests check the lookup against a shell that stands in for
  `pg_ctl`. It lists the shell's process and leaves out the shell, directly
  and under `sudo`, waits until the shell starts a process, lists nothing once
  the shell exits, and fails once its limit passes. The restart tests and these
  five passed on Linux x64 with 18.7, 17 of 19 with the run-as cases skipped,
  and the full suite with 18.7 on Debian 13 x64 ran 15,652 tests, of which
  15,592 passed, 60 skipped and none failed (exit 0). The TLS
  cases report inconclusive on servers without OpenSSL, which `ankus init`
  source builds on Linux and macOS are unless given
  `--configure-flag=--with-ssl=openssl`.
  A first start canceled or out of time while `initdb` runs now lets `initdb`
  finish within `ShutdownTimeout`, because the single-user `postgres` it runs
  keeps its System V segment unless it exits on its own. Past that the start
  kills the processes below `initdb` until it exits and removes their
  segments, and on Windows it ends `initdb`'s process tree; `RunAs` starts do
  the same through `sudo`. `WalDirectory` passes `--waldir` to `initdb`, and
  `PostgresTestVolume` gives tests a small file system: a disk image on macOS,
  a `tmpfs` through `sudo -n mount` on Linux, a virtual disk on Windows, or a
  leased volume from `ANKUS_TEST_VOLUMES` on runners without root. The initdb
  tests hold `initdb` on a `COPY` from a FIFO, or a named pipe on Windows, at
  the end of a copied `system_views.sql`, and the WAL tests fill the volume
  until the server stops and check that it recovers once space returns. A
  sweep outside the repository then canceled and timed out each process the
  harness starts at random moments and checked for processes, segments and
  directories left behind. A canceled `pg_basebackup` run as another account,
  for a backup or a new standby, hung in 11 of 505 iterations with 18.7 and
  13.23 on Linux x64: the WAL streamer that `--wal-method=stream` forks
  between the process table read and the kill outlived it under init, holding
  the output open and its walsender busy.
  Cancellation now stops the tool's descendants with `SIGSTOP`, reads the
  table again until every process it lists has stopped, and then kills them.
  A tool whose descendants it ends runs under a shell that stays its parent,
  because `sudo` stops itself when its child stops and a stopped child of the
  test host stalls .NET on macOS. `CanceledCommandsEndWhatTheyStartMeanwhile`
  cancels a shell that starts a process every millisecond, and before the
  change it timed out after 30 seconds as another account with 18.7 on Linux
  x64. A password file whose write is canceled once it exists is now deleted.
  On Windows `initdb` starts a restricted copy of itself, PostgreSQL 13.23's
  single-user `postgres` waited on its own buffer lock while exiting once its
  data directory was deleted under it, and `DriveInfo` reports the host
  drive's space for a folder-mounted VHD, so the tests find the outer
  `initdb`, let a held start finish before deleting its directory, and read
  the volume's space from `Win32_Volume`. On macOS `ps -o comm` cuts paths to
  16 characters, so the tests read `ucomm`. Directories that a server run as
  another account reads are made beneath `/tmp` on macOS, because the
  per-user temporary directory there admits only its owner, and the disk image
  is attached with ownership honored, which an account's own attach otherwise
  ignores. A mount that failed deleted its mount point twice, and the second
  delete's exception hid the mount's error. The WAL cases now report
  inconclusive with that error where the host can neither create a volume nor
  lease one, as in an unprivileged container, and CI warns there. The cluster, account, process tree
  and installation tests then passed with 13.23, 14.25, 15.20, 16.16, 17.12,
  18.7 and 19.0 on Linux x64 (Debian 13), 69 of 69 each with the run-as cases.
  After the macOS and volume changes they passed 69 of 69 with 18.7 on Linux
  x64 with leased volumes, 69 of 69 with 18.7 on macOS 15.8.1 x64, the two
  mixed-major cases beside 19.0 in a second run, and 51 of 69 with 17.12 on
  Windows 11 x64, where the 18 run-as and Unix process cases skip. In an
  unprivileged Debian 13 container the five WAL cases reported inconclusive
  with the mount's error. The sweep, run on #317's branch, which adds
  restores, upgrades and checkpoints, then left nothing behind in 300
  iterations each with 14.25 and 18.7 on Linux x64, 18.7 on macOS x64 and
  17.12 on Windows x64.

- Test clusters restore base backups and copies, start streaming standbys and
  upgrade with `pg_upgrade` ([#314](https://github.com/ankus-net/ankus/issues/314)),
  which worf's pull mode needs for restore, failover and upgrade tests.
  `CreateBaseBackupAsync` runs the installation's own `pg_basebackup` with
  streamed WAL and a fast checkpoint as the server's account, and
  `CopyDataDirectoryAsync` copies a stopped cluster's data directory and rejects
  links. `PostgresTestBackup.StartClusterAsync` copies the backup again, so one
  backup starts several clusters, each with its own data, socket and log
  directories and password file and the source's settings, users, `pg_hba.conf`
  lines and TLS files. Given a stopped source's port, the new cluster takes over
  the source's hold on it, and the source starts again after the new cluster is
  disposed. Crash recovery writes no signal file, archive recovery writes
  `recovery.signal` and standby recovery `standby.signal` with
  `primary_conninfo`. `ArchiveWal` sets an `archive_command` that copies into a
  directory beside the data directory, and restores read it through
  `restore_command`; without an archive, archive recovery gets one that finds
  nothing. Targets cover `immediate`, restore points, WAL locations, times and
  transaction IDs, with `recovery_target_inclusive`, a timeline and the pause,
  promote and shutdown actions. The start waits for paused replay, for the end
  of recovery, or for the postmaster's `shutdown at recovery target`, after
  which the cluster is stopped and holds its port. A target in crash recovery
  is rejected, because PostgreSQL ignores it there. The copy drops the recovery
  lines its `postgresql.auto.conf` inherited, because PostgreSQL 13 to 19
  reject a second kind of recovery target even when it is empty.
  `StartStandbyAsync` takes a base backup, with `--create-slot --slot` when
  given `SlotName`, writes `primary_conninfo` for the primary's address, port,
  superuser and password, `primary_slot_name` and the archive's
  `restore_command`, and waits until `pg_stat_wal_receiver` streams.
  `FailoverSlots` adds the database to `primary_conninfo` and sets
  `sync_replication_slots` and `hot_standby_feedback` on PostgreSQL 17 and
  later, and throws `NotSupportedException` before 17. `PromoteAsync` runs
  `pg_ctl promote -w`. `CheckUpgradeAsync` and `UpgradeAsync` run the target
  installation's `pg_upgrade`, chosen by installation, major or `pg_config`, on
  a stopped cluster. The new cluster gets the harness's settings, password and
  TLS files and the original's data checksum setting from `pg_controldata`,
  because `initdb` enables checksums by default from PostgreSQL 18 and
  `pg_upgrade` requires them to match. On Unix `pg_upgrade` reaches both servers
  through a private socket directory, so a `local` line that trusts the
  superuser leads the original's `pg_hba.conf` while it runs; on Windows it
  connects to `127.0.0.1` with a password file in its working directory. The
  report holds the tool's output and the files it wrote, which 13 and 14 put in
  the working directory and 15 and later in `pg_upgrade_output.d`, and a failed
  upgrade throws with that report and removes the new data directory. The
  upgraded cluster takes the original's port, and the original, which copy mode
  leaves intact, starts again after the upgraded cluster is disposed.
  `PostgresExtensionTest.CheckUpgradeAsync` and `UpgradeAsync` publish the
  extension for the target first. PostgreSQL 14.25, 15.20, 16.16, 17.12, 18.7
  and 19 record an attribute version in each column's options, `pg_attver`, and
  earlier minor releases reject it, so `pg_upgrade` from those releases to an
  earlier minor release of a newer major fails while restoring the schema after
  `--check` passed; it showed here as 17.12 to 18.6 on Windows and 14.25 to
  15.19 on Linux. The cross-major tests pass over such pairs, the test helpers
  take `PG13_PG_CONFIG` to `PG19_PG_CONFIG` ahead of discovery, and CI names
  the Windows and macOS ARM64 runners' current minor releases that way.
  `ankus init` now reads those variables when it runs, because its help
  printed a set variable's value beside the variable's name.
  Upgrading an extension from 15 to 16 on macOS failed `pg_upgrade`'s library
  check, because the control file's `module_pathname` named the `.so` library
  and PostgreSQL 16 loads `.dylib` libraries on macOS. Generated control files now omit
  the suffix, as cargo-pgrx's do, and PostgreSQL appends the platform's suffix
  when it loads the library; an authored `module_pathname` may still name the
  file with its suffix.
  The backup, standby, upgrade and restart classes, 26 tests that include an
  upgrade between neighboring majors, passed with exit code 0 on Linux x64
  (Debian 13.7 PGDG packages with OpenSSL and a second account for the RunAs
  cases) and on Windows x64 (EDB binaries, where the 2 RunAs cases skip) with
  13.23, 14.25, 15.20, 16.16, 17.12, 18.7 and 19.0, and on macOS x64 (macOS
  15.8.1, MacPorts 13 to 18 with OpenSSL and a 19.0 source build) with 13.23,
  14.25, 16.16, 17.12, 18.7 and 19.0. On macOS, 15.20 failed the fixture
  upgrade to 16.16 on the module path; with the change above it passed those
  26 tests and the custom and versioned library name samples.
  Given 18.6 for PostgreSQL 18, the 17.12 run passed over that pair and
  upgraded from 16.16 instead. A Debian full suite with 18.7 ran 15,664 tests,
  and its only failures were two checks that compared `probin` with the
  suffixed filename. The first CI run (53110689357) failed those two on every
  platform, the `init` help check on macOS and Windows, and on macOS the major
  selection tests, which found PostgreSQL 19 through `PG19_PG_CONFIG` and then
  asked discovery for it; those tests choose their other major by discovery
  again. CI run 53117819811 on 8bfae8db passed all 15,664 tests on each
  platform: 15,603 passed and 61 skipped on Linux x64 with 18.7 and on Windows
  x64 with 17.12, and 15,588 and 76 on macOS ARM64 with 18.7, with the RunAs
  cases running on Linux and macOS. CodeQL reported no findings.
  The next macOS ARM64 run (53123920671 on 3bdaaa1e) failed one `initdb` on
  System V shared memory that #313's startup timeout tests had left on the
  runner, which #313's entry above covers. The leftover segments were removed
  from the runner and the validation machines. CI run 53130635325 on 1634e824,
  with a copy of that fix, passed all 15,664 tests on each platform, with the
  same passed and skipped counts as above, and left no segment on the macOS
  ARM64 runner. CodeQL reported no findings.
  Review then found that an upgrade or check ended by its `Timeout` or the
  caller's token could leave a server running. `pg_upgrade` starts each server
  with `pg_ctl`, which exits once the server is ready, so the postmaster left
  `pg_upgrade`'s process tree and killing the tree missed it. The new cluster's
  disposal then deleted the data directory under its server, and the
  original's server kept running on `pg_upgrade`'s port. Cancellation now
  sends `pg_upgrade` `SIGSTOP` on Linux and macOS, so it starts nothing more
  and stays the parent of what it started, and on Windows ends `pg_upgrade`
  alone through a handle that keeps its descendants findable. On Unix its
  standard input is a copy of its output, so each tool it starts holds the
  output open until it exits, while `pg_ctl` gives the server `/dev/null`. On
  Windows the servers inherit the output too. Until the tools it started have
  exited, or on Windows until the output closes, any server that
  `postmaster.pid` names in either data directory is stopped, which also ends
  a tool that was using it and the `pg_ctl` that was starting it. As in #313's
  starts, `pg_ctl` within `pg_upgrade` also gave up after `PGCTLTIMEOUT`, which
  was the cluster's `StartupTimeout`, and left a server that had not yet
  written `postmaster.pid` where no stop could find it. `PGCTLTIMEOUT` is now
  the upgrade's `Timeout` plus `ShutdownTimeout` plus 30 seconds, and a server
  still without the file `ShutdownTimeout` after the cancellation is ended
  with its `pg_ctl`. On Linux and macOS that follows the same stop and second
  check as a start, and on Windows it ends `pg_upgrade`'s process tree.
  One test ends `UpgradeAsync` and `CheckUpgradeAsync` with the caller's token
  and with `Timeout` while the original's server or the new one is held before
  `postmaster.pid` by an `include` of a FIFO or named pipe and released 17
  seconds later, past a 15 second `StartupTimeout`, or is running with
  `pg_upgrade`'s first connection held in `post_auth_delay`. Another never
  releases the held server, in both methods, for both servers, with the token
  and with `Timeout`, and once as another account. Each checks that the
  upgrade waits while the server is held, that the postmaster exits within two
  seconds of the upgrade returning and leaves no segment, that the original
  has no `postmaster.pid` and nothing is left beside it, and that it starts
  again on its own port with its rows. A postmaster whose data directory was
  deleted under it ran for about 15 seconds on Linux before a write there
  failed, and then exited and removed its segment, so only the time tells that
  nothing stopped it. Before cancellation stopped those servers, all 8 cases
  of the first test failed with 18.7 on Linux x64 and macOS x64: the four
  starting cases returned at once, and the four running ones left the
  postmaster running, on macOS two of them in deleted data directories after
  the test run had ended. On Windows x64 the starting cases failed the same
  way, and the running ones had not returned 17 minutes later, because the
  servers, one of them in a deleted data directory, held `pg_upgrade`'s output
  open. With that change but the old `PGCTLTIMEOUT`, all eight held cases
  failed with 18.7 on Linux x64, returning once `pg_ctl`'s 15 seconds ran out
  while the server was still held. With both changes the upgrade, restart,
  port handoff and run-as cluster tests passed with 13.23, 14.25, 15.20,
  16.16, 17.12, 18.7 and 19.0 on Linux x64 (Debian 13), 46 each with the
  run-as cases. #313's macOS fix then showed that stopping a child of the test
  host stalls .NET 10 on macOS, and `pg_upgrade` was the host's or `sudo`'s
  child. It now runs under a shell that stays its parent, so stopping it
  leaves every process that the host or `sudo` started running, and the end
  of a canceled upgrade and the tests' wait for it fail after a limit.
  A cluster whose log #313's `WalDirectoryBase` keeps apart carries it through
  each copy. A base backup or copy holds the log in its own `pg_wal`, and a
  cluster started from one, a standby or an upgraded cluster moves it to its
  own directory beneath that base and links `pg_wal` there, with a junction on
  Windows. Disposal deletes the directory. An upgrade canceled or out of time
  while the new cluster's `initdb` is held lets `initdb` finish first, as a
  first start does. On Linux, `CheckpointAsync` saves a `Checkpointable`
  server's processes and memory with CRIU, along with a copy of the data
  directory and log from the same moment, and `RevertAsync` restores them
  under the same postmaster start and closes the connections made before it;
  macOS and Windows throw `PlatformNotSupportedException`. The server runs in
  an IPC namespace that root creates through `sudo -n unshare --ipc`, with
  `dynamic_shared_memory_type = sysv`, so the checkpoint holds all of its
  shared memory. CRIU dumps with `--leave-running --tcp-close`, and a revert
  kills every process in the namespace, puts the copied files back and
  restores the processes detached. The tests check the postmaster's start
  time, that rows and WAL written after the checkpoint are gone, that the
  server takes new work, and that a checkpoint or revert canceled or out of
  time while an action script holds CRIU on a FIFO, or never released, leaves
  no process, segment or file. The kernel reuses IPC namespace numbers and a
  restore keeps process IDs, so the tests tell processes apart by ID and start
  time. The dedicated runners that take CI's Linux test job allow their
  account only the commands these cases run as root. The cases and CI ask
  `criu check` whether CRIU can run, because root in an unprivileged
  container runs `criu` but lacks kernel access that `criu check` tests, such
  as writing `ns_last_pid`, and its dumps failed there. So the versions
  workflow's container runner reports them inconclusive with a warning. The
  restore and upgrade WAL cases use a 256 MB volume, since they keep two
  servers' logs of at least two 16 MB segments each and a 64 MB disk image on
  macOS has 62.5 MB free. The #313 sweep also left empty `.archive`
  directories in 2 of 358 iterations with 18.7 on Linux x64, where another
  account's `mkdir` made the directory and was canceled before it returned. A
  WAL archive and an upgrade's work directory are now deleted when their
  creation fails, and `CanceledArchiveCreationsDeleteTheDirectory` failed
  without the change. The cluster, account, process tree and installation
  tests, with the checkpoint cases run as root through CRIU 4.1.1, then passed
  with 13.23, 14.25, 15.20, 16.16, 17.12, 18.7 and 19.0 on Linux x64
  (Debian 13), 129 of 130 each with the platform case skipped. After the
  macOS, volume and CRIU probe changes they passed 130 of 131 with 18.7 on
  Linux x64 with leased volumes and the platform case skipped, 113 of 131 with
  18.7 on macOS 15.8.1 x64, where the 18 checkpoint cases skip, and 87 of 131
  with 17.12 on Windows 11 x64, where the 44 run-as, Unix process and
  checkpoint cases skip. In an unprivileged Debian 13 container the checkpoint
  and WAL cases reported inconclusive. The sweep then canceled and timed out
  every process the harness starts, with pg_basebackup, pg_upgrade, CRIU and
  the commands run through sudo among them, and left no process, shared
  memory segment or directory behind in 300 iterations each with 14.25 and
  18.7 on Linux x64, checkpoints and reverts included, 18.7 on macOS 15.8.1
  x64 and 17.12 on Windows 11 x64. Run as a CI runner's account under the
  documented rule, the checkpoint and WAL cases passed 28 of 29 with 18.7 on
  Linux x64, the platform case skipped.

- `PgFileSystem.GetSpace` reads the total, free and available bytes of the file
  system that holds a path, and `GetWalDirectory` resolves the data directory's
  `pg_wal` ([#315](https://github.com/ankus-net/ankus/issues/315)), for worf's
  pull mode, where a hub watches the disk that holds its WAL while a spoke is
  offline for days. Both follow symbolic links, junctions and mount points to
  the directory itself. Linux reads `statvfs` in `f_frsize` units, as df does.
  macOS reads `statfs`, because its `statvfs` casts 64-bit block counts to a
  32-bit `fsblkcnt_t`, which a volume over 16 TiB of 4 KiB blocks exceeds.
  Windows opens the path, takes the volume from
  `GetFinalPathNameByHandleW(VOLUME_NAME_GUID)` and reads it with
  `GetDiskFreeSpaceExW`, or reads a network share's directory; `DriveInfo`
  would report the drive letter's disk for a junction or folder mount.
  PostgreSQL 13 to 19 all open WAL as `pg_wal` under the absolute `DataDir`,
  which `initdb -X` makes a symbolic link, or a junction on Windows, so
  `GetWalDirectory` resolves `DataDir/pg_wal` with `realpath` or the final path,
  which names a volume mounted only at a folder by that folder. The work runs in
  the memory bridge as operation 53 with `malloc` only and no PostgreSQL call
  that can raise. A failure returns a status and errno or `GetLastError`, and
  managed code raises `DirectoryNotFoundException`,
  `UnauthorizedAccessException`, `PathTooLongException` or `IOException`, as
  .NET maps the same errors, with the path and the system's message.
  `PgFileSystemTests` check the request encoding, block scaling, sizes past
  `long.MaxValue`, buffer growth, invalid UTF-8 and every status against a
  scripted bridge. `FileSystemSpaceTests` compare a backend's numbers with
  `df -P -B1` on Linux, df and `DriveInfo` on macOS, where df's used column
  counts only an APFS volume's own blocks, and `fsutil volume diskfree` on
  Windows, read just before and after, within 1/64 of the file system and at
  most 1 GiB, since other jobs write to the same disks. They cover the data
  directory, a file and a relative path; a symbolic link to `/dev/shm` on Linux
  and `/dev` on macOS, and a junction and a symbolic link to another volume on
  Windows; a folder mount, which is `/dev/shm` on Linux, a disk image attached
  at a folder on macOS and another volume's GUID path mounted in a folder on
  Windows, as `mountvol` writes it without the mount manager's record, which
  needs an administrator; missing paths, a link loop and an unsearchable
  directory; and an uncaught failure, after which the session carries on.
  Clusters with `pg_wal` moved and linked as `initdb -X` does, to `/dev/shm`, a
  disk image, another Windows volume and a directory under a Windows folder
  mount, report that directory and its disk, and PostgreSQL's next segment
  appears there. In an elevated Windows process, a virtual disk mounted only at
  a folder is read and holds a cluster's WAL as well. The worker connection
  test checks that a worker reads its WAL disk before it connects, resolves the
  same directory as its backend and raises `DirectoryNotFoundException` for a
  missing path. PostgreSQL reads a junction into `MAX_PATH` wide characters,
  and `mklink /J` stores the target a second time as its display name, so a
  server whose `pg_wal` was an `mklink` junction to a target of about 130
  characters stopped with "could not get junction"; `initdb` stores no display
  name, as PowerShell's junctions do, and the tests make `pg_wal` that way.
  Windows CI runs as a service account that may not create symbolic links or
  attach virtual disks, and mounting a Linux tmpfs needs root, which neither CI
  nor the LXC validation host has, so CI checks junctions, GUID folder mounts,
  disk images and `/dev/shm`. By hand, a cluster that `initdb -X` put on a 64 MB
  tmpfs mounted at a folder (Linux x64, PostgreSQL 18.7) and one it put on a
  256 MB virtual disk mounted only at a folder (Windows x64, PostgreSQL 19.0)
  reported their WAL directories, and numbers equal to df's and fsutil's.
  HFS+ stores names decomposed, so `realpath` returns a disk image's `é` as `e`
  and a combining accent, and the macOS check compares composed forms. The
  CI account NETWORK SERVICE has an elevated token without being an
  administrator, so the virtual disk test checks membership of Administrators,
  and its temporary directory is on the checkout's volume, so the tests find
  another volume in the account's local application data.
  On Linux x64 with PostgreSQL 13.23, 14.25, 15.20, 16.16, 17.12, 18.7 and
  19.0, `FileSystemSpaceTests` passed all 6 that run on Linux, and the worker
  connection test passed on 18.7; on an LXC host whose root is a ZFS dataset,
  with PostgreSQL 18.6, both passed as well. On Windows x64 in an elevated
  process with PostgreSQL 13.23, 17.12, 18.7 and 19.0, all 8 passed, and
  `PgFileSystemTests` passed 17 of 17 on Linux and Windows. #316's CI
  (53104915227) ran all 15,647 tests on Linux x64 and macOS ARM64 with
  PostgreSQL 18 and Windows x64 with 17, with none failed; on Windows only the
  virtual disk test was skipped. CodeQL on the branch, with the generated C
  (53092622613), reported no findings.

- In-backend connections send data, bind parameters and bound every wait
  ([#306](https://github.com/ankus-net/ankus/issues/306)). `walrcv_*` calls wait
  without a deadline, and a stopping worker stayed in them, so
  `PgReplicationConnection` now drives the libpq that `libpqwalreceiver` loads
  in nonblocking mode, with each version's `libpqrcv_connect` keys, connection
  string checks (the 16+ syntax check and the proxy option safelist of patched
  minors), settings, secure search path and notice handling. `Connect` splits
  the host list as libpq does, looks up each host name when its turn comes,
  after a check for interrupts and a stop, and gives each address its own
  `connect_timeout`. It follows `PQconnectPoll`: a failed or timed-out connect
  goes on to the next address, SQLSTATE `57P03` (from libpq 14) or a
  `target_session_attrs` mismatch to the next host, and a rejected login ends
  the connect. Each attempt names one address and a sentinel host with port 0,
  which libpq reaches, and rejects without a connection, only when it would go
  on. A host name lookup blocks, as in libpq, and `hostaddr` avoids it.
  `Execute`, `Query`, `QueryBinary`, `StartCopy`, `Send`, `EndCopy` and
  `EndStreaming` take a timeout, and every wait watches the socket and latch, so
  a cancel or `statement_timeout` raises its error and a worker asked to stop
  gets `OperationCanceledException`; a timeout throws `TimeoutException`, and
  both close the connection. `Receive` returns `TimedOut` with the connection
  open, also after a copy's data has ended while the command's result is still
  due, which the next `Receive` picks up, and `TimeSpan.Zero` never waits. When
  a server's error ended a stream that way, `EndStreaming` or `Send` waits for
  the rest of the result and throws the first error as `PgRemoteException` with
  the connection open. A command's result waits in the connection while the next
  one arrives, so an error raised in that wait leaves it for the close to free.
  `PgReplicationParameter` carries text or binary bind parameters with type
  OIDs, `QueryBinary` returns binary values as bytes, `StartCopy` accepts
  `COPY ... FROM STDIN`, and `EndCopy` returns the command tag.
  `PgRemoteException` carries the server's detail, hint and context, and its
  SQLSTATE now on PostgreSQL 13 too. A worker between transactions recovers from
  a cancel during a call and can connect again. Backend tests round-trip text,
  binary, bytea and NULL parameters and binary results, refuse parameters on a
  replication connection, check every remote error field, copy rows in with a
  rejected row's error and context, time out commands, queries and a send to a
  server that stopped reading, end command, query and send waits with a cancel
  or a statement timeout, connect to a loopback listener that drops connection
  requests (a full listen queue on Linux and macOS, conditional accept on
  Windows) alone and first in a host list, refuse an invalid timeout and an
  option outside the safelist, and terminate a background worker during its
  connect, command, query, send and end of copy, checking that it exits cleanly
  without a restart; a canceled worker reconnects and records its query. A fake
  server on loopback rejects a login first in a host list, which ends the
  connect there; fails `target_session_attrs=read-write` before an unresolvable
  host and a rejecting one, whose messages then arrive in host order; answers
  `57P03` on every address of `localhost`, with one connection made; and holds
  back a copy's CommandComplete and ReadyForQuery, where `Receive` with no
  timeout and with one second returns `TimedOut` and the next call gets `Ended`;
  and fails a stream with an error while it holds back ReadyForQuery, where
  `EndStreaming` and `Send` after a `Receive` that timed out or woke throw the
  server's error, also when a second error follows, and the connection runs
  commands again. Commands and queries canceled, timed out or ended by
  `statement_timeout` after their first result leave the session and a new
  connection working, and on Linux 16 of them grow glibc's allocated bytes by
  less than four results. Unit tests cover the parameter block and timeout
  conversion. Before these fixes the full suite passed in CI at 7308f86 on Linux
  x64 and macOS ARM64 with PostgreSQL 18.7 and on Windows x64 with 17.12, 15,623
  tests across the six test projects in each job with none failed. At b272b35
  each job ran 15,635 tests; macOS passed, and on Linux and Windows `Receive`
  with one second returned `Woken` after 155 and 632 ms. Another test had
  dropped a database on the shared cluster, and from PostgreSQL 15
  `DROP DATABASE` waits on a process signal barrier that sets every backend's
  latch: on a Debian Linux x64 host it woke a waiting `Receive` with 18.7, where
  `CREATE DATABASE` and `SELECT 1` did not, and it did not with 13.23. The test
  now receives again after a wake. The full suite passes on that host with 18.7
  (15,640 tests, none failed, 60 skipped), where every server loads libpq 19,
  and there the connection tests before the second-error test, the subscriber
  sample, the replication benchmark and the worker cancellation tests pass with
  13.23, 14.25, 15.20, 16.16, 17.12 and 19.0. The 48 connection tests pass
  locally on Linux x64 with 13.23, 14.25, 15.20, 16.16, 17.12, 18.7 and 19.0,
  each with its own release's libpq, and on Windows x64 with 13.23, 17.12 and
  19.0, where the memory test is Linux only. On the Debian host the bridge from
  7308f86 fails six of the new tests: the rejected login connects through the
  next host, the lookup's message comes before the first host's, both addresses
  of `localhost` get a connection, `Receive` with one second throws
  `TimeoutException`, `Receive` with no timeout waits 30 seconds for the held
  result and returns `Ended`, and 16 ended commands grow glibc's allocated bytes
  by 16.8 MB. The bridge from b272b35 fails the four stream error tests with one
  error, where `EndStreaming` and `Send` report "no COPY in progress" and close
  the connection, and without its first-error rule the current bridge reports
  the second error as "unexpected result after CommandComplete" and closes the
  connection. The generated C compiles with Clang and MSVC against the 13.23,
  14.25, 15.20, 16.16, 17.12, 18.7 and 19.0 headers, with MSVC against 17.11 and
  18.6, and with GCC in the allocator fault fixture, which rejected the first
  per-host lookup for a variable `longjmp` could clobber; CodeQL reported no C
  or C# findings at 7308f86 and no C# findings at b272b35.

- `PgRole` finds roles and checks what a given role may do
  ([#308](https://github.com/ankus-net/ankus/issues/308)), for worf's pull mode,
  where a hub's `SECURITY DEFINER` functions identify a spoke by its session
  user and the apply worker checks the spoke's rights on each change.
  `SessionUser` and `CurrentUser` match `session_user` and `current_user`, and
  `Find` takes an exact name or an OID. `IsMemberOf`, `HasPrivilegesOf` and
  `CanSetRole` call `is_member_of_role`, `has_privs_of_role` and, from
  PostgreSQL 16, `member_can_set_role`; earlier versions let every member set a
  role, so `CanSetRole` calls `is_member_of_role` there. `HasTablePrivilege`
  and `HasColumnPrivilege`, by name or zero-based ordinal, check as
  `has_table_privilege` and `has_column_privilege` do, through the `_ext`
  checks that report a missing object from PostgreSQL 14 and through a lookup
  just before each check on 13. `IsRowLevelSecurityActive` calls
  `check_enable_rls` without raising for `row_security = off`. The checks run
  in the memory bridge under `PG_TRY` with no subtransaction. A missing role,
  relation or column, a call outside a transaction, a process with no user and
  `MAINTAIN` before 17 return a status, and managed code raises `42704`,
  `42P01`, `42703`, `25000`, `55000` or `0A000`, which the caller can catch and
  continue. Names pass through a scratch context reset on each call.
  `RoleTests` compare every answer with `pg_has_role`, `has_table_privilege`,
  `has_column_privilege` and `row_security_active`, and with fixed
  expectations: grants, revokes, `PUBLIC`, owners, superusers,
  `pg_read_all_data`, `pg_write_all_data` and `MAINTAIN` on tables, views,
  sequences and `pg_class`; `INHERIT`, `NOINHERIT` and two-level chains, and
  PostgreSQL 16's per-grant `INHERIT` and `SET` options; column grants by name
  and ordinal, system and dropped columns; a `SECURITY DEFINER` function under
  `SET ROLE` and `SET SESSION AUTHORIZATION`, which sees the caller as the
  session user and refuses `SET ROLE` with `42501`; row-level security with
  `BYPASSRLS`, membership of a `BYPASSRLS` role, ownership, membership of the
  owner, `FORCE` and `row_security = off`; every missing-object error caught in
  the same call and raised to the client; a commit callback with no
  transaction. A DEBUG5 run of 700 checks reports no `StartSubTransaction`, and
  140,000 checks leave the backend's used memory within 64 KB.
  `PgRoleTests` check the request encoding, argument validation and status
  errors against a scripted bridge, and the worker connection test checks that
  a worker raises `55000` before it connects and reports its role as both users
  after. On Linux x64 with PostgreSQL 13.23, 14.25, 15.20, 16.16, 17.12, 18.7
  and 19.0, `RoleTests` passed 9 of 9 on each, at 0.22 to 0.58 µs per check,
  and on 14 through 19 the backend used no more memory after 140,000 checks
  than after the first 14,000. #311's CI (52950131805) ran all 15,622 tests on
  Linux x64 and macOS ARM64 with PostgreSQL 18 and Windows x64 with 17, with
  none failed; macOS needed a second attempt after two build tests could not
  resolve `api.nuget.org`. The checks took 0.14 to 0.28 µs each there.
  CodeQL on the branch (52953436172), including the generated C, reported no
  findings. Full suites on Linux x64 with PostgreSQL 13.23 and 19.0 ran all
  15,622 tests with none failed and exit code 0.

- Message channels and latch wakeups
  ([#307](https://github.com/ankus-net/ankus/issues/307)), for worf's pull mode
  ([ankus-net/worf#46](https://github.com/ankus-net/worf/issues/46)).
  `PgMessageChannel.Create` makes a dynamic shared memory segment with two
  `shm_mq` queues, one each way, attaches the creator and pins the mapping, so
  the channel outlives the SQL call. A worker given `Handle` as its argument
  attaches as the only peer, claimed with an atomic flag in the segment.
  `SetWorker` passes the worker's `BackgroundWorkerHandle` to both queues and
  keeps its memory after the call's lease ends, so a worker that fails to start
  or stops before attaching ends the backend's waits with `Detached`. `Send` and
  `Receive` call `shm_mq_send` (with `force_flush` from PostgreSQL 15) and
  `shm_mq_receive` without waiting, then wait on the latch as
  `MessageQueueSend` or `MessageQueueReceive`, so messages larger than the
  queue pass in pieces and cancellation, `statement_timeout`, termination and
  timeouts end every wait. A receive that finds the latch set and no whole
  message ready returns `Woken`, as `PgReplicationConnection.Receive` does, so
  a process can wait for a message and a `PgLatch.Set` wakeup together. A
  receive clears the latch each time its wait finds it set, so a wakeup that
  comes with a message is returned as `Success` and gone, and callers check
  their condition after every receive, as after a send, which keeps waiting and
  clears a wakeup. The queue also sets the latch as the other side writes and
  reads. Queue and latch waits reset the latch only when `WaitLatch` reports
  `WL_LATCH_SET`, as the logical apply worker does after its timed wait, because
  a reset after a timeout loses a wakeup that comes between the two. `shm_mq`'s
  own waits on 13 through 19 reset unconditionally, but they have no timeout. A
  send that ends early must be repeated with the same bytes. In a
  worker a termination request returns `Terminated`, and a cancellation outside
  a transaction is recovered as for `PgBackgroundWorker.Wait`. `PgLatch.Set`
  looks a PID up with `BackendPidGetProc` and then every `PGPROC`, which finds
  workers without database access, and `PgLatch.Wait` waits on the caller's
  latch in a backend or a worker. `PgBackgroundWorkerOptions.ExtraData` and
  `PgBackgroundWorker.ExtraData` carry the 128-byte `bgw_extra` field. The
  native operations are numbers 51 and 52, after the role operation's 50
  ([#311](https://github.com/ankus-net/ankus/pull/311)), and a generator test
  checks that each native operation number matches the runtime's. pgrx has no
  counterpart. The `ankus_message_channel` test extension's 23 integration
  tests cover messages of 0 bytes to 3 MB through 1,024-byte queues both ways, a
  worker that exits partway through a message, a backend session that ends
  partway through one, cancellation and termination of each side while it
  waits to send and to receive, `statement_timeout`, timeouts with the resend
  rule, a worker that stops before attaching, a refused second peer, segment
  removal at session end and after `Dispose`, a backend woken in `Receive` by
  `PgLatch.Set` from another session and a send that keeps waiting through one,
  latch wakeups of a backend and of a worker outside the process array, a
  wakeup that comes with the worker's echo, and wakeups that come as a timed
  receive, send and latch wait time out. For the last two the test pauses the
  backend's process in its wait (`SIGSTOP` on Linux and macOS,
  `NtSuspendProcess` on Windows) while another session sets its latch, so the
  echo and the timeout come before the backend runs again. The receive then
  returns the echo with the latch clear, and the backend sees the signal only
  because it checks before every receive. Linux ends a paused wait with
  `EINTR`, and PostgreSQL then reports the timeout that passed, so on Linux each
  timed wait must return `TimedOut` or false with the latch still set. A wait
  that one of PostgreSQL's own wakeups ends before the pause is tried again, up
  to three times. With the unconditional reset and a loop that checked only
  after `Woken`, all four failed on PostgreSQL 18.7: each timed wait returned
  with the latch clear, and the signal was seen only after an unrelated wakeup
  almost 10 seconds later. With the change, on Linux x64 (Debian 13, SDK
  10.0.405) the 23 tests passed on each of PostgreSQL 13.23, 14.25, 15.20,
  16.16, 17.12 and 19.0 with exit code 0, and on Windows x64 with PostgreSQL
  17.7 they passed 23 of 23 with exit code 0. After merging #311, the complete
  PostgreSQL 18.7 suite ran 15,654 tests with none failed and exit code 0. At
  the previous commit, #312's CI (53045635691) ran all 15,630 tests on Linux
  x64 and macOS ARM64 with PostgreSQL 18 and Windows x64 with PostgreSQL 17
  with none failed, and CodeQL (53045635688, and 53045721093 for the C
  analysis) reported no findings.

- C#'s updated memory safety rules reject `unsafe` on a type and make only an
  `unsafe` block an unsafe context, so 51 of the 56 sample and test extensions
  failed to build with them on, 857 of 1,076 errors in generated code
  ([#296](https://github.com/ankus-net/ankus/issues/296)). Generated types are no
  longer `unsafe`. Generated members with pointers in their signatures and
  `extern` members are `unsafe`, and every generated body keeps its statements in
  an `unsafe` block, a form both rule sets accept. ANKUS129 and its fix accept
  only an `unsafe` block when the `updated-memory-safety-rules` feature or the
  `MemorySafetyRulesVersion` property turns the rules on, and `Ankus.Sdk` makes
  that property visible to analyzers. Every generator test now also compiles its
  generated source under the updated rules and fails on any error they add, and
  integration tests build both templates with the rules on, checking a pointer
  dereference that only the original rules accept and ANKUS129 through both
  switches. The samples, the test extensions and the guides' examples use the
  same form. With SDK 10.0.405 for PostgreSQL 18, 55 of the 56 sample and test
  extensions compile under both rule sets, and the samples with version
  branches also do for PostgreSQL 13 and 15; with SDK 11.0.101, all 46 samples
  compile under the updated rules. `Ankus.TestExtension` stays on the original
  rules, because its explicit-layout fields and a non-pointer extern need an
  `unsafe` under the updated rules that the repository's IDE0380 rejects under
  the original ones. #297's CI (50452969958) ran all 15,602 tests on Linux x64,
  macOS ARM64 and Windows x64 with none failed. On main `b47b028c`, the
  PostgreSQL versions run (50456214522) passed Linux x64 13 through 17 and 19,
  the platform versions run (50456216947) passed macOS ARM64 13 through 17 and
  19 and Windows x64 13 through 16, 18 and 19, the .NET versions run
  (50456219389) passed the `net11.0` line on Linux x64, macOS ARM64 and Windows
  x64, and Linux ARM64 (50456221760) passed both lines with PostgreSQL 18. Each
  of those 23 jobs ran all 15,602 tests with none failed. With 0.2.41 from
  nuget.org, new solutions built under the original rules and failed under the
  updated ones in generated code: on SDK 10.0.405, `net10.0` gave 12 CS9360 and
  4 CS9363, or 16 and 12 with a background worker, and on SDK 11.0.101
  `net11.0` gave CS9377. 0.2.42 shipped from `f332c91c` (release run
  50479868662), and nuget.org listed its seven packages about 8 minutes after
  it finished. A consumer check on Linux x64 with PostgreSQL 18.7 used its own
  tool path, package folder, HTTP cache and Ankus home. With 0.2.42, which
  reported `f332c91c`, new `net10.0` solutions on SDK 10.0.405 and `net11.0`
  solutions on SDK 11.0.101 built under both rule sets, and with the updated
  rules on, the plain template passed its 7 tests and the background worker
  template its 8. The 0.2.41 solutions passed the same tests under the updated
  rules after the tool update and `ankus upgrade`.
- Native binding inputs for PostgreSQL 15 through 19 now come from pgrx 0.20.1
  (`357d7580`); 13 and 14, which pgrx 0.20 dropped, stay on 0.19.3. The
  catalogs gain 68–94 functions and 640–690 reference constants per major, the
  OID catalog is unchanged, and the header manifests for 15–19 follow 0.20.1's
  rules, adding `utils/timeout.h`, `utils/errcodes.h`, `datatype/timestamp.h`
  and `common/scram-common.h`; all seven match their pinned release byte for
  byte. 14.25 through 18.7 and 19.0 turned `DatumGetHeapTupleHeader`,
  `DatumGetHeapTupleHeaderCopy` and, before 18, `HeapTupleHeaderGetTypMod` from
  macros into functions; the helper transitions now record the releases that
  did, so a build wraps the macro only where its headers lack the function, and
  the wrappers compile against 13.23, 14.24 and 18.6.
- PostgreSQL 19.0 shipped on 2026-11-19, and 14.25, 15.20, 16.16, 17.12 and
  18.7 on 2026-11-12 with the fix for CVE-2026-6460. pgrx 0.20.0 and 0.20.1
  followed; their 100 commits are triaged in the
  [0.20.1 delta](docs/contributing/evidence/parity-requirements.md#pgrx-0201-release-delta-and-refresh-gates),
  where every open port stays listed. Development and CI servers now run 13.23,
  14.25, 15.20, 16.16, 17.12, 18.7 and 19.0: PGDG packages on both Linux hosts,
  `ankus init` builds and Homebrew on the MacBook, MacPorts and an `ankus init`
  build on the Intel Mac mini, and EDB archives on the Windows runners, whose
  primary job now selects its installation by secret as the version workflows
  do. The header manifests for all seven are current. `PgSqlStates` is
  regenerated from the new tags and gains `DatumVersionMismatch` (22P07). Fixed
  releases check a composite datum's version before reading it. Typed composite
  arguments already read through `DatumGetHeapTupleHeader` and
  `heap_deform_tuple`, but a raw `PgDatum` copy of a composite was detoasted
  and flattened, which stamped a datum formed before the upgrade as current; it
  now takes its header from `DatumGetHeapTupleHeader` too. New backend tests
  read a composite formed under a rolled-back `ALTER TYPE` and unmarked
  composites through both paths: they raise 22P07 on the fixed releases and
  read unchanged on 13.23, and the raw case returned its value without an
  error on 19.0 before the change. `CompositeDatumTests` passes on Linux x64
  for each of the seven versions.
- Four small 0.20.1 ports are done. `ankus regress` takes several test names,
  runs their matches in command-line order once each, and fails on every name
  that matches nothing; `-- pgrx-regress-skip` and `-- pgrx-regress-only`
  comments skip a test by major as cargo-pgrx's do. `ankus init` retries the
  release list and checksum fetches. Test servers start with `PGHOST`, `PGPORT`
  and `PGUSER` naming themselves, so a backend's connection by database name
  reaches them; the new subscription test fell back to the default socket
  without it. `RegressionSelectionTests`, the regress integration tests and
  `BackendsReachTheirServerByDatabaseName` pass on Linux x64 with 18.7.
- The platform-version run after the 19.0 move failed on Windows 13 and 14 with
  sharing violations on the server log: deleting a log directory right after
  disposal, and replacing the retained log while stopping. `pg_ctl stop -w`
  returns once it sees `postmaster.pid` gone, polling every 100 ms, and the
  postmaster removes that file before it exits. Stopping a 14.25 server 20 times
  on the Windows runner host, the log stayed open for 8 to 40 ms after the file
  was removed in 18 stops, until the postmaster and the `cmd.exe` that
  redirects its output exited. On Windows the test cluster now waits, within
  its shutdown timeout, until it can open the log exclusively before reading or
  deleting it. The postmaster-death test's recovery restart also logged to the
  retained log, which disposal replaces; it now logs to the server's own file.
- A rethrown `PgException` restores the untranslated message, the context
  lines' domain and the `errno` behind `%m`, which the transport dropped, as
  pgrx 0.20.1's copy of a caught ERROR keeps them (`3bf6120d`). A native log
  hook in `RethrownErrorsKeepTheirReportIdentity` saw a null message id on the
  rethrow before the change; `PgDiagnosticTests` pass on Linux x64 with 18.7.
  The Windows platform-version run on main then passed for every major from 13
  through 19.
- `PgLogLevel` gains `WarningClientOnly` and `FatalClientOnly`, as pgrx 0.20.1
  adds `WARNING_CLIENT_ONLY` and `FATAL_CLIENT_ONLY` (`b3a6c767`). They take the
  next values, 13 and 14, so released values are unchanged; the native bridges
  and managed checks now ask whether a level is below ERROR or terminal instead
  of comparing its number. PostgreSQL 13 has no client-only warning and only 19
  has the client-only fatal, so earlier majors reject them. `PgLogTests`, with
  the new backend tests, pass on Linux x64 with 13.23, 18.7 and 19.0.
- Npgsql 11.0.0 replaces 10.0.3 for the repository's tests. The first run
  failed every scaffold test with NU1605: new test projects pinned Npgsql
  10.0.3 while `Ankus.Testing` asked for 11.0.0. Test projects now take Npgsql
  from `Ankus.Testing`, as pgrx's scaffold takes its client from the test
  framework (`b507b2e7`), and `Ankus.Testing` keeps 10.0.3 as its minimum, so
  projects created earlier, which pin it, still build after `ankus upgrade`.
- Before 0.2.33, main at `529190ed` passed PostgreSQL versions (46239231288),
  Linux ARM64 (46239233623), .NET versions (46241338916) and platform versions
  for macOS ARM64 and Windows x64 on 13 through 19 (46246682021). A consumer
  check in a fresh `ankus new` solution against 18.7 compared 0.2.32 from
  nuget.org with a local 0.2.33 pack: `ankus regress a_one b_two` exited 1
  with "Unrecognized command or argument 'b_two'" on 0.2.32 and ran both in
  command-line order on 0.2.33; after `ankus upgrade`, the project's tests
  passed with its own Npgsql 10.0.3 pin; and a new 0.2.33 project with no
  Npgsql reference resolved 10.0.3 through `Ankus.Testing` and passed its tests. 0.2.33 shipped
  from `289c342a` (release run 46257276438), and nuget.org listed the seven
  packages about 7 minutes after it finished. The same checks from nuget.org,
  with the tool and packages reporting that commit, matched the local ones:
  0.2.32 rejected two regress names and 0.2.33 ran them in order, the upgraded
  project passed with its Npgsql 10.0.3 pin, and a new project passed with no
  Npgsql reference.
- Five more 0.20.1 ports are done. `PgBackendThread.IsActive` and `AssertActive()`
  match `assert_active_thread()`, and `PgInterrupts.Check` rejects another
  thread before reading backend state. `PgTransactionId.Max` and a new
  `PgMultiXactId` match the macros in the headers of 15 through 19.
  `PgNodes.DangerousIsA` and `DangerousTryCast<T>` take raw node pointers that
  may be NULL. Generated `PgExtensionInfo.Version` equals the version
  `pg_extension` records. The backend tests pass on Linux x64 with 18.7.
- pgrx 0.20.1's three fixes for reports below ERROR were already true of Ankus,
  and now have proofs. A native fixture's error context callback raises an
  ERROR while PostgreSQL formats a NOTICE from managed code; the function catches
  it as a `PgException`, its `finally` runs, and its next query returns. Twenty
  thousand caught ERRORs that carry a message domain leave `TopMemoryContext`
  where it was. A generator test checks that no generated memory context is a
  child of `ErrorContext`, which PostgreSQL resets when it raises an ERROR while
  handling another.
- Test-mode extensions share a `tests` schema, as in pgrx 0.20.1 (`35add593`).
  The extension fixture creates it outside any extension before `CREATE
  EXTENSION ... CASCADE`, and a test build doesn't create `[PgSchema("tests")]`,
  so a required extension's test objects and the extension's own land there;
  the cascade test checks that the schema belongs to neither and each function
  to its own extension.
- pgrx 0.20's safety audit (`6e9ccefe`) is ported. `PgHeapTuple.Get<PgDatum>` on
  a dropped attribute returns null, as pgrx returns `None`, and five cases its
  audit tested now have Ankus proofs: a packed composite read from a table,
  array elements and SPI scalars against `fetch_att`'s bits, a SQL_ASCII
  `text[]` read as `string[]` (22021), `MERGE ... RETURNING` through SPI on 17
  and later, and wrong-typed arguments rejected before the call (42804 by OID,
  42883 by name). The bit comparison found a defect: a `PgDatum` read from an
  SPI row rebuilt `oid`, `regclass` and `xid` cells zero-extended, as
  `ObjectIdGetDatum` does, while PostgreSQL's copy of a 4-byte value is the
  sign-extended one `fetch_att` reads. They now rebuild as `int32`, so a value
  such as `4294967295::oid` has the same bits from a row and from an array.
  The full integration suite passes on Linux x64 with 18.7 (5,657 tests, 27
  skipped for platform or account requirements).
- `PgAlign` ports pgrx 0.20.1's alignment helpers (`8313b798`): `TypeAlign`,
  `TypeAlignDown` and the `SHORTALIGN` through `BUFFERALIGN` forms, with the
  `ALIGNOF_*` constants. A native fixture compares them with the server's own
  constants and macros, so each CI platform checks its values.
- SQL migration fragments port pgrx 0.20's `cargo pgrx migrate` (`b30f8eb5`,
  `5f982131`, `9bb4efa8`, `f84b57ac`). A project opts in with
  `AnkusUnreleasedSqlDirectory`; `ankus migrate assemble`, `info` and `check`
  order fragments by declared dependency and ID, assemble them with `-- Fragment:`
  markers, and check dependencies, undeclared uses of another fragment's
  objects, mixed released and unreleased objects, upstream copies and released
  scripts. Installing commands and `Ankus.Testing` fixtures add a temporary
  upgrade, its version's base schema and control file, and remove an earlier
  installation's, and `package` refuses fragments unless told otherwise. The
  code lives in `Ankus.PgConfig` behind `ExtensionMigrationProject`,
  `ExtensionMigrationPlan`, `ExtensionMigrationChecks` and
  `ExtensionUnreleasedFiles`, which the tool and the test library share.
- `ankus package` builds RPM and DEB packages on Linux, as pgrx 0.20's
  `cargo pgrx package` does (`60cc04d9`, `4a31190c`, `69d49b2c`).
  `AnkusRpmPackage` and `AnkusDebPackage` enable them with the PGDG and Debian
  layouts; `AnkusRpm*` and `AnkusDeb*` settings and items replace defaults with
  pgrx's variables, relative sources resolve against the project, and
  `--no-distrib-packages` stages the files only. With only Microsoft packages
  allowed, Ankus writes both formats itself: an ar archive of gzipped tarballs,
  and an RPM v4 lead, SHA-256 signature header, header and gzipped cpio payload.
  On Linux x64, `dpkg-deb` and rpm 4.20.1 read both, rpm verifies the digests,
  and their payloads extract.
- The tree walkers and mutators have one signature on every major, as in pgrx
  0.20.1 (`a44517ac`). Through 15 the walkers were blocklisted and the mutators
  took an unprototyped callback, which `[PgNativeCallback]` can't implement; from
  16 only the `*_impl` walkers were bound. Ankus now wraps all eleven with 16's
  typed callbacks, declaring `tree_walker_callback`,
  `planstate_tree_walker_callback` and `tree_mutator_callback` before 16, and a
  backend test walks a parse tree and mutates a constant with managed callbacks.
- Before 0.2.34, main at `480797ef` passed PostgreSQL versions (46336939969),
  Linux ARM64 (46336942937) and platform versions for macOS ARM64 and Windows
  x64 on 13 through 19 (46336945863); .NET versions passed at `7acee1e6`
  (46326619180), and later commits changed only tests. Those runs first caught
  two test inputs: `'\377'::"char"` reads a backslash before PostgreSQL 15,
  which added the `\ooo` form, and plain `char` is unsigned on Linux ARM64, so
  a 0xFF `"char"` widens to 0xFF there. A consumer check in a fresh `ankus new`
  solution against 18.7 read `4294967295::oid` as a `PgDatum` from an SPI row
  and from an array: 0.2.33 from nuget.org gave `00000000ffffffff` and
  `ffffffffffffffff`, and a local 0.2.34 pack gave the array's bits for both.
  0.2.34 shipped from `079f7a43` (release run 46352215456), and nuget.org
  listed the seven packages about 20 minutes after it finished. The same check
  from nuget.org, with the tool reporting that commit, passed all eight of the
  project's backend tests.
- Extension bindings now expose PostgreSQL's macro constants as `NativeConstants`,
  as pgrx does in `pg_sys` (`300c7222`, `993d2009`). Builds already derived
  them from the installation's headers with the target compiler, as bindgen
  does, but never emitted them; 18.7's bindings gain about 6,900. On 19 the
  `BUFFER_LOCK_*` modes are re-exported as `BufferLockMode` members, as pgrx
  re-exports them. Backend tests compare `BLCKSZ`, `NAMEDATALEN`,
  `PG_VERSION_NUM` and `PG_MAJORVERSION` with the server and lock a real buffer
  through `LockBuffer` on every major. For 15 through 19, the derivation now
  also has the compiler evaluate the PostgreSQL macros bindgen can't, as pgrx
  0.20.1's probe does, such as 19's `BT_READ`, which names an enum member.
  Against the pinned 0.20.1 catalogs, the derived constants for 15.20, 16.16,
  17.12, 18.7 and 19.0 differ only in the port, the version string and the
  assert-only settings of these local builds.
- Extension builds for 15 through 19 now derive bindings under pgrx 0.20.1's
  bindgen configuration (`4a4a74da`, `0a522c80`, `42f0b2ff`). bindgen 0.73
  aligns a record with bitfields as a whole, with one leading `_bindgen_align`
  field when no other field gives the alignment. pgrx's rustdoc pass trims
  documentation indentation and fences code blocks as `text`. The 0.20.1
  blocklist binds `MemoryContextSwitchTo`, `GETSTRUCT`, `heap_getattr`,
  `varsize_any`, the `TransactionIdPrecedes` family and the other helpers
  0.19.3 blocklisted. The compiler also reads the headers as the other build
  flavor, by blanking `USE_ASSERT_CHECKING` or defining it, and a name only one
  flavor declares, or a function the flavors declare differently, is left out
  of both. On Linux x64 the derived catalogs for 15.20, 16.16, 17.12, 18.7 and
  19.0 (assert-enabled) differ from the pinned 0.20.1 catalogs only in this
  host's glibc (`_IO_FILE._total_written` and its `__uint64_t`), the configured
  port, the version string, 19's `HAVE_MEMSET_EXPLICIT` and pgrx's generation
  marker. A release 18.7 build binds the same functions and globals as the
  assert-enabled one; its structures differ where the headers' assertion
  sections change them. 13.23 and 14.25 derive byte-identical catalogs to
  before.
- Node types carry their own tags, as pgrx 0.20's `IsA!` and `makeNode!` read
  them (`fa05ec25`, `a3624710`). A generated node type whose name has a `T_`
  tag implements `IPgNativeTaggedNode` with the selected headers' value, so
  `PgNodes.DangerousIsA<Query>(node)`, `DangerousAllocate<Query>(owner)` and
  `PgNodeReference.IsA<Query>()` need no tag argument. `DistinctExpr` and
  `NullIfExpr` share `OpExpr`'s structure in C and have no C# type of their
  own, so they keep the tag overloads. A backend test allocates a
  `RangeTblRef` by type and the server prints it by that tag.
- Header helpers that touch no C global run on any thread, as pgrx 0.20 runs
  translated static inline bodies (`a2ee5ec4`). The raise analysis now also
  proves that a body reads and writes no variable with static or thread
  storage, directly or through the helpers it calls, and the generated call
  then skips admission entirely: `MAXALIGN` works from a worker thread, while
  `MemoryContextSwitchTo`, which writes `CurrentMemoryContext`, is still
  refused there. A 18.7 test extension build marks 487 such helpers.
- `PgTsVector`, `PgTsQuery` and `PgTsConfig` port pgrx 0.20's text search
  types (`29e24d37`). Both values carry the bytes PostgreSQL stores, through
  the path generated base types use, so arguments, results, arrays and SPI
  cells pass them unchanged, and a native table calls PostgreSQL's own
  functions for parsing, formatting, `@@`, `||`, `&&`, `||`, `!!`, phrases,
  `ts_rank`, `ts_rank_cd`, ordering and configuration lookup. Lexemes and query
  items come from helpers compiled against the selected headers, as pgrx reads
  them through its bindings. Equality and hashing follow pgrx: a tsvector by
  its canonical bytes, a tsquery by PostgreSQL's comparison, which ignores
  labels and prefix flags. Backend tests compare every operation with SQL over
  sample matrices.
- `PgDsmLwLock<T>` and `PgDsmLwLockTranche` port pgrx 0.20's locks for dynamic
  shared memory (`77ed68ab`). The tranche is a named tranche requested at
  shared preload, which gives one server-wide ID on every major without
  PostgreSQL 19's `LWLockNewTrancheId` change. The lock lives in a parallel
  custom scan's memory, is initialized in place in `InitializeShared`, and is
  acquired through the scan's shared-memory handle, which checks that the
  selected field lies inside the segment. Its leases share the registered
  locks' accounting, so callback exit releases a forgotten guard and an abort
  that released the lock is noticed. `Ankus.Examples.ParallelScanLwLock` ports
  pgrx's `parallel_scan_lwlock` example with a parallel custom scan.
- Function-like macros become `NativeMethods` methods on 15 through 19, as
  pgrx 0.20 generates a Rust macro for each one (`993a0054`, `ab37f028`,
  `7b0ef3b2`). The build expands every macro under the include root with
  placeholder formals, reads the members, casts, dereferences and caller
  identifiers in the expansion, and lets Clang type each operand: an untyped
  one starts as a distinct placeholder struct whose diagnostics name the
  parameter, value or result it must match. The typed macro becomes a C
  function compiled against the same headers, and joins the helpers through
  the same raise analysis and guard selection. Operands used only
  arithmetically get `int64`, `uint64` and `double` overloads, dereferenced
  ones `char`, `unsigned char`, `int64` and `uint64` pointees; type operands
  become C# type arguments, with node types passing `T.Tag`, and their
  wrappers run the macro's expansion with the size and tag the caller passes,
  since MSVC compiles the wrappers on Windows and has no variable-length
  arrays; return macros return their `Datum`; members in `offsetof` are byte
  offsets; object-like macros that read a global take no arguments; and
  functions that an assert-enabled build declares where release headers define
  macros are called the same way in both. Against pgrx 0.20.1's documentation
  snapshot, the 1,260 macros it generates for 18 all have a method, a helper
  or a function binding on 18.7 except `GET_STRING_RELOPTION` and
  `multi_for_advance_cell`, which read a member their operand names, and
  `lengthof`, which measures a C array; 15.20, 16.16, 17.12 and 19.0 match
  likewise. `native-macro-report.json` lists every method and skip. Backend
  tests on 15.20, 18.7 and 19.0 call scalar, node-type and backend-state
  macros. With text search, DSM locks, migration fragments and packaging
  stacked beneath it, the complete suite passes on Linux x64 with PGDG's 17.12
  and 18.7: 15,566 tests on each, 15,506 passed, 60 platform skips, no
  failures.
- A wrapper that runs a macro's expansion keeps `__FILE__` and `__LINE__`.
  The preprocessor had replaced them with the scratch expansion file's path and
  line, so `VARATT_EXTERNAL_GET_POINTER`'s assertion in an assert-enabled
  build named a deleted file, and two derivations of the same headers differed.
  The PostgreSQL platform versions run at `42c1ba49` (46450317222) failed
  `NativeSourceCacheSurvivesHelperRelocationAndProducerCleanup` on macOS ARM64
  with 17 and 19 that way. Each invocation now sits behind a `#line` directive
  with a fixed name and line, which the tokens map back; repeated derivations
  against assert-enabled 17.12 and 19.0 now give identical records.
- `GET_STRING_RELOPTION`, `multi_for_advance_cell` and `lengthof`, the three
  macros pgrx 0.20.1 generates that had no method, now have one on 15 through
  19. A member that a macro reads through another operand, which pgrx's macros
  take by name, is passed by address: the expansion drops the base and its
  operator, so `(optstruct)->member` and `state.l` read the member pointer, and
  an operand read only for its members, as `multi_for_advance_cell`'s `state`
  is, leaves the parameters. An array measured with its first element takes
  both types, so `lengthof<TArray, TElement>()` divides their sizes as the C
  does. Operands passed by address, which the macro dereferences, assigns or
  reads as a member, now have an overload per integer width and `double`, where
  dereferenced ones had `char`, `unsigned char`, `int64` and `uint64` and places
  the value families; the members these macros read are `int`. On 18.7 the
  wrappers grow from 1,654 to 1,826, every earlier one still present, and the
  macros with a method gain exactly the three. Backend tests on 15.20, 18.7 and
  19.0 read a string option, advance a list cursor to a cell and past the end,
  and count `NameData`'s 64 characters.
- Clang 22 on Windows reads PostgreSQL's headers as Clang 21 does (`f4baa1c0`).
  pgrx keeps the MSVC atomics pointer mismatch a warning; Ankus's Clang steps
  already pass the server headers with `/imsvc`, where it stays quiet, and only
  `/I` reproduces the error. With PostgreSQL 18 on Windows, clang-cl 22.1.3 and
  21.1.7 derive identical catalogs, inventories, macro functions and skips once
  the macro typing reads Clang 22's `__size_t` and `__ptrdiff_t` sugar as the
  type it stands for and resolves forward record declarations by tag.
- The first complete local suite on 19.0 failed `SharedPreloadWaitsForThreadsLeftRunning`
  every time: the postmaster stopped with "host service threads did not detach".
  PostgreSQL wasn't the cause. Repository builds embed a runtime staged under
  `artifacts/nativeaot` whenever one exists, and this checkout still had one
  staged on 2026-10-10, before fork commit `c3a7618b` replaced that fixed-time
  failure with progress reports. The same test failed on 18.7 with that payload
  and passed on 19.0 with the pinned 10.0.15-ankus.3 package. Staging now writes
  the runtime's version beside the payload, CI checks it, and a repository build
  stops when a staged payload names another version or none; with the old
  payload restored, the build fails with that message. CI's runtime cache keys
  move to v4 so each platform restages once with the file. On the pinned runtime
  the complete suite passes on Linux x64 with 19.0: 15,411 tests, 15,348
  passed, 63 platform skips, no failures.
- `ankus regress`, `run` and `connect` no longer give psql a 10-second
  `connect_timeout`. pgrx passes only the host and port, so libpq waits for the
  server. On main at `c9a846e0`, the Windows PostgreSQL 17 job ran beside
  another suite on the same machine, and the second regress run in
  `NewSolutionScaffoldsRunnableRegressionSetup` failed with "timeout expired"
  after 15 seconds; the system log shows no TCP port exhaustion in that hour.
- A development cluster's status waits while `postmaster.pid` exists but
  `pg_ctl status` can't read it, as pg_ctl's own start wait does. In the
  PostgreSQL platform versions run at `21d4c70a` (46498756374), Windows x64
  with 13 failed `DevelopmentClusterRecoversAfterStartupFailure`: under load,
  the postmaster meant to fail on an occupied port was still starting when the
  5-second start gave up, and the cleanup's status found its PID file empty.
  pg_ctl reported that only in the Windows event log, which recorded "server
  did not start in time" and "the PID file ... is empty" at 20:51:44 UTC, so
  Ankus saw exit code 1 with no output. The status now retries for up to 10
  seconds while the file exists; a test that leaves an empty PID file for a
  second fails with pg_ctl's message without the change. The next platform
  versions run (46533739979) caught that test on Windows with 14: pg_ctl read
  the empty file, and the file was gone by the time Ankus looked for it, as it
  is when a postmaster exits. The status now gives up only when there was no
  PID file before or after the query.
- An extension whose only custom-type arguments were PostgreSQL's text search
  types failed its native build with an undeclared
  `ankus_declared_argument_type`, which came only with the extension's own base
  types. The bridge now defines it before the first function that calls it. A
  consumer check found it in a fresh `ankus new` solution with the text search
  guide's `Score` function. Repository extensions declare base types, so their
  bridges always had it. Generator tests cover such a function, an aggregate,
  which reads its arguments another way, and an extension with both.
- Before 0.2.35, main at `9b55e025` passed PostgreSQL versions (46558286929)
  and platform versions for macOS ARM64 and Windows x64 on 13 through 19
  (46558291342); Linux ARM64 (46533735303) and .NET versions (46533744826)
  passed at `b23eabea`, and the one later commit changes only how the
  development cluster's status reads a PID file in transition. Earlier runs of
  those workflows caught the scratch-file `__FILE__` in macro wrappers on macOS
  with 17 and 19 (#258) and the PID file race on Windows with 13 and 14 (#259,
  #260). A consumer check in a fresh `ankus new` solution called the text
  search guide's `Score` and the macro guide's `makeNode<Query>`,
  `IsA<Query>`, `palloc_object<long>` and `TransactionIdAdvance`. 0.2.34 from
  nuget.org has no `PgTsVector`; a local 0.2.35 pack first failed the native
  build with an undeclared `ankus_declared_argument_type` (#257), then passed
  all eight tests against 18.7 on Linux and against 17.12 on Windows, where
  MSVC compiles the macro wrappers. 0.2.35 shipped from `d5328e1d` (release run
  46579115459), and nuget.org listed the seven packages about 28 minutes after
  it finished. The same check from nuget.org, with the tool reporting that
  commit, passed all eight tests against 18.7.
- Before 0.2.36, main at `a4e81dc1` passed PostgreSQL versions (46692458718),
  Linux ARM64 (46692465996), platform versions for macOS ARM64 and Windows x64
  on 13 through 19 (46692473320) and .NET versions (46692480630). A consumer
  check in a fresh `ankus new` solution against a local 0.2.36 pack added a
  function calling `GET_STRING_RELOPTION`, `multi_for_advance_cell` and
  `lengthof` beside the 0.2.35 check's text search and macro calls; all eight
  tests passed against 18.7 on Linux and against 17.12 on Windows, where MSVC
  compiles the new wrappers. 0.2.35 has none of the three methods. 0.2.36
  shipped from `29c3cc8d` (release run 46732174246), and nuget.org listed the
  seven packages about 13 minutes after it finished. The same check from
  nuget.org, with the tool reporting that commit, passed all eight tests
  against 18.7.
- A `PgNativeCallback` hook cost about 0.44 µs a call, so an extension with
  four executor hooks added close to 2 µs to every statement. Each call zeroed
  a 2.8 KB error buffer and compared its binding's identity, and the fork
  runtime called `getpid` on entry and again on exit, since glibc doesn't cache
  the process ID. The dispatcher now clears only the buffer's header and field
  slots and releases diagnostics only after a failing status, and each
  generated dispatcher caches the provider that accepted its binding, as raw
  calls have since #115. The runtime fork's child fork handler records that the
  process isn't the fork host, so the host check reads a flag; runtime packages
  `10.0.15-ankus.4` and `11.0.0-ankus.4` carry it. With the hooks sample
  preloaded on a PostgreSQL 18.7 release build on Linux x64, a PL/pgSQL loop
  that reads a row 1,000 times went from 2.03 to 1.74 ms against 1.59 ms
  without the sample, and `SELECT 1`, which passes two hooks, from 11.00 to
  10.28 µs against 9.86 µs. Under callgrind an executor-run hook that chains to
  `standard_ExecutorRun` went from 5,450 to 1,540 instructions a call: 465 in
  the C dispatcher, 556 entering managed code and 494 in the chained raw call. A
  runtime test checks that the cache vouches only for the provider that
  admitted it and that a failed scope, a held lock lease or a call outside any
  callback still goes through the full checks. The new runtime passed the
  retained-services, active-GC, host-shutdown, signal-mask, host-signal and
  lock-statics fork probes on Linux x64.
- Before 0.2.37, main at `d9f60ece` passed PostgreSQL versions (47425914927),
  Linux ARM64 (47425925342), platform versions for macOS ARM64 and Windows x64
  on 13 through 19 (47425919983) and .NET versions (47425931459). A consumer
  check in a fresh `ankus new` solution added an executor-run hook that counts
  its calls and chains to `standard_ExecutorRun`, and a test that times a
  PL/pgSQL loop of 1,000 statements, against PostgreSQL 18.7 built without
  assertions on Linux x64. All eight tests passed on 0.2.36 from nuget.org and
  on a local 0.2.37 pack, which restored runtime `10.0.15-ankus.4`. With the
  library loaded by each session, the loop's median went from 0.90-0.92 ms to
  0.82-0.85 ms. Preloaded, as hook extensions usually are, it went from
  1.09-1.15 ms to 0.82-0.83 ms. 0.2.36 called `getpid` twice per hook only
  with fork support on, which Ankus turns on when the postmaster loads the
  library. 0.2.37 shipped from `c55ab4f0` (release run 47453129799), and
  nuget.org listed all 27 packages about 11 minutes after it finished. The
  same check from nuget.org, with the tool and `Ankus.Runtime` reporting that
  commit, passed all eight tests, and the preloaded loop's median was
  0.79-0.85 ms against 1.08-1.13 ms on 0.2.36.
- A `PgNativeCallback` call still allocated its 2.8 KB error buffer from
  `TopMemoryContext` and freed it on return. PostgreSQL built with assertions,
  as `ankus init` and `cargo pgrx init` build it, fills every allocation through
  `RANDOMIZE_ALLOCATED_MEMORY`, so there the buffer cost about 26,000
  instructions a call, many times the rest of the dispatch. Worf's cost tests
  found it on CI's Linux and macOS servers. The buffer now lives in the
  dispatcher's frame, which every cleanup path runs in, so a recursive ERROR
  that resets `ErrorContext` still can't free it. Under callgrind the hooks
  sample's executor-run hook went from 28,083 to 1,491 instructions a statement
  on PostgreSQL 18.7 built with assertions, and from 1,490 to 1,425 on the PGDG
  18 release package, both on Linux x64. A backend test counts
  `TopMemoryContext` allocations while a C fixture raises 1,000 notices through
  two chained managed log hooks, requires none, and fails with 0.2.37's
  dispatcher at 2,000, two for each notice. Its first form counted the
  statements around a PL/pgSQL loop, and platform versions run 47499981400
  failed it on Windows x64 with PostgreSQL 14 at 126 against a bound of 100.
  Each allocation was PostgreSQL's own: a resource owner, or the 128-byte owner
  array of a new local lock. While the loop ran, DDL in other test sessions
  overflowed the backend's invalidation queue, and the next statement locked
  each catalog again as it rebuilt the caches. Four sessions creating and
  dropping schemas reproduced 126 three times on the same runner. Counting only
  inside the fixture's reports gives zero there with or without them.
- Before 0.2.38, main at `7542dcf9` passed PostgreSQL versions (47520537900),
  Linux ARM64 (47520542812), platform versions for macOS ARM64 and Windows x64
  on 13 through 19 (47520535401) and .NET versions (47520540413). The 0.2.37
  consumer check ran again against PostgreSQL 18.6 built by `ankus init` with
  assertions and `RANDOMIZE_ALLOCATED_MEMORY` on Linux x64. All eight tests
  passed on 0.2.37 from nuget.org and on a local 0.2.38 pack, both restoring
  runtime `10.0.15-ankus.4`. The preloaded hook's loop of 1,000 statements took
  2.84-3.02 ms at the fastest on 0.2.38 against 4.22-6.05 ms on 0.2.37, with a
  PostgreSQL versions suite sharing the host. On Windows x64 against the EDB
  18.1 release build, which doesn't randomize allocations, the hooks sample's
  loop of 1,000 statements took about 1,570 µs against 1,555 µs before the
  change and 1,410 µs without the sample. 0.2.38 shipped from `a93d172b`
  (release run 47565152360), and nuget.org listed its seven packages about
  7 minutes after it finished. The same check from nuget.org, with the tool
  reporting that commit, passed all eight tests, and the preloaded loop took
  2.81-2.88 ms at the fastest.
- A callback into an extension and each call it made back into PostgreSQL
  still cost about 880 and 450 instructions in Ankus, which worf's cost tests
  count on every statement. Each managed entry looked up seven thread-locals,
  each through `__tls_get_addr` in a shared library. The dispatcher set a jump
  buffer even for a call that succeeded, cleared its error's field slots and
  walked the caller's memory contexts looking for `ErrorContext`. A raw call
  made four calls to check its admission and walked every recovery frame for a
  failed one. Generated callbacks now enter one `NativeCallbackScope`, which
  reads the thread's state once and restores it on exit without another
  lookup. The dispatcher sets a jump buffer only to raise a failure, leaves its
  error for the managed callback to write when it fails, and walks memory
  contexts only when `ErrorContext` has children. A raw call checks its
  admission inline, the recovery bridge counts failed frames, the pending-error
  check runs inline and generated bindings no longer zero their argument
  frames. Under callgrind the hooks sample's executor-run hook, which chains to
  `standard_ExecutorRun`, went from 1,488 to 912 instructions a statement on
  the PGDG 18.7 release package on Linux x64: about 500 for the callback and
  390 for the call back, with five thread-local lookups against 13.
- Code that PostgreSQL calls directly couldn't reach a shared aggregate without
  a lease, while pgrx's `PgAtomic::get` returns a reference that lasts as long
  as its static, and atomic fields offered only full barriers.
  `PgShared<T>.DangerousGetPointer()` and `PgAtomic<T>.DangerousGetPointer()`
  return the value's address for the backend's life. The postmaster, which
  replaces shared memory after a crash, is refused one. `ReadAcquire()` and
  `WriteRelease(value)` on `PgAtomic<T>` and `PgAtomicValue<T>` load and store
  as pgrx's `Ordering::Acquire` and `Ordering::Release` do. `Value` now reads
  after a full barrier without taking the cache line for writing, as the
  compare-exchange it replaces did, and four- and eight-byte `Add`, `Subtract`,
  `And` and `Or` use `Interlocked` directly. Runtime tests cover each ordering,
  the unaligned and other-process refusals and 80,000 concurrent updates from
  four threads. The shared aggregate and atomic backend tests write through the
  address on a managed thread, read it with acquire ordering from another
  backend, and check the postmaster's refusal before and after crash
  reinitialization. With both changes the full suite passed on Linux x64
  against the PGDG 18.7 package: 15,518 tests, with 60 skipped for other
  platforms.
- Before 0.2.39, main at `d49564d0` passed PostgreSQL versions (47596754535),
  Linux ARM64 (47596757490), platform versions for macOS ARM64 and Windows x64
  on 13 through 19 (47596760143) and .NET versions (47596762485). A consumer
  check in a fresh `ankus new` solution with shared preload added an
  executor-run hook that counts its calls and chains to `standard_ExecutorRun`,
  a test that times a PL/pgSQL loop of 1,000 row reads, and a function that
  keeps a shared aggregate's address, writes through it on a managed thread and
  reads it back with acquire ordering from a second session, against the PGDG
  18.7 package on Linux x64. On 0.2.38 from nuget.org the eight tests without
  the address function passed, and the function failed to build, since 0.2.38
  has no `DangerousGetPointer`, `ReadAcquire` or `WriteRelease`. On a local
  0.2.39 pack all nine passed, restoring runtime `10.0.15-ankus.4`. On an idle
  host the median of each run's loop medians was 1.65 ms on 0.2.39 against
  1.70 ms on 0.2.38, a gap inside the spread between runs, so callgrind's
  counts above measure the change. 0.2.39 shipped from `8ad8c42c` (release run
  47617544477), and nuget.org listed its seven packages about 9 minutes after
  it finished. The same check from nuget.org, with the tool and
  `Ankus.Runtime` reporting that commit, passed all nine tests.

- A power outage on 2026-11-23 cut CI run 45292881030 for #225: the Linux and
  Windows runners restarted mid-suite, and the MacBook lost DNS for about four
  minutes. Two of its three macOS failures came from Ankus's generated binding
  project, which restored with NuGet audit on and warnings as errors, so an
  extension build failed with NU1900 whenever no source could supply
  vulnerability data, even with every package cached. That project restores
  only the SDK packs the consumer's own restore audits, so it now turns NuGet
  audit off. A new test points `auditSources` at a closed port and builds a
  companion from a local feed; it failed with NU1900 and NU1905 before the
  change and passes after it. The third failure downloaded MSTest.Sdk for a new
  consumer, which needs the network. 0.2.32 shipped both changes (release run
  45310136128). From nuget.org on Linux x64 with PostgreSQL 18.6, 0.2.31
  rejected `ankus start --postgresql-conf logging_collector=on` and failed a new
  extension's build with NU1905 in the binding project when its NuGet audit
  source was unreachable; on 0.2.32 the server started with the collector on,
  `pg_rotate_logfile()` returned true, and the same build passed. nuget.org
  listed the seven packages about 7 minutes after publishing.
- Development clusters wrote `logging_collector = off` and
  `log_destination = 'stderr'` and rejected both settings, so the single file
  `pg_ctl -l` writes grew without limit and PostgreSQL could not rotate its
  own logs. pgrx passes every `--postgresql-conf` setting to the server. Ankus
  now leaves both to PostgreSQL's defaults and passes them through, so
  `--postgresql-conf logging_collector=on` and PostgreSQL's other logging
  settings rotate the server's logs. A new test starts a cluster that way
  through the tool, rotates with `pg_rotate_logfile()`, and finds a logged
  message in the file `current_logfiles` names and not in Ankus's file. On
  Linux x64 with PostgreSQL 18.6 it passes, with the existing cluster and
  diagnostics tests. #225's CI (45297252927) passed on Linux x64, Windows x64
  and macOS ARM64, each job running all 1,415 build and 5,642 integration
  tests with none failed.
- A development cluster start that failed after PostgreSQL handed its output to
  the logging collector reported only `redirecting log output to logging
  collector process`. The error itself, such as another server holding the
  port, went to the file `current_logfiles` names. It showed up on Windows
  after a log tool turned the collector on in `postgresql.auto.conf` while
  another Ankus home's cluster held the same port. A start now records the
  collector's files first, and a failed start reports the text the collector
  added during it. The collector's own process can name its file after the
  postmaster exits, so when that start's stderr shows the hand-off the report
  waits up to 10 seconds for the postmaster's last message. A new test fails
  `ankus start` on a held port with the collector turned on by
  `--postgresql-conf` and then by `postgresql.auto.conf`, both appending to one
  day-named file. Before the change each printed only the hand-off; now each
  prints its bind failure once, and the cluster starts once the port is free.
  Unit tests cover a late `current_logfiles`, csvlog-only output, a log
  directory outside the data directory, and files the snapshot never saw or
  rotation emptied. #280's CI (47921747696) passed on Linux x64 and macOS ARM64
  with PostgreSQL 18 and on Windows x64 with 17, each job running all 15,586
  tests with none failed, and the full suite passed on Linux x64 against the
  PGDG 18.7 package. Before 0.2.40, a consumer check on Linux x64 with PGDG
  18.7 started a cluster in a new home, added `logging_collector = 'on'` to
  its `postgresql.auto.conf`, stopped it, held its port with another listener
  and started it again. 0.2.39 from nuget.org printed only the hand-off. A
  local 0.2.40 pack printed the collector's file with the bind failure, and
  both started once the port was free. 0.2.40 shipped from `e9ba8ade` (release
  run 47943314397), and nuget.org listed its seven packages about 7 minutes
  after it finished. From nuget.org, with the tool reporting that commit, the
  same check printed the bind failure on Linux x64, and on Windows x64 with
  PostgreSQL 18.6 a second Ankus home whose cluster held the same port made
  the first home's start print the collector's bind failure.
- .NET 10.0.16 and 11.0.1 shipped on 2026-12-08 as security releases. Six of
  their fixes are in library code Native AOT compiles into an extension that
  uses it: CVE-2026-128145 in the JSON and CBOR readers, CVE-2026-133284 and
  CVE-2026-133301 in TLS authentication on Linux, CVE-2026-133285 in the ZIP
  reader, CVE-2026-133293 in asynchronous sockets on Windows and
  CVE-2026-136570 in System.Text.Json. Both lines move to them. The fork
  branches `ankus/runtime-10.0.16` and `ankus/runtime-11.0.1` import
  dotnet/dotnet's shipped `src/runtime` (10.0.16: tree `0305c2f7`, dotnet/runtime
  `e90aefe1` plus 82 files of release changes; 11.0.1: tree `994a200e`,
  dotnet/runtime `ee358105` plus 68 files) and merge it over the previous fork
  branch. Every conflict was in a file the two shipped versions changed, so
  each took the new release's side, and the fork's patch set, compared line by
  line, is identical before and after. The one exception is the patched Pkcs
  package the build tasks referenced: upstream now downloads NuGet.Packaging
  without restoring its dependencies on 10.0 and uses the SDK's on 11.0, so the
  fork drops it. Runtime and compiler-host packages become `10.0.16-ankus.1`
  and `11.0.1-ankus.1` with ILCompiler 10.0.16 and 11.0.1, `Ankus.Runtime`'s
  System.Formats.Cbor and `Ankus.PgConfig`'s System.Diagnostics.EventLog move
  to 10.0.16, and CI builds the `net11.0` line with SDK 11.0.101. On Linux x64
  with Clang 23.1.2, every documented fork probe case passes on both branches
  on its first run: 50 on 10.0.16 and 47 on 11.0.1, which has no debug-header
  probe. They cover the retained-service and descendant checks under the
  workstation collector and under server GC with fixed and dynamic heap counts,
  active-GC with both collectors, host shutdown, signal masks, host signals,
  lock statics, delayed threads, debug headers and every diagnostics script,
  and `dotnet-trace report` opens all five traces. #285's CI (48184854672)
  built both runtimes on Linux x64, macOS ARM64 and Windows x64 with SDK
  10.0.405, and each test job ran all 15,586 tests with none failed. On main
  `dc830dac`, the PostgreSQL versions run (48190248310) passed Linux x64 13
  through 17 and 19, the platform versions run (48190252367) passed macOS
  ARM64 13 through 17 and 19 and Windows x64 13 through 16, 18 and 19, the
  .NET versions run (48190256433) passed the `net11.0` line on Linux x64,
  macOS ARM64 and Windows x64, and Linux ARM64 (48190260539) passed both
  lines with PostgreSQL 18. Each of those 23 jobs ran all 15,586 tests with
  none failed. 0.2.41 shipped from `cc66c27f` (release run 48223116775), which
  built both runtime lines for all five runtime identifiers, and nuget.org
  listed its 27 packages about 23 minutes after it finished. A consumer check
  on Linux x64 with PGDG 18 used its own tool path, package folder, HTTP cache
  and Ankus home. With 0.2.40 from nuget.org, new `net10.0` and `net11.0`
  solutions restored runtimes `10.0.15-ankus.4` and `11.0.0-ankus.4` with
  System.Formats.Cbor 10.0.15 and passed their 7 tests each. After the tool
  update to 0.2.41, which reported `cc66c27f`, and `ankus upgrade`, they
  restored `10.0.16-ankus.1` and `11.0.1-ankus.1` with System.Formats.Cbor
  10.0.16 and passed the same tests.
- Scheduled platform versions run 44559769049 lost one Windows/PostgreSQL 16.15
  case before its test body ran. One second after `initdb` shut the new cluster
  down, the server started, and its checkpointer exited with `FATAL: incorrect
  checksum in control file` while the startup process was finishing. The
  postmaster restarted every process, and the fixture's first connection got
  `57P03`. On Windows each PostgreSQL server process reads `pg_control` again
  with a plain `read()` as it starts, without `ControlFileLock` (REL_16_STABLE
  `SubPostmasterMain`, and `launch_backend.c` on master), so a process that
  starts while another rewrites the file can read a partial copy. The two
  earlier Windows losses recorded below were new backends that read it during
  a checkpoint. `PostgresTestCluster` now retries a startup whose log shows
  that message with a fresh cluster, under the port-collision retry's limit of
  three attempts, so tests that check the log for a restart still see a clean
  one. A connection the fixture opens is retried up to twice more when it
  closes without a server error and the log shows a new occurrence; a `57P03`
  from a restart mid-test still fails. New tests corrupt `pg_control` before
  the first start (the postmaster's own read reports the same message) and,
  on Windows, under a running server between connection attempts. Npgsql's
  default `GssEncryptionMode.Prefer` reopens once after any failure, so one
  attempt can start two backends, and the Windows tests count at least one
  occurrence per attempt; the first CI run's exact counts saw two. On Linux x64
  with PostgreSQL 18.6 the startup test failed with that message before the
  change and passed after it, and the bounded test passed. #222's CI
  (44649677415) passed on Linux x64, Windows x64 and macOS ARM64, with all four
  new tests passing on Windows, and on `fd2d3aee` the Windows/PostgreSQL 16 job
  of the platform versions run (44655811215) passed all 5,641 integration
  tests. 0.2.31 shipped the change (release run 44664475117; the runtime
  packages were unchanged and skipped). From nuget.org on Windows x64 with
  PostgreSQL 18, a cluster whose `pg_control` was corrupted under it failed its
  connection after one attempt on `Ankus.Testing` 0.2.30, with two backends
  reading the file, and after three on 0.2.31, with six; neither restarted the
  server, and both connected once the file was repaired. nuget.org listed the
  seven packages about 7 minutes after publishing.
- A Native AOT library could abort without a message on its first contended
  lock. The runtime reads the lock spin settings when a lock is first contended,
  and that can happen inside a class constructor while another thread runs a
  different one. On Unix, reading `DOTNET_Lock_SpinCount` marshalled the name
  through `Encoding.UTF8`, and the first `AppContext` access decoded the runtime
  configuration through it, so contention inside UTF8Encoding's class
  constructor found `Encoding.UTF8` still null. The `TypeInitializationException`
  then failed the process, and its message could not be written through the
  broken encoder. Dependabot's docs update hit it once in the host-signals probe
  on a hosted Ubuntu runner (job 133828560017 of run 44020496969); across the 473
  runtime builds since 2026-10-13 that ran the probe, that is the only failure.
  Stock 10.0.15 Native AOT behaves the same. The fork now reads the two settings
  with `getenv` on Unix, parses them by hand with `Convert.ToInt16`'s and
  `short.Parse`'s rules, which also keeps the parse from constructing
  `CultureInfo` when a setting is present, and decodes `AppContext`'s
  configuration with `Utf8.ToUtf16`. Over 7.6 million inputs in the en-US, tr-TR
  and invariant cultures the hand parser matched the shared one, and over 3.3
  million byte sequences, including every code point, the decoder matched
  `Encoding.UTF8.GetString`. The new `lock-statics` fork probe races
  `Encoding.UTF8` against another class constructor in 200 fresh processes after
  every Linux and macOS runtime build. On Linux x64 the previous runtimes aborted
  52 to 62 (10.0.15) and 51 to 102 (11.0.0) of 200 processes per run, and a
  first fix that left `AppContext` alone still aborted 120 of 200 in CI; core
  dumps showed `TryInitializeStatics` reaching `Utf8StringMarshaller` and then
  `AppContext`'s class constructor from inside UTF8Encoding's. The corrected
  10.0.15 and 11.0.0 runtimes (fork commits `aaba10bb` and `2ea08c6c`) each
  passed 10,000 processes on debian-dev, half of them pinned to four CPUs. On
  macOS ARM64 the probe passed 200 of 200 even on that first fix, so it detects
  this race on Linux only. Windows x64 reads the environment as UTF-16 but
  decoded `AppContext`'s configuration the same way; the probe's Unix host does
  not run there, so a scratch supervisor loaded the same library in fresh
  processes on the Windows CI host. The race failed 19 of 1,000 on
  `10.0.15-ankus.2` with fail-fast status 0xC0000602 and none of 3,000 on the
  corrected runtime. Packages become `10.0.15-ankus.3` and `11.0.0-ankus.3`.
  #219's CI (44364384728) passed on Linux x64, Windows x64 and macOS ARM64. On
  `93819568` the PostgreSQL versions run (44370162510)
  passed Linux x64 13, 14, 15, 16, 17 and 19, Linux ARM64 (44370167455) passed
  both lines, and the .NET versions run (44376597493) passed `net11.0` on Linux
  x64, macOS ARM64 and Windows x64. The probe passed 200 of 200 in every Linux
  and macOS runtime build of both lines, and every test job ran all 1,414 build
  and 5,637 integration tests with none failed. Intel macOS builds the new
  runtime only in the release. 0.2.30 shipped the change (release run
  44408089019), and the probe passed 200 of 200 in its Linux x64, Linux ARM64,
  macOS ARM64 and Intel macOS runtime builds for both lines. From nuget.org on
  Linux x64 with PostgreSQL 18.6, new `ankus new` solutions for `net10.0` and
  `net11.0` passed their tests on `10.0.15-ankus.3` and `11.0.0-ankus.3`, and
  their libraries carry the new environment and configuration readers; on
  0.2.29 the same steps used `10.0.15-ankus.2` without them. nuget.org listed
  all 27 packages about 43 minutes after publishing.
- Dependencies move to MSTest.Sdk 4.5.3, NuGet.Configuration and
  NuGet.Versioning 8.0.0, System.CommandLine 3.0.0, and for the docs Starlight
  0.43.1, Astro 7.4.12 and markdown-satteri 0.4.10. NuGet 8.0 comes from
  NuGet.Client's `release/8.0.x`; for the settings, source and version APIs
  the tool uses it only adds publish-age settings and relaxes nullable
  annotations. System.CommandLine 3.0 adds four public members, and every
  `ankus` command prints the same help as before. A missing argument's error
  now names the argument. Starlight 0.43 changes its scoped-style strategy;
  screenshots of the home, guide, CLI reference and API pages in light and dark
  themes at desktop and phone widths match the previous build. Dependabot
  alert 6 reported picomatch, a transitive dependency of the docs build, under
  GHSA-fc5q-39xc-vjpf. GitHub withdrew that advisory on 2026-11-18, no
  patched release exists, and the alert is dismissed as inaccurate.
- The scheduled additional platforms run 44103986658 on `acbb210a` passed its
  seven Intel macOS suites, and its cross-architecture build failed on its
  first cache step. That job restores the Apple silicon runtime that the
  primary workflow caches from `main` and failed on a miss. CI on `main` last
  restored the entry on 2026-11-13. On 2026-11-17 hosted CI for four Dependabot
  pull requests saved more than 9 GB of NuGet, binding and runtime caches, and
  GitHub kept the repository under its 10 GB limit by evicting the least
  recently used entries, which included every runtime cache `main` had used.
  The job now builds and saves the host runtime on a miss. After CI on
  `8e450129` passed (44244897762) and its cache entry was deleted, dispatched
  run 44248400443 missed, built the runtime in 2.7 minutes and saved it, and
  the Intel runner loaded the cross-built Hello library into PostgreSQL 18.6,
  where the call returned 42.
- A PostgreSQL server with a preloaded Ankus extension could exit at startup
  under heavy CPU load with `NativeAOT fork support: host service threads did
  not detach.` Every wait in the runtime fork's fork support, and in the
  collector's fork retirement and resume, failed after 10,000 one-millisecond
  polls. Each wait is for another runtime thread that needs only CPU time: on
  each host callback the runtime starts a replacement finalizer, and leaving the
  callback waits for it to attach. On a loaded Linux x64 host, 15,168 watched
  starts left a new thread runnable without running for up to 1.4 s, and the
  failing start passed 10 s. The waits now continue until the thread finishes,
  and after 10 s and then every minute they report what they wait for and every
  attached thread with its role. The new `delayed-threads` fork probe holds each
  new runtime thread for 11 s; the 10.0.15 runtime before the change failed
  both of its cases, and both pass after it. The full probe run then found a
  second path to the same message: with server GC and fixed heaps, a finalizer
  retired before it ran managed code allocated thread-static storage in
  `Thread.OnThreadExit` after the collector was retired and waited for a
  collection that never ran.
  `ThreadStore::DetachCurrentThread` now skips the managed exit callback for a
  thread without thread statics. The retained-services probe with
  `DOTNET_GCHeapCount=4` failed 4 of 100 runs before both changes and passed 100
  of 100 after. Its inventory check also failed about one run in a hundred with
  exit 182: Linux lists a joined thread in `/proc/self/task` until `do_exit`
  releases it, and the run that caught one read state X with `PF_EXITING`, gone
  100 ms later. The probes now count only threads that have not entered
  `do_exit`. Fork commits `9d096fd0` (10.0.15) and `be3ef9cf` (11.0.0) carry the
  three changes; packages become `10.0.15-ankus.2` and `11.0.0-ankus.2`. On Linux
  x64 every fork probe case passes on both lines (retained services and
  descendants, server GC with fixed and dynamic heaps, active GC, host shutdown,
  host signals, signal masks, diagnostics with `dotnet-trace report`, delayed
  threads, and debug headers on 10.0.15), and the fixed-heap server GC case
  passed 200 of 200 runs on each line. An extension thread still running when a
  preload callback returns now delays startup until it ends, with the report in
  the server log, where it used to fail startup after about 10 s.
  `SharedPreloadWaitsForThreadsLeftRunning` leaves a 15 s thread from the
  postmaster's initializer; on `10.0.15-ankus.1` with PostgreSQL 18.7 the server
  failed to start with `host service threads did not detach` after 11.8 s.
  #208's CI (43357503967) passed on Linux x64, Windows x64 and macOS ARM64. On
  `f66c8d90` the PostgreSQL versions run (43360834034) passed Linux x64 13, 14,
  15, 16, 17 and 19, Linux ARM64 (43360837605) passed both lines, where the new
  test took 17 s, and the .NET versions run (43365018835) passed `net11.0` on
  Linux x64, macOS ARM64 and Windows x64. Every test job ran all 1,414 build and
  5,637 integration tests with none failed. Intel macOS builds the new runtime
  only in the release. 0.2.29 shipped the change (release run 43376795381). A
  new `ankus new` solution whose `[PgInitialize]` leaves a 15 s thread failed to
  start PostgreSQL 18.7 on 0.2.28 with `host service threads did not detach`,
  and on 0.2.29 from nuget.org it started and logged the wait report naming the
  thread as `other`.
- PostgreSQL 14.25, 15.20, 16.16, 17.12, 18.7 and 19rc2 (released 2026-11-12)
  fix CVE-2026-120143: SPI_finish now drops every portal whose query
  environment is the connection's, since a trigger's transition tables live
  only as long as that environment. Ankus gave a trigger callback's cursors the
  callback's lifetime instead: each SPI connection's environment is allocated
  in the callback's context, and `ankus_close_trigger_cursors` closes the
  callback's cursors before that context is deleted. On the patched releases a
  cursor opened by one `Spi` call was dropped when that call returned, so the
  next `Fetch` failed with 34000. The scheduled Linux ARM64 run (43248159890),
  whose runner installed 18.7, failed `TransitionInsertRowsMatchActualWritesAcrossOwners`
  (cursor and plan_cursor), `EscapedTransitionCursorsExpireAndBackendRecovers` and
  `SuspendedCursorCleanupKeepsTransitionEnvironmentUntilAllOwnersEnd` on both
  lines. A cursor Ankus opens in a trigger callback now takes an environment of
  the callback's own, with the same transition tables, so a connection's
  SPI_finish no longer matches it, and it still closes when the callback exits.
  A cursor that SQL declares can't read a transition table in any release, so
  only Ankus's own tracked cursors carry a trigger's environment. On a local
  18.7 build the six rows failed before the change. After it, all 123 trigger
  tests pass on 14.25, 15.20, 16.16, 17.12, 18.7 and 19rc2, and on 13.23 and 18.6,
  which lack the fix. #206's CI (43318155917) passed on Linux x64, Windows x64
  and macOS ARM64, and its CodeQL run with C analysis (43313996098) was clean.
  Linux ARM64 (43322231411) passed on main on both lines with 18.7. 0.2.28
  shipped the fix (release run 43347974324). A new `ankus new` solution whose
  statement trigger fetches a transition cursor twice failed with 34000 on
  0.2.27 and passed on 0.2.28 from nuget.org, against PostgreSQL 18.7.
- .NET 10.0.15 shipped on 2026-11-10 as a security release. The default
  `net10.0` line moves from 10.0.14 to it: the fork branch
  `ankus/runtime-10.0.15` imports dotnet/dotnet v10.0.15's shipped
  `src/runtime` (tree `670a3dbf`, dotnet/runtime `a3788b71` plus 114 files of
  release changes) and merges it. The four conflicts were between the two
  shipped versions' own version files; the fork's 147-file patch set is
  identical before and after. Runtime and compiler-host packages become
  `10.0.15-ankus.1` with ILCompiler 10.0.15. The release fixes the runtime
  denial of service in CVE-2026-109475, which covers 10.0.14, and NativeAOT
  interface dispatch templates, thread-static alignment and EventPipe writers.
  `Ankus.Runtime`'s System.Formats.Cbor dependency moves to 10.0.15 for
  CVE-2026-118747. All 39
  fork probe cases pass on the 10.0.15 branch on Linux x64: the retained-service
  and descendant checks, active-GC with workstation and server collectors
  (fixed and dynamic heap counts), host shutdown, signal masks, host signals,
  independent debug headers and every diagnostics script. CI passed on Linux
  x64, Windows x64 and macOS ARM64, and the PostgreSQL versions run
  (42953343630) on `2a8b5312` for Linux x64 13 through 19. The platform
  versions run (43211206976) on `615bad45` passed on macOS ARM64 and Windows
  x64 for every major outside CI's, each job running all 1,414 build and 5,636
  integration tests with none failed. GitHub skipped its scheduled run during
  the 2026-11-11 Actions outage, so it was dispatched by hand.
- `FreshEditorLoadPreparesDependenciesAndCompilerOptions` failed both rows on
  Intel macOS in every run since it was added (the scheduled additional
  platforms run 42825232895 on all seven majors with `net10.0`, and the
  `net11.0` run 42936862728): the stub build tool exited 134 with
  `FileNotFoundException` for its own project reference. That runner's
  temporary directory is under `/var/folders`, which macOS reaches through the
  `/var` symbolic link; the MacBook runners use a directory without links.
  Restore records a referenced project by its real path while MSBuild loads it
  by the path it was given, so the referenced library is missing from the
  executable's `deps.json`. A plain SDK solution (top project, executable,
  library) reproduces this on Linux under a symlinked `TMPDIR`, without Ankus.
  The test now resolves its directory's links first; under a symlinked `TMPDIR`
  on Linux its two rows failed before and all four `SdkDesignTimeBuildTests`
  pass after. Ankus extensions are libraries that run the packaged build tool,
  so they do not build such a chain.
- `Ankus.Testing` clusters log statements slower than a second, and PostgreSQL
  then formats the statement's bind parameters as text. PostgreSQL 13's
  `interval_out` raises "interval out of range" for an interval whose hours
  exceed 32 bits, and the error replaced the statement's result:
  `IntervalSignMatchesPostgresComparison ("maximum",1)` failed in the `net11.0`
  Windows x64/PostgreSQL 13 run (42928398818) once its first binds took about
  1.5 s, while the same test passed on Linux 13 and Windows 14. Test clusters now
  set `log_parameter_max_length = 0`, so slow statements are still logged
  without their parameters. `SlowStatementLogsLeaveParametersOut` forces that
  log line for the maximum interval: on PostgreSQL 13 it failed with 22008
  before the change and passes after it, and it passes on 18 with and without.
- .NET 11.0.0 shipped on 2026-11-10 with SDK 11.0.100. The `net11.0` line moves
  from RC3 to it: the fork branch `ankus/runtime-11.0.0` imports dotnet/dotnet
  `297acf93`'s shipped `src/runtime` as a commit on dotnet/runtime `deae2e32`
  and merges it over the RC3 port, ending at `ffd1737f`. The five conflicts
  were all upstream changes between RC3 and 11.0.0 (two version files, a QUIC test
  project, a shared-memory method and the managed HPKE check), and the build
  tasks keep the patched Pkcs package. Runtime and compiler-host packages
  become `11.0.0-ankus.1` with ILCompiler and framework packs `11.0.0`, and new
  `net11.0` solutions pin SDK 11.0.100 with no prerelease SDKs.
  `ankus upgrade` moves a solution's 11.0.100 release-candidate SDK pin to
  11.0.100 and turns `allowPrerelease` off; other SDK pins stay as they are.
  SDK 11.0.100 keeps an extension's documentation file in an optimized Native
  AOT publish, which RC2 lost, but Ankus keeps `UseOptimizedPublish` off. On
  Linux x64 with SDK 11.0.100, the fork builds and every fork probe passes on its
  first run: the eight retained-service and two descendant checks, workstation
  and server active-GC (fixed and dynamic heap counts), all diagnostics checks,
  host shutdown, signal masks and host signals. With every repository extension
  targeting `net11.0` and SDK 11.0.100, the complete suite passed on `17b1cd41`
  in the .NET versions runs for Linux x64 13 through 19 (42928344764,
  42928353733, 42928362429, 42928370812, 42928380167, 42927089481,
  42928389760), Windows x64 13 through 19 (42928398818 on its second attempt,
  42928408398, 42928417191, 42928425478, 42927089481, 42928434136,
  42928443121), macOS ARM64 13 through 18 (42932066050, 42935185637,
  42938181399, 42940944388, 42943973809, 42927089481) and Linux ARM64 18
  (42930020133). macOS ARM64 19 passed on `503112cf` (42975797002), and Intel
  macOS 18 on `bc243267` (42962029130). Before #200, Intel macOS 18 and 13
  (42936862728, 42948782136) passed every integration test and failed only its
  two editor-test rows. A
  `net11.0` extension built with SDK 11.0.100 using C# 15 union types, closed
  records, collection expression arguments and runtime async
  (`<Features>runtime-async=on</Features>`) loaded in PostgreSQL 18.6 and
  returned the expected values. SDK 11 builds in a long-lived MSBuild server
  by default, which the repository's tests turn off with
  `MSBUILDDISABLENODEREUSE`. On Linux one server process served three publishes
  of an extension that switched `AnkusPgConfigPath` from 18 to 17 and back
  through the environment and changed its source between them, and each output
  loaded in its own PostgreSQL 18.6 or 17.11 server. Intel macOS then passed
  13 on `503112cf` (42975653333) and 14, 15, 16, 17 and 19 on `71496040`
  (42987247175, 43000114844, 43013193586, 43026531207, 43041497269), each with
  every build and integration test run (1,414 and 5,636) and none failed, so
  `net11.0` is supported on .NET 11.0.0.
- `Spi.QuoteIdentifier`, `QuoteQualifiedIdentifier` and `QuoteLiteral` called
  outside a SQL callback, as in a background worker between transactions, go
  through the memory bridge, which received the UTF-8 text with a length and no
  terminator. In a UTF-8 or SQL_ASCII database `pg_any_to_server` returns its
  input unchanged, and `quote_identifier` and `quote_literal_cstr` then read to
  the next zero byte, past the managed array. A worker extension's exchange
  messages of about 85 KB or more, which .NET places on the large object heap,
  arrived with a stray `\001` byte after their JSON on PostgreSQL 18.6, in up
  to six calls in a row. The bridge now copies each piece of text into a
  terminated buffer before converting it. A native probe compiled with the
  emitted bridge passes three bytes followed by other letters and returned
  `"tblXYZ"`, `"schQRS"."tblXYZ"` and `'tblXYZ'` before the change, and
  `tbl`, `sch.tbl` and `'tbl'` after it, with the other Spi helper tests passing
  on PostgreSQL 18.6. The PostgreSQL versions run (42725928712) passed on
  Linux x64 for 13 through 19, and the platform versions run (42725867259)
  on macOS ARM64 and Windows x64 for every major, on 538f2ac1.
- `ankus init` on Windows x64 builds a release from source with meson when EDB
  has no archive for it, as for PostgreSQL 19rc1, and that build had no ICU,
  while EDB's builds of 13 through 18 and the Linux and macOS builds link it.
  An extension test that created an ICU collation failed only on Windows 19,
  with 0A000 "ICU is not supported in this build". The source build now
  downloads ICU 78.3's official Win64 MSVC build, checks it against a SHA-256
  pinned in Ankus, passes it to meson through `ICU_ROOT` with `-Dicu=enabled`,
  and copies `icuuc78`, `icuin78` and `icudt78` beside the programs, with ICU's
  license in `share\icu`. A Windows installation without `icuuc`, which only an
  earlier Ankus source build can be, is moved aside and built again; a server
  running from it fails the move and leaves it whole. On Windows x64 with
  Visual Studio 18's compiler, `ankus init --pg19 download` built 19rc1 in a new
  home; its server initialized with the ICU locale provider, imported 909 ICU
  collations, and compared `'abc' = 'ABC'` as true under a nondeterministic ICU
  collation. After its ICU libraries were removed, the next `ankus init` built
  it again with them, and a later run with `--pg18 download` reused both
  installations. The PgConfig tests passed on Linux x64 and Windows x64.
- A self-hosted runner's suites now stop when free disk space falls below
  4 GiB, after the watch reports the volumes, including macOS's swap volume,
  the checkout, the temporary folders, the SDK, NuGet and Ankus caches in the
  home folder, and the suite's largest processes by resident memory beside one
  total for all others. It first totaled the whole home folder. On 2026-12-05
  two suites at once on the macOS runner grew its swap files to 16 GiB, free
  space fell below 20 GiB, and that walk made macOS ask the signed-in user to
  let the runner service read Photos, Contacts, Desktop, Documents and
  Downloads. Each suite's generated binding compiles peak near 11 GB there, so
  that host now runs one suite at a time. On the macOS
  runner, #187's suite used about 55 GB more than usual within a few minutes,
  outside the runner temp, NuGet and `artifacts` folders the watch measured,
  and the full disk kept the runner from writing its job log, so the job's
  reports survived only in the runner's own page files. With thresholds set
  above the free space, the watch stopped a child process and printed every
  report on Linux x64 and macOS ARM64.
- Visual Studio starts design-time builds while it builds the solution, such
  as after Clean. An extension's design-time build and its real build both wrote
  `obj/.../ankus-bindings`, and the repository's design-time builds of
  Ankus.Build, the runtime, the generators and the code fixes used other global
  properties than the solution build but the same `bin` and `obj` folders. Clean
  then Build failed with CS2012 on `Ankus.CodeFixes.dll` in a developer's
  Visual Studio, where 47 of 53 extensions' design-time stamps had been deleted
  and not written again. A fresh clone built with Visual Studio 18.12's
  `devenv /build` failed on the Triggers sample's `native-records.json`, held by
  another process. Design-time builds now keep their bindings in
  `ankus-editor-bindings`, and the tools they build go to `bin/ankus-editor` and
  `obj/ankus-editor`. The editor's analyzers, build tool and binding runtime come
  from there, and the runtime reference keeps the runtime project's path, which
  the editor maps to the project. With Visual Studio 18.12's MSBuild on Windows
  x64, a solution build started together with design-time builds of every
  sample after Clean failed in 2 of 3 cycles before the change, with CS2012 on
  `Ankus.Generators.dll` and the SharedMemory sample's `native-records.json`
  held by another process, and passed 7 of 7 after it. `devenv /build` also
  built a fresh clone and three Clean then Build cycles without errors. The
  editor load test asserts that design-time builds write none of the build's
  folders and fails against the previous targets. For extensions built with the
  packaged SDK, a design-time build started with a build of the same extension
  failed 3 of 10 times on Windows x64 with 0.2.23, on `native-records.json` held
  by another process, and 0 of 10 with 0.2.24's bindings targets.
- Extension projects set `EmitCompilerGeneratedFiles`, so builds write their
  generated sources to disk. Visual Studio's CodeLens opens a reference at the
  file path of its document, and Roslyn gives a generated document a path under
  the compiler's generated-files folder, so a reference into
  `ExtensionDispatchers.g.cs` named a file that did not exist and double-clicking
  it did nothing. With Visual Studio's MSBuild and Roslyn's MSBuildWorkspace, the
  Enums sample's `AdvanceDelivery` reference resolves to
  `obj/.../generated/Ankus.Generators/Ankus.Generators.PgFunctionGenerator/ExtensionDispatchers.g.cs`,
  which now exists; before the change it resolved beside the assembly, where no
  file was written.
- Ankus.IntegrationTests removes `TESTINGPLATFORM_EXPERIMENTAL_VSTEST_RUNSETTINGS`
  and `TESTINGPLATFORM_VSTESTBRIDGE_RUNSETTINGS_FILE` once its run starts.
  Visual Studio's Test Explorer passes its runsettings in them, and the suite's
  consumer `dotnet test` runs inherited its results directory, so their TRX
  reports landed in the solution's TestResults folder and 21 tests found none
  beside their projects. With that variable naming another results directory,
  the consumer report tests failed 9 of 9 before the change and pass 9 of 9 on
  Linux x64 with PostgreSQL 18.
- Repository extensions run Ankus.Build from a copy its build stages in a folder
  named for that build (`bin/<configuration>/net10.0-tool/<build>`), instead of
  from its output folder. Visual Studio starts a design-time build for every
  extension when it opens the solution, and their binding commands held
  `Ankus.Build.dll` and `Ankus.PgConfig.dll`, so Clean Solution warned MSB3061
  for both. With Visual Studio's MSBuild, cleaning Ankus.Build while the staged
  tool is open now removes its output without warnings, and holding the output
  folder's copy instead reproduces MSB3061. The editor test asserts every binding
  command ran from the staged copy and that one stage remains, and fails against
  the previous targets. Ankus.Build.Tests also records the .NET installation
  through `NetCoreRoot`: built by Visual Studio, `MSBuildToolsPath` named
  Visual Studio's MSBuild folder, so its temporary projects pinned an SDK search
  path without SDKs and failed in Test Explorer.
- `dotnet test` and Visual Studio's Test Explorer run the Windows native tests
  without a developer prompt. Ankus.Build.Tests and Ankus.IntegrationTests
  import the x64 environment CI's `windows-toolchain` command selects, through
  vswhere and `vcvarsall.bat x64`, whenever the process lacks one, and leave out
  `Platform` as CI does. Test Explorer had reported 243 failures. From a 32-bit
  Windows PowerShell with no developer environment, `dotnet test` at the
  repository root now passes all six test assemblies on Windows x64: 15,386
  tests, 54 skipped as Linux or macOS only.
- Workflows install .NET through `.github/actions/setup-dotnet`, which puts a
  self-hosted runner's SDKs in a `dotnet` folder beside its checkout. The
  runners on each host shared one install directory, and the 0.2.23 release's
  two Windows runtime jobs extracted SDK 11.0.100-rc.3.26522.148 into it at
  once: one failed on the `hostfxr.dll` the other had loaded, and the install
  was missing six files until they were restored from Microsoft's archive. The
  Linux and macOS runner pairs had extracted the same SDK together too. A
  runner's tool cache would not separate them, since one Linux host's runners
  share it.
- The repository SDK's references to Ankus.Generators, Ankus.CodeFixes and
  Ankus.Build inherit a command-line `PublishAot`. They removed it before, so
  CI's `dotnet build Ankus.slnx -p:PublishAot=false` built each of them in two
  configurations at once, and main's quality job failed when one copied
  `obj/Release/netstandard2.0/Ankus.Generators.dll` while the other was writing
  it. The binlog of that build now shows one evaluation of every `src` project.
  `SdkToolReferenceTests` builds the copied targets in such a solution, failing
  with Ankus.Build in two configurations before the change; Ankus.Build.Tests
  passed 1,414 tests on Linux x64 (9 skipped).
- Both Native AOT lines move to the releases that fix GHSA-p3jp-9v83-76w9, the
  Brotli decoder out-of-bounds write (#173): NuGet audit reported NU1903 for
  ILCompiler 10.0.13 and 11.0.0-rc.2 and failed restores that treat warnings as
  errors. Each fork merges a commit whose tree is the `src/runtime` Microsoft
  shipped, as for 10.0.13. The 10.0.14 VMR (`0427b9abbead3fa64c6655eb4290c537397131fa`)
  still takes dotnet/runtime `6aa72daa24f66c01c3d7b6a32519e9d21396deec` and
  changes 15 files against shipped 10.0.13; `ankus/runtime-10.0.14` merges it
  without conflicts and ends at `081020a735c715386e1119b38deef62d71d93d77`, which
  also moves the fork probes from the 10.0.12 packs audit now rejects to 10.0.14.
  The RC3 VMR (`5254d8bcf59917edc1e1abc33bdf2442b77b1c70`) takes the same
  dotnet/runtime commit as RC2, `474ed963699fc29809015392738a15231aaae2de`, and
  `ankus/runtime-11.0-rc3` merges it without conflicts, ending at
  `26bd8cd2491758464345629aa1a5a4789ddd85f7` with the probes on the RC3 packs and
  SDK. The upstream tail-call epilogue fix and the patched Pkcs build tasks stay,
  since neither release has them. Packages are `10.0.14-ankus.1` with compiler
  10.0.14 and `11.0.0-rc.3.26522.148-ankus.1` with compiler
  11.0.0-rc.3.26522.148, and `net11.0` projects pin SDK 11.0.100-rc.3.26522.148.
  On debian-dev, Linux x64, `runtime-build` and `runtime-pack` pass for both
  lines with every host-shutdown, signal-mask and host-signals check, and the
  RC3 fork's own probe suite passes all 30 steps.
- A first Visual Studio build of a fresh clone failed with CS0006 in
  `Ankus.Examples.Hello.Tests` and `Ankus.IntegrationTests`, which could not find
  the Hello, Arrays, Notify and PglzInspect reference assemblies in `obj`. Before
  binding generation, an editor's design-time build compiles Ankus.Build, the
  runtime, the generators and the code fixes, and it passed Visual Studio's
  `BuildingInsideVisualStudio` on to them. Under that property MSBuild only asks
  project references for their paths, so Ankus.PgConfig, which Ankus.Build
  references, never built, and each extension's design-time build failed with
  CS0006 for its reference assembly. Visual Studio's up-to-date check takes a
  project's outputs from its design-time build, so after that failure it could
  count a sample that was never compiled as up to date and only copy its runtime
  files. The dependency build now removes the property, so the tools build their
  own references once, in the same configuration.
  `FreshEditorLoadPreparesDependenciesAndCompilerOptions` gives the build tool a
  project reference and loads once as Visual Studio does; before the fix that row
  fails with the same CS0006. With Visual Studio 18.11.2 on Windows x64, a clone
  with no `bin`, `obj` or `.vs` built all 72 projects without errors, deleting
  those four samples' `obj` outputs rebuilt them without errors, and an unchanged
  build found all 72 up to date. The repository also applies every IDE suggestion
  reported at information severity. Roslyn's release tracking reads diagnostic
  descriptors only from field initializers, so the 294 descriptors IDE0032 found
  behind pass-through properties are now internal fields, as
  `SqlTypeProviderDiagnostics` already declared its own, and callers use them
  directly. The four discard switches IDE0066 converts have arms of different
  types, so each switch expression selects an `Action` that makes the call, and
  the method then invokes it. That form exhausted ANKUS044's analysis budget in
  `ParityTemporalRecovery`, which selects one of 23 callbacks inside a loop, so
  every command in the method was reported. The flow analysis took blocks in
  the order they were queued, so the switch's join ran again after each arm and
  analyzed the callbacks chosen so far each time; it now takes the lowest
  pending block, and a callback called again from an equivalent state reuses
  its earlier result. A 24-arm generator test took more than 10,000 steps
  before and takes 1,353 now. Local helpers that reach a new state on every
  call still exhaust the budget and fail closed.
  `IsExternalInit` must stay in `System.Runtime.CompilerServices`, so it moved to
  `src/Common/System/Runtime/CompilerServices`, a folder that matches its
  namespace, and the generator links it, as dotnet/runtime shares its own copy.
  `dotnet format style --severity info` now reports nothing, and the Release
  build has no warnings. CI run 41805513744 passed all 15,386 tests on Linux x64
  with PostgreSQL 18 (58 skipped), macOS ARM64 with PostgreSQL 18 (71 skipped)
  and Windows x64 with PostgreSQL 17 (54 skipped).
- A row, composite or query cell keeps an exact copy of text that a SQL_ASCII
  database holds as bytes that are not valid UTF-8. Every cell read converted
  text to UTF-8 with `pg_server_to_any`, which raises for such bytes, so
  `PgRelationWriter.Find`, `FindConflict`, tuple copies and SPI rows failed on the
  whole row. pglogical applies these rows, and worf's apply stopped on them. The
  copy is a detached cell marked as text that does not convert: reading it as a
  managed value throws `PgException` 22021, `Get<PgDatum>` keeps its bytes, and
  writing the row back restores them. Text, `varchar`, `char`, `json` and `jsonb`
  are checked directly, and enums, arrays and custom types through their output
  text; only SQL_ASCII databases pay for the check. `SqlAsciiTextThatIsNotUtf8KeepsItsBytes`
  finds, conflicts, updates and copies such a row through a writer, a composite
  and a query, and `UntranslatableTextKeepsItsBytesAndRejectsManagedReads` covers
  the transport. Column names in such a database can hold the same bytes, so each
  byte of a name that is not valid UTF-8 reads as an unpaired low surrogate from
  U+DC80 to U+DCFF and travels in that surrogate's three-byte form, which valid
  UTF-8 never holds; rows, query columns and anonymous records keep the name's
  exact bytes. `SqlAsciiColumnNamesThatAreNotUtf8KeepTheirBytes` finds and
  rewrites a row by such a name, reads it from a query, and sends a record with
  it, and `PgAttributeNameTests` covers the escape.
- A recoverable `RunInSubtransaction` scope now recovers DDL that fails inside a
  managed utility hook. The hook's raw `standard_ProcessUtility` failure was
  recorded on the enclosing scope, although the hook's own native frame owns it
  and the statement's subtransaction rolls it back. That rollback runs relcache
  invalidation callbacks; a managed one found the stale scope failure in its
  binding check, so its dispatcher raised during `AbortSubTransaction`, and the
  backend ended with "Unable to recover PostgreSQL state after a guarded SPI
  failure", then hung exiting while it held its locks. Without such a callback
  the stale failure still blocked the rest of the scope. A scope's failure now
  applies only at the callback depth where the scope runs its work, which is how
  native recovery frames already nest. `UtilityHookDdlFailureRecoversInsideRecoverableScope`
  runs an overlapping partition directly and through PL/pgSQL `EXECUTE` with the
  hook and a managed relcache callback installed; before the fix both cases hit
  that FATAL on PostgreSQL 18. The runtime test
  `NestedCallbackRawFailureLeavesEnclosingScopeUsable` covers the managed rule.
- The patched runtime now finds the return address of a thread that a GC
  suspension stops in a self-recursive tail call's epilogue on Unix x64. This is
  upstream's fix for dotnet/runtime#135912 (#135990), which no release branch
  carries; both lines take it with its regression test, as fork commits
  `8f71811a046` (10.0.13) and `5b9c21283a5` (11.0 RC2). Such an epilogue ends in
  `pop …; jmp` to the method's own entry. The runtime treated it as body code,
  applied the body's unwind rule to a stack pointer the epilogue had already
  raised, and wrote the return-address hijack into a slot of the caller's frame
  while it kept the real value where the collector couldn't update it. A
  hosted-runner CI run (41212614226) hit this in the compiler itself: `ilc`,
  which embeds the same runtime, threw a `NullReferenceException` reading
  `GraphBuilder._graph` while building generic cycle information.
  `ForEachEmbeddedGenericFormalWorker` ends its array, byref and pointer cases
  with such a tail call, and its body rule (`CFA = rsp+112`) puts a misplaced
  hijack on the `GraphBuilder` constructor's `this` (`rbp-0xe8`) or
  `EmbeddingStateList._builder` (`rbp-0xc0`). Once the collector moves the
  builder, restoring the hijacked slot leaves the old address there, and the
  next edge reads `_graph` from freed memory. The window is one epilogue, so
  23,258 hello-world compilations on hosted runners and 1,400 extension
  compilations on a Linux host, with and without a 64 KB gen0 budget, didn't
  reproduce it. Upstream's regression test, which forces collections while
  `ImmutableSortedDictionary` searches recurse through such a tail call, did: on
  hosted Ubuntu 24.04 runners, 75 runs on 10.0.13-ankus.1 ended in 54 Access
  Violation crashes in `ImmutableSortedDictionary.Node`, 19 runs over the
  300-second limit and 2 passes, and 75 runs on the fixed runtime in no crash,
  38 passes in 79–291 seconds and 37 runs over the limit. CI run 41262683606
  built the fixed runtime on Linux x64, macOS ARM64 and Windows x64 and passed
  the complete suite on each (15,371 tests, none failed; PostgreSQL 18, 18 and
  17). Extensions on Linux x64 and Intel macOS embed this runtime too, so the
  fix ships as **10.0.13-ankus.2** and **11.0.0-rc.2.26504.105-ankus.2**.
- Security checks run on every change. `SECURITY.md` describes private
  vulnerability reporting, Dependabot proposes NuGet, workflow and site updates
  weekly, secret scanning and push protection are on, and
  [Picket](https://github.com/willibrandon/picket) scans each change; its one
  false positive, a test key, was rewritten rather than ignored. The `CodeQL`
  workflow runs the `security-and-quality` suite on C#, workflows and the site's
  TypeScript, and on `main` a dedicated Linux runner traces the C bridge and
  fixtures that the integration tests compile. `eng/Ankus.CodeQl.cs` fails the
  workflow on any result. The first scan reported 3,181 C# results; all are fixed
  in code except 89 that describe code which must stay, each marked with a
  `// codeql[rule]` comment saying why: catches that hand every exception to
  PostgreSQL at the native boundary or report a cleanup failure with the one that
  caused it, two `GC.Collect` test helpers, interpolated SQL that `Spi.Sql` binds
  as parameters, and resources whose ownership passes elsewhere. A local scan of
  the committed tree reports zero unsuppressed C# and workflow results. Code
  scanning keeps a marked result open, so on `main` the same app dismisses its
  alert as won't fix with the comment's reason, and reopens it if a later
  analysis reports the result without the comment. CI run
  38489425334 passed on Linux x64, macOS ARM64 and Windows x64, and the Linux
  version matrix 38491737010 passed the complete suite on PostgreSQL 13 through
  19 beta 4.
- The traced C now passes CodeQL too. Its first scan reported 8,450 results in
  the emitted bridges and the fixtures composed from them. 7,524 came from two
  queries that read every `PG_TRY` as a stack address escaping into a global,
  since it links a jump buffer on its own stack into `PG_exception_stack`; a
  comment cannot mark a macro expansion, so `.github/codeql-config.yml` turns
  those two off and says why. The rest are fixed in the generator: a `PG_TRY`
  nested in another names its variables apart, through PostgreSQL's
  `PG_TRY(name)` from 16 and the same expansion before it; node layouts and an
  extension's base types are tables; long cases of the memory and list switches
  are functions; a strict function's NULL checks and frees are loops; handles
  are found through one checked lookup; and long functions and fixtures explain
  their steps. Local scans of the PostgreSQL 13 and 18 bridges of every sample
  and test extension, and of the fixtures, report no results. Generator and
  runtime unit tests pass (5,033 and 2,489). The complete PostgreSQL 18 suite on
  Linux x64 passed 14,935 of 14,987 with 52 platform skips before the last three
  memory switch cases moved into functions; the 763 memory, allocator, list,
  node and ownership backend tests pass after it, and the PostgreSQL 13
  integration suite passed 5,523 of 5,540 with 17 platform skips.
- The pinned runtime stopped building once its CI cache was evicted. October's
  .NET security release reports CVE-2026-70162 and CVE-2026-84008 against
  `System.Security.Cryptography.Pkcs` 9.0.6, which `NuGet.Packaging` brings to the
  runtime's installer and Crossgen2 build tasks, and the runtime build treats
  NuGet's audit warnings as errors. Fork commit `f97c4de` makes those tasks
  restore the patched 10.0.13; they only run during the build, so the runtime and
  compiler packages keep version `10.0.13-ankus.1`. The unpatched tree reproduces
  the failure and the patched one restores both tasks and the ILCompiler publish
  project. Ankus's own 72 projects have no vulnerable package. On the new commit,
  Linux version run 38523429618 passed PostgreSQL 13, 15, 16, 17 and 19 beta 4,
  and 14 failed one Valgrind case whose five-second startup timeout expired
  before PostgreSQL reached its preload on the shared host; it now allows 30
  seconds. Platform-version run 38523432351 passed macOS ARM64 13, 14, 16, 17
  and 19 beta and Windows x64 13–16 and 19. The macOS 15 suite passed, but
  runner cleanup failed when another runner's job kept the shared compiler
  server busy; cleanup now reports that as a warning. A host restart cut off
  Windows 18. Both cells then passed on `badb5d0`, the scheduled Linux run passed
  every major including 14, and Intel macOS passed 19 beta, whose earlier
  failures were the writer and `pg_dump` cases fixed since. CI on a merged
  Dependabot update later failed one Windows consumer restore with `NU1900`:
  both Windows runners share one account's NuGet HTTP cache, and NuGet's audit
  found a cached response still open in the other runner's restore. Each
  dedicated runner now keeps its own HTTP cache. A macOS CI suite then sat for
  over an hour on a consumer `dotnet publish` with no CPU use. Its managed stacks
  showed a deadlock inside the SDK between CLI telemetry and MSBuild's logging:
  the telemetry setup loaded an assembly whose load event MSBuild logs under its
  logging lock, while MSBuild, holding that lock, gave the telemetry an event
  that needed the same load. The workflows and the integration suite now turn
  CLI telemetry off.
- `ankus status` and `ankus info` seemed to hang when run from a large solution's
  directory, such as this repository's root. Without `--pg`, these commands use
  the PostgreSQL selection of the project or solution in the current directory.
  Reading it started one `dotnet msbuild` evaluation per project and per
  reference, one after another, and evaluated shared references again for every
  project: 46 seconds here on Linux and minutes on a slower machine. Projects are
  now evaluated side by side, each project and property set once, and results are
  still read in solution order, so the selection and the first reported problem
  are unchanged. The same commands take 6 seconds here, and `ankus test` on a
  solution benefits too. A failure stops the remaining evaluations and waits for
  their processes. New PgConfig tests cover a shared reference and the order of
  reported problems; the 52 selection and cluster backend tests pass on Linux x64
  with PostgreSQL 18.
- Test logs no longer accumulate without bound. Every run adds a server log per
  cluster and a binary log per extension publish, and nothing removed them: one
  validation checkout held 21,866 files and 6.4 GB under `artifacts/test-logs`,
  and an extension project's `bin/ankus-test-logs` grows the same way. pgrx keeps
  server output in memory for its failure report, so it has nothing to clean.
  The first cluster a test process starts in a log directory now removes the
  server logs, the files their collector keeps beside them (on Windows, PostgreSQL's
  stderr and the event sidecars) and the publish binary logs that the fixtures
  named, once they are seven days past their last write, and leaves every other
  file. The integration suite expires its own `artifacts/test-logs` the same
  way, and the package pack logs it writes into `artifacts` now keep one fixed
  name per package. Tests cover the recognized names, a prune beside foreign and
  recent files, and a real cluster start; with the cluster tests they pass on
  Linux x64 with PostgreSQL 18 (35 of 35).
- `PgHeapTuple.Set`, which triggers and custom scans call for every row, now
  skips the generated-mapping registries for built-in types such as `string` and
  `long`. It looked up the type's datum mapping and arrays first because a
  generated mapping could claim a built-in type, and then SPI parameters and tuple
  cells would have converted it differently. The datum and custom type registries
  now reject a type with a built-in conversion, or one whose array has one (`byte`
  for `bytea`), as Rust's coherence rules do for pgrx, so `Set` caches each
  built-in type's OID. Two new in-backend benchmarks went from 63.8 to 26.9 ns
  for a text cell and from 73.0 to 28.3 ns for an `int` cell, and the
  `NumberScan` sample's rows from 189 to 157 ns; details are in the
  [guard-tier evidence](docs/contributing/evidence/guard-tiers.md#managed-custom-scans).
  Runtime (2,490) and generator (5,033) tests pass, as do the 365 trigger,
  custom scan, composite and tuple backend tests on Linux x64 with PostgreSQL 18.
  CI 38615376583 on 81cd651, which includes the log retention change, passed on
  Linux x64, macOS ARM64 and Windows x64. Its first CI run had failed on Windows,
  where PostgreSQL writes stderr beside the retained log and the log appears only
  when read; retention now covers every file named after a cluster's log.
- .NET 11 RC2 (SDK 11.0.100-rc.2.26504.105, 2026-10-13) was checked against the
  `net10.0` target, as RC1 was. Its Native AOT publish skips the full build, so
  the output directory stays empty, yet it still copies the documentation file
  from there; extensions with documentation could not publish, and a plain
  `PublishAot` console app fails the same way. `Ankus.Sdk` defaults `UseOptimizedPublish` to
  `false`, which keeps the SDK 10 publish path and output. The test fixture's
  publish no longer inherits the MSBuild paths of the SDK that ran the tests,
  which had loaded SDK 11 tasks into an SDK 10 build. `dotnet sln add` now
  rejects a project that a reference adds again, and CA2026 flags an undisposed
  `JsonDocument`; one test each changed. With SDK 10.0.402 beside RC2 for the
  generated consumers, the complete PostgreSQL 18.6/Linux x64 suite passed
  14,956 of 15,010 with 52 platform skips. The two failures are an editor-load
  test's rows that see RC2's preview notice, which release SDKs do not print.
  On the stable SDK, CI 38633861172 on 0903e5d passed on Linux x64, macOS ARM64
  and Windows x64; the macOS job's first attempt lost nuget.org during restore
  (NU1900) and passed when rerun.
- The runtime fork now has a .NET 11 line. Its 31 changes over 10.0.13 were
  applied to `v11.0.0-rc.2.26504.105` as one change (fork commit `34f19a015e3`,
  branch `ankus/runtime-11.0-rc2`) and adapted where .NET 11 moved the code:
  the collector is split into separately compiled files, so the fork state is
  shared through its internal header; the thread pool's semaphore and worker
  requests were rewritten, so worker retirement and post-fork recovery follow
  the new design; and EventPipe sessions now publish before they enable. Native
  AOT also links one workstation collector build into both runtime flavors, so
  that build could not tell a server collector existed and the first server
  probe saw a single heap; each collector now exports its own entry points and
  the runtime, compiled per flavor, picks the one that owns the heap. .NET 11
  removed the debug header and auto-trace that two changes touched. Built with
  Clang 19 for Linux x64, the runtime passes every fork probe: 10 retained
  service and descendant cases, workstation and server active-GC with fixed and
  dynamic heaps, all eight diagnostics suites, host shutdown, signal masks and
  host signals.
- The `net11.0` PostgreSQL major matrix is complete: with every repository
  extension on `net11.0`, the complete suite passes for PostgreSQL 13–19 on
  Linux x64 and macOS ARM64 (`.NET versions` runs from 8d495aa and 9f356ee),
  Windows x64 (the same, and fd1ce1d for 16 after its GUC race fix) and Intel
  macOS (runs 38691451402 to 38691511171 on 635ec77, one major at a time on the
  Intel runner).
- Extensions can target `net11.0`. `Ankus.Sdk` picks the runtime line from the
  extension's framework (e9e34eb), the package projects and CI build each line
  (c46e410), and `ankus new --framework net11.0` or the templates' `--framework`
  option sets the projects' framework and pins SDK 11 RC2 with prerelease
  allowed. .NET 11's Native AOT publishes the library under `TargetName`, so a
  custom library name now replaces that entry and publishes its symbols beside
  it. Releases build and verify both lines' packages on every RID, and the
  `.NET versions` workflow takes a PostgreSQL major. Retargeting every repository
  extension to `net11.0` exposed three test assumptions: native fixtures searched
  every framework's build output for the emitted bridge, the scaffold tokens were
  missing from the tool's pattern, and the design-time build test counted the
  preview SDK's NETSDK1057 notice. The fixture feed now packs both lines, and
  the framework-template consumer cases target the extensions' own framework, so
  a `net11.0` run builds and tests real .NET 11 consumers in PostgreSQL.
  On PostgreSQL 18.6/Linux x64 those changed cases pass 15 of 15 on both
  `net10.0` (SDK 10) and `net11.0` (SDK 11 RC2). The first `.NET versions`
  dispatches found three CI faults, now fixed: runtime commands rejected the
  line argument they had just gained; fork probes published from the repository
  root, whose `global.json` selects SDK 10, instead of their own directories,
  which pin each line's SDK; and on Windows the runtime checkout's own SDK kept
  build servers running, so cleanup could not delete it. Releases now install
  SDK 11 for the `net11.0` probes too. The Windows `net11.0` runtime built and
  packed on its first attempt. In `.NET versions` run 38663466641 on 6a33260 the
  `net11.0` runtime builds and passes its fork probes on Linux x64, macOS ARM64,
  Windows x64 and, in run 38663487329, Intel macOS. With every repository
  extension on `net11.0`, the complete suite passes on macOS ARM64 against
  PostgreSQL 18.6 (14,954 passed, 65 platform skips) and on Windows x64 against
  PostgreSQL 17.11 (14,973 passed, 46 skips), about 25 minutes each, and on
  Linux x64 against PostgreSQL 18.6 (14,967 passed, 52 skips) in 55 minutes, as
  it also does locally. Intel macOS passes it against PostgreSQL 18.6 (14,954
  passed, 65 skips) in 83 minutes. SDK
  11's `dotnet test` shows the test host's live output, so a binding test's
  deliberate compiler errors became annotations; that step now runs without
  setup-dotnet's compiler matcher.
- PostgreSQL 19 resets `ErrorContext` after every outermost report (commit
  89d57c1fb35), and a reset deletes the contexts beneath it. A guarded backend
  call made its per-operation context a child of the caller's, so a report
  from code running in a child of `ErrorContext` deleted that context, and the
  call then deleted it again. PostgreSQL keeps small deleted contexts on a free
  list for reuse, so the second delete listed the same storage twice and later
  contexts shared it. On Windows with PostgreSQL 19 beta 4 under `net11.0`,
  that left a cycle in the context tree, so listing contexts requested 1 GB and
  the next `pfree` saw an invalid pointer; the earlier macOS `AllocSetCheck`
  fault was the same corruption. Assertion builds miss it because a recycled
  context still looks valid. A 19 build that frees deleted contexts and
  overwrites them failed the test every time, and symbolizing the bridge
  showed the second delete. Beneath `ErrorContext` the operation now owns a
  context under `TopMemoryContext` and deletes it on every path. The test also
  creates three small contexts after the report and requires distinct ones;
  with the old bridge a normal PostgreSQL 19 build then crashes every time,
  and with the fix the memory classes pass on 19 under `net10.0` and
  `net11.0`.
- Running the complete suite on that overwriting 19 build found a second fault.
  PostgreSQL leaves `ErrorContext` current while an ERROR propagates, and
  logical decoding's handler restores whatever was current when it caught the
  error after rolling back the transaction it decoded in. Ankus's error reporter
  and the entry points PostgreSQL calls switched back to their caller's context
  before rethrowing, so when the WAL decoder sample rejected a type, that
  rollback deleted the caller's context and the next handler allocated in it.
  Catch blocks now return to the context the error arrived in before
  rethrowing, and finally blocks restore their caller's context only when no
  error has left `ErrorContext` current. A native fixture calls a failing
  function and records the context current when its ERROR arrives: a SQL
  function's error and an Ankus function's both arrive in `ErrorContext`, and
  before the change the Ankus one did not.
  With both fixes, the complete integration suite passes on the overwriting
  PostgreSQL 19 build: 5,539 passed and 17 skipped, with no assertion failure.
- The project moved to the `ankus-net` GitHub organization, with the runtime
  fork beside it, and the documentation to `https://ankus.net`, the repository's
  Pages custom domain. Package metadata, workflows, runner guards and every link
  name the new home; the site is served from the domain root, so it no longer
  needs a base path or the plugin that added one. Packages publish from the
  `ankus` nuget.org organization through a trusted publishing policy for
  `ankus-net/ankus`, and nuget.org has reserved the `Ankus` ID prefix for that
  organization.
- Linux ARM64, which pgrx supports, is now a fifth runtime identifier. Both runtime lines enabled the collector's fork checkpoints and
  the runtime's fork support only on Linux x64 and macOS; that code relies on
  POSIX fork handling rather than an instruction set, so the fork now enables
  it on Linux ARM64 too (`72c3927a21d` for .NET 10, `9692d0ff7ad` for .NET 11).
  The schema reader accepts AArch64 ELF libraries and rejects one architecture
  where the other was requested. Runtime and compiler packages, release
  verification and the release matrix gain `linux-arm64`, built on GitHub's
  hosted `ubuntu-24.04-arm` runners, and the `Linux ARM64` workflow runs the
  complete suite there on both target frameworks. The first run built both runtime lines and passed their fork probes on
  Linux ARM64. Its tests then failed to compile: plain C `char` is unsigned
  there, and bindings followed the target, so `char *` became `byte*` on Linux
  ARM64 and `sbyte*` everywhere else, and code written for one did not compile
  on the other. Bindings now map plain `char` to `sbyte` on every target, as
  Rust's `c_char` gives portable code one name, and reject a plain `char`
  bitfield on an unsigned target, where its value would read with the other
  sign. PostgreSQL's headers declare none. In `Linux ARM64` run 38706865565 on
  8b8e04e, the complete suite then passes against PostgreSQL 18 on both
  `net10.0` and `net11.0`: 14,973 passed and 52 platform skips each, in about
  72 minutes on the hosted runner.
  On PostgreSQL 13 to 17 (runs 38756151062 to 38756208956 on 0746e49) every
  test passed on both frameworks except one run-as case: the
  run-as account could not execute `initdb`. Tests stage PostgreSQL 13 to 17
  inside the workspace, and a hosted runner's home directory does not let
  other accounts search it; 18 and later run from the system package and
  passed. CI now lets other accounts search the directories above the
  workspace on hosted runners; listing them stays closed.
- PostgreSQL 19 RC1 changed an executor API. The hosted ARM64 runner installed
  `19~rc1` and every extension failed to compile: `RelationFindReplTupleByIndex`
  gained a `skipduplicates` argument (2f7bf51b7b0), because the apply worker now
  records whether its key index is the replica identity instead of deciding
  again during the search, where a concurrent REINDEX could change the answer.
  16 to 18 keep the old function and add `RelationFindReplTupleByIndexExt`.
  Beta 4 and RC1 both report `PG_VERSION_NUM` 190000, so the relation writer
  selects the form by catalog version (202610061 in RC1) and passes `true`: its
  key is always the replica identity or primary key. RC1 changed no SQLSTATE,
  type or function catalog entries. The packaged PostgreSQL 19 on the
  dedicated Linux hosts is now RC1, and the complete suite passes on it on
  Linux x64: 14,976 passed and 52 platform skips. Every runner host now has
  RC1: the packaged server on the dedicated Linux hosts, `ankus init --pg19
  download` on both Macs (which selects the newest prerelease), and a meson
  build of the checksum-verified source on Windows, the same way beta 4 was
  built there. The complete integration suite also passes on an RC1 build
  with assertions that never recycles deleted contexts and overwrites them:
  5,540 passed and 17 skipped.
- Release rehearsal 38759505000 on 0746e49 failed both Windows runtime jobs
  32 seconds into the runtime's `build.cmd`, right after its restore and
  before any compilation, and the log showed only the exit code: CI starts
  batch files through the shell, whose console the runner never reads. The
  same build passes when run as the runners' NETWORK SERVICE account with
  their environment, with both runtime lines building at once, and with both
  extracting into one empty package folder, so the trigger is not yet known.
  The release path differed from CI's in one way: it restored into the
  runners' shared package folder instead of one of its own. It now isolates
  that folder as CI does, and a batch file's output goes to a log the job
  prints. In rehearsal 38778949479 on 6ae03a5 both Windows lines then built
  and packed their runtimes, which places the fault in the shared folder,
  though its exact trigger was never captured. The job's new cleanup step
  failed instead: the runtime compiles with the compiler from Roslyn's toolset
  package, whose server the SDK's `build-server shutdown` does not reach, so
  it kept the checkout's own SDK open and `git clean` could not delete it.
  Cleanup now stops any process still running from that SDK, which only the
  job's own build uses. In both rehearsals every other runtime package job
  passed, including Linux ARM64 and hosted Intel macOS on both lines. CI
  38780573792 on 03b4375 passes on all three platforms. On 6ae03a5 one
  Windows case had failed to link: the MSVC linker rejected the object
  ILCompiler wrote with `LNK1103: debugging information corrupt`. It had never
  happened before and did not recur; it ran while manual MSVC builds of the
  runtime loaded the same host, against the rule to keep that host free while
  its runners work. If it happens again on an idle host, it needs its own
  investigation.
- The first PostgreSQL 19 RC1 platform run (38785565865 on 03b4375) failed on
  both hosts for reasons outside RC1. On macOS ARM64 the disk filled while the
  release rehearsal's two runtime builds ran beside the suite, with 20 GB of
  stale investigation trees and two profiling clusters of mine still on the
  runner hosts; those are removed. On Windows one case's cleanup was
  canceled: five tests set a short `statement_timeout` (100 ms to 1 s) to
  provoke a cancellation and then reset it on the same session, but the
  reset is itself armed with that timeout, and with two runtime builds
  compiling on the same host it ran longer. The program-cancellation test now
  gives the timed statement its own connection, configured with the timeout
  at startup, and the four that check same-session recovery retry their
  cleanup when the timeout they set cancels it.
- CI 38791251483 on 12f71f8 failed before building: restoring the CI script on
  a Windows runner reported NU1900 because another runner was replacing
  NuGet's vulnerability data in the service account's shared HTTP cache. The
  three Windows runners share that cache and a package folder, but NuGet
  coordinates them through lock files under `NUGET_SCRATCH`, which defaults to
  each runner's own `TEMP`. Since 32390ee test builds used a per-runner HTTP
  cache, but the CI script's own restore ran before that setting. The
  workflows now set `NUGET_HTTP_CACHE_PATH` beside each runner's checkout for
  the whole job.
- PostgreSQL 19 RC1 passes the complete suite on every platform CI covers:
  Linux x64 (run 38785556292, 14,976 passed and 52 skips), Linux ARM64 on
  both frameworks (38777760999, 14,976 and 52 each), macOS ARM64 (38791251393,
  14,963 and 65), Windows x64 (38791251393, 14,982 and 46) and Intel macOS
  (38785575156, 14,963 and 65). Linux ARM64 on
  PostgreSQL 13 (38777749438) passes on both frameworks with the run-as fix.
  Release rehearsal 38788408053 on be35ef6 builds, packs and verifies every
  package for all five runtime identifiers on both lines; later commits
  change only tests and documentation.
- A first user of 0.1.0 saw `dotnet build` fail with only `MSB3073: The command
  "dotnet …/Ankus.Build.dll binding-sources …" exited with code 1`. No
  PostgreSQL 18 was registered on that machine, and the build tool said so,
  but it wrote the message to standard error as plain text, which MSBuild's
  `Exec` logs as a message that the default console output hides. Every
  failure of the build tool was hidden the same way. Its first line on
  standard error is now in MSBuild's canonical error format, `Ankus.Build :
  error : <message>`, so the build reports it as an error, with the details
  after it. The not-found and not-registered messages now offer `ankus init
  --pgNN download` beside a `pg_config` path. Tests run the tool directly and
  through `Exec` and fail with the old output; a PgConfig test checks the
  registry message. This ships in 0.1.1.
- Raising the repository's default version to 0.1.1 failed six integration
  tests on every platform (CI 38814462084). Samples take their extension
  version from the package version, and the tests repeated `0.1.0` in script
  names and catalog checks. They now read each sample's `default_version` from
  its published control file, so a release no longer requires editing tests.
- 0.1.1 is released (release run 38821901839 on 0fe3c72). Its first attempt
  lost GitHub's hosted Intel macOS runner partway through building the
  `net11.0` runtime ("the hosted runner lost communication with the server");
  the re-run built it, verified every package and pushed the seven 0.1.1
  packages. The runtime and compiler packages were unchanged and nuget.org
  already had them, so they were skipped as duplicates. `net11.0` also passes
  the complete suite against PostgreSQL 19 RC1 on Linux x64, macOS ARM64,
  Windows x64 (run 38804186774) and Intel macOS (38804197997).
- After updating the tool to 0.1.1, the same user's `ankus upgrade` kept
  reporting "already current". `ankus upgrade` finds versions with `dotnet
  package search`, and NuGet keeps each feed's package listing for 30 minutes.
  The first upgrade ran at 00:52:36 UTC, before nuget.org added 0.1.1 to the
  Ankus.Sdk listing at 00:53:45, and every upgrade until that copy expired
  reused it. The tool update itself had seen 0.1.1 in the separate Ankus.Tool
  listing. Version discovery now uses an empty HTTP cache, so each upgrade reads
  the feeds' current listings; the fixed tool chose 0.1.1 on that machine
  while its stale copy remained. A test publishes a release on a local feed
  between two upgrades and fails without the change. This ships in 0.1.2.
- `ankus upgrade` also left the `ankus.tool` pin in a generated solution's
  `.config/dotnet-tools.json` at its old version, so `dotnet ankus` kept
  running the old tool. It now updates that pin in the manifest `dotnet tool
  restore` would use, found the way the .NET SDK finds it: each directory's
  `.config/dotnet-tools.json`, then `dotnet-tools.json`, from the project
  upward, stopping at the first manifest that lists the tool or is marked as
  the root. Tests check the generated solution's manifest, other tools and
  formatting, and that a manifest beyond a root one is left alone.
- 0.1.2 is released (release run 38839379088 on 87d99c5). The same user
  upgraded with it while nuget.org was still listing the release: Ankus.Tool
  and Ankus.Testing already listed 0.1.2 but Ankus.Sdk did not, and because
  each package took its own newest version, the solution mixed Ankus.Sdk 0.1.1
  with Ankus.Testing 0.1.2 (NuGet warning NU1608 on `Ankus.Runtime`). Ankus
  packages are released together with one version, so `ankus upgrade` now
  plans twice: the first pass records which Ankus packages take their version
  from the package sources, and the second moves them all to the newest
  version every one of them lists, with a note when a newer release is only
  partly listed. A test lists 0.3.0 for Ankus.Tool alone and checks that the
  package and the tool pin both move to 0.2.0 and the note names
  Ankus.Testing.
- The build on that machine then failed with only `/usr/bin/clang exited with
  1: #define __llvm__ 1`. It has Arch Linux's `postgresql-libs`, which installs
  `pg_config` but not the server headers, and discovery accepted it from
  `PATH`. Discovery now skips an installation whose server include directory
  has no `postgres.h` and names it in the not-found error. The preprocessing
  failure also put clang's macro listing before its error, so the build's
  one-line summary showed a `#define`; the compiler's error now comes first. A
  PgConfig test discovers a `pg_config` without headers, then with them, and a
  Build test checks that a missing `postgres.h` is the first line. Both fail
  without their fixes.
- 0.1.3 is released (release run 38847011548 on 94a8654) with the one-release
  upgrade, the header check and the compiler error order. nuget.org listed
  all seven packages within six minutes of the push. From nuget.org alone, a
  solution created with `Ankus.Tool` 0.1.2 upgraded to 0.1.3 after `dotnet
  tool update` (global.json, Directory.Packages.props and the tool pin) and
  its 7 tests passed against PostgreSQL 18 on Linux x64.
- The guides told users to run `dotnet new install Ankus.Templates::0.1.3`.
  The .NET 10 SDK still accepts `::` but warns that it is deprecated in favor
  of `@`, which a user saw on the first install. The README, the getting
  started guide and the CLI reference now use `Ankus.Templates@<version>`. A
  template test reads the command from all three, requires them to agree, and
  runs it as written against the test feed, failing on any deprecation
  warning. No release was needed; the packages were unaffected.
- On a Mac with Xcode, `dotnet build` of a new solution failed with only
  "Native preprocessing requires one supported Clang identity". The build ran
  the `clang` on `PATH`, which is Xcode's Apple clang 17, while Homebrew's LLVM
  20, 22 and 23 were installed but, as Homebrew does, kept off `PATH`. When
  `AnkusClangPath` is unset, the build now takes the first Clang 20 or later
  among `PATH`, Homebrew's `llvm` and `llvm@N` on macOS, `clang-N` and
  `/usr/lib/llvm-N` on Linux, and `Program Files\LLVM` on Windows; if none
  qualifies, the error names each Clang it found and its version. An explicit
  Clang that is too old reports its version and the setting to change. On that
  Mac, the 0.1.3 build tool fails and the fixed one collects and verifies the
  PostgreSQL 18 bindings. Build tests select a newer Clang over an older one
  first on `PATH`, check both messages, and read the host Clang's version.
- 0.1.4 is released (release run 38862847295 on d9a5824) with the Clang
  selection. nuget.org listed all seven packages by 07:24 UTC. On the Mac
  where 0.1.3 failed, a copy of that solution upgraded to 0.1.4 and built with
  Xcode's Apple clang 17 still first on `PATH` and `AnkusClangPath` unset.
- On Windows, the 0.1.4 build failed in the binding layout probe with
  `link.exe exited with 1: link: extra operand '/OUT:...checks.exe'`. The
  probe ran a bare `link.exe`, and outside a Developer Prompt the first one on
  `PATH` was Git for Windows' coreutils `link`, while MSVC's linker sat beside
  the `cl.exe` the build had passed by full path. The probe now links with that
  adjacent `link.exe`, and finds `llvm-objcopy.exe` on `PATH` or in LLVM's
  standard installation, as the Clang selection does. On the machine that
  failed, with Git's `link.exe` still first on `PATH`, the 0.1.4 build tool
  fails and the fixed one collects and verifies the PostgreSQL 18 bindings.
  Build tests check the adjacent linker, a compiler named without a directory,
  and a missing LLVM tool.
- 0.1.5 is released (release run 38908582715 on 1bb1ce4) with the Windows
  linker fix; its first CodeQL run flagged a `foreach` that maps its variable,
  rewritten with `Select`. On the Windows machine that failed, with Git's
  `link.exe` still first on `PATH`, a copy of that solution upgraded to 0.1.5
  and built.
- pgtail (willibrandon/pgtail#67) could not find an Ankus cluster's log: it
  read `logging_collector` only from `postgresql.conf`, where Ankus's included
  `ankus.conf` turns it off, and had no way to learn where `pg_ctl -l` sends
  the server's output. Each `ankus start` now writes that path to
  `.ankus-log` in the data directory, one line: `<label>.log`, or on Windows
  the `<label>.log.stderr.log` file the `.log` snapshot is built from. The
  `.ankus-cluster` marker stays the label alone, because every Ankus version
  compares it before using a cluster, and an older tool would otherwise refuse
  clusters a newer one had started. An integration test checks the recorded
  path, that the server's own warning reaches that file, the unchanged marker,
  and the new path after the Ankus home moves.
- 0.1.6 is released (release run 38943653260 on b0b110a) with `.ankus-log`.
  On Windows x64, `ankus start` from the 0.1.6 package in a temporary home
  wrote `pg18.log.stderr.log` to `.ankus-log`, and that file held the
  server's "ready to accept connections". A first attempt on a port already in
  use still wrote the file, since Ankus writes it before launching the server.
- The Clang search added in 0.1.4 covered Homebrew but not MacPorts, which
  keeps each LLVM release under `/opt/local/libexec/llvm-N` and links only
  suffixed names such as `clang-mp-20` into `/opt/local/bin`. pgrx's bindgen,
  through clang-sys, has no MacPorts directory either, but accepts any
  libclang 11 or later, so Xcode's always satisfies it; Ankus needs Clang 20.
  macOS now also tries MacPorts' versioned installations, newest first. On the
  Intel Mac mini, with Apple clang 17 first on `PATH` and only MacPorts LLVM
  20 installed, the 0.1.6 build tool stops at Apple clang and the fixed one
  collects and verifies the PostgreSQL 18 bindings. Build tests check the
  search order and that a MacPorts Clang wins over an older one on `PATH`.
- CI 38970927551 on 1e72b1e lost its Windows/PostgreSQL 17 test job before any
  test ran: building a test extension, the binding step could not create its
  preprocessor output file in the runner's temp directory, and Windows
  returned "Insufficient system resources exist to complete the requested
  service" (`ERROR_NO_SYSTEM_RESOURCES`). The copy uses 64 KB buffers, the
  host had 1.1 TB free on D: and 31 GB of free memory afterwards, the System
  log has no resource exhaustion event that day, the change under test only
  touches macOS, and none of the 25 previous CI runs' Windows jobs reported
  it. The job was rerun. Record it again if it repeats.
- The three Windows runners' temporary directories held about 227 GB in
  roughly 147,000 entries. Most were empty directories with random names: the
  .NET SDK's tool downloader (`ToolPackageDownloaderBase`) calls
  `Directory.CreateTempSubdirectory()` for its asset files and never deletes
  the directory, so every `dotnet tool install`, `update` or `restore` leaves
  one or two behind, and a suite leaves about a hundred.
  The space was in Ankus test roots that cancelled suites had left, such as a
  30 GB one from 2026-10-06; cleanup removed only `ankus package tests *`
  directories. `runner-cleanup` now removes every `ankus*` temporary directory
  and every empty one older than 12 hours, skipping other accounts' entries
  in a shared `/tmp` silently. Applying the same rule once by hand on the idle
  Windows host removed 172 abandoned Ankus directories and about 146,000 empty
  ones and freed about 226 GB.
- 0.1.7 is released (release run 38975555924 on 1e72b1e, after the rerun of
  CI's Windows job above). On the Intel Mac mini, with Apple clang 17 first on
  `PATH` and `AnkusClangPath` unset, a solution created by `Ankus.Tool` 0.1.7
  from nuget.org built against MacPorts PostgreSQL 18 and LLVM 20.
- Background workers never flushed their statistics (#5): `RunTransaction`
  committed without `pgstat_report_stat`, so a worker's row and I/O counts
  stayed in its own memory until it exited, and autovacuum never saw tables a
  long-running worker wrote. A job queue built on Ankus bloated until its
  throughput collapsed. pgrx's `BackgroundWorker::transaction` has the same
  gap. As PostgreSQL's worker_spi does, the bridge now reports the worker as
  active during a transaction and idle after it, flushes the counts after
  each transaction without force, which PostgreSQL rate limits, and flushes
  with force before `Wait` sleeps outside a transaction. An integration test
  starts a worker that inserts 100 rows and then waits, and requires
  `pg_stat_user_tables` to show the inserts and `pg_stat_activity` to show the
  worker idle while it still runs.
- Release run 38839379088's net11.0 macOS ARM64 runtime job warned that "a
  build server did not stop": its cleanup ran `dotnet build-server shutdown`
  while the MacBook's other runner was compiling, and the shared compiler
  server refused (`VB/C# compiler server failed to shut down`). The same
  warning appeared on two earlier macOS ARM64 jobs. Runners on one host share
  the account's compiler server, and the compiler loads analyzers without
  locking them, so the server holds nothing in a checkout and stopping it only
  interrupted the other job. Cleanup now leaves the host SDK's servers
  running; it still stops the servers of the runtime checkout's own SDK.
- A review of Ankus from building an extension with it became issues #6
  through #13, and a macOS run became #18. Each was fixed in its own pull
  request, whose CI passed the complete suite on Linux x64 and macOS ARM64
  with PostgreSQL 18 and on Windows x64 with PostgreSQL 17 on GitHub-hosted
  runners, with CodeQL clean.
  - `PgSettings.Run` (#6, PR #24, CI 39022542430) changes settings while a
    callback runs, as a function's `SET` clause does: it opens a GUC nest
    level, saves each value with `GUC_ACTION_SAVE` and the current user's
    privileges, and calls `AtEOXact_GUC` when the callback returns or throws.
    Values are checked in a subtransaction first, so a bad name, value or
    privilege is a `PgException` the caller can catch; an error that must
    roll back leaves the values to that rollback. Its integration tests cover
    each way a callback ends, nesting, a plain `SET` inside a scope and the
    three rejections, and pass on PostgreSQL 13, 15, 18 and 19 RC1 on
    debian-dev; the new C compiles without warnings under `-Wall -Wextra`
    against the 13 and 18 headers.
  - Benchmarks (#7, #9, #11; PRs #22, #19, #20, CI 39011781272, 39009051439,
    39010077689). `RollbackPerBatch` and `RollbackPerIteration` roll the
    benchmark subtransaction back natively, and a probe benchmark passes only
    when every iteration starts from an empty table. `ankus bench` warns when
    `debug_assertions` is on, and `ankus init --pgNN download --release`
    builds without assertions under its own build identity. Bench runs `LOAD`
    first and, when the server says the library needs
    `shared_preload_libraries`, preloads it and restarts.
  - Tooling (#8, #10, #12, #13, #18; PRs #21, #17, #16, #15, #23, CI
    39010899066, 39008088070, 39019199283, 39007253379, 39012397015).
    `ankus regress` stages the extension through `extension_control_path` on
    PostgreSQL 18 and later, so a read-only installation is left alone, and
    explains the requirement before 18. A failed source build leads with
    configure's or the compiler's error, keeps the output and `config.log`
    beside the installation, and finds pkg-config in Homebrew's and MacPorts'
    directories. Test clusters create the `postgres` superuser, as
    `ankus start` does, so a trusted extension's objects are now owned by
    `postgres`. Root help lists commands as `dotnet --help` does, each default
    appears once, and `schema --no-build` replaces `--skip-build`, which
    stays as a hidden alias. Installation paths are compared with symbolic
    links resolved; on the Intel Mac mini `ankus init --home /tmp/...
    --pg18 download` now installs PostgreSQL 18.6.
- Pull requests always ran on GitHub-hosted runners, 90 to 110 minutes each,
  because CI picked the dedicated runners only for pushes to `main`. A pull
  request willibrandon opens from a branch in this repository now uses them
  too; forks and other authors' pull requests stay on GitHub's. Merging the
  review's pull requests queued nine `main` runs behind the one runner with
  `ankus-linux-primary-x64`, so behemoth's two version runners carry that
  label as well. The merged runs then exposed four test problems the hosted
  runners had hidden, each fixed through its own pull request:
  - On Windows, `pg_ctl` starts the server through `cmd /c`, which can
    outlive `pg_ctl stop` while it still holds the server log, so moving or
    reading the cluster right after a stop failed in
    `StartRecordsTheServerLogPath` on every dedicated Windows run (main CI
    39041910214, its rerun, and 39041919277). A stop now waits, up to ten
    seconds, until nothing holds the log open for writing; the test passed on
    the dedicated Windows runner with the change and failed without it in the
    same round.
  - `RegressLeavesAReadOnlyInstallationAlone` looked for the probe's control
    file, which an earlier test can already have installed into the staged
    copy; it now compares the directories before and after (main CI
    39042214181).
  - `ValgrindStartupFailureRecovers` gave a start under Memcheck five seconds
    to reach a failed bind; on a busy runner it timed out first (main CI
    39042224967). A failed bind ends the start when the server exits, so it
    uses the normal startup timeout.
  - The Subscriber sample's `unsubscribe` never waited for its terminated
    worker: its loop began with `pg_stat_clear_snapshot() IS NULL`, and a
    void result is not null. When the provider's slot drop finished first,
    dropping the origin failed "in use by PID" (CI 39056254299). It now
    clears the snapshot in its own statement before each check.
  The Docs workflow also gained a `pages` concurrency group after two merges a
  minute apart collided on one Pages deployment (Docs run 39041919234).
- 0.2.0 is released (release run 39070043803 on 2b69103, after CI 39067583224
  passed on the dedicated Linux, macOS and Windows runners with CodeQL clean).
  The hosted Intel macOS net10.0 runtime job lost its runner mid-build, as it
  has before, and passed on rerun. The seven 0.2.0 packages were pushed and
  the unchanged runtime packages skipped; nuget.org listed all seven within
  four minutes. On debian-dev, `Ankus.Tool` 0.2.0 from nuget.org created a
  solution whose 7 tests pass against PostgreSQL 18, and a function added to
  it returned `250ms|5s` from `PgSettings.Run("lock_timeout", "250ms", ...)`
  under `ankus run` with the session at `5s`. `ankus run` still installs into
  the PostgreSQL installation, so Debian's read-only packages need a writable
  build there, as `ankus regress` did before PostgreSQL 18 staging.
- Every Ankus project failed to build in Visual Studio 2026, whose MSBuild
  runs on .NET Framework. `Path.GetDirectoryName("")` throws there, and the SDK
  and Ankus.Testing called it on an empty `AnkusPgConfigPath`; the binding
  compiler took the .NET SDK from `MSBuildToolsPath`, which under Visual
  Studio is its own MSBuild folder; the 89-character binding file name pushed
  a project about 120 characters deep past the 260-character limit that
  MSBuild on .NET Framework enforces without Windows long paths; and every
  test project got MSB3270, because the SDK marked the extension's IL x64 for
  its runtime identifier, which only the .NET Framework reference resolver
  can read. PR #35 skips the empty lookups, uses `NetCoreRoot` and
  `NETCoreSdkVersion`, keeps 16 digits of the binding identity in the file
  name (the assembly still embeds and verifies all 64) and defaults
  `PlatformTarget` to `AnyCPU`. `VisualStudioBuildsNewSolutionCleanly` builds
  a new solution with Visual Studio's MSBuild on Windows, with and without an
  explicit pg_config, and requires no errors or warnings.
- 0.2.1 is released (release run 39119671753 on 2b5c98f). The first 0.2.1 run,
  39112874049 on 9f694a5, failed in both Windows runtime jobs: Visual Studio
  18 Insiders on the runner host had updated itself overnight from MSVC 14.51
  to 14.52.37025, which reports C4047 in the runtime's `dn-umap.c` (a `bool`
  function returning a pointer), and the runtime's `init-vs-env.cmd` picks
  the newest Visual Studio including previews unless a developer environment
  is active. CI never noticed because its runtime build is cached by fork
  commit. PR #38 runs the `windows-toolchain` step, which activates the newest
  stable Visual Studio (18.11, MSVC 14.51.36231), before both runtime builds;
  a release dry run, 39114517547, then built every package. Upstream
  dotnet/runtime still has the same `dn-umap.c` code, so it will meet this
  warning when a stable MSVC adopts 14.52. Nothing from the failed run reached
  nuget.org, so its release and tag were recreated at 2b5c98f. nuget.org
  listed all seven packages within four minutes. On Windows x64, `Ankus.Tool`
  0.2.1 from nuget.org created a solution that Visual Studio 2026's MSBuild
  built with no errors or warnings, and its 7 tests passed against
  PostgreSQL 18. Two intermittent failures on the dedicated runners were also
  fixed: `TraceScanRunsParallelIndexChildren` now vacuums until its shared
  table is all-visible (PR #39), and a Windows `ankus bench` install that
  failed once with only "Access to the path is denied" now names the file
  (PR #37); record it again if it repeats.
- `dotnet test` in a fresh clone on the MacBook, from an interactive shell
  whose `PATH` starts with Xcode's Apple clang 17 and with no staged runtime,
  failed 5,856 of 15,093 tests. The integration suite's setup ran
  `binding-call-sources` without a compiler, and the record, collection and
  header-inspection paths took the first `clang` on `PATH`; only
  `binding-sources` used the Clang 20 search added in 0.1.4. CI never saw it
  because its macOS job puts Homebrew's Clang first. The build tests also
  passed `clang` from `PATH` themselves, `SelectsTheHostClang` required it to
  be Clang 20, and the package consumer tests packed the runtime from a local
  stage even though the guide says a released runtime needs none. PR #41
  routes every unnamed compiler through `ClangSelection.ResolveAsync`, gives
  the build tests one helper using the same search, packs only a staged
  runtime and otherwise restores the published one, and drops the guide's
  `PATH` instruction. In a copy of that clone, under the same shell, the
  complete suite then failed only the two tests the change rewrites, and both
  pass there now.
- 0.2.2 is released (release run 39209782227 on aab38a0, after CI
  39207671181, CodeQL, Docs and the secret scan passed). All seven packages
  were pushed and listed on nuget.org. On the MacBook, with `/usr/bin/clang`
  first on `PATH`, `Ankus.Tool` 0.2.2 from nuget.org created a solution whose
  7 tests passed.
- 0.2.24 is released (release run 42163399869 on 07908815, after CI, CodeQL,
  Docs and the secret scan passed on that commit). It carries #186, which keeps
  Visual Studio's design-time builds out of the folders of the build beside
  them, and #185, which writes extensions' generated sources to disk for
  CodeLens. #187's first macOS suite failed when the runner's disk filled;
  10-second samples of the rerun showed swap on macOS's VM volume grow from
  2 GB to 15 GB and back within three minutes, and #188 now stops a suite below
  4 GiB free. The disk and swap stayed above 56 GB free and at 3 GB during
  main's suite and the release's runtime builds on the same Mac. nuget.org
  listed every package within 6 minutes of publishing. On Windows x64 with
  PostgreSQL 18, its own package folder and HTTP cache, a design-time build
  started with a build of the same extension failed 0 of 10 times with
  `Ankus.Sdk` 0.2.24 from nuget.org, which writes `ankus-editor-bindings` and
  `ExtensionDispatchers.g.cs` under `obj`, against 3 of 10 with 0.2.23, which
  writes neither.
- 0.2.25 is released (release run 42506077261 on 57e91bdc, after CI, CodeQL,
  Docs and the secret scan passed on that commit). It carries #191, which links
  ICU into the Windows source builds `ankus init` makes when EDB has no archive
  for a release. nuget.org listed every package within 20 minutes of
  publishing. On Windows x64, `Ankus.Tool` 0.2.25 from nuget.org, with its own
  tool path and package folder, reported 57e91bdc, built PostgreSQL 19rc1 from
  source with ICU 78.3, and its server compared `'abc' = 'ABC'` as true under a
  nondeterministic ICU collation.
- 0.2.26 is released (release run 42743014590 on 5f6c4aa8, after CI, CodeQL,
  Docs, the secret scan and both PostgreSQL versions runs passed). It carries
  #194, which keeps Spi quoting outside a SQL callback to the bytes it is
  given. nuget.org listed every package within 8 minutes of publishing. On
  Linux x64 with PostgreSQL 18, a background worker made from the 0.2.26
  template, with its own tool path and package folder, quoted 1,200 strings of
  about 100 KB beside large-object-heap arrays filled with 0x01 between
  transactions. With `Ankus.Sdk` 0.2.26 from nuget.org every quoted length was
  exact and its 9 tests passed; the same project on 0.2.25 got 82 wrong lengths.
- 0.2.27 is released (release run 42972588534 on 503112cf, after CI and
  CodeQL passed on that commit). It carries #201, which moves `net10.0` to .NET
  10.0.15 and System.Formats.Cbor to 10.0.15, #199's move of `net11.0` to .NET
  11.0.0, and #200's test fixes. CI's Windows job on #202 first failed one
  connection with WSAENOBUFS while the host logged Tcpip event 4231, and passed
  on rerun. nuget.org listed every package within 25 minutes of publishing. On
  Linux x64 with PostgreSQL 18, with its own tool paths, package folder, HTTP
  cache and Ankus home, a 0.2.26 solution embedded ILCompiler and
  System.Formats.Cbor 10.0.14; `ankus upgrade` from `Ankus.Tool` 0.2.27 moved
  both to 10.0.15 and its 7 template tests passed. A new 0.2.27 `net10.0`
  solution passed the same tests with 10.0.15, and a new `net11.0` solution
  pinned SDK 11.0.100 without prereleases and passed them with ILCompiler
  11.0.0. nuget.org's vulnerability data did not yet list CVE-2026-118747, so no
  restore reported it.
- 0.2.23 is released (release run 41786569653 on 00c41b7f, after CI, CodeQL,
  Docs and the secret scan passed on that commit; CI's quality job passed on
  rerun, and #177 fixes the race that failed it). It carries #175, which moves
  both Native AOT lines to the releases that fix GHSA-p3jp-9v83-76w9 (#173). The
  first attempt's Windows net11.0 runtime job failed in setup-dotnet: tar could
  not replace a `hostfxr.dll` that the net10.0 job on another runner had loaded
  from the install directory the runners shared, and that install was six files
  short until they were restored from Microsoft's archive. The rerun passed, and
  #178 gives each self-hosted runner its own install. nuget.org listed every
  package within 9 minutes of publishing. On Linux x64 with PostgreSQL 18 and
  its own tool path, package folder, HTTP cache and `ANKUS_HOME`, solutions made
  by `Ankus.Tool` 0.2.22 failed restore with warnings as errors on NU1903 for
  ILCompiler 10.0.13 (`net10.0`) and 11.0.0-rc.2.26504.105 (`net11.0`). After
  `ankus upgrade` to 0.2.23 from nuget.org, whose tool reports 00c41b7f, they
  resolve the compiler and Native AOT packs at 10.0.14 and
  11.0.0-rc.3.26522.148, restore without warnings and pass their 7 tests each.
  The `net11.0` solution keeps the RC2 SDK in `global.json`, and publishes with
  SDK 11.0.100-rc.2.26504.105 as well as RC3.
- 0.2.22 is released (release run 41557700726 on e6ed96ac, after CI, CodeQL,
  Docs and the secret scan passed on that commit). It carries #166, which keeps
  column names a SQL_ASCII database holds that are not valid UTF-8 exact, and
  #168. CodeQL's C analysis runs only on main, and on #166's merge it found
  `cpp/loop-variable-changed` in the new name helper, once in each generated
  bridge, 45 alerts; #168 steps through names in `while` loops, a dispatched
  CodeQL run passed on its branch, and main's analysis closed all 45. That
  merge's Windows PostgreSQL 17 job and #167's each failed one regression test
  whose reused run took about 11 seconds and differed; both passed on rerun, and
  #169 makes those reused runs print their native differences. The Intel macOS
  runtime builds took 20 and 40 minutes, and nuget.org listed all seven packages
  within 7 minutes of publishing. On Linux x64 with PostgreSQL 18 and its own
  tool path, package folder and `ANKUS_HOME`, a solution made by `Ankus.Tool`
  0.2.21 from nuget.org, which finds and rewrites a row through `PgRelationWriter`
  by a column named with byte 0xE9 in a SQL_ASCII database, failed that test with
  `22021: invalid byte sequence for encoding "UTF8": 0xe9` (8 tests, 1 failed).
  After `ankus upgrade` to 0.2.22 from nuget.org, whose tool and `Ankus.Runtime`
  report e6ed96ac, all 8 passed.
- 0.2.21 is released (release run 41502688318 on c8bff0c7, after CI
  41498796974, CodeQL, Docs and the secret scan passed on that commit). It
  carries #163, which keeps text a SQL_ASCII database holds as bytes that are
  not valid UTF-8 exact in rows. Its first version moved the check for an exact
  copy ahead of every type, and an `interval` of `-9 days` or a `timetz` offset
  of `-00:00:09`, which carry -9 in the same transport field, then failed as
  "Invalid detached PostgreSQL value transport"; the check now runs only for
  types that hold text, and `ArraysPreserveBinaryValuesAcrossOwners` covers both
  values. The Intel macOS runtime builds took 29 and 17 minutes, and nuget.org
  listed all seven packages within 8 minutes of publishing. On Linux x64 with
  PostgreSQL 18 and its own tool path, package folder and `ANKUS_HOME`, a
  solution made by `Ankus.Tool` 0.2.20 from nuget.org, which finds, conflicts
  and updates a row in a SQL_ASCII database through `PgRelationWriter`, failed
  that test with `22021: invalid byte sequence for encoding "UTF8": 0xe9 0x20
  0x6c` (8 tests, 1 failed). After `ankus upgrade` to 0.2.21 from nuget.org,
  whose tool and `Ankus.Runtime` report c8bff0c7, all 8 passed and the row kept
  its bytes.
- 0.2.20 is released (release run 41311793528 on 636e09c0, after CI
  41309896295, CodeQL, Docs and the secret scan passed on that commit). It
  carries #160, which lets a recoverable `RunInSubtransaction` scope recover
  DDL that fails inside a managed utility hook while a managed relcache
  callback is registered. The Intel macOS runtime builds took 29 and 22
  minutes. nuget.org listed all seven packages within 8 minutes of publishing.
  On Linux x64 with PostgreSQL 18 and its own tool path, package folder and
  `ANKUS_HOME`, a solution made by `Ankus.Tool` 0.2.19 from nuget.org, with a
  utility hook, a relcache callback and an overlapping partition run in a
  recoverable scope, failed that test with "Unable to recover PostgreSQL state
  after a guarded SPI failure" (8 tests, 1 failed). After `ankus upgrade` to
  0.2.20 from nuget.org, whose tool and `Ankus.Runtime` report 636e09c0, all 8
  passed. PR #160's first Windows run failed `BackgroundWorkerPostmasterDeathStopsWaiters`
  once when replacing its retained server log copy raised "Access to the path
  is denied" in `PostgresServerLog.ReplaceFile`; the rerun passed. Record it
  again if it repeats.
- 0.2.19 is released (release run 41273773297 on 79191466, after CI
  41272162555, CodeQL, Docs and the secret scan passed on that commit). It
  carries #157, the runtime fix for recursive tail-call epilogues, as runtime
  and compiler packages `10.0.13-ankus.2` and `11.0.0-rc.2.26504.105-ankus.2`.
  The release built both runtime lines for all five runtime identifiers from
  the new fork commits; the Intel macOS builds took 16 and 18 minutes. All seven
  packages and the 20 runtime and compiler packages were listed on nuget.org
  within 13 minutes of publishing. With its own tool path, package folder and
  `ANKUS_HOME` on Linux x64, `Ankus.Tool` 0.2.19 from nuget.org reported
  79191466, and an extension made from the 0.2.19 templates packaged against
  PostgreSQL 18 with compiler and runtime `10.0.13-ankus.2`, whose
  `TrailingEpilogueInstructionsCount` has the fixed comparison.
- 0.2.18 is released (release run 41061323932 on 41e31230, after CI
  41061284911, CodeQL, Docs and the secret scan passed on that commit). It
  carries #151, which documents that the SPI write-intent helpers assign a
  transaction ID, and #154, which fixes #152 and #153. The verify job and then
  the publish job failed to download the build artifacts from GitHub before
  anything was pushed, and each passed when rerun. All seven packages were
  pushed, and the flat container listed them about 8 minutes after publishing.
  `Ankus.Tool` 0.2.18 from nuget.org reported 41e31230, and the published
  `Ankus.Generators` contains both fixes' native code.
- 0.2.17 is released (release run 40951099652 on 7209c8d2, after CI
  40947442000, CodeQL, Docs and the secret scan passed on that commit). It
  carries #146, which reports SPI values and range bounds without a PostgreSQL
  conversion at compile time as ANKUS541 and ANKUS542. All seven packages were
  pushed, and the flat container and the registration index listed them about
  8 minutes after publishing. On Linux x64 with PostgreSQL 18.6, a solution
  from 0.2.16 compiled 19 forms, including two method groups, and all 19
  failed in the backend. From a local 0.2.17 pack and then from nuget.org,
  each form failed the build with one error at the same location, 18 ANKUS541
  and one ANKUS542, while 16 corrected forms and the template's 7 tests passed
  and a helper marked `[PgConvertible]` reported its caller. Worf at 5d2b94c
  built with no errors or warnings against both. The first nuget.org tool
  restore ran the local pack's tool through a stale tool resolver cache entry;
  after that entry was removed, `ankus --version` and the restored analyzer
  and runtime reported 7209c8d2.
- 0.2.16 is released (release run 40859457556 on 5ecb9bfc, after CI
  40856105673, CodeQL, Docs and the secret scan passed on that commit). It
  carries #143, which keeps the `ankus regress` lock out of the extension's Git
  changes. All seven packages were pushed, and the flat container and the
  registration index listed them about 10 minutes after publishing. On Linux
  x64 and Windows x64 with PostgreSQL 18, `Ankus.Tool` 0.2.16 from a local pack
  and then from nuget.org created a solution, committed it to Git, and left
  `git status` empty while a run waited, after it, after a killed run and after
  a failing `--repeat 2` run. It refused a second run while the first held
  `bin/ankus/regress.lock` and deleted an abandoned `.ankus-regress.lock`;
  `--dry-run` created no lock. The same check with 0.2.15 on Linux x64 listed
  the lock during the run and after the killed run, and listed both repeat
  diffs. One Windows x64 run of #143 failed
  `DatabaseRemovalHonorsForceLocksCancellationAndRecovery` when a forced
  `DROP DATABASE` still found the session it had terminated after PostgreSQL's
  five-second wait. Its rerun passed, none of the 25 failed CI runs before it
  had that failure, and its cause is not known.
- 0.2.15 is released (release run 40812941164 on dbaafd4c, after CI
  40810705083, CodeQL, Docs and the secret scan passed on that commit). It
  carries #139, which keeps Visual Studio's discovery errors out of Windows
  builds. All seven packages were pushed; the flat container listed them about
  5 minutes after publishing and the registration index that `dotnet tool
  install` reads a few minutes later. On Windows x64 with
  `NoDefaultCurrentDirectoryInExePath` set and Visual Studio 18, `Ankus.Tool`
  0.2.15 from nuget.org created a solution whose design-time build and
  publication succeeded with no vswhere text in their diagnostic logs, the
  publication linked with Visual Studio's `link.exe`, and its 7 tests passed
  against PostgreSQL 18.
- 0.2.14 is released (release run 40783341020 on 4c36659f, after CI
  40780330612, CodeQL, Docs and the secret scan passed on that commit). It
  carries #135, which lets Go to Definition open Ankus.Runtime, Ankus.PgConfig
  and Ankus.Testing declarations at their own location. All seven packages
  were pushed and listed on nuget.org about 7 minutes after publishing. On
  Linux x64 with PostgreSQL 18.6 and 0.2.14 from nuget.org, the language server
  of the C# extension 2.160.4 opened `PgFunctions.Call` and
  `PgFunctionArgument.Create` from worf at their declarations in the embedded
  sources, and from `PgFunctions.cs` it opened `PgFunctionArgument` and
  `PgFunctionCallOptions` at theirs; `NativeMethods.TupleDescAttr` and, from
  it, `TupleDescData` opened at theirs too. Worf's 30 regression tests and 26
  tests passed.
- 0.2.13 is released (release run 40746395534 on ac738315, after CI
  40742559285, CodeQL, Docs and the secret scan passed on that commit, and
  PostgreSQL versions 40694580522, .NET versions 40705954107 and platform
  versions 40720265440 passed every major on dc97c5d0). It embeds one source
  document per generated binding declaration in the companion PDB (#130). All
  seven packages were pushed and listed on nuget.org about 9 minutes after
  publishing. On Linux x64 and Windows x64 with PostgreSQL 18.6, worf's 30
  regression tests and 26 tests passed on 0.2.12, on a local 0.2.13 pack before
  publishing, and on 0.2.13 from nuget.org after. Worf's companion PDB from
  0.2.12 embeds no binding source, so none of its 27,682 binding methods on
  Linux and 27,801 on Windows has a source to open; from 0.2.13 every one opens
  its own embedded document, as does every generated type except the
  `NativeMethods` and `NativeGlobals` classes. On Linux x64, building worf with
  fresh bindings took 64 and 65 s on 0.2.12 and 66 s twice on 0.2.13, and
  builds that reused the cached bindings took 10 to 11 s on both. A machine
  whose NuGet read the Ankus.Sdk version list shortly before 0.2.13 was listed
  kept failing to resolve the SDK, because the SDK resolver reuses a cached
  version list for up to 30 minutes; `dotnet nuget locals http-cache --clear`
  fixed it.
- 0.2.12 is released (release run 40628231264 on d16e7188, after CI
  40626024451, CodeQL, Docs and the secret scan passed on that commit). It
  moves the tool to System.CommandLine 2.0.14 and drops the package readme's
  outdated status line. All seven packages were pushed and listed on nuget.org
  about 6 minutes after publishing. On Linux x64 with PostgreSQL 18, 61
  `ankus` command forms gave the same exit codes and output on 0.2.11 and on
  0.2.12, both from a local pack before publishing and from nuget.org after.
  They cover every command's help, `--pg 18`, `--pg=18` and `--pg:18`,
  `--home`, repeated `--property`, arguments after `--`, and the errors for
  unknown and incomplete options; only timings, generated ids and the first
  build's binding cache lines differed. The solution that `ankus new` created
  from 0.2.12 on nuget.org passed its 7 tests.
- 0.2.11 is released (release run 40393546066 on a7eb1fe9, after CI
  40386643224, CodeQL, Docs and the secret scan passed on that commit). All
  seven packages were pushed and listed on nuget.org about 17 minutes after
  publishing. On Linux x64 with PostgreSQL 17, worf's 26 tests passed with
  `Ankus.Tool`, `Ankus.Sdk` and `Ankus.Testing` 0.2.11 from nuget.org and made
  2 publishes in 2 min 37 s, where 0.2.10 made 13.
- 0.2.10 is released (release run 40274256110 on 195075ff, after CI
  40264229777, CodeQL, Docs and the secret scan passed on that commit and
  PostgreSQL versions 40264236999 and platform versions 40264238925 passed
  every other major). All seven packages were pushed and listed on nuget.org
  about 10 minutes after publishing. On Linux x64, a solution from
  `Ankus.Tool` 0.2.10 on nuget.org passed its 11 tests against PostgreSQL 17,
  including direct and guarded raw calls, a `pq_sendint32` ERROR that a
  subtransaction recovers, writers that see a changed table, and writers for
  300 tables that leave the type cache as it was; from 0.2.9 the same solution
  grew the type cache by 145,584 bytes. On Windows x64 with PostgreSQL 13, a
  solution from 0.2.10 on nuget.org read, wrote and took the address of
  `CheckPointTimeout`, got CA1416 and `PlatformNotSupportedException` for
  `wal_receiver_status_interval`, and passed its 12 tests.
- 0.2.9 is released (release run 40176641713 on 3c566f17, after CI
  40175173282, CodeQL, Docs and the secret scan passed on that commit). All
  seven packages were pushed and listed on nuget.org, and the unchanged
  runtime packages were skipped as already published. On Linux x64, a solution
  from `Ankus.Tool` 0.2.9 on nuget.org compiled the three examples from #109
  as written and 11 other separator forms, rejected a reversed separator with
  ANKUS044, and passed its 13 tests against PostgreSQL 18, including one that
  counts no subtransaction across relation writer opens that receive a new or
  changed table's descriptor. The same solution from 0.2.8 reported ANKUS044
  for both of the issue's rejected examples and every other form, and its
  subtransaction test counted eight.
- 0.2.8 is released (release run 40156053583 on 17d67916, after CI
  40154571138, CodeQL, Docs and the secret scan passed on that commit). All
  seven packages were pushed and listed on nuget.org, and the unchanged
  runtime packages were skipped as already published. On Linux x64, a solution
  from `Ankus.Tool` 0.2.8 on nuget.org with a backend check that opens 1,000
  relation writers in one transaction, writes a row through each, disposes
  them and makes a raw `NativeMethods` call passed its 8 tests against
  PostgreSQL 18.
- 0.2.7 is released (release run 40083608945 on 67c1268a, after CI
  40082070145, CodeQL, Docs and the secret scan passed on that commit). All
  seven packages were pushed and listed on nuget.org, and the unchanged
  runtime packages were skipped as already published. On Linux x64, a
  solution from `Ankus.Tool` 0.2.7 on nuget.org with a backend check that
  runs a command built with `Spi.ParameterReference`, passes a `long` to
  `pg_usleep` and reads `FETCH_ALL()` passed its 8 tests against
  PostgreSQL 18.
- 0.2.6 is released (release run 39910251927 on 3c0b6c11, after CI
  39907909470, CodeQL, Docs and the secret scan passed on that commit). All
  seven packages were pushed and listed on nuget.org. On Linux x64, a solution
  from `Ankus.Tool` 0.2.6 on nuget.org with a backend check that calls
  `TupleDescAttr` and `fetch_att` passed its 8 tests against PostgreSQL 13,
  where both are macros.
- 0.2.5 is released (release run 39869923422 on ace334b1, after CI
  39867468493, CodeQL, Docs and the secret scan passed on that commit). All
  seven packages were pushed and listed on nuget.org. On Linux x64,
  `Ankus.Tool` 0.2.5 from nuget.org created a solution whose `.gitignore`
  matches `dotnet new gitignore` plus the `pg_regress` entries, and whose 7
  tests passed against PostgreSQL 18 with IDE0005 as an error.
- 0.2.4 is released (release run 39538883670 on ed764b4, after CI
  39536250666, CodeQL, Docs and the secret scan passed on that commit). All
  seven packages were pushed and listed on nuget.org. On Linux x64,
  `Ankus.Tool` 0.2.4 from nuget.org created a solution whose 7 tests passed
  against PostgreSQL 18.
- 0.2.3 is released (release run 39377193381 on d8544e8, after CI
  39374489223, CodeQL, Docs and the secret scan passed on that commit).
  All seven packages were pushed and listed on nuget.org, and the unchanged
  runtime packages were skipped as already published. On Linux x64, `Ankus.Tool` 0.2.3 from nuget.org created a
  solution whose 7 tests passed against PostgreSQL 18.
- PRs #57, #58 and #59 merged minutes apart on 2026-10-21, and each started a
  full main CI run. Both MacBook runners took a macOS suite at once, the disk
  filled, and all three runs failed with "No space left on device". Once the
  MacBook restarted with 42 GB free, main CI 39630723146 was rerun alone and
  passed on Linux x64, macOS ARM64 and Windows x64; its macOS suite used at
  most about 15 GB. That day's scheduled version runs predate #57 and #58.
  .NET versions 39605686971 failed the Windows net11.0 runtime build on MSVC
  14.52's C4047, and PostgreSQL versions 39596624997 failed
  `SkipsAnOlderClangForANewerOne` with "Text file busy". Dispatched again on
  main, the Windows net11.0 runtime built (39664495581) and PostgreSQL 19
  passed (39661277733). The .NET versions Windows test job then stopped before
  its build. Each Windows runner sets `PGROOT` to its PostgreSQL 17.11
  installation, and the workflow replaced it with an empty value when no secret
  names the major. #60 then fell back to `Program Files`, which holds 17.7, and
  the run failed the suite's 17.11 minimum (39675557483). The version workflows
  now pass a selected root as `ANKUS_PGROOT`, so the runner's `PGROOT` stays in
  effect for its default major.
- Scheduled PostgreSQL versions 39775310216 failed four Windows jobs on
  2026-10-22 when file opens returned Windows error 1450, "Insufficient system
  resources", in builds, `initdb` and action setup. Rerun under a two-second
  memory sampler, PG14 failed with the same error at 15:08:51 UTC as the commit
  charge reached its 70 GB limit (RAM plus a system-managed 23.5 GB page file),
  and PG13's build failed when available memory read zero. Three Windows suites
  were building at once while WSL on the same host held its full 32 GB, which
  also counts against that limit. PG19's publish failed while Windows shrank the
  page file back. The 2026-10-15 scheduled run passed with the same three
  suites. The host now has a fixed 64 GB page file, a 111 GB commit limit; on
  the next rerun commit peaked at 77.6 GB and no build failed for resources.
- That rerun followed a reboot, after which Visual Studio Preview installed an
  update it had deferred until close. The update replaced the shared Windows SDK
  headers from 15:44 to 16:03 UTC, and every PG14 and PG19 failure in that
  window was a missing SDK header such as `winsock2.h`.
- Two failures were real. On PostgreSQL 18 and later, `ankus regress` and
  `ankus bench` stage the extension beside the publication and name it in
  `extension_control_path` (#21). Ankus writes that setting as UTF-8, and
  PostgreSQL on Windows opens the path in the ANSI code page, so
  `NewSolutionScaffoldsRunnableRegressionSetup` with a `Café.Δelta` project
  could not create its extension on PG18 or PG19. A PostgreSQL 18.6 server on the
  host found a probe control file under an ASCII path and under an accented path
  written in code page 1252, and missed both paths written as UTF-8. Windows
  publications with non-ASCII paths now install into the installation as before
  PostgreSQL 18. `StartRecordsTheServerLogPath` failed on PG13 and PG14 because
  PostgreSQL before 15 writes a Windows service's output to the event log
  instead of stderr, and the runners are services; under a service the test now
  reads the warning from the combined log, where Ankus retains those events.
  On main at c2ebb5d (#62), CI 39822242853 passed on Linux x64, macOS ARM64
  and Windows x64, and PostgreSQL versions 39822093700 passed every Windows
  major from 13 through 19 except 17, which primary CI covers. PG13, PG14, PG18
  and PG19 each executed 5,543 integration tests with no failure, including
  both `Café.Δelta` cases and `StartRecordsTheServerLogPath`. Commit on the host
  peaked at 86.8 GB during those runs, above the old 70 GB limit.
- Linux ARM64 39776359356 failed `WorkerIdleWaitRecoversRepeatedCancellation`
  on net10.0. Its worker reported that the idle wait ended without
  cancellation. PostgreSQL's `SIGUSR1` handler sets the latch for every process
  signal, so a latch wait can end for something other than the event it waits
  for. The worker waited once and treated any wake as the cancellation; it and
  the transactional wait case now keep waiting until cancellation or
  termination ends the wait. The four worker cancellation tests pass 8/8 on
  Linux x64 against PostgreSQL 18.6, and Linux ARM64 39807696041 on the branch
  passed net10.0 and net11.0 against PostgreSQL 18, with 5,564 net10.0
  integration tests and no failure.
- The MSTest consumer templates imported
  `Microsoft.VisualStudio.TestTools.UnitTesting`, which MSTest already imports
  when implicit usings are on, as the templates set them. A consumer that
  enforces code style failed its test build on IDE0005. The templates drop the
  import, and the installed-template test now runs the generated tests with
  IDE0005 as an error. On Linux x64 against PostgreSQL 18.6 it failed all three
  template cases on the old templates, and they pass on the new ones along with
  every `ankus new` scaffold case. xUnit and NUnit add no implicit usings, so
  their templates keep theirs.
- The templates' `.gitignore` listed only build output and regression results.
  Microsoft's project templates ship none and leave it to `dotnet new
  gitignore`, while templates that create a whole solution, such as Avalonia's,
  ABP's and both Clean Architecture templates, ship the same `.gitignore` that
  `dotnet new gitignore` creates. The Ankus templates' `.gitignore` is now that
  one, as the .NET 10.0.400 SDK creates it, with the `pg_regress` output entries
  added at the end. The template test also checks that Git ignores Visual Studio
  and Rider files and project `.user` files.
- `NativeMethods` lacked `TupleDescAttr` before PostgreSQL 18 and `fetch_att`,
  `att_isnull` and `store_att_byval` before 16, because those majors define them
  as macros and the bindings follow pgrx's function inventory. An extension
  calling them needed its own per-version code. Across the seven supported
  majors 276 helpers change between function and macro, mostly `Datum`
  conversions and page, item pointer, buffer and heap tuple helpers before 16,
  heap tuple header helpers before 18 and varlena helpers before 19; a few, such
  as `bms_is_empty`, became macros later. 26 already had wrappers. The other 250
  are now wrapped wherever they are macros, using the prototype of the nearest
  major that declares the function, with three bodies written out where the
  macro's shape differs. The exact helper source compiles to objects with
  `-Wall -Wextra -Werror` against the headers of 13.23 through 19 RC1, with and
  without assertions. A consumer extension calls `TupleDescAttr`, `fetch_att`,
  `store_att_byval`, `att_isnull`, `Datum` conversions, varlena and item
  pointer helpers with the same code on every major, and passes against
  PostgreSQL 13, 15, 16, 18 and 19 on Linux x64; on 13 it does not build
  without the change. On main at d3851b3 (#68), CI 39894316353 passed on Linux
  x64, macOS ARM64 and Windows x64, PostgreSQL versions 39894333622 passed every
  other Linux major, and platform versions 39894336001 passed every other
  Windows and macOS major.
- pglogical's regression suite could not run under `ankus regress` (#71, #73,
  #75). Its backends connect to their own server with only `dbname=...`, which
  works in pg_regress's temporary instance because the postmaster inherits
  `PGHOST` and `PGPORT`. The development server now starts with `PGHOST`,
  `PGPORT` and `PGUSER` naming itself and its `postgres` role, without the
  caller's other libpq variables, on every platform. `hba_file` now accepts an
  absolute path or one relative to the current directory, so a suite keeps its
  own authentication rules, and a suite's `client_min_messages` replaces the
  `warning` default that regress shares with `cargo pgrx regress`. A regress test
  subscribes its database to itself by name, records a notice and is refused for
  a role its `pg_hba.conf` rejects; without the environment change the
  subscription fails with the issue's socket error.
- ANKUS044 rejected an SPI command whose positional parameters are numbered at
  run time, as pglogical's SPI apply path builds them, because the numbers are
  appended as runtime text (#78). `Spi.ParameterReference(n)` returns `$n`, and
  the analyzer accepts it as it accepts the quoting helpers, in interpolations,
  concatenation, builders and `Select` method groups. A runtime integer appended
  after `$` is still reported.
- `ankus init --pg19 download` failed on Windows while EDB published no
  PostgreSQL 19 archive (#79). When EDB has no archive for a release, Ankus now
  downloads the source and builds it with meson and Visual Studio's compiler,
  with debug information and, unless `--release`, assertions and allocated
  memory randomization, as Unix builds have; it names any missing meson, Perl,
  Bison or Flex first. On the Windows x64 runner PC, with EDB serving no 19rc1
  archive, `ankus init --pg19 download` built 19rc1 with MSVC 19.52, registered
  it, and the server started with `debug_assertions` on.
- An output plugin's startup callback runs outside a transaction when a WAL
  sender starts streaming, and native callbacks bound SPI only when entered
  inside one, so pglogical's startup could not read its catalog (#80).
  `PgTransaction.Run` runs work with SPI in the current transaction, or else
  starts one, commits it when the work returns and rolls it back if it fails,
  as pglogical's startup does with `StartTransactionCommand`. It uses the worker
  transaction's native path without the worker's activity and statistics
  reporting, and needs a backend connected to a database. A test output plugin
  reads the database name at startup; SQL decoding calls it inside a
  transaction, a WAL sender outside one, and a failing read rolls back and the
  next stream starts normally. The test also found that from PostgreSQL 18,
  which keeps `TopTransactionContext` allocated between transactions,
  `PgMemoryContext.Get(TopTransaction)` returned it outside a transaction where
  13–17 return null; it is now null whenever no transaction is in progress.
- `PgRelationWriter.Find` searched only the replica identity or primary key, so
  an insert that collided on another unique key failed with `23505` where
  pglogical resolves the conflict (#76). `FindConflict` searches the replica
  identity index, then each other valid unique btree index without expressions
  or a predicate, as `pglogical_tuple_find_conflict` does, and `PgFoundRow`
  now names the matching index. It ports pglogical's `find_index_tuple`, a
  dirty-snapshot index scan that waits for a concurrent writer of the row and
  retries when the row changes before it is locked. PostgreSQL's own
  `RelationFindReplTupleByIndex` cannot do this from PostgreSQL 16 on, because
  for any index other than the replica identity or primary key it also requires
  every column to match. A NULL matches only in a `NULLS NOT DISTINCT` index.
- `PgRelationWriter` inserted one row per call, so pglogical's batched apply had
  no equivalent (#77). `InsertBuffered` checks each row as
  `ExecSimpleRelationInsert` does and holds up to 1,000, then `Flush`, any other
  writer operation, a full batch or disposal writes them with
  `table_multi_insert`, adds their index entries and queues their `AFTER ROW`
  triggers, as COPY's multi-insert buffer does. As with COPY and pglogical, a
  table with `BEFORE` or `INSTEAD OF` row insert triggers or a volatile default
  other than `nextval` gets each row at once. Tests check the 1,000-row
  batches, ordering with a later update, `AFTER` triggers, both fallbacks and a
  unique violation raised when the batch is written.
- `PgRelationWriter.Find` failed on a row with an enum type the extension does
  not declare, because row transport rejected such enums before converting
  them (#83). A row cell now keeps an exact copy of an undeclared enum, or an
  array of one, as it does for other types without a managed conversion, so
  such rows can be found, written back unchanged and deleted, and a C# row
  trigger receives them. An SPI query that returns one as a column still fails
  with `0A000`.
- ANKUS044 still rejected the SPI guide's separator, `i > 0 ? ", " : ""`, in a
  loop that appends quoted identifiers or `name = $n` items, such as a column
  list or an `UPDATE ... SET` list (#109). The fix for #93 accepted the
  guide's own loop only because one parameter reference may follow another,
  while the analysis still let the empty separator run on any pass. The flow
  analysis now keeps the paths on which a counter still has the constant it
  was last set to apart from the paths after it was incremented, and a test
  such as `i > 0`, `i != 0`, `i == 0` or `i >= 1` keeps only the side it can
  take; a `bool` flag set only to constants works the same way, and splits
  nest for inner loops. Paths that reach a split without its counter join both
  sides, and a condition such as `i++ < n` advances the counter before either
  branch. Tests accept the issue's three examples as written and 16 more
  forms, including `for` loops from 0 and 1, `while`, `+= 1`, `long` counters,
  string concatenation, `if` and `?:` separators, three flag forms and nested
  `OR`/`AND` lists, and still reject the empty branch on later passes, a first
  pass that would turn a literal into an escape string, a test against the
  wrong value, a counter written by a runtime value, a decrement, a callback
  or a reference, a counter or flag that never changes, an unquoted item, and
  an unquoted item reached after the counter advanced in a `while (i++ < n)`
  condition. The main runs listed for #111 cover this change.
- A raw `NativeMethods` call still cost about 46 ns and a `NativeGlobals` read
  about 19 ns where the C operation takes a few (#115), so a logical decoding
  output plugin that makes several calls per row spent most of its time getting
  into and out of PostgreSQL. Each call read four thread-static fields of
  different classes, compared its binding's 64-byte identity, and in native code
  built a request envelope and walked the memory-context tree before `PG_TRY`.
  The callback's capability, the innermost failed scope and the held lock leases
  now share one per-thread object, each generated binding caches the provider
  that accepted it, and the native entry calls the body directly under `PG_TRY`,
  finding the recovery context only after an error. A call the cache does not
  vouch for runs the previous checks in their order. An inline helper or macro
  wrapper whose body the selected headers show cannot raise an error runs
  without the guard or a GC transition, as a C caller would run it: everything
  it calls must be another such helper, a memory or string function, a builtin
  or `ExceptionalCondition`, and it must not call through a function pointer,
  use inline assembly or divide integers by anything but a constant other than
  zero and minus one. A libclang worker reads the bodies from a serialized AST,
  as a JSON dump of them passes 400 MB with the Windows SDK headers, and the
  bodies are read as system headers, as PostgreSQL's own are; if Clang cannot
  compile them every call keeps its guard. PostgreSQL 18 on Linux has 500 such
  helpers, including `TupleDescAttr`, `GETSTRUCT`, the datum conversions and the
  list and varlena accessors, and PostgreSQL 13 on Windows has 382, while
  `pq_sendint32` keeps the guard because it can enlarge its buffer and
  `XLogFromFileName` because it calls `sscanf`. On Linux x64 with PostgreSQL 18,
  `GetCurrentTransactionNestLevel` went from 46 to 25 ns, `pq_sendint32` from
  46 to 27 ns, `TupleDescAttr` from 46 to 10 ns and a `MyProcPid` read from 19
  to 8 ns, each including about 2.5 ns of benchmark loop. Build tests check
  which helpers qualify, covering literal, `sizeof` and variable divisors,
  floating division, builtins, assertions, outside calls, recursion, function
  pointers and assembly, and that a qualifying call skips a guard that refuses
  the others. The binding integration test checks the generated entries for real
  headers and that `pq_sendint32` still turns PostgreSQL's buffer-limit ERROR
  into a `PgException` that a subtransaction recovers. On Windows with
  PostgreSQL 13, a solution built from the packed packages passed its 8 tests,
  including direct `TupleDescAttr` and `MAXALIGN` calls and that ERROR. On main
  at 195075ff (#120), which also has #116 and #119, CI 40264229777 passed on
  Linux x64, macOS ARM64 and Windows x64, CodeQL left no open alert, PostgreSQL
  versions 40264236999 passed every other Linux major, and platform versions
  40264238925 passed every other Windows and macOS major.
- `PgRelationWriter.Open` started a subtransaction whenever it loaded the
  table's row descriptor, which a backend writing many tables did on almost
  every call, and each subtransaction's end walks state that grows with the
  backend's relations (#111). In pglogical's `huge_tx_100k_tables` test this
  held an apply worker to about 1,000 rows a second. The writer's own open now
  returns the descriptor, without a subtransaction, whenever the type cache's
  identifier differs from the copy the backend already has; as with every writer
  operation, an error there fails the call. A test counts PostgreSQL's DEBUG5
  subtransaction reports across opens that reuse a descriptor, receive a new
  table's and receive a changed table's, and across inserts, updates, deletes
  and lookups by key and with replicated rows, and finds none; against the
  previous code it finds eight, two lines for each of the four opens that
  loaded a descriptor. On main at 0ec639ca (#112), CI 40166499847 passed on
  Linux x64, macOS ARM64 and Windows x64, CodeQL left no open alert,
  PostgreSQL versions 40167866758 passed every other Linux major, and
  platform versions 40167868519 passed every other Windows and macOS major.
- On Windows, `NativeGlobals` failed to link a variable that the headers
  declare without `PGDLLIMPORT` (#116), as PostgreSQL 13 and 14 declare
  `wal_receiver_status_interval` and `CheckPointTimeout`, because an import
  library gives a variable exported as data only its `__imp_` slot. The build
  now reads the installation's `postgres.lib` and reaches an exported variable
  through that slot, as a `PGDLLIMPORT` declaration does; PostgreSQL 13's
  `postgres.exe` exports 241 variables that its headers leave unmarked. A
  variable that `postgres.exe` does not export, such as
  `wal_receiver_status_interval` before PostgreSQL 15 or `MyClientSocket` in
  PostgreSQL 17, keeps its members, marked `[UnsupportedOSPlatform("windows")]`
  with the reason, so CA1416 reports an unguarded use, and they throw
  `PlatformNotSupportedException`. Build tests read an import library's symbol
  table and reject malformed ones, classify marked, unmarked, missing,
  thread-local and defined variables for 64-bit and 32-bit Windows, and run
  generated accesses through stand-in import slots on Linux and macOS with
  nothing defining the bare names, which fails when a body uses the bare name.
  The binding integration test reads and writes `CheckPointTimeout` against
  `pg_settings` and, on Windows with PostgreSQL 13 and 14, requires CA1416 for an
  unguarded read of `wal_receiver_status_interval`. On Windows with PostgreSQL
  13, a solution built from the packed packages read, wrote and took the address
  of `CheckPointTimeout`, got the warning and the exception for
  `wal_receiver_status_interval`, and passed its 9 tests, where the same source
  on 0.2.9 failed to link `CheckPointTimeout`. The main runs listed for #115
  cover this change.
- Opening a `PgRelationWriter` loaded the table's row type into the type cache
  to number its descriptor, which left an entry per table for the backend's
  life, and before PostgreSQL 18 every relcache invalidation walks the whole
  type cache (#119). An apply that had written to many tables slowed on every
  later DDL statement: replaying the drops of 20,000 written tables took 76 s on
  PostgreSQL 17 and 9.4 s on 18. The writer now sends the relation's own
  descriptor and recognizes a changed table by a stamp per table that a
  relcache invalidation callback removes, as the apply worker's relation map
  forgets an invalidated table; a full cache reset clears every stamp. A test
  opens writers for 500 tables and requires the type cache's memory to stay the
  same, where the previous code added 242,640 bytes, about 485 per table.
  Another rolls a new column back to a savepoint and requires the next writer to
  see the original columns. The writer tests passed on Linux x64 with
  PostgreSQL 13, 14, 17 and 18. On Linux x64, with one row written to each of
  10,000 tables, dropping them all in the same backend took 15.8 s on
  PostgreSQL 17 and 15.4 s on 15 with the previous code and takes 1.9 s and
  2.0 s now; on PostgreSQL 13, measured beside other suites, it went from 27.5
  to 4.0 s. The main runs listed for #115 cover this change.
- `PostgresExtensionTest.StartAsync` published the extension again for every
  fixture (#122), so a test that starts several servers paid for a publish per
  server, about 9 s each for worf on Linux. Fixtures in one test run that select
  the same project, configuration, installation and build properties now copy
  the first fixture's publication, and each still installs its own copy in its
  own cluster. A stamp beside the cached publication names the publish that
  made it, and a fixture publishes again when the stamp is missing or another
  process wrote it. A test starts two fixtures and requires one publish,
  different library directories, and that the second still works after the
  first is disposed; a fixture with another build property publishes again, and
  so does one after the stamps change. Against the previous code it finds two
  publishes for the first two fixtures. On Linux x64 with PostgreSQL 17,
  worf's two multi-node test classes, with five servers between them, made
  five publishes in 66 s on 0.2.10 and make one in 29 s with packages built
  from this change. Its whole suite of 26 tests made 13 publishes in 3 min 52 s
  on 0.2.10 and makes 2 in 2 min 46 s. On main at a7eb1fe9 (#123), CI
  40386643224 passed on Linux x64, macOS ARM64 and Windows x64, and CodeQL left
  no open alert. Its first macOS ARM64 attempt ended with exit code 7 after the
  generator tests' host had passed all 5,082 tests, as in remaining-work item
  1, with no crash report on the runner; the rerun passed.
- The generator tests' host on macOS ARM64 ended with exit code 7 after
  passing all 5,082 tests in CI 40608977029 on 80c4c577 (#125), as in two
  earlier runs. The MacBook's memory-pressure report from that minute shows the
  host at 32.3 GB on a 24 GB machine, with macOS killing about 300 other
  processes, and its report from CI 40264229777, which passed, shows 20.9 GB.
  `SpiInterpolationAnalyzerTests` and `NativeUnsafeAccessAnalyzerTests`
  created a metadata reference to every platform assembly for each test case,
  and so did four build tool test classes. Roslyn's
  `MetadataReference.CreateFromFile` copies the whole file into native memory
  that is freed only when the reference is finalized, so the 304 parallel SPI
  analyzer cases held gigabytes the GC could not see. Each test project now
  shares one reference set, as most generator tests already did. On Linux x64
  the SPI analyzer tests peaked at 5.94 GB in 11.3 s and now peak at 0.31 GB in
  2.7 s, and all generator tests peaked at 9.15 GB and now peak at 2.14 GB. On
  the MacBook, with 12 workers, the generator tests now peak at 2.36 GB and
  pass in 75 s. The complete suite passed on Linux x64 with PostgreSQL 18:
  15,202 tests, 55 skipped. On main at f5b23f3d (#127), CI 40619247918 passed
  on Linux x64, macOS ARM64 and Windows x64, where the macOS generator tests
  took 1 min 40 s against 3 min 19 s before, and no memory-pressure report
  followed.
- Go to Definition on a generated binding such as `NativeMethods.TupleDescAttr`
  opened a 20 MB decompiled file that VS Code would not display (#130). The
  companion's PDB named one source file, which existed nowhere, so the editor
  decompiled the whole of `NativeMethods`, about 297,000 lines. The generator now
  marks a document for each top-level type and for each member of
  `NativeMethods` and `NativeGlobals`, and the companion compile embeds those
  documents in the PDB: 13,314 for PostgreSQL 18 on Linux x64, the largest
  55 KB. Types compile from their own documents. Each class's members stay in
  one declaration mapped to their documents with `#line`, because a first
  version that split the classes into 10,000 partial declarations made the
  compiler take 47 to 51 s where it had taken 35 s. On Linux x64 with
  PostgreSQL 18, building the Hello sample with a fresh companion took 44.8 and
  43.8 s before and takes 45.4 and 45.8 s now; with the companion cached, a
  build without changes takes 5.1 s and one after an edit 6.5 s, as before. The
  PDB grows from 1.8 MB to 14.8 MB. Target information exported by an earlier
  version has no markers, and its source still compiles as one file. Going to
  the `NativeMethods` or `NativeGlobals` class itself still shows the
  decompiled class.
- Go to Definition into Ankus.Runtime, Ankus.PgConfig and Ankus.Testing
  opened many declarations at the first line of their file, and from inside
  that file it did nothing for names such as `ReadOnlySpan` (#134). Roslyn
  opens a declaration by compiling only the documents the PDB names for it
  against the consumer's references and matching the declaration there. These
  libraries relied on implicit global usings and a global using of
  `Ankus.CompilerServices`, which those documents lack. With the Roslyn in C#
  extension 2.160.4, 255 of 3,595 public declarations in Ankus.Runtime 0.2.13
  opened at the first line, 39 of 169 in Ankus.PgConfig and 11 of 58 in
  Ankus.Testing. The three libraries and the generator, which compiles one
  runtime file, now disable implicit usings and give every file its own using
  directives. The text interfaces of sixteen types moved from one shared file
  into a file per type, so no file depends on another type's members, and the
  libraries embed their sources in the PDB, so editors open them without
  Source Link. The API pages for `PgTime`, `PgTimeTz`, `PgTimestamp` and
  `PgTimestampTz` had shown the shared file's summary and now show their own.
  `PackageSourceNavigationTests` opens every public declaration
  as Roslyn does and requires its own location; it fails when one file's
  `using System` moves to a global using. Through the C# extension's language
  server, Go to Definition on `PgFunctions.Call` in worf opens its declaration
  from the embedded source, and from there `PgFunctionArgument` and
  `PgFunctionCallOptions` open theirs, as do `PostgresTestCluster` and, from
  it, `PostgresInstallation`. Ankus.Runtime.dll grows from 820 KB to 1.39 MB.
  Members that another file declares still do not open from inside a document,
  because outside the documents it compiles Roslyn sees only the library's
  public surface. The complete suite passed on Linux x64 with PostgreSQL 18:
  15,221 tests, 55 skipped. On main at ce9f9e86 (#135), CI 40767242311 passed
  on Linux x64, macOS ARM64 and Windows x64.
- `ankus regress` kept its lock in `pg_regress/`, so `.ankus-regress.lock`
  appeared in an extension's Git changes during every run, and a run killed on
  Linux or macOS left it there (#142). The lock is now `bin/ankus/regress.lock`
  beside the publications, which .NET gitignore files exclude, and a run deletes
  the file an earlier version abandoned in the suite unless that version's run
  still holds it. The generated gitignore also covers the
  `regression.<number>.diffs` files that `--repeat` keeps. On Linux x64 with
  PostgreSQL 18, Ankus 0.2.15 showed the lock in `git status` of a new solution
  during a run and after a killed one, and showed both repeat diffs.
  `RegressLeavesGitChangesAlone` commits a new solution and checks `git status`
  while a run waits in SQL, after it ends, and after a failing `--repeat` run,
  and checks that a second run of the same suite is refused while the first
  holds the lock. Without the change it failed on the lock during the run;
  with it, the 27 regress and template tests that run on Linux x64 pass with
  PostgreSQL 18.
- `Spi.Sql` interpolations, `SpiParameter.Create`, typed SPI reads and writes,
  datum and function call conversions, enum lookups and range construction
  accepted any managed type, so a value with no PostgreSQL conversion compiled
  and failed only when it ran in the backend (#146). The worf port met it with a
  `ulong` system identifier. pgrx rejects the same code at compile time through
  its `IntoDatum`, `FromDatum` and `RangeSubType` bounds, as Ankus already did
  for function signatures with ANKUS040. The runtime now marks each such type
  parameter, and the `Type` parameters of `Prepare`, with the public
  `[PgConvertible]` attribute. `PgConversionAnalyzer` reports a closed type
  argument, method group or `typeof` operand without a conversion as ANKUS541,
  and a range bound without a range type as ANKUS542, at the type argument or
  the value that inferred it. Its classifier follows the runtime's `SpiType`,
  `SpiArray`, `PgArrayViews` and `SpiRange` tables and counts a mapped, enum or
  custom type by its attribute. `object`, interfaces, open type parameters and
  base classes of converted types stay value-dependent, because a read matches
  the cell's value against the requested type. An extension can mark its own
  helper's type parameter to check that helper's callers.
  `ClassificationMatchesRuntimeParameters` binds 1,166 types through the
  runtime's `SpiParameter.Create` outside PostgreSQL: the public non-generic
  Ankus types and 42 .NET types as scalars, nullable values, vectors,
  two-dimensional arrays, `PgArray<T>`, `PgArrayView<T>` and ranges. The
  classifier agrees on every one, and `BoundsMatchRuntimeRanges` checks range
  bounds the same way. On Linux x64 with PostgreSQL 18.6, a solution from
  Ankus 0.2.16 compiled 17 forms (interpolations, explicit and inferred
  parameters, scalar, row, datum and prepared reads, a prepared `typeof`,
  function calls, a range and an enum without `[PgEnum]`), and all 17 failed in
  the backend. With a local 0.2.17 pack each form failed the build with one
  error at that form, 15 corrected forms and the template's 7 tests passed, and
  a marked helper reported its caller. Worf at 5d2b94c built with that pack and
  no diagnostics, and a `ulong` probe added to it reported ANKUS541. The
  repository builds with no diagnostics, and the complete suite passed on
  Linux x64 with PostgreSQL 18.6: 15,362 tests, 61 skipped. After method groups
  were added, the 5,224 generator tests pass.
- The SPI write-intent helpers assign the transaction an ID before they run,
  even for a `SELECT`, as pgrx's `Spi::get_one` and `SpiClient::update` do,
  but only the SPI guide said so (#150). Worf read a catalog with
  `Spi.ExecuteScalar` in its utility hook, so every `DROP INDEX CONCURRENTLY`
  failed as "must be first action in transaction". The XML documentation of
  `Execute`, `ExecuteScalar`, `ExecuteScalars` and the `Query` and `QueryRaw`
  overloads that default to writable execution, on `Spi`, `SpiSession` and
  `SpiPreparedStatement` and with `SpiCommand`, now says so and points to
  `Select`, and each `readOnly` parameter says what `false` does. The
  behaviour is unchanged.
- A managed check hook pushed `GetTransactionSnapshot()` whenever it ran in a
  transaction without an active snapshot (#152). At connection start
  PostgreSQL applies database and role settings under a catalog snapshot it
  registered, and `GetTransactionSnapshot` asserts that none is registered when
  it takes a transaction's first, so every connection of a role or database
  that set a shared-preloaded hook's setting aborted on assertion-enabled
  servers. Worf met it with `ALTER ROLE ... SET worf.conflict_resolution`. The
  same push fixed a transaction's snapshot at a `SET` before its first query,
  so a later `SET TRANSACTION ISOLATION LEVEL` failed. Before the first
  snapshot a check now reads with a snapshot of its own, taken as snapmgr takes
  its secondary one, and while a snapshot is registered at that point its SQL
  runs read-only, so write-intent helpers assign no transaction ID there.
  PostgreSQL 13 and 14 on Windows export `FirstSnapshotSet` without a DLL
  import annotation, so it's resolved from the server's exports there.
  `SharedPreloadChecksDatabaseAndRoleSettingsAtConnectionStart` connects as a
  role and through a database that set a shared-preloaded check's setting, and
  `CheckBeforeFirstQueryLeavesTransactionSnapshot` sets a hooked setting before
  `SET TRANSACTION ISOLATION LEVEL`. On an assertion-enabled PostgreSQL 18.6
  without the change, the first connection failed `TRAP: failed
  Assert("pairingheap_is_empty(&RegisteredSnapshots)")` in snapmgr.c and the
  second test failed with 25001.
- `walrcv_connect` allocates its connection in the current memory context, so a
  `PgReplicationConnection` opened in a function, trigger or hook pointed at
  freed memory once that statement's or transaction's context ended (#153).
  Worf kept one across a `CREATE INDEX CONCURRENTLY`'s internal commits and its
  backend crashed. The connection is now allocated in `TopMemoryContext`, as
  the bridge's own entry already was. `ConnectionsOutliveTheStatementThatOpenedThem`
  keeps a replication and an ordinary connection across statements and a
  rolled-back transaction; without the change the first later query ended the
  backend with signal 11 on PostgreSQL 18.6. With both changes, the 134 GUC and
  replication connection tests pass on assertion-enabled PostgreSQL 15.19,
  17.11 and 18.6 on Linux x64, and the 5,224 generator tests pass.
- On Windows, VS Code failed to load an Ankus 0.2.14 extension project (#139).
  The Claude Code extension sets `NoDefaultCurrentDirectoryInExePath` in the
  extension host, which every extension's build host inherits. Visual Studio
  18's developer script then cannot run `vswhere.exe` by name and writes an
  error to stderr. .NET 10 Native AOT's `findvcvarsall.bat` captures stderr with
  the tools directory, so the binding checks received a `cl.exe` path that began
  with the error and failed to start it. The SDK now runs that script with
  stderr discarded before Native AOT's own discovery and hands Native AOT the
  result, which .NET 10 reads in place of its own run. The .NET 11 targets
  already discard the script's stderr and ship no `findvcvarsall.bat`, so they
  are unchanged. CI selects a developer environment for Native AOT and never ran
  this discovery. `BuildsIgnoreDeveloperScriptErrors` clears that setting, sets
  the variable, and runs an editor design-time build, a publication and a
  Visual Studio MSBuild build of a new extension, failing on any such error in
  their diagnostic logs. With the test and without the change, CI run
  40801314316 failed its design-time and publication rows on Windows x64 with
  the same `cl.exe` error, the only 2 failures among 5,618 tests. On Windows x64
  with Visual Studio 18 and ILCompiler 10.0.13, the design-time build of a new
  extension failed on 0.2.14 with 23 log lines naming vswhere and passes with
  none; its publication links with Visual Studio's `link.exe`; and a VS Code
  project load with C# Dev Kit 3.40.215 lists no vswhere messages, where each
  of the four loads before it did. MSBuild keeps files under the NuGet package
  folder in memory in its reused worker nodes and never checks them again, so
  testing an edited package file in an editor needs those nodes stopped first.
- Disposing a `PgRelationWriter` took time proportional to the writers still
  open (#104). Open writers were a singly linked list that every operation
  walked to find its writer, that close walked twice more, and that the context
  reset callback walked again after close had unlinked the writer. They are now
  in a hash table by id, built with PostgreSQL's `simplehash.h`, and the
  callback does nothing once close has removed the writer. A first version used
  dynahash, and on macOS every writer crashed its backend, because the static
  linker bound `hash_create` and `hash_search` to libSystem's functions of the
  same names. On Linux x64 with PostgreSQL 18, a statement that opens 20,000
  writers on 20,000 tables, inserts a row through each and disposes them took
  14.8 s oldest first and 6.5 s newest first, 10.7 s and 2.7 s of it disposing;
  it now takes 1.0 s and 0.8 s, 28 ms and 30 ms of it disposing. Tests open 500
  writers for one table, write through each and dispose them in either order,
  and open a writer in a subtransaction that rolls back, after which the
  transaction still commits. On main at 915d1003 (#106), CI 40148525554 passed
  on Linux x64, macOS ARM64 and Windows x64, CodeQL left no open alert, and
  PostgreSQL versions 40148541481 passed every other Linux major; platform
  versions 40140841680 passed every other Windows and macOS major at ce0d0b93
  (#105), before #106 changed only a test.
- `ankus init --release` built PostgreSQL with assertions and memory
  randomization in the development build's directory (#99), because
  `PostgresProvisioner.InstallAsync` copied the caller's options without
  `Release`. The copy now keeps it. A test asks for a release build where its
  directory already exists and gets the refusal for that directory, where the
  previous code went on to download a development build.
- A `PgProcess.OnExit` callback could not log (#101), so a worker could not
  report its exit as pglogical's `pglogical_worker_detach` does with
  `elog(LOG)`. The exit bridge now passes the guarded logger that initializers
  and native callbacks use, which needs no transaction, and every extension
  that has the exit bridge also has that logger. The shared-array test's exit
  callback logs each slot release, and the test finds both the normal exit's
  and the terminated backend's lines in the server log. PostgreSQL versions run
  40140839885 at ce0d0b93 lost the PostgreSQL 16 case once: the dispatcher
  reports the first failure after every callback has run, so the failing
  callback's warning followed the release the test waited for, and the test read
  the log before the warning arrived, 3 ms after the release's own line. The
  test now waits for the warning.
- On Windows with PostgreSQL 13–16, an ordinary connection to a host name that
  resolves to an address the server does not listen on failed instead of trying
  the next address (#95). Its connect loop waited for the socket to become
  writable, which Windows reports for a refused connect, so libpq failed on
  that socket. As libpqwalreceiver does, the loop now waits for the connect to
  complete on Windows while libpq reports `CONNECTION_STARTED`, and advances
  libpq only when the socket is ready. A test connects through `localhost` to a
  server that listens only on 127.0.0.1.
- ANKUS044 rejected the SPI guide's own `Spi.ParameterReference` example
  (#93). In a loop, the analyzer summarizes a command with quoted fragments
  and accepts a join only at a token boundary, and with an empty first
  separator one reference could directly precede the next. A positional
  parameter ends at its last digit, so a summary now records when it ends
  with one, and a following reference is accepted. Tests compile the guide's
  example and still reject separators such as `0`, which would extend the
  number, or `a`, which would join an identifier.
- With the backend transaction operation, the generated background-worker
  dispatcher reached 101 lines, and CodeQL's C analysis on `main` flagged it once
  for each of the 48 extensions it builds as poorly documented. The latch wait
  and database connection now have their own functions. On main at 06bff4fa
  (#89), CI 40072947626 passed on Linux x64, macOS ARM64 and Windows x64,
  CodeQL left no open alert, PostgreSQL versions 40074461611 passed every other
  Linux major, and platform versions 40074463443 passed every other Windows and
  macOS major.
- A function's `PgDatum` argument was copied through the same guarded operation
  as `PgDatum.CopyTo`, which runs in an internal recovery subtransaction, so
  every call started one (#92). Each subtransaction's end walks state that grows
  with the relations a transaction has created, and pglogical's
  `huge_tx_100k_tables` test, which calls such a function 100,000 times after
  creating 100,000 tables, had run about 83,000 calls after 3 hours. Arguments
  are now copied by their own operation on the guard's lightweight path, as
  borrowed array cells are read, so a failure fails the call as an ERROR from
  `PG_GETARG_DATUM` does. The copy is still detoasted into the call's context.
  A test counts PostgreSQL's DEBUG5 subtransaction reports: 200 `name` and
  `text` argument reads produced 400 lines before the change and none after,
  and a compressed table value now reads with none. `ToPostgresString()` and
  `PgDatum.Create` keep their subtransactions, since a type output function,
  domain check or encoding conversion can fail in a way callers catch and
  recover from.
- A `NativeMethods` call cost about 150 ns and a `NativeGlobals` access about
  as much, where the C call or variable access takes a few (#98). Each made two
  native round trips, one to check the binding and one to run the body, and each
  round trip zeroed the 2.6 KB managed error buffer; the SPI and datum boundary
  zeroed it too. A binding the provider accepted is now accepted again in managed
  code while the guard would admit the call: the native callback publishes its
  failed-frame count and ErrorContext cleanup flag, and any other state takes the
  native check, which reports exactly as before. A raw call runs through a native
  entry that writes the error only when it fails, the body lookup no longer makes
  a GC transition, and boundaries clear only the error fields native code reads.
  Plain globals are read and written in place through an address cached after
  the first checked access, since copying a variable cannot raise an ERROR;
  volatile, atomic and thread-local globals keep their guarded C bodies. Heap
  frames and function-pointer calls still validate before allocating or checking
  for null. On Linux x64 with PostgreSQL 18, best of 15 runs of a million
  iterations on a loaded host, `GetCurrentTransactionNestLevel` went from 145 to
  49 ns, a `CurrentMemoryContext` read from 145 to 18 ns, a read and write from
  288 to 35 ns, `palloc` and `pfree` from 299 to 106 ns, and a binding check
  alone from 64 to 18 ns. Integration tests make generated calls and global
  accesses from a thread with no callback, after a caught ERROR with and without
  a subtransaction, and across in-place writes that `pg_settings` reports; they
  pass against the previous runtime as well.
- An exception from a `[PgNativeCallback]` hook or C# trigger nested in a backend
  call reported each enclosing `PgErrorContext` twice, once from the text
  recorded when it was thrown and once from the context callback the backend
  call had put on PostgreSQL's stack (#84). The recorded text now keeps only the
  contexts of the callback that converts the exception, since PostgreSQL reports
  the enclosing ones itself. A test fires a C# trigger that rejects a row from a
  function's SPI insert and finds the function's context once.
- A C `long` parameter was `long` in `NativeMethods` on Linux and macOS and
  `int` on Windows, where C `long` has 32 bits, so source that passed a `long`
  built only on Unix (#87). Where C `long` has 32 bits, each function with such
  parameters now also takes `long` (`ulong` for `unsigned long`) and throws
  `ArgumentOutOfRangeException` for a value outside 32 bits before calling
  PostgreSQL. `NativeMethods.FETCH_ALL()` returns `FETCH_ALL` at the platform's
  width. A generated binding test checks both widths, and a test extension
  passes a `long` to `pg_usleep` and reads `FETCH_ALL()` on every platform.
- `PgReplicationConnection` always opened a logical replication connection, so
  a role without `REPLICATION` could not run pglogical's ordinary catalog
  queries and every query took a WAL sender (#72). `Connect(..., replication:
  false)` opens an ordinary connection. PostgreSQL 17 and later open it through
  `libpqwalreceiver`; before 17 that module connects only for replication, so
  Ankus connects with the libpq it loaded, polling the socket and latch as
  `libpqwalreceiver` does, and hands the connection to `libpqwalreceiver`'s
  query, copy and disconnect functions in the `WalReceiverConn` layout those
  versions share. The connection then sets the secure search path, the database
  encoding and the date, interval and float settings a logical connection asks
  for. A test connects as a role without `REPLICATION`, sees itself as a client
  backend with those settings, copies a table, and is refused a replication
  connection.
- macOS killed the Generators test host on the MacBook runner (main CI
  39517461878) as the largest process, at 26.7 GB compressed. The generator wrote
  the native source, SQL, graph and exports as single `AssemblyMetadata`
  literals of up to a megabyte, and Roslyn keeps every small parsed node,
  literals included, in a process-wide cache, so each compilation in the test
  host, and each generator run in a compiler server or IDE, left one alive. On
  debian-dev the suite's live large-object heap reached 5.3 GB and its peak
  working set 14.4 GB. The generator now writes each value in parts of at most
  1,024 characters (`Ankus.NativeSource`, then `Ankus.NativeSource#1` and so
  on), and the build joins them; the large-object heap then peaks at 1.7 GB,
  ends at 348 MB, and the working set peaks at 9.6 GB.
- `StartRecordsTheServerLogPath` failed now and then on a dedicated Windows
  runner (PR #41's first CI run, 39197108639) when it renamed the Ankus home
  right after `StopAsync`. On the Windows runner host, a loop that starts a
  development cluster, stops it and renames its home passed about 1,500 cycles
  on an otherwise idle machine and failed 9 of 150 beside two full local
  suites. Three of those failures lasted under a second, while the server's
  `cmd /c` wrapper exited; six lasted 45 seconds to 6 minutes. During the long
  ones no process held a handle anywhere in the home, nothing was delete
  pending, every file accepted a delete disposition and deletes succeeded;
  only renames of the directories above the cluster's files were refused, and
  the refusing directory moved through `global`, `base/1`, `base/4` and
  `base/5`. Renaming a subdirectory made it refuse again. Copies of the same
  files written by a .NET process, with or without a staged rename and from a
  short-lived writer, and `initdb` without a server never failed under the
  same load, so the hold follows a server run. Microsoft Defender's
  minifilter is the only antivirus filter on the host and this matches its
  background scanning; proving it needs an administrator to exclude a test
  directory. The test now copies the home to its new path, which exercises
  the same Ankus behavior, and that flow passed every cycle under the same
  load.
- Scheduled run 38729094424 lost one Windows/PostgreSQL 18.6 case before its
  test body ran: the server reset the connection during authentication. The
  new backend had failed with `FATAL: incorrect checksum in control file` in
  the same millisecond the checkpointer finished writing `pg_control`. Its
  rerun passed. On 2026-10-24, CI 40062484244 for #86 lost
  `NamespaceLookupTests.TypeSearchPathAndExactSignaturesArePreserved` on
  Windows/PostgreSQL 17.11 the same way: a new backend logged the same FATAL
  during an immediate checkpoint that started 57 ms earlier and completed 6 ms
  later. Its rerun passed. Both were the partial `pg_control` read that
  `PostgresTestCluster` now retries, recorded with run 44559769049 above.
- Platform versions run 40102478124 on main at 4ae4a132 lost one
  Windows/PostgreSQL 13 case,
  `NumericTests.TemporalExtractionPreservesNumericPrecision` for the largest
  interval (2147483647 months, 2147483647 days and the largest microsecond
  count), with `22008: interval out of range` from a statement that reads the
  interval through `extract`, the test's extraction function and
  `interval_send`. The same case passed on Windows/PostgreSQL 13 at 06bff4fa
  that morning, and the rerun of the failed job passed. The cause is unknown.
- The same matrix found two test races. On Windows, a test that ends its
  backend with FATAL can see a connection reset instead of the report, so all
  three such GUC tests now accept a reset there and read the report from the
  server log. On macOS, a worker restart check waited for a nonzero PID, but a
  worker PostgreSQL has not recorded yet reports none at all, which is not zero.
- A `BEFORE INSERT` row trigger now costs the same as PL/pgSQL. `perf` on
  Linux x64, comparing the trimming sample with a PL/pgSQL trigger that does
  the same, found five Ankus-only costs:
  - interface calls for every descriptor attribute access;
  - a native error buffer per call large enough to need `malloc`;
  - two native allocations and a managed release callback for every returned
    row;
  - eleven write-barriered references copied into each context;
  - an array for each modified row's replaced cells.
  Per-row paths now index a span. A call site that no other call is running
  lends its error buffer and a row buffer, which the returned row is written
  into when it fits. Contexts share one definition with their site, and
  replaced cells are a bitmask. In medians of five alternated rounds of
  1,000,000 rows in a UTF-8 PostgreSQL 18.6 database, the trimming trigger's
  overhead fell from 0.94 µs to 0.72 µs per row, equal to PL/pgSQL's 0.72 µs,
  and a trigger that only checks the name fell from 0.67 µs to 0.49 µs. On a
  second, noisier Linux x64 host it fell from 0.69 µs to 0.55 µs against
  0.52 µs for PL/pgSQL, and the checking trigger from 0.51 µs to 0.36 µs.
  Unit tests cover rows that fit the lent buffer, rows that do not, cells that
  own memory, and malformed buffers. Runtime and generator unit tests pass
  (2,493 and 5,033), and the 177 trigger, detached-cell, cleanup-owner and
  relation-writer integration tests pass on the PostgreSQL 19 build that
  overwrites freed contexts. The complete suite passes on PostgreSQL 18.6,
  Linux x64: 14,976 passed and 52 platform skips.
- GitHub flagged the C# scan's quality: read from source alone, it resolved only
  81% of calls. Nearly all the misses were MSTest calls in the test projects,
  whose global `using` MSTest's package adds through MSBuild, which a scan of the
  sources cannot see. Each test project now states it in a source file, and the
  scan resolves 97% of calls with no build, so it stays as fast as before. A
  traced build resolved 99.98% but took over 40 minutes on a hosted runner. Its
  run found 36 results in hand-written code, now fixed, except a build tool's
  top-level catch, the one `mallinfo2` call and five runtime tests that dispose
  at the step they check, which carry comments. The generator no longer emits
  identity casts, and one shared walk over a type's containers replaces three
  copies and the loops CodeQL misread as leaving a type null. The C analysis on
  `main` closed 8,146 alerts, the 89 marked C# results are dismissed with their
  reasons, and code scanning has no open alert.
- Two tests depended on their host. The first exception thrown under a
  `PgErrorContext` could go unrecorded when another thread pushed the first
  context at the same moment, because the push marked the exception handler as
  installed before installing it; macOS ARM64 hit this once in the runtime unit
  tests. The handler is now installed under a lock before any push returns. The
  relative `pg_config` selection tests could not form a relative path on
  GitHub-hosted Windows, whose work directory is on another drive than
  PostgreSQL; such a consumer now reaches the installation through a directory
  junction in the shared work root. The eight selection cases still pass on
  Linux x64 with PostgreSQL 18. A design-time build test's four fake
  dependencies, which MSBuild builds in parallel, appended to one log, and
  Windows refused one write; each now keeps its own log.
- Assertion-enabled PostgreSQL builds on macOS ARM64 stopped in
  `PgRelationWriter`. A writer began one `AFTER`-trigger query when it opened and
  ended it when disposed, so a writer left open at commit left the query on the
  stack; it also reopened the table's indexes for each change, which PostgreSQL
  19 asserts against. Each change is now its own trigger query, as in the
  built-in apply worker, so its `AFTER` triggers fire when it completes, and the
  writer opens the indexes once. A new backend test counts an `AFTER` trigger's
  rows after each change and after disposal. The subscriber sample now drops a
  slot with `WAIT`, because PostgreSQL 13 still reported the stopped worker's
  sender as active. PostgreSQL 19's assertion-enabled `pg_dump` cannot order
  casts of same-named types in different schemas, since it names casts by type
  names alone; the child-process test dumps a database of its own. Windows can
  reset a connection before the client reads the FATAL that closed it, so that
  test reads the server log. The writer, subscriber, replication, child-process,
  transaction-callback and C-string backend tests pass on Linux x64 with
  PostgreSQL 13, 18 and 19 beta 4 (80 each).
- Managed custom scan providers: a class marked `[PgCustomScan]` implements
  `IPgCustomScan<TState>` with static `Plan`, `Begin` and `Read` methods, and
  optionally `IPgRescannableCustomScan<TState>` and
  `IPgExplainedCustomScan<TState>`. The generator emits the method tables,
  registers them during library load and chains `set_rel_pathlist_hook`. Rows
  go into the scan's own slot, so PostgreSQL applies conditions and projection.
  Path bytes are stored in the plan as a `bytea` constant. State is disposed at
  scan end and, through a query-context reset callback, after errors. Paths are
  not offered for system columns, row locks, modified tables, inheritance
  parents, `TABLESAMPLE` or an extension whose load failed; the last case was
  found by the existing registry-collision test, where the new hook made every
  later query fail. `ANKUS535`–`ANKUS539` report contract, name, duplicate,
  container and async mistakes. The `NumberScan` sample's backend tests cover
  conditions, NULL, EXPLAIN and EXPLAIN ANALYZE, nested-loop and subquery
  rescans, LIMIT and closed cursors, provider exceptions and NOT NULL
  violations with same-session recovery, dropped columns, the cases that keep
  ordinary scans, and a name another module registered first, which rejects
  every load attempt while ordinary queries keep working. A retried load skips
  names it already registered, so it reports the real conflict. The 74 custom
  scan backend tests pass on Linux x64 with PostgreSQL 13, 18 and 19 beta 4.
  The full PostgreSQL 18
  suite ran 14,846 tests with 52 platform skips; its one failure was the
  compiler-services type inventory, which now lists the two new transport types.
- A managed custom scan row cost 650 ns for one `bigint` column and 840 ns with
  a `text` column as well, on a PostgreSQL 18.6 release build. The sample read
  a setting on every row; reading it once per scan brought these to 302 ns and
  492 ns. Each cell also searched every generated type mapping, which built-in
  types can skip, and each empty tuple was validated and copied; with both
  fixed the rows cost 182 ns and 330 ns. See the
  [measurements](docs/contributing/evidence/guard-tiers.md#managed-custom-scans).
  The PostgreSQL 18 suite passes with these changes.
- String setting properties now also locate their variable. Each read compares
  the bytes it points to with those it last converted and converts from the
  server encoding only when they differ; a null pointer, before PostgreSQL
  registers the setting, still reads the declared default by name. The last
  conversion is held weakly: the existing lifetime tests require a read value,
  which can be 64 KB, to be collected once its caller drops it, and the first
  version of the cache failed them. A backend test reads a string setting
  before it is set and across three assignments, including one back to an
  earlier value. The configuration and custom scan backend tests pass on
  PostgreSQL 13, 18 and 19 beta 4, and the full PostgreSQL 18 suite passes
  (14,862 tests, 52 platform skips).
- A `BEFORE` row trigger that returns its NEW row unchanged no longer converts
  it back: `PgHeapTuple` records replaced cells, and when the returned row is the
  context's own NEW row with none replaced and no mutable cells, PostgreSQL
  keeps the row it passed in. A validating trigger's overhead fell from 1.21 µs
  to 0.76 µs per row. Unit tests cover clones, replaced cells and byte arrays,
  and every existing backend test whose trigger returns NEW now takes this
  path; the trigger backend tests pass on PostgreSQL 13 and 18, and the full
  PostgreSQL 18 suite passes (14,861 tests, 52 platform skips). A new
  [boundary costs](docs/src/content/docs/reference/performance.md) reference
  page lists the measured costs and how to keep hot paths cheap.
- Composite values cross the boundary without per-row catalog lookups. Managed
  code reuses a recent descriptor of the same type when every transported
  column matches it byte for byte, and the native side keeps the resolved facts
  of up to 16 row types, used only while every column still has the type,
  modifier, collation, flags and name it was built from. A call that reads and
  returns a composite went from 1.80 µs to 1.35 µs. A new backend test renames,
  adds, retypes and drops attributes of a composite type between calls in one
  session and checks both directions. The composite, tuple, trigger, SPI,
  domain, set and array backend tests pass on PostgreSQL 13 and 18, and the full
  PostgreSQL 18 suite passes (14,860 tests, 52 platform skips).
- Complete Linux x64 suites on the current source (**07923d5**, runtime
  ankus.5) pass on every other supported major: PostgreSQL 13.23, 14.24,
  15.19, 16.15, 17.11 and 19 beta 4 each ran 14,861 tests with 52 platform
  skips and no failures, in 26 to 27 minutes each, alongside the PostgreSQL
  18.6 suite on **f3f3f6f**.
- Today's native bridge changes (trigger call sites, type modifiers, domains,
  row writes, setting reads and managed custom scans) were checked on every
  supported major: the 540 trigger, composite, tuple, domain, setting and
  custom scan backend tests pass on Linux x64 with PostgreSQL 14, 15, 16, 17
  and 19 beta 4, as they did earlier on 13 and 18.
- `PgReplicationConnection` connects from a backend to a PostgreSQL server
  through `libpqwalreceiver`, the first piece of the
  [logical replication toolkit](#beyond-pgrx-logical-replication-toolkit). A new
  guarded memory operation loads the module once, calls the `walrcv_*` table
  through each version's macros (the connect signature changes in 16 and 17),
  keeps connections in a backend-local registry with a scratch context for the
  last result, and waits with `WaitLatchOrSocket` so latch wakeups, query
  cancellation and statement timeouts end a wait. `Query` returns rows as text
  in UTF-8, `Execute` runs commands, `StartCopy`, `Receive`, `Send` and
  `EndStreaming` cover `COPY` out and `START_REPLICATION`, and a failure on the
  server throws `PgRemoteException` with its SQLSTATE (from PostgreSQL 14)
  without touching the local transaction. Closing counts as cleanup, so a
  `using` block still closes a connection after an error and the server
  releases its slot. Backend tests run queries with NULL and non-ASCII text,
  `IDENTIFY_SYSTEM` against `pg_control_system()`, a remote division by zero
  followed by another query, a three-row `COPY`, use after dispose, an
  unreachable server, a logical stream of three inserts whose status update
  advances the slot's confirmed position, and a wait that a statement timeout
  ends, after which the slot becomes inactive. All seven pass on PostgreSQL 13,
  14, 15, 16, 17, 18 and 19 beta 4, and the full PostgreSQL 18 suite passes with
  them (14,901 tests, 52 platform skips).
- `PgReplicationConnection.CopyInto` reads a running `COPY ... TO STDOUT` into
  a local table, as table synchronization does: a data source callback hands
  `BeginCopyFrom` the stream's bytes, waiting on the socket and latch, and
  PostgreSQL's own `CopyFrom` checks constraints, fills indexes, routes
  partitions and fires triggers. It makes tablesync's checks (`INSERT`
  privilege, and refusal of tables whose row-level security applies to the
  user). Backend tests copy three rows with NULL and non-ASCII text into a table
  with reordered columns and a default, reject a row through a check
  constraint, and check the privilege and row-level security refusals as an
  unprivileged role.
- `PgRelationWriter` writes rows as the apply worker does, the second toolkit
  piece. It opens the table in `ROW EXCLUSIVE` mode and builds executor state
  through each version's range-table and result-relation interfaces, then
  inserts, updates and deletes through `ExecSimpleRelation*`, finding rows with
  `RelationFindReplTupleByIndex` on the replica identity index or primary key,
  or `RelationFindReplTupleSeq`, under an exclusive tuple lock. `Find` returns
  the row with its `xmin`, commit origin and commit timestamp. Each operation
  makes `TargetPrivilegesCheck`'s checks, including the row-level security
  refusal, because these helpers apply no policies. `AFTER` triggers run when
  the writer closes, a pre-commit callback fails a commit that leaves one open,
  and each change's memory, including the executor's per-tuple context, is
  reset before the next, as the apply worker resets its message context.
  `PgReplicatedRow` carries values in replication's text or binary form; the
  writer converts them with each type's input or receive function, checks text
  encoding, gives unsent columns their defaults on insert and keeps them on
  update, as `slot_store_data`, `slot_fill_defaults` and `slot_modify_data` do.
  Backend tests cover keyed and keyless updates, unique and check violations
  with session recovery, triggers under `session_replication_role`, an open
  writer at commit, found rows' transactions, privileges and row-level security
  as an unprivileged role, 50,000 inserts in one writer with less than 1 MB of
  memory growth (PostgreSQL 14 and later, through
  `pg_backend_memory_contexts`), and replicated rows with defaults, NULLs,
  binary values, unsent update columns and invalid text, binary and encoding.
- `PgReplicationOrigin` and `PgLsn` manage replication origins. Each operation
  makes the checks of its `pg_replication_origin_*` SQL function except
  privileges, sets and clears the session origin as those functions do, and
  follows PostgreSQL 19's move of the session's transaction fields into
  `replorigin_xact_state`. Backend tests on a cluster with
  `track_commit_timestamp` apply a row on an origin's behalf and check
  `pg_replication_origin_progress`, the commit timestamp and the found row's
  origin, a second session's refusal, drop while in use, reset, advance forward
  and backward, reserved names and missing origins.
- The [subscriber sample](samples/Ankus.Examples.Subscriber/) proves the toolkit
  together. Its background worker creates a `pgoutput` slot, copies the
  published tables in the slot's snapshot with the starting position recorded
  through the origin in the same transaction, then applies each remote
  transaction in one `RunTransaction` call with `PgReplicatedRow`, and reports
  durable progress. Its backend test, on a cluster with a provider and a
  subscriber database, checks the copy, streamed inserts, an update that leaves
  a 100,000-byte TOAST value unchanged, a delete, a truncate, local defaults,
  commit origin and timestamps, origin progress, recovery after an apply error
  rolls back and the worker restarts, and unsubscribing. Building it found
  three toolkit gaps, now fixed: the quoting helpers worked only inside a SQL
  callback (they now also work in a worker between transactions, through the
  memory bridge with a per-call context); replication commands converted their
  text in the worker's process-lifetime context; and a replication query that
  returns rows outside a transaction crashed in `libpqwalreceiver`'s catalog
  lookups (it now raises an error, and the guide says rows need a
  transaction). The 60 toolkit, sample and SPI quoting backend tests pass on
  PostgreSQL 14, 15, 16, 17 and 18. On 13 the sample first failed because
  PostgreSQL 13 reports no SQLSTATE for remote errors, and on 19 an origin test
  compared PostgreSQL 19's newly zero-padded position text; with the sample
  looking slots up and the test comparing positions as values, the sample and
  origin tests pass on 13, 18 and 19. `PgLsn` keeps the unpadded form Npgsql
  and rust-postgres use and parses both. The full PostgreSQL 18 suite passes
  (14,933 tests, 52 platform skips).
- C# Dev Kit lists a design-time build's high-importance messages as problems.
  Opening this repository showed 217: four binding progress lines from every
  extension project and MSBuild's "project -> output" line for each SDK
  project the editor's background build compiled. The SDK now logs the build
  tool's output at low importance in design-time builds, rebuilds its own
  projects only when an input changed or an output is missing (a stamp file),
  and when it does rebuild them, copies their assemblies through an editor-only
  `CustomAfterMicrosoftCommonTargets` file that skips MSBuild's high-importance
  copy notice. Command-line builds are unchanged. Build tests check both
  importance settings, that every SDK command uses them, that unchanged loads
  build nothing while edited sources and missing outputs rebuild, and that a
  load which rebuilds every dependency prints nothing at minimal verbosity.
- `PgLwLock<THeader, TElement>` sizes shared memory at startup, the fifth
  toolkit piece: pglogical keeps one worker slot per `max_worker_processes`,
  while pgrx's shared values have a compile-time size. The registration's size
  is fixed when the extension registers it during load, so PostgreSQL 15's
  request hook and earlier versions' load-time requests both see it, and Windows
  backends that load the library again attach to the same size. Elements start
  at the first 8-byte boundary after the header. Guards copy the header or an
  element by index (rejected before PostgreSQL when out of range) and pass the
  header and a span to `Read` and `Mutate` callbacks; the lease gained
  length-checked block reads and writes that the existing typed accessors now
  use too. Unit tests cover registration, identity, initializers, impossible
  lengths, copies, spans and bounds; a packaged-consumer backend test sizes an
  array from `max_worker_processes` (13 and 3), claims slots from two backends,
  and checks an out-of-range index. It passes on PostgreSQL 13–19 beta 4, and
  the existing shared-memory backend tests pass after the lease change.
- `PgErrorContext` adds context lines to errors and messages, as an
  `ErrorContextCallback` does in C. `PG_END_TRY` restores
  `error_context_stack` even on success, so a guarded call cannot leave a
  callback on it; contexts live in a native list instead, and each guarded
  entry into PostgreSQL (memory-bridge operations and SPI calls) puts one
  callback for all of them on the stack while it runs. The text is copied to
  native memory when set, so PostgreSQL never calls managed code while
  reporting. A managed exception thrown while contexts are active records them
  on first throw and is reported with them. A function's leftover contexts are
  removed when it returns, through an unguarded removal that works during
  error cleanup. Backend tests check an SPI division by zero, a managed
  exception with nested and updated contexts, notices before and after an inner
  context is removed, and that a forgotten context does not reach later errors;
  they pass on PostgreSQL 13, 18 and 19. With both changes the full PostgreSQL 18
  suite ran 14,945 tests with 52 platform skips and one failure, a generator test
  that searched the generated SPI entry by its old name; it now anchors on the
  entry's core, and the 5,033 generator tests pass.
- `PgProcess.OnExit` runs managed cleanup when a backend or worker exits, as a
  C extension's `before_shmem_exit` callback does; pglogical releases its
  worker slot this way. One native callback per process, registered on first
  use (forked children clear inherited ones), runs the process's managed
  callbacks newest first with the exit code, with a memory scope for shared
  memory and locks but no SQL or logging. A managed failure is reported as a
  warning, because an ERROR during exit becomes FATAL, and the remaining
  callbacks still run. `PG_ENSURE_ERROR_CLEANUP` needs no counterpart: Ankus
  unwinds managed code before reporting a FATAL raised in a backend call, so
  `try`/`finally` runs. A unit test checks registration, order, removal and the
  reported failure; the shared-array backend test claims a slot with an exit
  callback that frees it and records the exit code, and checks a normal
  disconnect (0) and `pg_terminate_backend` (1) with a throwing callback logged
  as a warning. It passes on PostgreSQL 13, 18 and 19.
- `PgChildProcess.Run` runs a program from a backend or worker, as pglogical
  runs `pg_dump` and `pg_restore`. Unix starts it with `posix_spawn`, because
  `fork` is unsafe with runtime threads, and resets the signals PostgreSQL
  handles or ignores (including `SIGPIPE`) to their defaults in the child;
  Windows uses `CreateProcessW` with the C runtime's quoting rules. The wait
  polls the child and sleeps on the latch: a termination stops the child
  before PostgreSQL exits, and a cancellation error stops and reaps it before
  propagating. The exit code follows .NET's convention of 128 plus the signal
  for a signaled child. Backend tests run `pg_dump` with a table named
  `Odd "Table" é` into a data-directory file whose name has spaces and an `é`,
  check a failing exit code and a missing program's `58P01` (Npgsql closes a
  connection after class 58 errors, so a new session continues), and cancel a
  `psql` running `pg_sleep` with a statement timeout, after which its session
  disappears where PostgreSQL can notice a closed client (14 and later, not
  Windows). They pass on PostgreSQL 13, 18 and 19, and the full PostgreSQL 18
  suite passes with them (14,950 tests, 52 platform skips). CI run 38411604638
  on **21b0972** failed both on Windows: that check cannot be enabled there,
  and Windows gives `pg_dump`, like any program with a narrow `main`, its
  arguments in the ANSI code page, so `é` did not survive. The Windows test now
  passes quotes, spaces and backslashes only, and the guide states the limit.
- Output plugin aliases: an `AnkusOutputPluginAlias` item makes `dotnet
  publish` build a small C library under that name, beside the extension
  library, that loads the library by name and forwards
  `_PG_output_plugin_init`, as pglogical's `pglogical_output` loads
  `pglogical`. It is compiled with the extension's compiler and PostgreSQL
  headers, listed in manifest format 5 (`pluginLibraries`), and copied by
  `ankus install` and `ankus package`; a publish without the item deletes the
  module. PostgreSQL checks `output_plugin_libraries` against the slot's
  plugin name, so the alias must be listed itself. Unit tests cover the
  manifest's validation, round trip and cleanup, the build tool's names and
  generated source, and `publish-sql`'s module list. A packaged-consumer
  backend test creates slots under both names, checks that trusting the
  library does not trust the alias (`42501`), decodes the same changes through
  one loaded library (an initialization count continues across the names),
  packages the module and removes it on republish. It passes on PostgreSQL 13,
  18 and 19, and the full PostgreSQL 18 suite passes with it (14,985 tests, 52
  platform skips).
- A replication benchmark runs one backlog through PostgreSQL's built-in
  subscriber and the subscriber sample on the same cluster: rows inserted and
  then updated while a lock holds the subscriber's table, timed from the lock's
  release until the subscriber matches. In the suite it runs 2,000 rows and
  checks that both copies converge; `ANKUS_REPLICATION_BENCHMARK_ROWS` and
  `_BATCH` size it. On PostgreSQL 18.6 (Linux x64), 100,000 rows in
  1,000-row transactions applied at about 290,000 changes/s built in and
  255,000 through the sample (three runs), and 20,000 single-row transactions
  at about 160,000 and 61,000 (two runs). The sample first looked its local
  table up with SPI in every transaction (41,000 changes/s); it now caches the
  OID per remote relation until a new relation message, as the built-in
  relation map does. The remaining gap is per transaction: a managed
  transaction, a writer's executor state per table, and a key lookup before
  each insert. It passes on PostgreSQL 13, 18 and 19, and with exit callbacks
  the full PostgreSQL 18 suite passes (14,947 tests, 52 platform skips).
- Repository security: private vulnerability reporting, Dependabot alerts and
  security updates, secret scanning and push protection are on (non-provider
  patterns and validity checks need GitHub Secret Protection, which a personal
  repository lacks). `.github/dependabot.yml` updates NuGet, workflow actions and
  the documentation site weekly. The five open alerts were all in the site's
  lockfile; updating Astro and Starlight and refreshing transitive versions fixed
  four, and an override moves expressive-code's `postcss-nested` from 6 to 7.0.2,
  whose only change is `postcss-selector-parser` 7.1.6, the fixed version; the site
  builds byte for byte the same. The `CodeQL` workflow scans actions, C/C++, C# and
  TypeScript with `security-and-quality` and fails on any finding through
  `eng/Ankus.CodeQl.cs`. The `Secret scan` workflow runs Picket on every change.
  Picket's scan of the tree found one false positive, a 64-digit test cache key,
  which the tests now build from its repeating pattern; the history scan finds only
  that key's original commit. `SECURITY.md` and `CONTRIBUTING.md` are new.
- The subscriber sample's cost per remote transaction fell from about 20 µs to
  10 µs, slightly below the built-in subscriber's. Profiling the apply worker
  and in-backend benchmarks (`WriterBenchmarks` in the sample, run with
  `ankus bench`) showed that copying the table's descriptor took 1.07 µs of a
  writer's 1.67 µs open and close. A writer now gets PostgreSQL's type cache
  number for the table's row descriptor when it opens and reuses the managed
  descriptor while that number is the same, so opening and closing takes
  0.54 µs; an `ALTER TABLE` in the same transaction or another session yields
  a new descriptor. The sample keeps its column map and rows while the
  descriptor instance is unchanged, and now commits with `synchronous_commit`
  off, as the built-in subscriber and pglogical do. Inserting a replicated row
  through a writer takes 1.8 µs against 7.1 µs through SPI. On PostgreSQL 18.6
  (Linux x64, `fsync = off`), 100,000 single-row transactions applied at
  50,400 changes/s before, 67,000 with the caching alone and 100,400 with both,
  against 84,000 to 90,700 built in. In 1,000-row transactions the sample
  went from 219,000 to 225,000 changes/s against about 270,000; the rest is the
  key lookup before each insert that pglogical's conflict handling needs. The
  writer tests pass on PostgreSQL 13, 18 and 19, and the full PostgreSQL 18
  suite passes with these changes (14,986 tests, 52 platform skips).
- Output plugin aliases passed CI run 38421871434 on **6a34324** with the rest
  of the full suite on Linux x64 (PostgreSQL 18), macOS ARM64 (18) and Windows
  x64 (17), so the generated module builds and loads with Clang on macOS and
  MSVC on Windows. CI run 38421841668 on **bda942a** passed the corrected child
  process tests on the same three platforms.
- The generated-binding test harness found its scope through a thread static in
  each collectible test assembly; one PostgreSQL 15 run of the build tests saw
  it read as null. It now finds the scope from the API pointer each call
  receives and declares the runtime's full API layout, so the runtime never reads
  past it. The 368 binding tests pass.
- Every native memory call cleared a 2 KB error record and zero-initialized a
  recovery frame that holds another, though only worker transaction boundaries
  use the frame and readers treat the message as a C string. The entry now
  clears only the record's fields and sets only the frame's link and flag, as
  the managed call boundary already does. A borrowed input's lifetime also
  skips re-reading the generation it captured a moment earlier on its first
  check. `int ViewLength(PgTextView)` went from 0.42 µs to 0.28 µs per call,
  alternating the two builds. The 1,431 memory, worker, recovery, error,
  cancellation, transaction, borrowed view and callback backend tests pass on
  PostgreSQL 13, 16, 18 and 19 beta 4, and the full PostgreSQL 18 suite
  passes (14,894 tests, 52 platform skips).
- A scalar function's text result is encoded into a buffer each thread reuses
  rather than its own allocation, which native code copied and then freed
  through a callback into managed code. The wrapper copies the bytes before any
  managed code can write another result, so set rows and other values that wait
  keep owned strings. `string Echo(string)` went from 124 ns to 97 ns per call,
  alternating the two builds on one PostgreSQL 18.6 cluster. Unit tests cover
  reuse, the terminating zero, long results that are counted and do not keep
  their buffer, and rejected text; a generator test checks that only scalar
  results use the buffer. The 1,598 text, string, encoding, function, JSON,
  enum and SPI backend tests pass on PostgreSQL 13, 16, 18 and 19 beta 4, and
  the full PostgreSQL 18 suite passes (14,894 tests, 52 platform skips).
- A function returning a named composite type no longer asks the catalog for
  its return type, the type's kind and base type, and a copied result
  descriptor on every call, or forms the row twice. The return type comes from
  the call expression, one type lookup answers whether the type exists and is
  a domain, and only `record` results are laid out again in the caller's
  columns. A call that reads and returns a composite went from 1.36 µs to
  1.12 µs, alternating the two builds on one PostgreSQL 18.6 cluster. The
  1,310 composite, tuple, set, SPI, domain, record and function-call backend
  tests pass on PostgreSQL 13, 16, 18 and 19 beta 4, and the full PostgreSQL
  18 suite passes (14,889 tests, 52 platform skips). The native row serializer
  also lost the unavailable-column mask that only trigger rows used; 1,096
  tuple, trigger, relation, index, SPI and generated-column backend tests pass
  on PostgreSQL 13 and 18 without it.
- Trigger rows cross the boundary as one value per column. Sampling the
  backend with gdb showed much of a row trigger's remaining overhead was the
  self-describing row format: every column's name, types, modifier, collation
  and flags were serialized, parsed and compared in both directions on every
  row, though the call site already gives both sides the relation's columns.
  Native code now sends a cell array over the site's shape, with unavailable
  generated columns marked; managed code keeps one descriptor variant for them
  per site. `NativeValue.FromTriggerRow` returns the relation's rows the same
  way, marking each cell of NEW that was not replaced and holds an immutable
  value, so `heap_modify_tuple` keeps PostgreSQL's datum for it; rows of other
  descriptors still describe themselves and are checked. The result tuple is
  built in the caller's context instead of being copied there, and the call's
  error record is cleared rather than zeroed. Alternating the two builds on one
  PostgreSQL 18.6 cluster, the trimming trigger's overhead fell from 1.27 µs to
  0.90 µs per row, against 0.54 µs for PL/pgSQL, and a validating trigger's
  from 0.75 µs to 0.55 µs. Unit tests cover kept, replaced, dropped,
  unavailable and mutable cells, OLD and copied rows, foreign descriptors, the
  site's descriptor variant and malformed cell rows. The 469 trigger, tuple,
  composite, generated-column and custom scan backend tests pass on PostgreSQL
  13, 16, 18 and 19 beta 4, and the full PostgreSQL 18 suite passes (14,889
  tests, 52 platform skips).
- Managed custom scan providers can run in parallel. A provider that
  implements `IPgParallelCustomScan<TState, TShared>` offers paths with
  `PgCustomScanPlanner.AddParallelPath`; Ankus adds them as partial paths with
  PostgreSQL's parallel divisor for rows and run cost, skips them for tables
  and queries that cannot run in parallel and for scans that depend on an outer
  row, and caps their workers at `max_parallel_workers_per_gather`. The provider lays out
  dynamic shared memory as an unmanaged `TShared`: the leader clears and
  initializes it before workers start and again before a rescan, every process
  that reads gets a `PgCustomScanSharedMemory<TShared>` handle before its first
  row, and the handle stops working at shutdown, before PostgreSQL frees the
  memory. Implementing the interface also makes the provider's ordinary paths
  parallel-safe. `ANKUS540` rejects more than one shared layout. The sample
  claims integers from an atomic counter, and backend tests show every integer
  read once by worker processes, a Gather Merge over each worker's ordered rows
  with no sort, three rounds of a rescanned Gather each reinitializing the
  memory, a provider without `Rescan` whose replacement states keep the shared
  memory while the leader reads too, and a worker's exception reaching the
  client with recovery after rollback. PostgreSQL restarts a Gather's child
  only after it reinitializes shared memory, so Ankus attaches the memory again
  to any state a restart begins. The 90 custom scan backend tests pass on
  Linux x64 with PostgreSQL 13 through 18 and 19 beta 4, and the full
  PostgreSQL 18 suite passes (14,883 tests, 52 platform skips).
- Managed custom scan paths can declare their row order, and providers can
  read backward and mark and restore positions. `PgCustomScanPath.SortKeys`
  names columns with direction and NULL placement; the bridge turns them into
  PostgreSQL's canonical pathkeys as `build_index_pathkeys` does for an index,
  using each type's default B-tree ordering and stopping at the first key the
  query has no use for. `IPgScrollableCustomScan<TState>` adds `ReadBackward`,
  so a cursor without `SCROLL` can fetch backward and a `SCROLL` cursor needs
  no `Materialize`; `IPgMarkableCustomScan<TState>` adds `Mark` and `Restore`
  for merge joins. The generator passes each capability's PostgreSQL flag in
  the provider table. Backend tests cover nine cursor movements over a filtered
  scan, `ORDER BY` and `LIMIT` without a sort and the orders that still need
  one, and a merge join that restores the inner scan once per repeated outer
  key with no `Materialize`. The 85 custom scan backend tests pass on Linux
  x64 with PostgreSQL 13, 15, 16, 17, 18 and 19 beta 4.
- Managed custom scan providers learn which columns PostgreSQL reads. At plan
  time the bridge collects the columns the query needs above the scan and
  those its conditions use, as postgres_fdw does; a whole-row reference reads
  them all. `PgCustomScanContext.IsColumnRead` exposes the set, and a column
  that is not read may stay unset even when it is `NOT NULL`. The sample skips
  formatting its label when no query reads it. `PgCustomScanPlanner` reports
  the same set while planning, with the table's descriptor loaded on first use,
  so a provider can price a path by the columns it must produce; the sample
  charges twice as much when its label is read. PostgreSQL 19 rewrites
  `count(label)` on a `NOT NULL` column to `count(*)`, which the tests now
  account for. The 78 custom scan backend tests pass on PostgreSQL 13, 18 and
  19 beta 4, and the full PostgreSQL 18 suite passes (14,858 tests, 52 platform
  skips).
- Writing a row to native code encodes column names once per descriptor, tracks
  cycles only for rows with nested values, reuses the outermost buffer and
  encodes text straight into it. A trigger row's overhead fell from 1.42 µs to
  1.32 µs. The affected backend tests pass on PostgreSQL 13 and 18, and the full
  PostgreSQL 18 suite passes (14,854 tests, 52 platform skips).
- Domain values are checked with PostgreSQL's `domain_check` after their base
  type's modifier, as PL/pgSQL does, instead of preparing a coercion expression
  per value. The backend keeps each domain's constraint state, which
  `domain_check` refreshes when the domain changes, for up to 16 domains, and
  never clears it while a check is running. A trigger row with a `CHECK` domain
  column costs 0.5 µs less. New trigger cases cover a domain over `char(10)`, a
  `CHECK` domain over `varchar(10)` and a too-long value for a domain over
  `varchar(3)`. The domain, trigger, composite, set and SPI backend tests pass on
  PostgreSQL 13 and 18, and the full PostgreSQL 18 suite passes (14,854 tests,
  52 platform skips).
- Values written to a column with a type modifier, such as `varchar(64)` or
  `numeric(6,2)`, built, prepared and ran a coercion expression in a new
  executor state for every value. They now call the type's length coercion
  function, as PostgreSQL's assignment coercion does; domains and arrays keep
  the general path. A managed trigger row on a table with three `varchar`
  columns went from 5.0 µs to 3.1 µs. A new backend test checks that `char(10)`
  replacement values are padded and `varchar(10)` values are not. The trigger,
  composite and aggregate backend tests pass on PostgreSQL 13 and 18, and the
  full PostgreSQL 18 suite passes (14,851 tests, 52 platform skips).
- A row trigger's overhead fell from 3.24 µs to 1.42 µs per row, against
  0.56 µs for an equivalent PL/pgSQL trigger. Names, arguments, columns and base
  types that cannot change during a statement were converted, serialized and
  parsed again for every row. The native call site now keeps them in `fn_extra`,
  and a sixteenth slot identifies the site so managed code reuses what it parsed
  and each row reuses the site's descriptor. Tuple transports also stopped
  resolving a cell's base type a second time. The trigger, tuple and SPI backend
  tests pass on PostgreSQL 13 and 18, and the full PostgreSQL 18 suite passes
  (14,849 tests, 52 platform skips). See the
  [measurements](docs/contributing/evidence/guard-tiers.md#row-triggers).
- Scalar setting properties now read the variable PostgreSQL assigns, as pgrx's
  `GucSetting::get` does. A read was a backend call that searched the
  declarations by name and created a memory context; the first read now
  returns the variable's address through that same validated path, and later
  reads repeat only the managed access checks. A per-row integer read costs
  24 ns instead of about 350 ns. Reads inside callbacks that disable them still
  fail before and after the first read. Text settings still convert from the
  server encoding on each read. The configuration and custom scan backend tests
  pass on PostgreSQL 13 and 18, and the full PostgreSQL 18 suite ran 14,847
  tests; its one failure was a generator test still expecting the by-name read,
  now updated.
- The text array change in **cfd68a3** declared its null bitmap as `bits8`,
  which PostgreSQL 19 removed. Every extension with functions includes that
  code, so none built against 19 beta. Primary CI builds against 17 and 18
  only; the custom scan run on 19 found it. The bitmap is now
  `uint8`, the type `bits8` named in every earlier version.
- CI for **74c3ee4** ([38193316088](https://github.com/ankus-net/ankus/actions/runs/38193316088))
  failed once on macOS ARM64: the generator test process ended after 4,997 of
  5,018 tests with no failed test (exit code 7, "test host process crashed").
  The cases still running were the SPI interpolation flow-analysis tests. The
  log, the TRX and the runner's crash and memory-pressure reports hold no stack
  or cause. The rerun passed, and six direct runs on the same machine passed.
  It stays open under the first remaining-work item until it recurs with
  evidence. CI for **41b2111**
  ([38204764541](https://github.com/ankus-net/ankus/actions/runs/38204764541)),
  **6c008fc**, **f95d2cb**, **8bb5954**, **0883b1e**, **50c1491**, **feb2e51**
  and the earlier commits passed on all three platforms. CI for **3db7a56**
  ([38254761262](https://github.com/ankus-net/ankus/actions/runs/38254761262))
  did not run its tests: both macOS ARM64 runners, on a laptop that was off the
  home network, timed out downloading the workflow's actions, in the first
  attempt and in a rerun, so the test jobs were skipped. Its changes passed the
  full PostgreSQL 18 suite on Linux before the push, and CI for **7ed74c8**
  ([38261381904](https://github.com/ankus-net/ankus/actions/runs/38261381904)),
  which contains them, passed on all three platforms once the runners
  recovered.
- GUC hook (`ANKUS199`–`ANKUS201`) and benchmark setup (`ANKUS131`) errors
  now say what is wrong with the named method, such as "'Hook' returns bool"
  or "'Settings' has no method named 'Hook'", instead of restating the whole
  contract for every mistake.
- Aggregate transitions now resolve their result and argument types once per
  call site, as sets do, so an `int` sum with a `long` state costs 95 ns per
  row instead of 153 ns on the same release build. SPI result cells, whose
  column base types were already resolved once, no longer resolve them again
  for every cell: a row read in 1,000-row queries costs 93 ns instead of 106 ns.
- Set and table rows no longer look up each column's type for every row. The
  types are fixed for the call, so they are resolved when the set starts, and
  domain columns still check every value. An `int` set row costs 50 ns instead
  of 77 ns and an `(int, string)` table row 142 ns instead of 208 ns on a
  PostgreSQL 18.6 release build.
- Text array results no longer look up each element's type twice and copy it
  twice. Elements without a domain are checked as UTF-8 in one pass and
  written straight into the array in a second, the same layout PostgreSQL's
  `construct_md_array` produces, so a `string[]` result element costs 31 ns
  instead of 75 ns on a PostgreSQL 18.6 release build. A backend test checks
  NULLs past the first bitmap byte, empty and multibyte elements, element type,
  hashes and the empty array; all 512 array backend tests pass on Linux x64.
- The first release rehearsal ([38167639394](https://github.com/ankus-net/ankus/actions/runs/38167639394),
  **c51b0e4**) packed every managed package, but each runtime job checked
  out the Ankus repository instead of the runtime fork and failed with
  `not our ref`. Actions drops a job output that contains a masked value,
  and the runtime repository name contains one, so the checkout fell back to
  its default repository. Each packaging job now reads the runtime identity
  itself, as CI does. The package-set check also ran only in the publish
  job, which a rehearsal skips; a separate verify job now checks the set and
  each manifest's identity, license and source commit in both rehearsals and
  releases. The rehearsal reruns on these fixes.
- The second rehearsal ([38170635588](https://github.com/ankus-net/ankus/actions/runs/38170635588),
  **c412aca**) packed every managed package and the Linux x64, Windows x64
  and macOS ARM64 runtimes; their runtime builds took 2–4 minutes. On GitHub's
  hosted macOS 26 Intel runner the runtime built, but the fork's host-signal
  probe failed twice (`collect=2`). A diagnostic run of the cached runtime,
  which passes on the dedicated Intel runner, hung the compiler there too: its
  main thread sat in `_sigtramp` calling address 0. That runner starts
  processes with `SIGIO`, macOS's activation signal, set to the default action
  but with `SA_SIGINFO` still set, and 10.0.12's activation handler then
  chains to a null `sa_sigaction`. A process whose parent once caught `SIGIO`
  can inherit that state on any Mac. Upstream's 10.0.13 fix (`8250bd5`) checks
  for default and ignored handlers first. Linux has the same chain through
  `SIGRTMIN`, so a probe can set either state before loading a library and
  check it on every runner. Fork commit `fcf0c5c` extends the host-signal
  probe this way: on Linux x64 the 10.0.12 runtime crashes in both new cases,
  and with upstream's fix applied all three cases pass. The servicing update
  merges 10.0.13 with that probe, then reruns the rehearsal.
- Ankus library packages now embed their symbols. A package carried no PDB, so
  Native AOT had no source lines for framework code, and a debugger attached to
  a package-built extension showed Ankus frames without files or lines, while a
  checkout build showed them. Native AOT reads an embedded PDB first, so the
  extension's `.dbg`, `.pdb` or `.dSYM` now covers framework code as well, and
  Source Link maps it to the repository. A package test checks that the runtime,
  configuration and testing assemblies embed their PDB with Source Link.
  CI for **68037b7** ([38162580122](https://github.com/ankus-net/ankus/actions/runs/38162580122))
  and **c51b0e4** ([38166263958](https://github.com/ankus-net/ankus/actions/runs/38166263958))
  passes on Linux x64, macOS ARM64 and Windows x64.
- Editors now correct 117 declaration diagnostics, up from 64. An audit of all
  501 found the ones with a single mechanical answer: removing options or
  attributes that cannot apply, removing `async` from entries that await
  nothing (`Task<T>` becomes `T`), adding the trigger context, worker argument
  or benchmark parameter, fixing cast and worker parameter types, swapping
  reversed GUC bounds, and returning by value. Corrections that a caller could
  break, such as removing a setter that is still assigned, compare compiler
  errors only when applied and leave the source unchanged if they would add
  one. Diagnostics with more than one reasonable answer, such as SPI
  interpolation holes or snake_case names, stay without a fix. The guides list
  each correction next to its diagnostic. `ANKUS130` used to cover every
  benchmark declaration mistake; it now means a missing `static`, and
  `ANKUS527`–`ANKUS534` mark the other rules at the syntax that breaks them, as
  backend tests and workers already did.
- Native symbols no longer change with the extension's assembly version. Each
  exported `ankus_fn_…` name hashed the full assembly identity, version
  included, so a release that set a new `<Version>` (which
  `AnkusExtensionVersion` follows by default) renamed every export. After an
  in-place upgrade, functions the upgrade script did not recreate failed with
  `42883: could not find function`. Symbols now hash the assembly's simple
  name, which still separates extensions, as pgrx's wrapper names stay the same
  across versions. A packaged test upgrades `1.0.0` to `2.0.0` in place and
  calls an untouched function; it fails with the old naming and passes now.
  The version had also been hiding a Linux linking hazard: PostgreSQL loads
  libraries `RTLD_GLOBAL`, and each C wrapper calls its managed entry through
  an exported symbol, so with equal names a second versioned library of the
  same extension called the first one's code. Linux libraries now link with
  `-Bsymbolic`, binding their own references locally as macOS and Windows
  already do, and the side-by-side versioned library test passes again.
  A review of every guide against the code also corrected outdated names,
  diagnostics and behavioral claims. The parallel-worker initialization text
  now says that `PgInitialize` waits for restored settings only on PostgreSQL
  13–17, transaction callbacks never recover native input errors on any
  version, and `Open` resolves relation names through `regclass` input.
- Arrays of `bool`, `"char"`, `int2`, `int4`, `int8`, `oid`, `float4` and
  `float8` without NULLs now cross the call boundary as the packed block
  PostgreSQL stores, copied once, instead of one encoded record per element
  that each side parsed and managed code boxed. An `int[]` argument costs
  about 1 ns per element instead of 57 ns on a PostgreSQL 18.6 release build,
  and results, SPI cells and parameters take the same path. A function
  returning such a vector writes the block directly, so an array result costs
  185 ns per call instead of 400 ns. Reading a row,
  tuple or array cell that already has the requested type now skips the
  registry lookups that rule out `[PgDatumType]` mappings: SPI rows read in
  1,000-row queries cost 106 ns each in total, below PL/pgSQL's `FOR` loop. In
  a UTF-8 database, text arrays cross as each element's length and bytes, so a
  `text[]` element costs 34 ns instead of 90 ns. Set and table row costs are
  measured too; see
  [guard tiers](docs/contributing/evidence/guard-tiers.md#sets-arrays-and-spi).
- Extensions can now be built for another architecture, as pgrx's
  `cargo pgrx cross pgrx-target` allows. `ankus target export`, run on the
  target machine, measures that installation's native bindings with the
  project's toolchain and archives them with its `pg_config` values, its server
  headers and any headers it reads through the search paths in its cppflags,
  such as ICU or libxml2. `--target-info` on `build`, `publish` and `package`,
  or `AnkusTargetInfo` with `dotnet publish -r`, then builds for that runtime
  identifier against the archived headers without measuring them: no probe
  runs and neither LLVM Clang nor libclang is needed. Each archive is extracted once by hash, every file is
  checked against the hash recorded at export, and builds reject another
  runtime, major or Ankus version. Packages mirror the target's library and
  share directories. On Linux x64 with PostgreSQL 18, an exported archive
  packages an extension with Clang and libclang unreachable, and it loads and
  runs; altered files, another runtime, another Ankus version and a conflicting
  `--pg-config` are rejected. A manual Apple silicon publish for `osx-x64`
  produced an x86_64 library, confirming the host compiler payload carries
  the x64 JIT, and Windows x64 passes the same round trip on PostgreSQL 17 in
  CI. That run ([38137637601](https://github.com/ankus-net/ankus/actions/runs/38137637601))
  failed only a new unit test whose Windows cppflags used backslashes, which
  pg_config's shell words treat as escapes; it was fixed in **699d12a**. The
  first cross-architecture run ([38137646798](https://github.com/ankus-net/ankus/actions/runs/38137646798),
  **0330d0c**) passes: the Intel runner exported PostgreSQL 18.6 in 94
  seconds, the Apple silicon runner built an x86_64 Hello library from the
  archive in 67 seconds with Clang and libclang unreachable, and the Intel
  runner loaded it into a temporary server, where `add(19, 23)` returned 42.
- Aggregate support calls now keep their per-call-site state in `fn_extra`, as
  PostgreSQL's own aggregates do. Each transition used to look up the catalog
  signature, rebuild the aggregate's metadata and create and delete a memory
  context; it now reuses them and resets one scratch context per row. An `int`
  sum with a `long` state costs 170 ns per row over the built-in `sum` on a
  PostgreSQL 18.6 release build, down from 333 ns, and 156 ns once rows without
  `ORDER BY` stopped allocating sort-key lists. `PgAtomicValue<T>` gains
  the `Max` and `Min` that `PgAtomic<T>` has.
- The pending-interrupt test failed once on macOS arm64
  ([38131906576](https://github.com/ankus-net/ankus/actions/runs/38131906576)):
  it stopped at the first pending interrupt, and a concurrent test's dropped
  database had sent every backend a barrier before the statement timeout
  fired. The fixture now processes unrelated interrupts and keeps waiting for
  the cancellation.
- The public API of the `pgrx` crate is now mapped item by item in the
  [API mapping](docs/contributing/evidence/pgrx-api-mapping.md). Three passes
  over the datum, SPI and call, and backend runtime modules found gaps that are
  now filled: `PgDatum.Create` turns a managed value into a typed datum, as
  `IntoDatum` does; rows and tuples read any cell as a `PgDatum`, and results
  resolve column names without rows; triggers report their `UPDATE OF` columns,
  the columns an UPDATE assigns and their constraint deferral; memory contexts,
  heap tuples and descriptors can be borrowed or copied from native addresses,
  and a tuple formed as a native `HeapTuple`; unmapped enum labels resolve by
  type; intervals and times convert like PostgreSQL's casts; calendar constants,
  date-part names, `PgInterrupts.IsPending` and atomic `Max`/`Min` are public;
  and calling a function with `internal` arguments by name is rejected as it is
  by OID. Deliberate differences, such as `PgNumeric.Log`'s argument order and
  the scalar helpers running whole commands, are documented in the guides.
- Borrowed views and raw reads no longer enter PostgreSQL for flat values.
  Every view created and later deleted a private memory context, and every
  `PgDatum.Read<T>()` ran a guarded native operation in its own subtransaction,
  even for a short UTF-8 string or an `int`. A flat `text`, `varchar`, `bpchar`
  or `bytea` value without a domain is now borrowed in place, after the same
  UTF-8 check PostgreSQL makes, and built-in by-value types decode their datum
  word; compressed, external, domain and non-UTF-8 values keep the native path.
  On the assert-enabled PostgreSQL 16 that `ankus init` builds, a text view costs 154 ns instead of 2.33 µs,
  `Read<string>()` 185 ns instead of 1.28 µs, and a `PgTextView` parameter about
  0.41 µs per call instead of 3 µs, now that a borrowed input captures its
  callback lifetime in one native call instead of three.
- The scalar call boundary no longer zero-fills two 2.8 KB error buffers on
  every call; they are only valid after a failure, so clearing their headers is
  enough. On the same assert-enabled build, a managed `int` function costs about
  27 ns per call over a C built-in, down from 51 ns, and a text echo about
  148 ns, down from 171 ns. Set-returning rows save the same work per row.
- Rows and composites now match pgrx's lazy field reads. A cell whose type has
  no managed conversion (`tsvector`, `macaddr`, `money`, a base type the
  extension declares, or an array of one) is copied exactly instead of failing
  the whole `Select`, composite argument or trigger row. Reading it with the
  indexer or an ordinary type throws `NotSupportedException`; the rest of the
  row stays readable. `SpiRow.Get<T>` and `PgHeapTuple.Get<T>` accept a
  `PgDatumType`, or an array of one, when the cell has exactly the mapped type:
  the copy is rebuilt as a temporary datum for the reader and freed when it
  returns. `Set<T>`, `Set(SpiParameter)` and `PgHeapTuple.Create` write mapped
  values and raw datums through the same copy, and a returned row writes every
  unconverted field back unchanged. Backend tests cover by-value, fixed-length,
  variable-length and array cells from SPI rows, composite arguments and
  results, records and a BEFORE UPDATE trigger whose TOASTed `tsvector` column
  survives exactly; runtime tests cover the transport and its validation.
- Windows bridges now compile as C11. PostgreSQL 19's headers use `_Noreturn`
  and `alignas`, which MSVC accepts only under `/std:c11`; the layout probe and
  the extension bridge compile lacked it, so the Windows 19 cell failed before
  testing. With that fixed, the allocator test fixture's own C helper needed the
  flag too, and the source-built server needed ICU for the collation tests, as
  the EDB builds of the other majors have (its four ICU collation cases failed in
[38127753883](https://github.com/ankus-net/ankus/actions/runs/38127753883) and
[38129668001](https://github.com/ankus-net/ankus/actions/runs/38129668001)). The complete Windows x64 suite now
  passes on PostgreSQL 19 beta ([38130812681](https://github.com/ankus-net/ankus/actions/runs/38130812681)),
  and on 13–16 and 18 with the C11 bridges ([38119067045](https://github.com/ankus-net/ankus/actions/runs/38119067045)).
  Two Windows tests that failed under load now wait for the condition
  they check: a regression driver deleted right after it exits, and a parallel
  aggregate whose late worker found no blocks left to scan.
- Editors now fix the two most common entry-method errors. ANKUS033 offers
  **Make static** when the method reads no instance state, overrides or
  implements nothing, and no caller uses an instance receiver; ANKUS034 offers
  **Make internal** for a private or protected method or containing type, on
  every partial declaration that states accessibility; ANKUS174 and ANKUS179
  offer it for GUC properties and their classes, and ANKUS043 and ANKUS178
  replace `file` on a container when no other type shares its name. A GUC
  automatic getter also
  gets **Make static** (ANKUS170) and **Make partial** (ANKUS173), an authored
  getter can be removed (ANKUS175), and a container class made partial
  (ANKUS180). ANKUS038 offers **Pass by value** for `in` and `ref readonly`
  parameters, removing the modifier from every partial declaration and the `in`
  or `ref` from callers' arguments across the solution; the edit is dropped when
  any changed project gains a compiler error, as with a delegate, function
  pointer or overload that needs the reference. `ref` and `out` get no fix.
  The same corrections now cover every other entry kind: trigger and event
  callbacks, initializers, background workers, backend tests, native callback
  properties and handlers, enums, custom types, datum carriers and converters
  (resolved from the `typeof` argument) and output plugin initializers, 35
  further diagnostics in all. **Remove** deletes an attribute or option that
  cannot apply where it is written, for 16 more diagnostics: `Conditional` and
  `UnmanagedCallersOnly` on entries, SQL value metadata where no SQL value
  exists, set options on scalar functions, operator options an operator cannot
  take and `Schema` on a managed type provider. It keeps comments and layout,
  and leaves the source unchanged if other code still needs what it would
  remove.
  Generator tests compare
  the complete corrected source, regenerate it without diagnostics, and check
  that no fix is offered where the result would not compile.
- The third code review was re-checked against the current source. Every high,
  medium and low finding has a fix with tests. Two are kept by design. Each SPI
  call still runs in its own subtransaction by default, so a caught
  `PgException` leaves the transaction usable, as .NET code expects; `Atomic`
  scopes share one subtransaction for long write loops. ANKUS483 stays on the
  `PgSupportFunction` attribute, the typed selector that conflicts with
  `SupportFunction`. SQL that opens a subtransaction inside `Start` and
  subtransaction `PreCommit` callbacks ends the session, as it does under
  PostgreSQL itself; the guide's event table now says so, and a test pins the
  boundary: FATAL for the session, no cluster restart. A new test also covers a
  terminal cleanup report while a parallel worker commits: the worker exits,
  the leader gets PostgreSQL's ERROR from a parallel worker, and nothing PANICs.
  Two leftovers are now fixed. A `Default` that PostgreSQL's scanner
  would not close inside its parentheses (an open block comment, string, quoted
  name or dollar quote, unbalanced parentheses or a semicolon) is ANKUS060 at
  the value, under both `standard_conforming_strings` settings, instead of a
  broken `CREATE EXTENSION`. ANKUS497–499 escape quotes, backslashes and
  control characters in dependency identifiers. The last three guarded catches
  that flushed a caller's pending error (aggregate scopes, run-time GUC
  definition and initializer logging) now save and restore it like every other
  guard; their bridges compile cleanly under Clang 23 against PostgreSQL 13, 18
  and 19 headers. The pending-error fixture covers the shared mechanism, not
  these three entry points individually.
- The earlier Intel run ([38102775489](https://github.com/ankus-net/ankus/actions/runs/38102775489))
  failed one of 5,438 integration tests: a retried shutdown with a 500 ms
  timeout cancelled its `pg_ctl status` check before the slower host had
  started `pg_ctl`. Status checks now have their own allowance; the timeout
  bounds only the server's stop. The Intel runner and the Linux version runners
  now have the `ankus-runas` rule, so their run-as cases run instead of being
  inconclusive. The Intel rerun on **660ea5e** passes completely, and the
  ankus.5 Linux version matrix passes PostgreSQL 13–17 and 19 after the rerun.
- PgFunction's options were audited against pgrx 0.19.3's `#[pg_extern]`.
  Each has an equivalent: `raw` maps to raw SQL value parameters and results,
  and `should_panic` to `PgTest.ExpectedError`. Only `no_guard` is absent,
  deliberately, because every entry runs behind the native guard. Leakproof,
  rows, SET clauses and search paths go beyond pgrx's set.
- The other declaration surfaces were audited the same way: aggregate, trigger,
  type, enum, derive, operator, cast, schema, SQL, GUC, test and worker-builder
  options. Most map directly. Some map to a different model:
  - `creates = [Enum(T)]` is `PgEnum(GenerateSql = false)` plus an ordered
    `PgSql` block that creates the type.
  - `enable_shmem_access(startup)` is a `PgSharedMemory` initializer, which
    runs when PostgreSQL creates the value.
  - `pg_test::setup` is host code in the data-driven test method, which
    receives each `PgTestCase`; the migration guide lists it with
    `postgresql_conf_options()`.
  - `alignment = "on"` derives alignment from the Rust type. Ankus takes an
    explicit `Alignment`, because a CLR carrier's alignment does not determine
    the datum's (see the custom-type alignment review above).

  `extension_sql_file!` names a file block after the file. `[PgSqlFile(path)]`
  now does the same; the generator and the runtime attribute derive the same
  name with either separator, and a bad path is reported as a path error
  before any name check. The custom SQL sample now declares its files by path
  alone, as pgrx's `custom_sql` example does.

  `PgGucRegistry` now takes optional `PgGucHooks<T>` check, assign and show
  hooks, as pgrx's `define_*_guc_with_hooks` functions take hook functions.
  PostgreSQL's hook signatures carry no parameter identity, so the bridge
  prebuilds 64 hook slots; each slot's functions pass their definition to the
  shared hook path, and one generated managed entry selects the delegates
  registered for the slot. A repeated definition must pass the same hook
  methods.

  `pg_guard(unsafe_entry_thread)` needs no counterpart. pgrx latches the first
  thread that enters and panics on any other unless a function opts out.
  Ankus grants backend access per native entry, on whichever thread PostgreSQL
  calls, and refuses it on managed threads the extension starts. So the misuse
  pgrx guards against is already rejected, and the opt-out's case is already
  allowed.

  `NativeLayout` types, the counterpart of `pgvarlena_inoutfuncs`, no longer
  need `Pack = 1`: sequential structs are laid out as C lays them out, limited by
  `Pack`, and every write zeroes the padding in the destination, since .NET does
  not preserve padding through struct copies. Equal values therefore store equal
  bytes. Booleans and characters stay excluded because arbitrary input bytes are
  not valid values of those types.

  `[PgTest]` now takes `Volatility`, `ParallelSafety`, `SecurityDefiner` and
  `Cost`, as `#[pg_test]` passes `#[pg_extern]` options through; the shared
  function declaration reads and validates them. No declaration-audit option
  remains open.
- Binding catalogs can now be derived from the installed headers, as pgrx
  runs bindgen at build time, instead of from pgrx's generated output.
  `binding-catalog-headers` reads the header manifest through the compiler's
  libclang in a worker process and applies pgrx 0.19.3's bindgen configuration
  to types, functions, globals and macro constants, which a port of cexpr
  evaluates. A serialized AST needed two adjustments to read like parsed
  source: declarations are visited in source order before records are
  measured, and comments are kept although the headers are system includes.
  On Linux x64 the derived catalogs for 13.23 through 19 beta 4 differ from the
  pinned ones only by configuration (assertions, ICU, NLS, liburing, configure
  options, glibc); against a 19 beta 4 build configured like pgrx's, only
  `_IO_FILE`, the default port and the version string differ. Extension
  builds now use these catalogs: `binding-sources` derives them with the
  build's own Clang options and libclang, caches them by the preprocessed
  manifest, toolchain and build tool, and binds the generated declarations to
  their hash. The pinned catalogs remain the drift reference.
- The new weekly macOS cells found test assumptions that only held for
  packaged servers: PostgreSQL 13's memory fallback relied on the implicit
  library suffix, which is `.so` on macOS before 16; `pg_popcount32` is a
  pointer on every platform before 15; and source builds before 16 lack ICU.
  The tests now name the file, expect each major's declaration and report
  inconclusive without ICU. macOS 19 (an assert-enabled build) also aborted on
  `AllocSetCheck` after a test whose notice resets `ErrorContext`: the next
  statement's `PortalDrop` found a context whose recorded allocation differed
  from its blocks. It did not recur in an assert-enabled Linux suite, a full
  macOS suite, five macOS repeats with malloc scribbling or 20 repeats of the
  memory test classes on an assert-enabled Linux 19 build. The report bridge
  survives the reset as intended, so it remains open as an intermittent fault.
  It is now found and fixed: see the PostgreSQL 19 `ErrorContext` entry below.
  Since then, 11 repeats of the memory test classes on the macOS 19 assert build
  and the complete macOS 19 suite in platform-versions run 38109393201 passed
  without it.
- macOS 13 also hung in parallel queries: under load, a leader slept with its
  workers' tuple queues full. Logging every `SIGUSR1` send and delivery showed
  each of 12 stalls began when the leader's handler ran on the .NET finalizer
  thread. The kernel gives a signal sent to a process to any thread that leaves
  it unblocked, and PostgreSQL 13 wakes a latch from that handler assuming it
  interrupted the sleeping thread; every major runs its timeout, cancellation
  and shutdown handlers the same way. Runtime **10.0.12-ankus.5** starts runtime
  threads with asynchronous signals blocked and, on macOS, activates threads
  with `SIGIO` instead of `SIGUSR1`. That is enough on Linux, but macOS
  `sigprocmask` changes every thread's mask, so PostgreSQL unblocks them again
  within a millisecond. On macOS, generated bridges therefore wrap PostgreSQL's
  asynchronous handlers: one entered on another thread hands the signal to the
  backend thread, which holds it until it can run the handler, and the original
  sender is kept for PostgreSQL 19's log detail. The runtime calls the bridge
  before starting each thread, which also covers children of a preloading
  postmaster. A fork probe and `BlockedBackendSignalsWaitForTheBackendThread`
  fail with ankus.4 on Linux and macOS and pass with ankus.5. Under the load
  that produced 11–14 stalls per run, three runs complete with none. Complete
  suites with ankus.5 pass on Linux x64 13 and 18, macOS ARM64 13 and 18, and
  Windows x64 13 and 17: **14,511** tests each, zero failures. In
  [CI 38089102305](https://github.com/ankus-net/ankus/actions/runs/38089102305)
  for **1b35c17**, Linux and Windows pass, but macOS bridges failed to compile:
  Clang 23 rejects the routing readiness flag as set but never read in
  extensions without managed calls. Readiness now tests the shared pointer.
  The wrapper also tolerates code that saves a handler as a plain function and
  restores it, which drops `SA_SIGINFO`: it checks its installed flags before
  reading sender information, and the next runtime thread restores the flag.
  [Platform-versions run 38093011552](https://github.com/ankus-net/ankus/actions/runs/38093011552)
  on **8605619** passes macOS ARM64 13, 14, 15, 16 and 19 and Windows x64 13–16
  and 18 (**14,511** tests each, zero failures; 27m47s–29m06s macOS jobs,
  30m03s–58m09s Windows jobs sharing one host). macOS 17 failed one case: a
  restarted worker publishes its PID before the postmaster records it in the
  registration, so the test now waits for the registration before comparing.
  A local Windows 17 suite found a second race: a strict aggregate adopts the
  first partial state and combines only later ones, so the combine count is zero
  when concurrent tests leave the query one worker. The test now counts in an
  execution where both workers ran.
- The weekly platform-versions workflow now covers every supported stable major
  on Windows x64 and every major except 18 on macOS ARM64, which primary CI runs.
  Windows 14.24, 15.19 and 16.15 come from EDB's archives, pass the
  `postgresql-check` command and are selected through repository secrets, like
  13 and 18. macOS 13, 14, 17 and 19 are `ankus init` builds in a runner-local
  directory, selected through repository variables, so Homebrew keeps only the
  15 and 16 formulae. **7777c83** and **5c053d8** pass the Windows x64 suites on
  PostgreSQL 17.11 and 13.23 (**14,478** total each; zero failures; **23m40s** and
  **22m07s**).
- Code-fix tests now compare the complete fixed document.
  The exact comparisons exposed three defects: the injected-parameter fix left a
  space inside the brackets when it removed one attribute of several (`[ Keep]`,
  `[Keep ]`) and doubled the space where a list between comments disappeared, and
  on Windows the aggregate fix rewrote the existing line ending after the base
  list as CRLF. The injected-parameter fix now rebuilds the parameter's attribute
  lists itself, and the aggregate fix appends its capability by taking over the
  base list's trailing trivia instead of reformatting it. The 92 code-fix and
  guard tests pass on Linux and Windows.
- The guard tiers now have figures. `tests/Ankus.GuardTierBenchmarks` measures
  them with `ankus bench`, and on a PostgreSQL 18.6 release build a filtered log
  report costs 0.19 µs, a lightweight numeric parse or addition 0.60–0.72 µs, the
  same addition in an explicit subtransaction 1.19 µs, an SPI `SELECT 1` 2.89 µs
  and an invalid `TryParse` 5.51 µs, most of it the managed exception. The
  [guard tier measurements](docs/contributing/evidence/guard-tiers.md) also record
  13.23 and 16.15 assertion builds. Measuring them exposed a gap: before
  PostgreSQL 16, `TryParse` inside an explicit scope, which every benchmark
  iteration uses, could not recover invalid input, because input recovery opened
  its own subtransaction only when no scope was active. A scope already runs in a
  subtransaction, so input recovery now nests one there, in recoverable and
  atomic scopes alike. A new test parses each family's invalid text in both kinds
  of scope, and it and 125 related input, parallel, ownership and numeric tests
  pass on PostgreSQL 13.23, 16 and 18.6.
- The `Ankus` namespace now holds only the API extension authors use, the
  counterpart of `pgrx::prelude::*`, which the SDK imports implicitly. The
  registries, codecs and type writer that generated code calls moved to
  `Ankus.CompilerServices` beside the other generated-code helpers, and the
  System.Text.Json converters moved to `Ankus.Serialization`. The converters are
  no longer hidden: the value types still apply them through `[JsonConverter]`,
  and applications can add them to their own serializer options.
- `TryParse` of built-in numeric, date and time, network, geometry and range
  types no longer opens a subtransaction on PostgreSQL 16 and later: it calls
  the input function through PostgreSQL's soft-error interface and raises a
  failure only after the input function has returned, so the guard recovers it
  without rollback. It therefore also returns false inside transaction callbacks
  and parallel workers, where no subtransaction may start: the callback and
  parallel input tests now expect `false` and a committed transaction for all
  five families from 16, and the original SQLSTATE before. As with PostgreSQL's
  own `pg_input_is_valid`, only invalid input is soft; a hard error such as out
  of memory is no longer rolled back on 16 and later, and the native-fault
  ownership test now expects that. Log reports below ERROR skip the subtransaction too
  when no `emit_log_hook` is installed, since PostgreSQL's own formatting and
  client conversion hold nothing when they fail; both kinds of clean failure stay
  recovered in a parallel worker before 17 instead of being raised again when the
  function returns. A terminal cleanup report whose construction fails now has a
  test: the fault fixture fails the call into the report builder, and the backend
  still ends with the requested severity and transported message, FATAL after a
  read-only commit and PANIC after a durable one. A second test shows that a log
  hook failing during the report cannot make it recoverable: PostgreSQL promotes
  the hook's error to the pending FATAL.
- Evidence for this batch and the pending-error work: the full Linux x64 suite on
  PostgreSQL 18.6 ran 14,477 tests with 15 failures, and the Windows x64 suites on
  17.11 and 13.23 ran 14,477 each with 16 and 1. The failures were two existing
  tests that still expected the old input-recovery behavior on 16 and later, and
  on Windows a race in a test helper that read `postmaster.pid` while PostgreSQL
  was replacing it. With those updated, the affected input, ownership, parallel,
  callback and logging tests pass on Linux with PostgreSQL 18.6, 16 and 13.23
  (99 each, plus 208 broader on 18.6 and 13.23) and on Windows with 17.11 and
  13.23. The test extension's native bridge compiles for PostgreSQL 13, 16 and 18.
- A guarded call that caught its own error while PostgreSQL still had another
  error pending removed both, because PostgreSQL's error stack can only be
  flushed whole. A caller that cleans up before re-throwing, as logical
  replication's apply worker does, then reported `errstart was not called`
  instead of its own error. Guarded SPI, memory, logging, configuration-read and
  assign-hook calls now copy a pending error first and push it back after
  flushing their own. An empty ErrorContext proves none is pending, so ordinary
  calls skip the copy; otherwise the probe points `ErrorContext` at a private
  context while it runs, so its own error never resets memory a caller keeps
  beneath ErrorContext. Once no error is pending, leftovers of finished reports
  are released as PostgreSQL 19 does, so later calls take the fast path again. A
  C fixture repeats the apply worker's pattern with a savepoint abort callback
  whose warning a LATIN1 client cannot receive: before the fix the client saw
  `XX000: errstart was not called`, and now it sees the original `P0001` error.
- A worker started from a LATIN1 database now has a test: it logs non-ASCII text
  between transactions, catches a pre-commit callback's error after its
  transaction has ended, and survives two idle cancellations, with its report
  written to the log in LATIN1. The generator tests (4,773) and the 215 affected
  memory, callback, configuration, logging and worker integration tests pass on
  Linux x64 with PostgreSQL 18.6.
- Numeric, network and geometry values implement `IParsable<T>` and
  `ISpanFormattable`, and the six temporal types implement `IParsable<T>`, so
  generic .NET code and string interpolation use PostgreSQL's input and output
  rules. Format strings are rejected rather than reinterpreted, since PostgreSQL
  text has one canonical form; a backend test parses each kind through
  `T.Parse`. PostgreSQL downloads retry transient failures four times with
  backoff and report each retry. Version parsing accepts suffixes such as
  `11.2-FOO-BAR+`, as pgrx does, and schema selection warnings name the custom
  SQL's source line. pgrx's `value_struct_cast` and `value_union_cast` now run
  against the bindings generated from the server's own headers, which closes the
  last partial row of the [inline test mapping](docs/contributing/evidence/pgrx-inline-test-mapping.md).
  On Linux x64 with PostgreSQL 18.6 the full suite ran 14,471 tests: 14,416
  passed, 54 skipped and 1 failed, a new list test that wrongly expected a mocked
  native layer to return null. With that check moved to the backend-free NIL list
  test, the runtime module passes (2,424). The node and temporal integration tests
  also pass on PostgreSQL 13.23 (77), which runs the `Value` branch.
- **dd530d4** and **a842f7d** pass the Windows x64 suites on PostgreSQL 17.11 and
  13.23, run concurrently (**14,446** total each; **14,402** passed; 44 skips;
  zero failures; **24m46s** and **24m03s**).
- A cancelled CI job left its test servers running, and the runner then killed
  them outright, so each kept its System V shared memory segment. macOS allows
  32; the MacBook had leaked 18 from runs cancelled on 2026-10-07, and `initdb`
  then failed with "No space left on device". Runner cleanup now finds the
  postmasters carrying the job's `RUNNER_TRACKING_ID` and shuts them down so
  PostgreSQL removes its own segment. Checked on macOS and Linux with a tagged
  server: it stopped and released its segment, and other servers kept running.
  The 18 leaked segments were removed; the Intel Mac had none.
- A fresh audit of every finding in the private review notes against the current
  code finds most fixed. This batch closes several that remained: a relation
  opened inside `Spi.Connect` now belongs to the statement that opened the
  session, as in pgrx, instead of being released with the session's recovery
  subtransaction. `PgAssert` gives backend tests checks that name expected and
  actual values, and its `ThrowsSqlState` runs work in a subtransaction so a test
  can inspect an error and continue. Projects that enable implicit usings get
  `using Ankus` from the SDK. The `dotnet new` templates accept
  `--extension-name`, matching `ankus new`. The numeric guide notes pgrx's
  `XX000`. Linux ARM64, the last platform gap from the audit, is now supported (below).
  Binding catalogs are now derived from the selected headers.
- **2b841a3** passes the complete Linux x64 suite on PostgreSQL 18.6 with run-as
  (**14,442** total; **14,391** passed; 51 skips; zero failures; **41m03s**). Its
  Windows x64 suites on PostgreSQL 17.11 and 13.23, run concurrently at package
  concurrency 20 (**14,443** total each; **14,397** passed; 44 skips; **38m25s**
  and **36m34s**), failed only the bench test's cleanup: Git marks the object files
  of the repository that test creates read-only, and Windows would not delete
  them. **f1a6895** removes that repository with its attributes cleared, and the
  bench test then passes on both majors.
- `PgPropertyRunner` and `PgGenerators` port pgrx's `PgTestRunner`: a property
  runs against 256 generated inputs inside the backend, each in its own
  subtransaction, so a PostgreSQL error is a failing input whose work rolls back
  while the run continues. Failing inputs shrink by editing the recorded random
  choices, as Hypothesis does, so composed generators shrink without extra code;
  integers are a sign and a magnitude and reach their exact boundary. The report
  names the smallest input, its error and the seed. .NET has no Microsoft-owned
  property-testing package, so the generators are Ankus's own. pgrx-unit-tests'
  eight temporal `proptests` now run through it with pgrx's raw-value strategies.
- `ankus bench --report` prints pgrx's history report: a section per benchmark
  with its first successful run as the baseline, the ten most recent groups as
  bars with their change, drift marks for build configuration, PostgreSQL major,
  runtime and non-default settings, and counts of omitted failed runs. Run groups
  now record the extension and .NET SDK versions, the command line, the tool
  version, the Git commit, branch, dirty state and describe output, and each
  setting's unit, source and boot and reset values. A refresh blocked by a
  dependent object names `--cascade`, and `--wait` prints pgrx's waiting message.
  The bench test now covers default group names, `--postgresql-conf`, `--cascade`,
  `--resetdb`, partial and failed groups and comparison filtering. Test clusters
  can run under Valgrind (`ankus test --valgrind`), and every Valgrind start
  passes PostgreSQL's `valgrind.supp`, which `ankus init` now keeps in the PGXS
  tree. The cluster locale is asserted per platform, and an unknown
  `upgrade --package` fails before any change. Messages a test raises that
  contain `TMSG: ` reach its output live, as pgrx echoes them. Installing from a
  solution directory and `schema` from the project directory with a relative
  intermediate path are tested. `[PgBenchmark]` can report throughput
  in pgrx's units, which pgrx's own `Bencher` cannot set. The tooling mapping now
  has 82 covered rows, 12 documented differences, 24 Rust-specific rows and no
  gaps or partials.
- **921113f** passes complete suites on this repository's validation machine:
  Windows x64 on PostgreSQL 17.11 and 13.23 run concurrently at package
  concurrency 20 (**14,410** total each; **14,368** passed; 42 skips; zero
  failures; **41m44s** and **41m51s**) and Linux x64 on PostgreSQL 18.6 with
  run-as (**14,410** total; **14,359** passed; 51 skips; zero failures; **43m56s**),
  all three at once. Its primary CI
  ([37933668208](https://github.com/ankus-net/ankus/actions/runs/37933668208))
  passes Linux x64 on 18 (18m), Windows x64 on 17 (21m) and macOS ARM64 on 18
  (16m). Its PostgreSQL 19 beta 4 rerun
  ([37934631721](https://github.com/ankus-net/ankus/actions/runs/37934631721))
  passes Linux x64 with the PGLZ sample fix (**14,410** total; **14,359** passed;
  51 skips; zero failures; 25m job), completing PostgreSQL 13 through 17 and 19
  on the version matrix after 5b72b18's run. The platform version run on **10c1391**
  ([37917953859](https://github.com/ankus-net/ankus/actions/runs/37917953859))
  passes macOS ARM64 on PostgreSQL 15 (23m) and 16 (21m) and Windows x64 on 13
  (1h11m). Windows x64 on 18 failed two cleanups that deleted a cluster directory
  while a stopped server still held handles: the regression-prerequisite cleanup
  fixed in **ac6486e**, and the development-diagnostics cleanups, which now use
  the same retrying delete.
- Generated custom-type storage now serializes `Guid`, `DateOnly`, `TimeOnly`,
  `DateTime`, `DateTimeOffset` and `TimeSpan` members, as System.Text.Json does
  and as pgrx's serde storage does for its date type. JSON text uses
  System.Text.Json's formats; CBOR uses the registered UUID (37), full-date (1004)
  and date/time (0) tags where they exist. Runtime tests pin the bytes and text
  and reject other spellings; seeded pgrx `RandomData` values with unsigned
  64-bit and date-list members survive table storage, compression, arrays and
  every exchange path in the backend.
- A second source-case mapping covers pgrx's compile-fail, `todo` and UI cases,
  its testing framework, its benchmark runner and `cargo-pgrx/tests` (203 cases in
  118 rows: 66 covered, 14 partial, 3 gaps, 11 deliberate differences and 24
  Rust-specific at the time; see the entry above for the current counts). The test fixture now creates the extension with `CASCADE`, as
  pgrx's does, so an extension that `requires` another starts; a failed test's
  report includes the server's account of its backend when that process died;
  `ankus bench` prints pgrx's running line, intervals, change and group summary,
  with benchmarks missing from the current run and why a comparison is
  unavailable; and new tests pin the comparison summaries, concurrent test
  isolation, process-exit cleanup, the logging defaults and the composite and
  text-array signatures pgrx keeps in its `todo` corpus. Test clusters and the
  `start`, `run`, `connect`, `regress` and `bench` commands now run under
  Valgrind, and `ankus bench --report` shows benchmark history.
- `PgMemoryContext.CreateFlatArray<T>` builds a zeroed PostgreSQL array of a
  fixed-size scalar in place, the counterpart of pgrx's `FlatArray::new_zeroed_in`;
  it rejects zero-length dimensions, more than six dimensions and PostgreSQL's
  element and 1 GB allocation limits before allocating. `PgArrayView` and
  `PgArrayView<T>` expose the native SQL NULL bitmap like pgrx's `RawArray::nulls`.
  With these, every case in pgrx's unit-test corpus maps to a passing Ankus test,
  a documented difference or a Rust-specific guarantee.
- More of pgrx's unit tests now run in the backend: a backend ERROR's managed
  stack trace, seeded temporal round trips checked against `*_send` bytes, the
  installed signature matrix read back from `pg_proc`, a typed
  `PgArrayView<bool>`, a trigger opening its relation, an array-of-composite
  field set in code, the current memory context's parent, an untracked worker's
  termination, a parameter named like its function and a test-only function
  under `#if ANKUS_TESTS`. Test publications define `ANKUS_TESTS` and benchmark
  publications `ANKUS_BENCHMARKS`, like pgrx's `pg_test` feature. A generator
  test compiles every declaration kind beside types named `System`, `Ankus`,
  `Spi` and other names generated code uses. SPI conversion errors now name the
  source value's type.
- **ac6486e** passes the complete Windows x64 suite on PostgreSQL 17.11 (**14,382**
  total; **14,340** passed; 42 skips; zero failures; **58m** while the machine also
  ran PostgreSQL 13 and Linux suites and focused runs). Its PostgreSQL 13.23 run
  failed only two regression-prerequisite cleanups, which deleted a directory
  while a stopped server's handles were still closing; that cleanup now waits as
  PostgreSQL's own Windows `unlink` does. Its Linux run failed two cases on
  30-second client timeouts while five suites shared the machine; the next
  revision is validated without that contention.
- **805783b** passes complete Windows x64 suites on PostgreSQL 17.11 (**14,312**
  total; **14,270** passed; 42 skips; zero failures; **40m** while the machine also
  ran CI and Linux) and Linux x64 on PostgreSQL 18.6 with run-as (**14,261** passed;
  51 skips; zero failures; **43m**). Its PostgreSQL 13.23 Windows run failed only
  the benchmark payload test: a constant-time routine could measure zero ticks on
  Windows's 100 ns stopwatch under load. **10c1391** gives that test measurable work.
  **5b72b18** also passes Linux x64 on PostgreSQL 18.6 with run-as (**14,203**
  passed; 51 skips; **17m**) and CI
  ([37909292198](https://github.com/ankus-net/ankus/actions/runs/37909292198):
  Linux 25m, Windows 29m, macOS 15m while sharing hosts with local validation).
  The version matrix rerun with the socket fix
  ([37909296064](https://github.com/ankus-net/ankus/actions/runs/37909296064))
  passes PostgreSQL 13 through 17; 16 and 17 had failed on the socket path, and 13
  and 14 took **70m** on the flex runners. PostgreSQL 19 failed one pglz sample
  case: its beta defaults `default_toast_compression` to LZ4 when built with it,
  so the stored size no longer matched the PGLZ estimate. That case now sets the
  column to PGLZ on PostgreSQL 14 and later.

- `System.Text.Rune` maps to `varchar`, as Rust's `char` does in pgrx. Generated
  arguments, results, `Rune[]` and `PgArray<Rune?>` (`varchar[]`), SPI parameters,
  cells and edited rows all carry the scalar value as character text, and returned
  arrays keep the `varchar` element type. pgrx's `rt_char`, `rt_array_char`
  (including U+10FFFF and NULL elements) and `takes_char` values pass through all
  eight SPI paths in the backend. Where pgrx takes the first character and reads
  empty text as SQL NULL, a `Rune` requires exactly one scalar value: empty text,
  `'ab'`, a base letter with a combining accent and padded `bpchar` fail with
  38000 and the backend continues. Runtime tests pin the UTF-8 bytes and the
  unpaired-surrogate message.
- Two more mapped gaps are closed in the backend. A background worker whose wait
  loop ends on termination commits a final transaction that the launching
  backend reads after shutdown, as pgrx's `bgworker` does. pgrx's composite
  default and variadic cases run with and without arguments, including NULL
  rows, and an explicit function cast between two composite types installs,
  converts and keeps strict NULL. Borrowed-text set functions read table columns
  stored compressed inline, out of line and compressed out of line, and 10,000
  composites built from one descriptor stream to the client and through SPI.
  Methods whose only parameter is a nullable custom-text record or enum run on
  SQL NULL from non-strict functions, and a `string? = null` default is executed
  omitted, supplied and NULL.
- A configuration check that throws on its boot value while a library load
  registers the setting now fails that load with an ERROR carrying the managed
  message, matching pgrx and a C hook's ERROR; previously it was a rejection,
  which PostgreSQL turns into FATAL for a boot value. Only registration changes:
  returned rejections, reload checks and ordinary `SET` keep their policy, and
  the same backend loads the library again afterwards. `SHOW ALL` omits a
  no-show setting, and an unlabelled GUC enum member is set by its C# name and
  restored in parallel workers.
- Complete Windows x64 suites on **5b72b18** pass PostgreSQL 17.11 and 13.23
  concurrently at package concurrency 20 (**14,254** total each; **14,212** passed;
  42 skips; zero failures; **34m** each while sharing the machine).

- Three pgrx capabilities are added. `PgDiagnostic.Domain` and `PgException.Domain`
  carry the message domain of C's `ereport_domain` and pgrx's `ereport_domain!`:
  the native report passes it to `errstart`, and captured ErrorData returns it,
  so a caught error reports `test_extension_domain` after crossing PostgreSQL and
  backend errors report `postgres-<major>`. `PgLog.Write(level, $"...")` uses a new
  interpolated-string handler that evaluates nothing when PostgreSQL would not
  report the level, as pgrx's logging macros skip their arguments; at default
  thresholds DEBUG is skipped and WARNING evaluated. JSON and JSONB aggregate
  states run with strict, immutable, parallel-safe transitions. Direct calls pass
  and return path and polygon values, a borrowed empty bytea reports zero bytes,
  and double infinities, NaN and numeric-to-real overflow match SQL casts exactly,
  including PostgreSQL 13's rejection of numeric infinity. The pgrx mapping's
  remaining gaps are `Rune` to `varchar`, background-worker SPI after termination,
  composite VARIADIC/DEFAULT execution and a few smaller cases; `Rune` has since
  been added.
- The dedicated Intel macOS runner passes its complete suite on **a3e39c8**
  ([additional platforms 37892336665](https://github.com/ankus-net/ankus/actions/runs/37892336665), **1h15m**).
  The Linux version matrix on the same revision
  ([37892281684](https://github.com/ankus-net/ankus/actions/runs/37892281684))
  passes PostgreSQL 14 and 15. PostgreSQL 16, 17 and 19 fail the same 32
  consumer-fixture cases on newly added runners whose work directories are long:
  without an `ankus test` session, a fixture placed its Unix socket under `TMPDIR`
  and exceeded PostgreSQL's 107-byte socket path. The socket directory now stays
  under `TMPDIR` only while the longest socket path fits and otherwise uses `/tmp`,
  as PostgreSQL's own test clusters do; direct tests cover the byte boundary,
  including multibyte names. PostgreSQL 13's job stopped when its runner service
  received a shutdown signal. The matrix is to be rerun with the fix.
- The ankus.5 Linux version matrix
  ([38102793609](https://github.com/ankus-net/ankus/actions/runs/38102793609))
  passes PostgreSQL 14 and 15. The other four jobs were cancelled when the
  shared runner host's disk filled: 26 GB of package-test directories from
  suites cancelled on 2026-10-06 and 07 were still in its temporary directory,
  and the runner aborts a job it cannot log. `runner-cleanup` now removes such
  directories once they are older than any job can run. The four jobs are being
  rerun.

Earlier entries in this log are in the
[evidence archive](docs/contributing/evidence/port-history.md#active-validation-log-through-2026-10-09).

## Remaining work order

Primary CI, the Linux, macOS ARM64 and Windows x64 version matrices, including
PostgreSQL 19 RC1, Linux ARM64, and Intel macOS on 13–18 and 19 RC1 all pass on runtime **10.0.13-ankus.1**. The
declaration audit against pgrx 0.19.3 has no open option, and the third code
review's findings are fixed or kept by documented design.

1. Resolve discovered correctness and CI failures before accepting affected work. The generator tests' exit code 7 on macOS ARM64 was memory exhaustion from per-test metadata references, now shared. The build-tool tests' host crash is unexplained: on 2026-10-14 it died after 698 of 1,346 tests, and its crash report shows `fork()`, called by .NET's `Process.Start`, aborting in libmalloc's xzone allocator (`_malloc_fork_parent`: unlock of an `os_unfair_lock` the thread does not own) while two other threads waited on xzone's fork lock to allocate. macOS 26 uses xzone for every ARM64 process, with no setting to turn it off outside Apple, and Intel Macs never use it. Rerun a job that ends this way and record it. On macOS, an extension's references to `hash_create`, `hash_destroy`, `hash_search` and `hash_stats`, which `NativeMethods` bodies also make, bind to libSystem's functions of the same names: the static linker binds a name that a linked system library exports, and `-undefined dynamic_lookup` covers only names it cannot find. A probe linked with Native AOT's macOS libraries binds those four, and `getpeereid` and `timingsafe_bcmp`, which PostgreSQL defines only where the system lacks them, to libSystem; every other catalog function and global is looked up in the backend.
2. Keep the pgrx 0.19.3 [release-delta gates](docs/contributing/evidence/parity-requirements.md#pgrx-0193-release-delta-and-refresh-gates) satisfied: each has implementation and complete-suite evidence on runtime 10.0.13-ankus.1, which must be refreshed on each later serviced runtime.
3. Keep the [public API mapping](docs/contributing/evidence/pgrx-api-mapping.md) current as APIs change.
4. Measured hot paths are done: a trimming row trigger costs about the same as PL/pgSQL (0.72 µs against 0.72 µs per row on one host, 0.55 µs against 0.52 µs on another), as the [guard-tier evidence](docs/contributing/evidence/guard-tiers.md#row-triggers) shows. Keep the in-backend baseline, and measure again when boundary code changes, preserving recovery and ownership guarantees.
5. Keep samples and guides current with API changes, and recheck changed guides before release. Test discovery for MSTest, xUnit and NUnit consumers and samples for all 37 pgrx examples are complete.
6. Keep the [logical replication toolkit](#beyond-pgrx-logical-replication-toolkit) current as a pglogical port exercises it; every planned capability is done.
7. Support .NET 11 as an extension target (done). The runtime fork's changes are ported onto the .NET 11.0.0 release on branch `ankus/runtime-11.0.0` at fork commit `ffd1737f`, and every fork probe passes on Linux x64. `Ankus.Sdk` selects the `net11.0` line, `ankus new` and the templates take `--framework net11.0`, and CI and releases build both lines. 0.2.27 ships it, and the complete suite passes on every PostgreSQL major on Linux x64, macOS ARM64, Windows x64 and Intel macOS on 11.0.0.
8. 0.1.0 through 0.2.2 are released; 0.1.1 reports build tool failures as build errors, 0.1.2 and 0.1.3 fix `ankus upgrade` and PostgreSQL discovery for the first outside install, 0.1.4 finds a Clang 20 or later when the one on `PATH` is older, 0.1.5 links Windows binding probes with MSVC's linker, 0.1.6 records each development cluster's log path in `.ankus-log`, 0.1.7 finds MacPorts' LLVM, 0.2.0 adds `PgSettings`, the benchmark rollback modes and the fixes for issues #5 through #13 and #18, 0.2.1 builds in Visual Studio, and 0.2.2 searches for Clang 20 in every build tool command. For 0.1.0, release run 38804273089 on e71e226 built, verified and published all 27 packages to nuget.org through the trusted publishing policy: the seven 0.1.0 packages and the patched runtime and compiler for five runtime identifiers on both lines (`10.0.13-ankus.1` and the `11.0.0-rc.2.26504.105-ankus.1` preview). From nuget.org alone, `Ankus.Tool` 0.1.0 creates a solution whose 7 tests pass against PostgreSQL 18, the templates do the same and publish an extension, and a fresh clone of the repository publishes a sample without staging a runtime.

Continue independent work while CI runs. Before every commit and push, check and
record previous run outcomes, including live runs, and resolve reported failures.
Keep this file current; append detailed implementation evidence to the archive
with a clear tested revision, platform/version, outcome and any remaining scope.
