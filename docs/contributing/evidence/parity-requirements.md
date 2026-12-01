# Full port requirements

This is the complete repository-derived requirement inventory extracted from
the port history. Historical completion columns are omitted; these contracts
remain in scope until current implementation and complete validation prove them.
See [current status](../../../PROGRESS.md) and the [historical evidence](port-history.md#repository-derived-parity-inventory).

## Repository-derived parity inventory

Reference: [pgrx](https://github.com/pgcentralfoundation/pgrx), commit `fc91c63ebad11784647b50ee7e265c1fd9c9924f`,
workspace version `0.19.3`. Paths in this section are relative to that read-only repository. Native binding
inputs for PostgreSQL 15 through 19 now come from 0.20.1, commit `357d7580436f0b637d81741aa68fdb1a4c3d394d`.
The inventory originated with 0.19.2. The complete 0.19.3 release delta below is
also required, including correctness, safety, maintenance and command changes.
Updating native inputs does not establish full API-by-API parity.
This inventory covers feature families discovered in the workspace, including features absent from its
README. Each family's public APIs, options, error behavior, ownership rules, examples, and regression
cases require implementation and evidence. Family coverage is not API-by-API completion evidence; the
[public API mapping](pgrx-api-mapping.md) records that item by item.

### pgrx 0.20.1 release delta and refresh gates

pgrx [0.20.0](https://github.com/pgcentralfoundation/pgrx/releases/tag/v0.20.0)
and [0.20.1](https://github.com/pgcentralfoundation/pgrx/releases/tag/v0.20.1)
add 100 commits after 0.19.3 (`v0.19.3..v0.20.1`, ending at `357d7580`). pgrx
0.20 drops PostgreSQL 13 and 14; Ankus keeps both, so their catalogs stay on
0.19.3 when the other majors move. Each change is classified below. Open items
stay required until implemented and proven.

PostgreSQL releases (#2420, #2501, #2523, #2498, #2499):

| Upstream change | Required Ankus behavior and status |
| --- | --- |
| 19.0 and the November minors | Development and CI servers move to 13.23, 14.25, 15.20, 16.16, 17.12, 18.7 and 19.0 on every platform; the header manifests are current for all seven. Done on 2026-11-28; the full suites passed on every major at `a4e81dc1` in PostgreSQL versions (46692458718) for Linux x64 and platform versions (46692473320) for macOS ARM64 and Windows x64, with Linux ARM64 (46692465996). |
| CVE-2026-6460, `33ca1d85` | Typed composite arguments read through `DatumGetHeapTupleHeader` and `heap_deform_tuple`, which check datum versions on fixed releases. A raw `PgDatum` copy of a composite now also gets its header through `DatumGetHeapTupleHeader`, so a datum formed before the minor upgrade is marked and checked rather than re-stamped as current by `toast_flatten_tuple_to_datum`. `CompositeDatumTests` covers a rolled-back `ALTER TYPE` and unmarked datums through both paths. |
| SQLSTATE 22P07, `3ce5366a` | `PgSqlStates` is generated from `REL_13_23`, `REL_14_25`, `REL_15_20`, `REL_16_16`, `REL_17_12`, `REL_18_7` and `REL_19_0` and includes `DatumVersionMismatch`. Done. |
| Binding pin, `e0995ebd`, `357d7580` | Done: 15–19 read `357d7580` and 13–14 stay on `fc91c63e`; catalogs, OIDs and attribution are regenerated, and the manifests for 15–19 follow 0.20.1's rules, with `utils/timeout.h` (`d8e43231`), `utils/errcodes.h`, `datatype/timestamp.h` and `common/scram-common.h`, and match its bytes. `TimeoutTests` checks `get_timeout_active` under a set and an unset `statement_timeout` on 15–19. The helper transitions record `DatumGetHeapTupleHeader`, `DatumGetHeapTupleHeaderCopy` and `HeapTupleHeaderGetTypMod`, which minor releases turned into functions. |

Every code change in the delta is ported:

| Upstream change | Ankus behavior and evidence |
| --- | --- |
| Windows Clang 22, `f4baa1c0` | Clang 22 turns the pointer mismatch in PostgreSQL's MSVC atomics into an error. Ankus's Clang inspection already reads the server headers as system headers (`/imsvc`), where that diagnostic stays quiet, and its layout and native compiles use MSVC. On Windows with PostgreSQL 18, clang-cl 22.1.3 and 21.1.7 derive identical type catalogs, raw inventories, macro functions and macro skips; Clang 22's `__size_t` and `__ptrdiff_t` result sugar is read as the type it stands for, and forward record declarations resolve to their definitions, so the generated API doesn't depend on the Clang release. `/I` include paths reproduce the atomics error. |
| Generated C macros, `993a0054`, `ab37f028`, `7b0ef3b2` | On 15–19, each function-like macro in the selected headers is a `NativeMethods` method that runs it through a C function. Clang types operands from the expansion through placeholder probes; arithmetic operands get `long`, `ulong` and `double` overloads, operands passed by address get one per integer width and `double`, type operands are type arguments (`IsA<T>`, `makeNode<T>`, `palloc_object<T>`), an array measured with its element takes both types (`lengthof<TArray, TElement>`), a member read through another operand is passed by address (`GET_STRING_RELOPTION`, `multi_for_advance_cell`), `offsetof` members are offsets, and object-like macros reading globals take no arguments. `native-macro-report.json` lists every function and skip. Against pgrx 0.20.1's documentation snapshot, every macro it generates has a method, a helper or a function binding on 15.20, 16.16, 17.12, 18.7 and 19.0 (`NativeBindingMacroFunctionsTests`, `CMacroTests`). |
| Release-list retry, `743fe3c1` | `ankus init` retries the source index and checksum fetches with the archive's backoff (`ReleaseListFailuresAreRetriedWithBackoff`, `ChecksumFetchFailuresAreRetried`). |
| Test client environment, `cbe1a728` | Test servers start with `PGHOST`, `PGPORT` and `PGUSER` naming themselves, so a backend connection by database name reaches them (`BackendsReachTheirServerByDatabaseName`, which fails without it). |
| Regress test names, `ad360e64`, `56f7b3cc` | `ankus regress` takes several names, runs matches in command-line order once each, and reports every unmatched name; only `setup.sql` is setup (`RegressionSelectionTests`, `RegressDryRunAndSelectionAreReadOnly`, `RegressBuildsAndPreservesSetupLifecycle`). |
| Regress version directives, `d23b46c2` | `pgrx-regress-skip` and `pgrx-regress-only` comments skip a test by major, with cargo-pgrx's parsing, reporting, `--add` refusal and dry-run listing (the same tests). |
| Rethrow fields, `3bf6120d` | A rethrown `PgException` restores `message_id`, `context_domain` and `saved_errno`; a native log hook saw a null message id before the change (`RethrownErrorsKeepTheirReportIdentity`). |
| Log levels, `b3a6c767` | `PgLogLevel.WarningClientOnly` and `FatalClientOnly` take the next values, so released values are unchanged; bridges ask whether a level is below ERROR or terminal, and majors without a level reject it (`ClientOnlyWarningsSkipTheServerLog`, `ClientOnlyFatalsEndTheSessionWithoutServerLog`, `ClientOnlyLevelsKeepTheirSeverity`). |
| Scaffold Npgsql, `b507b2e7` | New test projects take Npgsql from `Ankus.Testing`, whose minimum stays at 10.0.3 so projects that pinned it keep building after `ankus upgrade` (the scaffold and upgrade integration tests). |
| Migration guide, `220551c0`, `d447b540` | The from-pgrx guide's "Coming from pgrx 0.20" section states where 0.20 differs for Ankus users, including that 13 and 14 remain supported. |
| 0.20 safety audit, `6e9ccefe` | `PgHeapTuple.Get<PgDatum>` on a dropped attribute returns null (`DroppedAttributesRemainNullAndUnwritable`). Proofs: a packed composite read from a table (`StoredCompositesArriveWithAShortHeader`); array elements and SPI scalars with `fetch_att`'s bits for `int2`, `int4`, `"char"`, `oid`, `xid` and `float4` (`ArrayElementsWidenLikeScalarValues`), which found SPI rebuilding `oid`, `regclass` and `xid` cells zero-extended, now fixed; a SQL_ASCII `text[]` read as `string[]` failing 22021 (`SqlAsciiTextThatIsNotUtf8KeepsItsBytes`); `MERGE ... RETURNING` through SPI (`MergeReturningReturnsRowsThroughSpi`); and a wrong-typed argument rejected with 42804 by OID and 42883 by name (`WrongTypedArgumentsAreRejectedBeforeTheCall`). |
| Alignment helpers, `8313b798` | `PgAlign` has the `TYPEALIGN` family and the `ALIGNOF_*` constants; they equal the server's constants and macros on each platform (`ManagedAlignmentMatchesTheServer`, `PgAlignTests`). |
| SQL migration fragments, `b30f8eb5`, `5f982131`, `9bb4efa8`, `f84b57ac` | `AnkusUnreleasedSqlDirectory` opts in; `ankus migrate assemble`, `info` and `check` (with `--base`, `--upstream`, `--deny-mixed-objects` and text, JSON or GitHub output) port pgrx's commands; `install`, `run`, `regress`, `bench` and `Ankus.Testing` fixtures assemble a temporary upgrade and `package` refuses fragments by default. `Ankus.Examples.MigrationFragments` ports `migration_fragments`, and a fixture upgrades a 1.1.0 database through its three fragments (`MigrationFragmentTests`, `UnreleasedFragmentsUpgradeAnExistingDatabase`). |
| DEB and RPM packages, `60cc04d9`, `4a31190c`, `69d49b2c` | `AnkusRpmPackage` and `AnkusDebPackage` make `ankus package` write PGDG-layout RPMs and Debian-layout debs with Ankus's own writers, with pgrx's defaults, variables, overrides, project-relative sources and `--no-distrib-packages`. `dpkg-deb` and rpm 4.20 read and extract them, and rpm verifies their digests (`DistributionPackageTests`, `PackageBuildsTheRpmAndDebTheProjectEnables`). `Ankus.Examples.Packaging` ports `packaging`. |
| Tree walkers, `a44517ac` | All eleven walkers and mutators are wrapped with PostgreSQL 16's typed callbacks on every major, and 13–15 declare those callback types (`TreeWalkersAndMutatorsTakeTypedCallbacksOnEveryMajor`, `ManagedCallbacksWalkAndMutateNodeTrees`). |
| Macro constants, `300c7222`, `993d2009` | `NativeConstants` emits the header macro constants an extension build derives from its installation's headers; on 19 `BUFFER_LOCK_*` are `BufferLockMode` constants. They match the server (`GeneratedConstantsMatchTheServer`), and a real buffer locks through `LockBuffer` with them on every major (`LockBufferTakesTheGeneratedModesOnEveryMajor`). |
| Header derivation under 0.20.1, `4a4a74da`, `0a522c80`, `42f0b2ff` | 15–19 derive bindings under 0.20.1's configuration: bindgen 0.73's record alignment field, pgrx's rustdoc pass, the 0.20.1 blocklist, and names only one build flavor declares left out (`NativeBindingFlavorsTests`, `NativeBindingDocumentationTests`, `HeaderCatalogFollowsBindgenRepresentations`). The derived 15–19 catalogs differ from the pinned ones only in host glibc and configuration. |
| Text search, `29e24d37` | `PgTsVector`, `PgTsQuery` and `PgTsConfig` carry the stored bytes through arguments, results, arrays and SPI; parsing, formatting, `@@`, concatenation, the query operators, every `ts_rank` and `ts_rank_cd` form, ordering, lexemes and items agree with PostgreSQL's SQL on sample matrices, including toasted and packed values and failed configuration lookups (`TextSearchTests`, `TextSearchPayloadTests`). |
| DSM and parallel-scan LWLocks, `77ed68ab` | `PgDsmLwLockTranche` registers a named tranche at shared preload, `PgDsmLwLock<T>` holds a lock and its value in a parallel custom scan's dynamic shared memory, and `PgCustomScanSharedMemory<T>.Share` and `Exclusive` acquire it with the `PgLwLock<T>` guards. `Ankus.Examples.ParallelScanLwLock` ports `parallel_scan_lwlock`: two workers claim 5,000 rows once each and a rescan counts again (`WorkersClaimRowsUnderTheLockAndRescansRestart`, `DsmLwLockLayoutTests`). |
| Active thread, `9847d780` | `PgBackendThread.IsActive` and `AssertActive()` match `assert_active_thread()`; Ankus has no build that drops its own checks, since they keep PostgreSQL errors from crossing managed frames (`OtherThreadsCannotReachTheBackend`). |
| Interrupt check off-thread, `f6a1dacc` | `PgInterrupts.Check` rejects another thread before reading backend state (`OtherThreadsCannotReachTheBackend`). |
| Typed constants, `d979b04e` | `PgTransactionId.Max` and `PgMultiXactId` with `Invalid`, `First` and `Max`; `PgOid.Invalid` is `InvalidRelFileNumber`. Each matches the headers of 15 through 19 (`TypedConstantsMatchTheHeaders`). |
| Raw node casts, `4c8a5e0d` | `PgNodes.DangerousIsA` and `DangerousTryCast<T>` for raw node pointers, with NULL as no match and the original address kept (`RawNodePointersCastByTag`). |
| Typed node tags, `fa05ec25`, `a3624710` | Each generated node type whose name has a `T_` tag implements `IPgNativeTaggedNode`; `PgNodes.DangerousIsA<T>`, `DangerousAllocate<T>` and `PgNodeReference.IsA<T>` use it, and `DistinctExpr` and `NullIfExpr`, which C# sees as `OpExpr`, use their tags (`NodesAllocateAndTestByType`, `SelectedNodeTagsFollowNativeDeclarations`). Lists of nodes hold pointers, which these test and `DangerousTryCast<T>` casts. |
| Global-free inline bodies, `a2ee5ec4` | A helper whose body cannot raise and reaches no variable with static or thread storage, directly or through the helpers it calls, runs on any thread without a backend callback; one that writes a global still requires the backend thread (`HelpersThatCannotRaiseAreFound`, `CallsThatReachNoGlobalNeedNoCallback`, `HelpersReachingNoGlobalRunOnAnyThread`). |
| Extension version, `edf43ae0` | Generated `Ankus.Generated.PgExtensionInfo.Version` and `PackageVersion`; the version equals `pg_extension.extversion` (`GeneratedExtensionVersionMatchesTheInstalledOne`). |
| Shared tests schema, `35add593` | The fixture creates `tests` outside extension membership before `CREATE EXTENSION ... CASCADE`, and test builds don't create `[PgSchema("tests")]` (`TestModeLeavesTheSharedTestsSchemaToTheHarness`, `FixtureInstallsRequiredExtensionsWithCascade`). |
| Reporting below ERROR, `435d2c16`, `9ee9e685`, `3ad2902c` | A context callback's ERROR during a NOTICE reaches managed code as a catchable `PgException` (`ErrorsRaisedWhileReportingANoticeAreCaught`); a reported ERROR's domain is freed with it (`ReportedDomainsAreFreedWithTheirErrors`); no generated context is a child of `ErrorContext` (`NoGeneratedContextLivesUnderErrorContext`). The logging guide says a report below ERROR can throw. |

Covered with existing evidence: `3e5bad35` (`GucRuntimeTests`), `454dd684`
(`/std:c11` everywhere), `8131044c` (`PgInternalTests`), `4389a940`
(`AggregateGeneratorTests`), `ad7d150a`, `88627532`, `4d826fb1`, `01d67d66`,
`5ce123f1`, `321b6608`, `28c33b58`, `94510e1d`, `911ee6de`, `722f65cd`,
`7ebc3252`, `4c4cd290` (`MemoryCallbackTests`), `4db05239`
(`SelectsLatestAcrossEverySupportedMajor`), `bc8d75d3`, `43996844`,
`586618d4`, `23c4ce6e`, the static-inline and Datum parts of the 0.20.0 merge.

Not applicable to .NET: pgrx CI, Rust toolchain, Cargo, crates.io, rustdoc and
dependency changes (`d7e5aaf1`, `13fc978d`, `786030b6`, `301d70d6`,
`6f5db0b1`, `2e8ae350`, `e634f960`, `5ad39026`, `59853d45`, `04989e75`,
`771da2b3`, `0bfec490`, `487f27ea`, `122b3758`, `77256640`, `2d453771`,
`26cf2a50`, `2e142e04`, `a69e288d`, `f5cf9346`, `8ec5cb7e`, `05217823`,
`47030f5e`, and the version commits `ee5c5840`, `ad097282`, `3e6d5de0`, `357d7580`), and pgrx macro-translator fixes that Ankus avoids by compiling
macros in C (`53d6b7d5`, `a05f0014`, `d2255c93`, `2502c206`, `df734ea4`,
`e1f64707`, `3206a419`, `61911b7f`).

### pgrx 0.19.3 release delta and refresh gates

The [release](https://github.com/pgcentralfoundation/pgrx/releases/tag/v0.19.3)
contains eleven commits after 0.19.2. The local reference and Ankus's catalog
generator already select the exact release commit above. Audit every changed
source and regression contract before accepting the refresh; a matching pin is
only the first gate.

| Upstream change | Required Ankus behavior and acceptance |
| --- | --- |
| Headers, #2377 / `4f36fae4` | Retain all seven expanded `pg13.h`–`pg19.h` manifests, foreign declarations, constants, node/type graphs, OIDs and attribution. The checked-in manifests match upstream byte for byte: 481, 490, 497, 501, 508, 524 and 535 direct includes, respectively. The .NET maintenance command now discovers headers from each selected PostgreSQL server include tree with the same deliberate exclusions, formatting and version guard; binding check mode separately compares all seven with the pinned pgrx bytes, and Linux full-suite CI checks the selected installed manifest. Source cases retain newly exposed function signatures, mutable global storage, callback fields, inline helpers and struct fields. Backend cases execute the hash and overflow helpers and compare `max_prepared_xacts` with PostgreSQL's setting system. The complete suites pass on every supported major and platform on runtime 10.0.13-ankus.1. |
| PostgreSQL 19 beta 4, #2383 / `46eae1dd` | Keep bindings, OIDs, SQLSTATEs, version metadata and server fixtures on the current PostgreSQL 19 prerelease. Ankus has since moved to 19 RC1, which added a `skipduplicates` argument to `RelationFindReplTupleByIndex` (catalog version 202610061); the bridge passes it only on RC1 and later. The complete suites pass on 19 RC1 on Linux x64, Linux ARM64, macOS ARM64, Windows x64 and Intel macOS. Stable supported majors retain their own APIs and headers. |
| Cargo argument forwarding, #2343 / `bc09b536` | Source-case reconciliation covers the idiomatic repeatable `--property`/`-p` equivalent through initial project evaluation, restore, build, schema/no-build reuse, publication and nested test/benchmark calls. Automatic response files and explicit precedence are retained. Consumer cases select a custom restore configuration, package root and intermediate root with spaces; project/solution discovery, explicit projects, repeated values and relative `pg_config` paths are covered. The complete suites pass on every supported platform on runtime 10.0.13-ankus.1. |
| Package prefix, #2382 / `577ee501` | Preserve custom installation-prefix layouts, libraries, control files and authored/upgrade SQL through relocation and PostgreSQL loading. `--prefix-dir` and backend package-prefix tests exist; retain them in refreshed platform/version acceptance. |
| Lazy error allocations, #2369 / `b91a9ae0` | The upstream changes replace eager Rust `ok_or`/`unwrap_or` values with closures. Corresponding Ankus CLI, declaration/type graph, binding, SPI and test-harness failure paths use conditional branches, `?? throw` or deferred diagnostics, so successful paths do not construct those errors. No mechanical .NET change or performance claim is warranted; exact diagnostics and ownership tests remain. |
| Shared-memory macro lookup, #2371 / `7d512caf` | Generated shared-memory hooks resolve framework helpers without consumer imports. A source case with fully qualified attributes, no `using Ankus` and colliding consumer `PgSharedMemory`/`PgLwLock<T>` names compiles and dispatches the intended consumer callbacks through globally qualified framework transport. Retain real preload/chaining evidence on every supported platform/version. |
| Reporting interrupts, #2374 / `925e50fc` | Hold interrupts for non-ERROR reports and restore holdoff state after recoverable failures. Preserve real cancellation, FATAL/PANIC intent and managed unwinding in ordinary, GUC, worker and cleanup paths. Existing native guards and hook tests remain required. The cleanup-reporting defects found during the refresh are fixed: completion-callback failures report through a fixed buffer that preserves the primary error and durable outcome, and a terminal cleanup report keeps its FATAL or PANIC intent even when building it fails. The complete suites pass on every supported major and platform on runtime 10.0.13-ankus.1. |
| Varlena pointer safety, #2368 / `3223e80e` | Ankus's native bridges detoast first, then obtain the payload address with `VARDATA_ANY` and length with `VARSIZE_ANY_EXHDR`; they never construct an intermediate managed span or native slice from a one-byte-header size. Existing native/backend tests cover one-byte, four-byte, compressed and external/toasted storage, zero payloads, exact 126/127 boundaries and ownership. Refresh supported-major evidence with the current source. |
| Contribution rules, #2384 / `96284542` | Apply relevant ownership, minimal unsafe scope, measurement and evidence principles through Ankus's existing .NET conventions and user instructions. Rust-only rules are not automatic repository policy changes. No change to Ankus's `AGENTS.md` is required by this refresh. |
| CLI skills/docs, #2385 / `c21c79e8` | Reconcile updated command options, defaults, examples and limitations with the CLI inventory and public guides. Keep maintainer commands in contributor documentation and personal validation details private. Do not import upstream shell scripts or Rust agent instructions into user workflows. |
| Release metadata, #2386 / `fc91c63e` | Keep the reference revision consistent across catalogs, OIDs, notices and parity documentation. Ankus versions its packages independently of pgrx's package version; 0.1.0 through 0.1.3 are released. Audit dependency and fixture changes for relevant .NET equivalents. |

Evidence on runtime 10.0.13-ankus.1: the complete suites, which include every
source and backend case named above, pass on Linux x64 for PostgreSQL 13–19 beta,
macOS ARM64 for 13–19 beta (assertions enabled), Windows x64 for 13–19 beta and
macOS x64 for 13–18 and 19 beta, and again on 19 RC1 on every platform. The same
cases passed earlier on 10.0.12-ankus.5. pgrx has no commit after 0.19.3 as of
2026-10-16.

Work order: fix confirmed correctness and safety defects first; verify and finish
the complete header/input refresh and its maintenance command; reconcile CLI,
allocation and shared-memory source cases; then refresh complete primary and
additional PostgreSQL/platform suites and release/package gates. Preserve all
previously inventoried requirements and record the actual tested revisions.
There are no deferred release-delta items.

### Development environment, commands, and distribution

The dispatch enum in `cargo-pgrx/src/command/pgrx.rs` contains all 17 commands below. Standard .NET
commands can supply the equivalent operation, with the Ankus tool providing PostgreSQL-specific behavior.

| Source command | Required equivalent behavior |
| --- | --- |
| `new` | Generate an ordinary extension project, control/configuration defaults, functions, and discoverable backend tests |
| `init` | Install/build supported PostgreSQL versions or register existing installs; persist configuration and toolchain options |
| `info` | Installation path, `pg_config` path, and exact PostgreSQL version queries |
| `start`, `stop`, `status` | Manage version-specific persistent development clusters, ports, logs, and lifecycle |
| `run`, `connect` | Build/install/load an extension and connect through `psql` or configured client, including `pgcli` |
| `test` | Backend test discovery, filters, expected errors, configuration, rollback, and supported-major matrix |
| `bench` | Attribute-driven benchmarks running inside PostgreSQL and result reporting (`pgrx-bench`) |
| `regress` | PostgreSQL regression SQL/expected-output suites and diagnostics |
| `schema` | Schema generation from one compilation, standalone extraction, ordering/dependencies, custom SQL, output options |
| `install` | Install libraries, control files, schema and upgrade scripts into selected PostgreSQL paths |
| `package` | Produce a relocatable installation tree for a selected version/target with custom library naming and an explicit installation prefix |
| `get` | Query extension control properties and derived extension metadata |
| `cross` / `pgrx-target` | Export target configuration/binding information and support target-aware build workflows |
| `upgrade` | Upgrade framework package references, including workspace/central versions and dry-run selection |

Additional tooling sources: `cargo-pgrx/src/{manifest,metadata}.rs`, command options in each command file,
`pgrx-pg-config/src/`, `pgrx-bindgen/src/`, and installation/upgrade fixtures in `cargo-pgrx/tests/`.
General build-property forwarding reaches project evaluation, restore and every
related build/test invocation, including nested fixture publication, matching the
upstream cargo-option contract. Automatic response files retain normal MSBuild
precedence. See the [CLI guide](../../src/content/docs/reference/cli.md#pass-msbuild-properties).
Execution-account options (`test --runas`, `regress --runas`) and privileged
installation (`install --sudo`) are implemented with real-account evidence. Every
Linux and macOS runner has a least-privilege run-as account, so these cases run
in CI, and the complete version and platform suites pass on runtime 10.0.13-ankus.1.
The framework also requires versioned extension SQL upgrades, custom/versioned shared-library names,
control-file settings, dependency handling, and deterministic packaging.
Primary author settings and native dependency/privilege behavior are implemented
through `AnkusExtensionControlFile`. `AnkusVersionControlFile` now carries
version-specific overrides through publish, install and package, with transactional
PostgreSQL update evidence. Alternate SQL directory layouts preserve omitted,
empty, relative and absolute values through installation and packaging, with
owned test staging and Unix parent/symbolic-link traversal. See the control and
directory milestones for exact tests and platform evidence; the complete
PostgreSQL/platform matrix passes on runtime 10.0.13-ankus.1.

NuGet packages now provide the extension-author project SDK, runtime, source generator, PostgreSQL configuration,
testing harness, and .NET tool. The SDK embeds a framework-dependent .NET 10 native-build helper and references
matching runtime/generator versions during the first restore. `Ankus.Generators` ships its generator and editor code-fix assemblies as analyzers;
compiler dependencies do not flow into extension projects. `Ankus.Testing` exposes its PgConfig and Npgsql dependencies.

`ToolCommandTests` packs unique versions and restores consumers outside the checkout with an empty package directory.
Installed-tool publishing/staging and direct `dotnet publish` both execute SQL in PostgreSQL 18. A separate MSTest
consumer uses the testing package and ordinary `dotnet test`, checks successful native calls, and recovers from a
managed exception on the same connection. Direct publishing also exercises Central Package Management and SDK
version selection from `global.json`. Paths contain spaces, including the NuGet cache; the SDK quotes native library
arguments that .NET 10's Unix Native AOT targets otherwise pass unquoted. Public publication still requires full feature
and platform/version validation.

### Source generation, schema, and extension declarations

Primary sources: `pgrx-macros/src/lib.rs`, `pgrx-sql-entity-graph/src/`, `pgrx/src/{fcinfo,iter,aggregate}.rs`.

| Feature family | Required behavior |
| --- | --- |
| `pg_extern` / `pgrx` | Names, schemas, overloads, strictness, defaults, named arguments, variadics, polymorphic/raw inputs and results |
| Function options (`extern_args.rs`) | Create-or-replace, immutable/stable/volatile, security invoker/definer, parallel modes, cost, support functions, dependencies, search path |
| `pg_schema`, `search_path` | Schema declarations, qualification, nested declarations, lookup/search-path semantics |
| `extension_sql!`, `extension_sql_file!` | Inline/file SQL, entity requirements, bootstrap/finalize positioning, declared created entities |
| `pgrx(sql = ...)` | Literal/disabled SQL generation with retained wrappers and entity dependencies |
| `default!`, `name!`, `composite_type!` | SQL default arguments, named table/aggregate fields, named composite type resolution |
| `SetOfIterator`, `TableIterator` | SETOF and TABLE results, nullability, tuple metadata, iteration cleanup on early exit/error |
| `pg_trigger` | Row/statement and before/after/instead-of triggers; event/argument metadata; OLD/NEW tuple access and modification |
| `pg_aggregate`, `AggregateName` | Transition/final/combine/serialize/deserialize; moving/inverse states; ordered-set/hypothetical; initial states, sort and parallel options |
| `pg_operator` and option attributes | Operator name, commutator, negator, selectivity/join support, hashes/merges, and schema dependencies |
| `PostgresEq`, `PostgresOrd`, `PostgresHash` | Equality, order and hash functions, operator classes/families and index use |
| `pg_cast` | Explicit/assignment/implicit casts and generated SQL |
| `pg_test` | Generated in-backend tests, discovery and expected-error metadata |
| `pg_bench` | Generated in-backend benchmarks, discovery, timing and result reporting |
| `pg_guard`, `initialize`, module magic | Guarded callbacks, bootstrap, panic/exception boundaries, module name/version and ABI checks |
| SQL entity graph and metadata | Type/function/schema dependencies, cycle diagnostics, SQL translation hooks, section encoding/decoding, ELF/PE/Mach-O extraction |

The operator option attributes are `opname`, `commutator`, `negator`, `restrict`, `join`, `hashes`, and
`merges`. GUC-specific derives/hooks are tracked with GUCs below. PostgreSQL event callbacks and owned
descriptive metadata are implemented as documented above. Custom scans, which pgrx exposes only through
its raw bindings, have native and managed providers; see the [custom scan guide](../../src/content/docs/custom-scans.md).

### Datum conversions and user-defined types

| Source | Required behavior |
| --- | --- |
| `datum/{from,into,unbox,borrow}.rs`, `nullable.rs`, `callconv.rs` | Conversion contracts, typed OIDs, SQL NULL distinct from zero, owned/borrowed lifetimes and argument/return ABI |
| `datum/{bytea_type,varlena}.rs`, `varlena.rs`, `toast.rs` | Bytes/text, C strings, packed/compressed/external TOAST, encoding, alignment, custom varlena layouts |
| `array.rs`, `array/`, `datum/array.rs` | Arrays, dimensions/lower bounds, null elements, owned and borrowed iteration, variadic arrays |
| `datum/{anyarray,anyelement,internal}.rs` | Polymorphic datums, resolved element OIDs, internal/pointer-bearing values |
| `datum/{numeric,numeric_support/}` | Arbitrary precision and constrained numeric types, arithmetic, rounding, conversion, exceptional values |
| `datetime.rs`, `datetime/` | Date, time, timestamp, timestamp with timezone, time with timezone, interval; infinities, ranges, arithmetic and time zones |
| `datum/{json,uuid,inet,geo,range}.rs` | JSON/JSONB, UUID, network, geometric and range datums with their operations |
| `heap_tuple.rs`, `htup.rs`, `tupdesc.rs`, `datum/tuples.rs` | Named/anonymous composites, tuple descriptors, access/mutation, dropped/null attributes, tuple ownership |
| `PostgresEnum`, `enum_helper.rs` | Label/OID mappings, schema lookup, generated enum DDL, enums in containers |
| `PostgresType`, `inoutfuncs.rs` | Custom base types with default CBOR in-memory/on-disk serialization and JSON human-readable input/output |
| `inoutfuncs`, `pgvarlena_inoutfuncs` type options | Custom textual representation, custom in-memory/on-disk layouts, alignment and manual datum conversion |
| `pg_binary_protocol` | Generated send/receive functions, binary protocol/COPY round-trips and invalid-input diagnostics |
| `postgres_type_variants` example/tests | All four custom-type paths, enum/struct variants, related derives and SQL override options |

Custom base types and PostgreSQL composite types have distinct storage and I/O contracts; both require
complete implementations. AOT serialization must use statically generated metadata/converters.

### Runtime and PostgreSQL internals

| Source modules | Required behavior |
| --- | --- |
| `spi.rs`, `spi/{client,query,tuple,cursor}.rs` | Sessions; read-only/read-write queries; typed parameters/results; tuple mutation; owned/borrowed prepared plans; keep/free; cursors, fetch, detach/find by name; scalar helpers and quoting |
| `memcx.rs`, `memcxt.rs`, `palloc.rs`, `palloc/`, `pgbox.rs`, `layout.rs` | Context selection/creation/switch/reset/delete; allocation/reallocation; context-bound cleanup; owned/borrowed server pointers |
| `fcinfo.rs`, `callconv.rs`, `fn_call.rs` | Function call context, collation, argument types/nulls, cached state, direct/named calls and result ownership |
| `list.rs`, `list/`, `stringinfo.rs` | PostgreSQL lists and string/binary buffer operations with native ownership |
| `rel.rs`, `itemptr.rs`, `pg_catalog/`, `namespace.rs`, `wrappers.rs` | Relation/index access and locks, tuple locations, function/type catalog lookups, namespaces and type resolution |
| `xid.rs` | Transaction identifier wrappers and conversions |
| `callbacks.rs` | Transaction/subtransaction callbacks, unregister and error cleanup |
| `guc.rs`, `PostgresGucEnum`, `pg_guc_hook` | Bool/int/real/string/enum settings, contexts/flags/bounds, hidden/named enum entries, check/assign/show hooks and structured errors |
| `bgworkers.rs` | Static/dynamic workers, startup/restart/shutdown, handles, signals/latches and backend connections |
| `shmem.rs`, `atomics.rs`, `lwlock.rs`, `spinlock.rs` | Shared memory registration, synchronization, atomics, lock lifecycle and preload initialization |
| `nodes.rs`, `pgrx-pg-sys/src/node.rs` | Node tags/type checks, allocation, conversion/string output, planner/executor node access |
| `pg_sys` hooks and `pgrx-examples/hooks` | Planner/executor, utility, parse, authentication and other exposed hooks; chaining and version-specific callback signatures |
| `pg_sys` custom scan structures/functions | Provider registration, paths/plans/states, executor lifecycle and supporting node/tuple APIs |
| `ffi.rs`, `pg_sys.rs`, `pgrx-pg-sys/src/submodules/{ffi,panic,pg_try,thread_check}.rs` | Native call guards, nested recovery, thread affinity, interrupts, deterministic managed cleanup |
| `pgrx-pg-sys/src/submodules/{elog,errcodes,panic,ffi,pg_try}.rs` | All log levels and SQLSTATE values; full diagnostics/context/object/location fields; catch/filter/rethrow behavior |
| `pgrx-pg-sys/src/{include,include.rs,cshim.rs,libpq.rs,port.rs,cstr.rs}` | PG13–19 functions, globals, constants, structs, unions, callbacks, inline/macro shims and string utilities |
| `pgrx-pg-sys/src/submodules/{datum,oids,transaction_id,htup,tupdesc,utils,cmp,sql_translatable}.rs` | Built-in OIDs, raw datum/tuple access, identifier helpers, comparison and SQL type metadata |
| `misc.rs`, `prelude.rs`, internal `ptr.rs`/`slice.rs` | Hash helpers, ergonomic API access, pointer/slice lifetime semantics underlying public APIs |

`pgrx-bindgen` and the per-major `pgrx-pg-sys/src/include/pg13.rs` through `pg19.rs` are required input
to the versioned raw API inventory. The raw API includes direct unsafe access as well as safe wrappers;
error-producing calls still need a native guard that prevents longjmp across managed frames.

### Examples and test corpus

All example directories in `pgrx-examples/` require a corresponding working .NET scenario and validation:

- Types/data: `arrays`, `bytea`, `composite_type`, `custom_types`, `datetime`, `json`, `numeric`,
  `postgres_type_variants`, `range`, `strings`.
- SQL/functions: `aggregate`, `generic_agg`, `custom_sql`, `operators`, `schemas`, `spi`, `spi_srf`, `srf`, `triggers`.
- Backend/runtime: `bgworker`, `errors`, `hooks`, `memory_contexts`, `notify`, `pglz_inspect`, `pgthread`,
  `pgtrybuilder`, `rewrite_manip`, `shmem`, `subtrans_infos`, `wal_decoder`.
- Build/tooling/constraints: `bad_ideas`, `benching`, `custom_libname`, `nostd`, `versioned_custom_libname_so`,
  `versioned_so`. Rust-specific mechanisms require an explicit idiomatic .NET capability mapping and tests.

Every directory above has a corresponding sample under `samples/` with backend
integration tests; the [pgrx examples reference](../../src/content/docs/reference/pgrx-examples.md)
maps each one, including the idiomatic .NET mapping of the Rust-specific
`bad_ideas` and `nostd` scenarios. Their backend tests run in the complete
suites, which pass on every supported major and platform on runtime 10.0.13-ankus.1.

Required test-source inventory:

- `pgrx-unit-tests/src/tests/`: datum/array/borrow/NULL/zero-datum tests; numeric/date/network/JSON/UUID/geometric/range
  tests; custom type/enum/composite/tuple tests; function/default/variadic/cast/operator/aggregate/schema/attribute tests;
  SPI/SRF/call-context tests; memory/list/relation/shared-memory/GUC/worker/callback/XID tests; guard/log/error tests;
  property/round-trip tests; lifetime/name/type-identity/signature/version/inline-binding and issue regressions.
- `pgrx-unit-tests/tests/{compile-fail,nightly,todo}` and `ui.rs`: diagnostics and unsupported-signature/lifetime cases,
  with each Rust-specific constraint translated to the relevant .NET compile-time or runtime guarantee.
- `pgrx-tests/src/framework{.rs,/}`: local installation/cluster management, backend test setup, expected errors,
  per-test transactions, diagnostics, cleanup, configuration and concurrent execution; `proptest.rs`: property testing.
- `pgrx-bench/src/` and `cargo-pgrx/src/command/bench.rs`: benchmark discovery and in-backend execution.
- `cargo-pgrx/tests/`: install/test regression fixture, CLI dependency upgrades and workspace fixtures.
- Inline unit tests in runtime, macro, SQL graph, binding-generation, and configuration crates; SQL and expected-output
  fixtures in the examples and regression-command paths.

The [pgrx unit-test mapping](pgrx-test-mapping.md) maps all 539 cases in
`pgrx-unit-tests/src/tests/` to named Ankus tests or a recorded reason; none
remain open. The [tooling test mapping](pgrx-tooling-test-mapping.md) maps 203
compile-fail, testing-framework, benchmark and `cargo-pgrx/tests/` cases; none
remain open. The [inline unit-test mapping](pgrx-inline-test-mapping.md) maps
the 156 inline tests in the runtime, macro, SQL graph, binding, configuration,
benchmark and `cargo-pgrx` crates; none remain open.

### Release evidence requirements

| Deliverable | Required evidence |
| --- | --- |
| Full runtime/macro/CLI parity | Source API/option inventory mapped to implemented APIs, behavior tests and examples |
| Native AOT safety | Trim/AOT-clean consumers; deterministic cleanup on exceptions, native errors, cancellation and recursive callbacks |
| PostgreSQL 13, 14, 15, 16, 17, 18, 19 beta | Per-major builds against that server's headers, version-specific APIs/gating and complete backend tests |
| Windows, Linux, macOS | Native builds, exports/loading, lifecycle, encoding, toolchain and installer tests for each supported RID |
| Ordinary .NET usage | One NuGet reference, attributed methods, `dotnet publish`, discoverable plain `dotnet test` and working tool commands |
| .NET support and runtime servicing | Explicit SDK/TFM/compiler/runtime/RID identities, current upstream patches, complete backend validation for each declared runtime major and documented rebuild instructions |
| Installation and upgrades | Clean install, relocation, removal, versioned-library coexistence, upgrade scripts and data compatibility |
| Examples and documentation | Every inventoried scenario runnable with tested usage/configuration/API documentation |
