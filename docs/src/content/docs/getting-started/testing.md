---
title: Test an extension
description: Run managed and PostgreSQL tests with ordinary dotnet test.
---

From a solution created by `ankus new`:

```console
dotnet test
```

`ankus new Hello --test-framework xunit` and `--test-framework nunit` generate
xUnit.net v3 and NUnit test projects. The installed `dotnet new ankus` and
`ankus-worker` templates accept the same options. MSTest remains the default.
All three frameworks discover individual backend cases, honor `IgnoreReason`
and use an asynchronous fixture to dispose the cluster and published extension.
Reports retain each backend test's managed identity; xUnit also shows its theory
arguments after that name.

The test project contains two kinds of tests. Managed tests call ordinary C#
methods directly. Backend tests publish the extension with Native AOT, start an
isolated PostgreSQL cluster, and exercise its generated SQL functions.

Backend testing requires PostgreSQL with server headers and the
[Native AOT toolchain](https://learn.microsoft.com/dotnet/core/deploying/native-aot/).
Extension builds also require LLVM Clang 20 or later with matching `libclang`;
see [publishing prerequisites](/getting-started/publishing/#prerequisites).
The fixture uses the extension project's evaluated `AnkusPostgresMajor` and
`AnkusPgConfigPath`, including imported and configuration-specific properties.
Without a version setting, it discovers PostgreSQL 18. Register a nonstandard
installation with `ankus init --pg18 /path/to/pg_config`. Missing prerequisites
fail initialization; tests are never silently skipped.

Plain `dotnet test -p:AnkusPostgresMajor=17` selects matching headers and a
PostgreSQL 17 server. Use `-p:AnkusPgConfigPath=/path/to/pg_config` for a specific
installation; its reported major is used when `AnkusPostgresMajor` is absent.
The testing package carries these build settings into the test host; `--no-build`
retains the settings from its previous build. An explicit
fixture `Installation` or `ANKUS_TEST_PG_CONFIG` takes
precedence. A selected path that reports a different requested major is rejected.

Use `ankus test --pg 17` to build and test against another registered version,
or `ankus test --all` to run against every registered major. Pass normal runner
arguments after `--`, for example:

```console
ankus test --pg 18 -- --filter "FullyQualifiedName~BackendTests" --report-trx
```

The command selects matching headers and servers, keeps reports per major, and
cleans up fixtures after an aborted host. See [test command options](/reference/cli/#run-extension-tests).

For SQL files with expected text output, use `ankus regress --pg 18`.
The [SQL regression guide](/reference/cli/#run-sql-regression-suites) covers
PostgreSQL's native comparator, setup scripts, and reviewing changed expectations.
On supported Unix systems, `ankus regress --pg 18 --valgrind` runs the server
under Memcheck. See [native memory diagnostics](/reference/cli/#inspect-native-memory-with-valgrind)
for prerequisites and reading the server log.

## Declare tests inside the extension

Use `[PgTest]` on a synchronous static `void` method in a partial class.
The method and its containing classes must be accessible from generated code
in the extension assembly: `public`, `internal`, or `protected internal` for
members and nested classes.

```csharp
using Ankus;

public static partial class BackendChecks
{
    [PgTest]
    public static void AdditionInsidePostgres()
        => PgAssert.AreEqual(42, Spi.ExecuteScalar<int>("SELECT 19 + 23"));

    [PgTest(ExpectedError = "expected failure")]
    public static void ExpectedFailure()
        => throw new InvalidOperationException("expected failure");
}
```

The method body executes inside the PostgreSQL backend. You can use SPI,
memory contexts and other backend APIs there. Test frameworks do not load inside
an extension, so check results with `PgAssert`, as pgrx tests use `assert_eq!`.
A failed check names the expected and actual values. Besides equality, null and
exception checks, it has `AreEqual` with a floating-point tolerance, ordinal
`Contains`, `DoesNotContain`, `StartsWith` and `EndsWith` for text, and
`HasCount` and `IsEmpty` for sequences. `PgAssert.ThrowsSqlState`
runs its work in a subtransaction and returns the PostgreSQL error, so the test
can inspect it and keep going in the same transaction:

```csharp
[PgTest]
public static void DivisionByZeroIsReported()
{
    PgException error = PgAssert.ThrowsSqlState(PgSqlStates.DivisionByZero,
        () => Spi.ExecuteScalar<int>("SELECT 1 / 0"));
    PgAssert.AreEqual("division by zero", error.Message);
}
```

Methods accept no SQL arguments;
injected `PgFunctionContext` and `PgMemoryContext` parameters remain available.
Methods and containing classes must be accessible to generated code and cannot
be generic. Every containing class must be partial. Invalid declarations produce
an error at the declaration or option that needs correction; valid sibling tests
and production exports remain available.

`BackendChecks.PostgresTests.Cases` contains immutable `PgTestCase` values.
Reading this catalog does not run the enclosing class's static constructor or
its test methods. Reserve the nested name `PostgresTests` for generated code.

The scaffold connects these cases to MSTest's ordinary data-driven tests:

```csharp
public static IEnumerable<TestDataRow<PgTestCase>> NativeCases
    => BackendChecks.PostgresTests.Cases.Select(test => new TestDataRow<PgTestCase>(test)
    {
        DisplayName = test.Name,
        IgnoreMessage = test.IgnoreReason,
    });

[TestMethod]
[DynamicData(nameof(NativeCases))]
public Task DeclaredTestsExecuteInPostgres(PgTestCase test)
    => extension.RunTestAsync(test, context.CancellationToken);
```

Start `extension` once during test-class initialization with test publication
enabled:

```csharp
extension = await PostgresExtensionTest.StartAsync(new PostgresExtensionTestOptions
{
    ProjectPath = projectPath,
    IncludeTests = true,
    PostgreSqlConfiguration = ["my_extension.mode = 'test'"],
}, context.CancellationToken);
```

Dispose it during test-class cleanup. The options also select `Installation`,
`Configuration` (default `Release` for direct fixtures, or the configuration
selected by `ankus test`), `BuildProperties`, `SharedPreload` and `Port`.
`BuildProperties` participate in project selection and the native publication.
When invoked through `ankus test`, forwarded MSBuild properties become the
default so the managed test build and nested fixture publish use the same values.
The fixture uses the selected installation's headers and server together.
Its publish uses the .NET SDK that the extension project's directory selects
through `global.json`, as `dotnet publish` there would, even when another SDK
runs the tests.

Fixtures in one test run that select the same project, configuration,
installation and build properties publish the extension once. Each copies that
publication and starts its own cluster, so a test that needs several servers
pays for one publish. Changes to the extension take effect in the next run.

For ordinary `dotnet test`, set `DataDirectoryBase` to put cluster data beneath
a chosen directory. The fixture creates and removes its own unique child;
your parent directory and other contents remain. With `ankus test`, use
`--pgdata ./test-data` to choose the base for every fixture in the command.
Server logs remain in the extension project's `bin/ankus-test-logs/` directory.

Set `ReuseSchema = true` to reuse the last successfully published installation
SQL and its embedded metadata while recompiling function bodies. With
`ankus test --no-schema`, this is the default; an explicit fixture option takes
precedence. Run normally first to generate the schema for the selected
configuration, PostgreSQL major and test-publication mode. Changes to native
declarations require another normal run. SQL-only changes take effect when
schema generation is enabled again.

The test server starts with `PGHOST`, `PGPORT` and `PGUSER` naming itself and
its superuser, as pg_regress's temporary instance does, and without the other
libpq variables of the process that started it. A connection a backend opens
with only `dbname`, such as dblink's or a subscription's, reaches the same
server, so a test can open a second session. Variables you set in
`ProcessEnvironment` take precedence.

Each case runs in its own transaction, which rolls back after success, failure
or cancellation. `ExpectedError` matches the server's primary message exactly;
a different error or unexpected success fails the test. Failure diagnostics
include the original managed name, database exception and backend session log.
`[PgTest(IgnoreReason = "reason")]` supplies an explicit framework skip reason.
Directly invoking an ignored case fails; the host must report the skip.

Set `PgTest.SearchPath` to control name resolution inside a backend test. For
example, `[PgTest(SearchPath = ["pg_catalog", PgSearchPath.ExtensionSchema, "pg_temp"])]`
uses the extension's installation schema. PostgreSQL restores the caller's path
when the function returns or raises an error. An empty array clears the path;
null preserves the caller's setting. The reserved extension-schema token makes
test publications non-relocatable, just as it does for
[ordinary functions](/function-declarations/#execution-options). Normal publications
exclude backend test functions and their search paths.

`Volatility`, `ParallelSafety`, `SecurityDefiner` and `Cost` set the test
function's execution options, as pgrx's `#[pg_test]` passes `#[pg_extern]`
options through. For example, `[PgTest(SecurityDefiner = true)]` runs the test
with the installing role's privileges.

Names in reports retain their C# identity. Generated SQL names fit PostgreSQL's
identifier limit, even for long C# method names. An explicit `[PgSchema]` selects
the function schema; otherwise the fixture uses the installed extension schema,
including a schema supplied by its control file.

With `IncludeTests`, the fixture creates a `tests` schema before `CREATE
EXTENSION ... CASCADE`, and it belongs to no extension, as pgrx's test framework
does. A test build doesn't
create `[PgSchema("tests")]` itself, so your extension and the extensions it
requires can all put test objects there. Object names in it are shared:
a second object with the same name, or a function with the same signature,
fails to create unless its SQL replaces the first. A normal build still creates
the schema.

Normal `dotnet publish` excludes test functions. The fixture sets
`AnkusIncludeTests` to match `IncludeTests` and rejects a conflicting
`BuildProperties` value; `true` also defines the `ANKUS_TESTS` compilation
symbol. Put SQL functions that only backend tests
call inside `#if ANKUS_TESTS`, as pgrx code uses `#[cfg(feature = "pg_test")]`. Other test hosts
can consume the same framework-neutral catalog and fixture. Use
[`[PgBenchmark]` and `ankus bench`](/benchmarks/) for measured backend work.

## Property tests

`PgPropertyRunner` checks a condition against many generated inputs inside the
backend, as pgrx's `PgTestRunner` does with proptest:

```csharp
[PgTest]
public static void DatesRoundTrip()
    => new PgPropertyRunner().Run(
        PgGenerators.Number<int>().Select(PgDate.FromRawSaturating),
        date => PgAssert.AreEqual(date, Spi.ExecuteScalar<PgDate>("SELECT $1", SpiParameter.Create(date))));
```

The test throws to fail. Each input runs in its own subtransaction, so a
PostgreSQL error fails that input and rolls back its work while the run
continues; passing inputs keep their changes until the test's transaction rolls
back. Query cancellation stops the run.

When an input fails, the runner shrinks it before reporting: numbers move toward
zero, text and arrays lose elements, and choices move toward the first
alternative. The `PgPropertyException` names the smallest failing input, its
error and the seed. Set `PgPropertyOptions.Seed` to replay the same inputs.
`Cases` defaults to 256 as in proptest.

`PgGenerators` provides integers of any width with `Number<T>()`, floating-point
values including NaN and the infinities, text, arrays, booleans, SQL NULL and
fixed choices. Compose them with `Select`, `Where` and LINQ query syntax; the
results still shrink.

## Declaration diagnostics

Backend-test errors identify the requirement and its authored source.
Correct the highlighted method, containing class, conflicting attribute or
metadata value. Each valid test keeps its discovery catalog and normal native
publication behavior even when another declaration is invalid.

| Diagnostic | Requirement |
| --- | --- |
| `ANKUS291` | PostgreSQL backend test must be static. |
| `ANKUS292` | PostgreSQL backend test must be synchronous. |
| `ANKUS293` | PostgreSQL backend test cannot be generic. |
| `ANKUS294` | PostgreSQL backend test must have an implementation. |
| `ANKUS295` | PostgreSQL backend test must return void. |
| `ANKUS296` | PostgreSQL backend test must be accessible. |
| `ANKUS297` | PostgreSQL backend test cannot have SQL arguments. |
| `ANKUS298` | PostgreSQL backend test context must be passed by value. |
| `ANKUS299` | PostgreSQL backend test has a conflicting role. |
| `ANKUS300` | PostgreSQL backend test requires a class. |
| `ANKUS301` | PostgreSQL backend test cannot have a generic container. |
| `ANKUS302` | PostgreSQL backend test cannot be file-local. |
| `ANKUS303` | PostgreSQL backend test container must be accessible. |
| `ANKUS304` | PostgreSQL backend test container must be partial. |
| `ANKUS305` | PostgreSQL backend test owner has a reserved name. |
| `ANKUS306` | PostgreSQL backend test catalog name is already declared. |
| `ANKUS307` | Invalid PostgreSQL backend test expected error. |
| `ANKUS308` | Invalid PostgreSQL backend test ignore text. |
| `ANKUS309` | PostgreSQL backend test requires a nonempty ignore reason. |

Editors offer **Make static** for `ANKUS291`, **Make synchronous** for
`ANKUS292`, **Make internal** for `ANKUS296`, `ANKUS302` and `ANKUS303`,
**Make partial** for `ANKUS304`, and **Pass by value** for an `in` or
`ref readonly` context (`ANKUS298`).

`ExpectedError = null` means successful execution is expected; an empty string
remains an exact expected message. `IgnoreReason = null` runs the test, while a
non-null reason must explain its omission. Both options preserve exact Unicode
and embedded quotes, and reject zero characters or unpaired surrogates.

## Use the fixture

[`PostgresExtensionTest`](/api/ankus.testing.postgresextensiontest/) is included
in the `Ankus.Testing` package, which also brings the Npgsql client its connections
use, as pgrx's test framework re-exports its `postgres` client. A test project
needs no Npgsql reference of its own; one it already has must be 10.0.3 or later.

```csharp
await using PostgresExtensionTest extension = await PostgresExtensionTest.StartAsync(
    projectPath, cancellationToken: context.CancellationToken);

await extension.Cluster.RunInTransactionAsync("addition", async (connection, transaction, token) =>
{
    await using var command = new NpgsqlCommand("SELECT public.add(19, 23)", connection, transaction);
    Assert.AreEqual(42, await command.ExecuteScalarAsync(token));
}, context.CancellationToken);
```

The fixture passes the same PostgreSQL installation to native compilation and
cluster startup, then executes `CREATE EXTENSION ... CASCADE`, so extensions
that your control file `requires` are created first when the installation
provides them. It leaves the selected installation untouched. Set `PostgresMajor` to test a
particular version, as [Run several PostgreSQL majors](#run-several-postgresql-majors)
describes.

If your control file declares a custom SQL `directory`, the fixture remaps it
inside its temporary storage. It stages the declared installation SQL, upgrades
and secondary controls without changing your author file or writing to its
original destination, including absolute paths.

For workers and shared-memory extensions, enable shared preload in the fixture:

```csharp
await using PostgresExtensionTest extension = await PostgresExtensionTest.StartAsync(
    projectPath, sharedPreload: true, cancellationToken: context.CancellationToken);
```

The fixture loads the published library before starting backends, then creates
the extension's SQL objects. `ankus new MyWorker --background-worker` generates
this setup and a test that observes a worker running in a separate process.

`RunInTransactionAsync` opens a connection and rolls back when the callback
finishes, including after assertion failures. Parallel tests use independent
connections. The generated fixture shares one cluster for its test class and
disposes it after all tests finish.

## Choose a test port

Fixtures choose an available port automatically so independent test runs can
start in parallel. For a predictable port while debugging, save a test base
with `ankus init --pg18 /path/to/pg_config --base-testing-port 33000`, then
request the resolved port explicitly:

```csharp
var registry = new PostgresRegistry();
PostgresInstallation installation = await registry.GetAsync(18, context.CancellationToken);
await using PostgresExtensionTest extension = await PostgresExtensionTest.StartAsync(
    projectPath, sharedPreload: false, port: registry.GetTestPort(18),
    installation: installation, cancellationToken: context.CancellationToken);
```

This starts the fixture on `33018`. You can also pass a literal port from `1`
through `65535`, or set `PostgresTestClusterOptions.Port` when creating a cluster
directly. An occupied explicit port fails startup; it never switches to another
port. Use different ports for concurrent fixtures, or leave port selection automatic.

## Run several PostgreSQL majors

Set `PostgresMajor` or `PgConfigPath` on the fixture or cluster options to choose
that test's PostgreSQL from the installed ones, so one run can start clusters of
different majors, such as an extension on PostgreSQL 17 that replicates to 18:

```csharp
await using PostgresExtensionTest older = await PostgresExtensionTest.StartAsync(
    new PostgresExtensionTestOptions { ProjectPath = projectPath, PostgresMajor = 17 },
    context.CancellationToken);
await using PostgresTestCluster newer = await PostgresTestCluster.StartAsync(
    new PostgresTestClusterOptions { PgConfigPath = "/usr/lib/postgresql/18/bin/pg_config" },
    context.CancellationToken);
```

A major alone uses the run's own installation when it is that major, as
`ankus test --pg` or `AnkusPgConfigPath` chose it. Another major is found as
`ankus init` finds installations: in the Ankus home first, then on `PATH` and in
the platform's usual locations. A fixture publishes the extension for its chosen
major, replacing `AnkusPostgresMajor` and `AnkusPgConfigPath` in its build
properties. Under `ankus test`, an explicit `Installation` whose major differs
from the run's is rejected as a likely mistake, while these two options choose
one on purpose.

## Restrict connections

Set `HostBasedAuthentication` to the lines of the cluster's `pg_hba.conf`. The
harness writes its own line first, which lets the superuser connect from
`127.0.0.1` with a random SCRAM password, so `OpenConnectionAsync` and
`RunInTransactionAsync` keep working. PostgreSQL uses the first line that matches
a connection, so your lines apply to every other connection, and one that no
line matches is rejected. An empty list rejects everything except the harness.
Each entry must be a single line. From PostgreSQL 14 a line that ends with a
backslash continues onto the next, so the harness rejects an entry that ends
with one, as it rejects line breaks:

```csharp
var options = new PostgresExtensionTestOptions
{
    ProjectPath = projectPath,
    HostBasedAuthentication = ["host all hub_reader 127.0.0.1/32 scram-sha-256"],
};
```

On Windows a rejected login can reach the client as a connection reset without
the server's error. A backend that rejects a login leaves its socket for process
exit to close, and Windows closes it with a reset that drops the error if the
client has not read it yet. The server log records the error on every platform,
so a test can find it with `ReadServerLog()`.

`Cluster.Password` is the superuser's password, and `CreateConnectionStringBuilder()`
returns the harness's connection settings, which include it, for a test to change.
The server's own processes find the password through `PGPASSFILE`, a libpq
password file in the data directory that only the server's account can read. Its
one line names this server's address, port and superuser, so a backend still
reaches its own server with only `dbname=`, while a connection it opens to another
server gets no password unless its conninfo has one. `PGPASSWORD` stays cleared,
so child processes such as `pg_dump` inherit no password, and another cluster's
backends log in to this one only through your lines.

Such a cluster stores role passwords as SCRAM secrets on every major, as
`initdb --auth-host=scram-sha-256` arranges, including PostgreSQL 13, whose
default is MD5.

## Serve TLS

Create a `PostgresTestCertificateAuthority` and set it as `CertificateAuthority`.
The cluster serves TLS with a server certificate the authority issues for
`127.0.0.1`, the address it listens on, so a client that trusts the authority can
connect with `sslmode=verify-full`, and a connection to another name for the same
server, such as `localhost`, fails verification. The authority makes its keys
with `System.Security.Cryptography` and deletes its directory when disposed.

The installation must be built with OpenSSL, as distribution, Homebrew and EDB
packages are. On Windows, a PostgreSQL that `ankus init` builds from source has
OpenSSL when meson finds it. On Linux and macOS, `ankus init` builds without
OpenSSL unless you add `--configure-flag=--with-ssl=openssl`, and Linux then
needs the OpenSSL development package, such as `libssl-dev`. Homebrew's
`openssl@3` is keg-only, so on macOS configure also needs its paths:

```console
ankus init --pg18 download --configure-flag=--with-ssl=openssl \
  --configure-flag=--with-includes=$(brew --prefix openssl@3)/include \
  --configure-flag=--with-libraries=$(brew --prefix openssl@3)/lib
```

```csharp
using PostgresTestCertificateAuthority authority = PostgresTestCertificateAuthority.Create();
await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
{
    PostgresMajor = 18,
    CertificateAuthority = authority,
    HostBasedAuthentication = ["hostssl all spoke1 127.0.0.1/32 cert"],
}, context.CancellationToken);

PostgresTestClientCertificate spoke = authority.CreateClientCertificate("spoke1");
NpgsqlConnectionStringBuilder builder = cluster.CreateConnectionStringBuilder();
builder.Username = spoke.UserName;
builder.Password = null;
builder.SslMode = SslMode.VerifyFull;
builder.RootCertificate = spoke.RootCertificatePath;
builder.SslCertificate = spoke.CertificatePath;
builder.SslKey = spoke.KeyPath;
```

A `cert` line logs a client in as the role its certificate's common name names.
`CreateClientCertificate` writes a key only the current account can read, as
libpq requires on Unix. For a connection that a server's backend opens, such as a
subscription, call `InstallClientCertificateAsync` on that cluster: it copies the
files into its data directory for the server's account and returns their paths.
`RootCertificatePath` names the authority's certificate there, for a backend that
logs in with a password over `verify-full`. The harness's own connections do not
use TLS.

## Stop and start a cluster

`StopAsync` stops the server in a `PostgresShutdownMode` and keeps its data, and
`StartAsync` starts it again on the same data directory, port and settings:

```csharp
await cluster.StopAsync(PostgresShutdownMode.Immediate, context.CancellationToken);
await cluster.StartAsync(context.CancellationToken);
```

`Smart` waits for connected clients and refuses new ones, `Fast` disconnects them
and shuts down cleanly, and `Immediate` ends every server process at once, as a
crash would. A stop that outlasts `ShutdownTimeout` throws, and a smart stop left
waiting keeps refusing connections until a fast or immediate stop ends it. After an immediate stop, the next start replays the write-ahead log,
keeping committed transactions and losing open ones. While a server is stopped,
the cluster keeps its port bound without listening, so connections are refused
and neither another cluster nor an outgoing connection can be given that port.
macOS makes a connection to such a socket wait for a timeout, so there the
cluster's socket connects to a private loopback peer. Connections are still
refused, but a listener from the same account that allows address reuse can
bind the port on macOS, as it can beside any connection. If something else has
the port when the server stops, the cluster keeps trying to bind it. On Linux the
restarted server binds beside that socket, and on macOS and Windows the cluster
releases the port just before `pg_ctl start`. A start that outlasts
`StartupTimeout` throws `InvalidOperationException` with the server log, and a
canceled one throws `OperationCanceledException`. Both return once the server has
written `postmaster.pid` or has exited. The server may still be starting then,
and `StopAsync` or disposal stops it. A server that hasn't written the file
within `ShutdownTimeout` is ended, which leaves no shared memory behind because
PostgreSQL creates it only after writing the file. Disposing a stopped cluster
removes its data as usual.

A first start canceled or timed out while `initdb` runs waits for `initdb` to
finish, up to `ShutdownTimeout`, because the `postgres` process that `initdb`
runs removes its shared memory only when it exits on its own. An `initdb` that
is still running after that is ended, and the shared memory it leaves is
removed. Commands that run as another account through `sudo` are ended the same
way, since `sudo` cannot pass on `SIGKILL`.

## Restore from a backup or copy

`CreateBaseBackupAsync` takes a base backup of a running cluster with its
installation's own `pg_basebackup`, and `CopyDataDirectoryAsync` copies a stopped
cluster's data directory, as a file-level backup would. Each returns a
`PostgresTestBackup`, whose `StartClusterAsync` starts a new cluster from a copy
of it:

```csharp
await using PostgresTestBackup backup = await cluster.CreateBaseBackupAsync(context.CancellationToken);
// Later writes are missing from the backup.
await cluster.StopAsync(cancellationToken: context.CancellationToken);
await using PostgresTestCluster restored = await backup.StartClusterAsync(
    new PostgresTestRestoreOptions { Port = cluster.Port }, context.CancellationToken);
```

The new cluster keeps the source's settings, users, databases, `pg_hba.conf`
lines and TLS files, and gets its own data directory, socket directory, password
file and server log. Disposal removes its data as usual. Give it the source's
`Port` to take a stopped source's place: the stopped source's hold on the port
passes to the new cluster, and the source can start again once the new one is
disposed. One backup can start several clusters, and disposing it deletes it.

`Recovery` chooses the signal file the server finds. `Crash`, the default, writes
none, so the server replays the WAL the backup holds and continues the source's
timeline. `Archive` writes `recovery.signal`, so the server also replays the
source's WAL archive and then leaves recovery on a new timeline. Set `ArchiveWal`
on the source's options to archive each finished WAL segment into
`WalArchiveDirectory`. The archive holds only finished segments, so call
`pg_switch_wal()` and wait for `pg_stat_archiver` before restoring past the
backup. `RecoveryTarget` stops archive or standby recovery at
`PostgresRecoveryTarget.Immediate`, a restore point, a WAL location, a transaction
or a time, and `RecoveryTargetAction` pauses there, promotes or shuts down:

```csharp
await using PostgresTestCluster paused = await backup.StartClusterAsync(new PostgresTestRestoreOptions
{
    Recovery = PostgresRecoveryMode.Archive,
    RecoveryTarget = PostgresRecoveryTarget.RestorePoint("before_change"),
}, context.CancellationToken);
await paused.PromoteAsync(context.CancellationToken);
```

The start returns once recovery reaches its target and the server has done the
action, or without a target once archive recovery has ended. A target the WAL
never reaches fails the start with the server log. After `Shutdown`, the cluster
is returned stopped and holds its port.

## Start a standby

`StartStandbyAsync` takes a base backup of a running cluster and starts it as a
hot standby that streams from that cluster, returning once its WAL receiver
streams:

```csharp
await using PostgresTestCluster standby = await primary.StartStandbyAsync(
    new PostgresTestStandbyOptions { SlotName = "standby", FailoverSlots = true }, context.CancellationToken);
await standby.PromoteAsync(context.CancellationToken);
```

`SlotName` creates a physical replication slot on the primary, as
`pg_basebackup --create-slot` does, so the primary keeps the WAL the standby still
needs. The slot stays on the primary after the standby is disposed. On PostgreSQL
17 and later, `FailoverSlots` sets what slot synchronization needs on the
standby: `sync_replication_slots`, `hot_standby_feedback`, the slot as
`primary_slot_name` and the database in `primary_conninfo`. Before PostgreSQL 19
the primary also needs `wal_level = logical`, and its logical slots need
`failover` set when they are created. Earlier majors reject the option.

`PromoteAsync` runs `pg_ctl promote` and returns once the server accepts writes on
a new timeline, for a standby or for archive recovery paused at its target. A
backup started with `Recovery = PostgresRecoveryMode.Standby` is also a standby of
its source, streaming without a slot.

## Upgrade with pg_upgrade

`UpgradeAsync` moves a stopped cluster to another installation with `pg_upgrade`
and starts the result on the original's port, with its users, passwords,
`pg_hba.conf` lines, TLS files and options. `CheckUpgradeAsync` runs
`pg_upgrade --check` instead and returns the tool's report:

```csharp
var upgrade = new PostgresTestUpgradeOptions { PostgresMajor = 18 };
await cluster.StopAsync(cancellationToken: context.CancellationToken);
PostgresTestUpgradeReport report = await cluster.CheckUpgradeAsync(upgrade, context.CancellationToken);
Assert.IsTrue(report.Succeeded, report.Output);
await using PostgresTestCluster upgraded = await cluster.UpgradeAsync(upgrade, context.CancellationToken);
```

The new cluster gets the original's data checksum setting, which `pg_upgrade`
requires to match and which `initdb` turns on by default from PostgreSQL 18. A
failed check's `Output` includes the files `pg_upgrade` wrote about the problem,
such as its list of missing libraries, and a failed upgrade throws
`InvalidOperationException` with the same report. `pg_upgrade` copies files by
default, so the original keeps its data and can start again after the upgraded
cluster is disposed. On Unix, `pg_upgrade` reaches both servers through a private
socket directory, so while it runs the original's `pg_hba.conf` begins with a
`local` line that trusts the superuser. An upgrade or check that is canceled or
outlasts `Timeout` returns once the servers `pg_upgrade` started have shut down,
and the original can then start again. As with a canceled start, a server that
hasn't written `postmaster.pid` within `ShutdownTimeout` is ended, and the new
cluster's `initdb` may finish first.

A fixture upgrades with its extension. `PostgresExtensionTest.UpgradeAsync`
publishes the extension for the new installation, stages it as a fixture of that
major would, and returns a fixture for the upgraded cluster. Dispose both
fixtures:

```csharp
await extension.Cluster.StopAsync(cancellationToken: context.CancellationToken);
await using PostgresExtensionTest upgraded = await extension.UpgradeAsync(
    new PostgresTestUpgradeOptions { PostgresMajor = 18 }, context.CancellationToken);
```

## Fill the write-ahead log's disk

`WalDirectoryBase` keeps each cluster's write-ahead log in its own directory
beneath that base, which `initdb --waldir` creates and `pg_wal` links to. The
link is a symbolic link on Unix and a junction on Windows, and disposal removes
it, the log and the data directory. `PostgresTestVolume` supplies a small file
system for the base, so a test can fill the log's disk without touching the
data directory's:

```csharp
await using PostgresTestVolume volume = await PostgresTestVolume.CreateAsync(
    64 * 1024 * 1024, context.CancellationToken);
await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
{
    Installation = installation,
    WalDirectoryBase = volume.Path,
}, context.CancellationToken);
```

On macOS the volume is a disk image that `hdiutil` attaches, which needs no
administrator. On Linux it is a `tmpfs` mounted through `sudo -n`, and on
Windows a virtual disk, which needs an elevated process. Where the test can't
create one, set `ANKUS_TEST_VOLUMES` to a directory whose subdirectories are
each a small mounted file system, with mode 1777 on Linux and Modify access for
each test account on Windows. A volume is leased to one test at a time through a
lock file beside it, across processes, and is emptied when the lease begins and
ends. Use a file system that doesn't compress, such as ext4 or NTFS, because
PostgreSQL fills new log segments with zeros.

Once the log's disk is full, the next write that needs a new segment fails with
a `PANIC`, and crash recovery can't finish, so the server exits. A restart fails
until space returns, and then recovers the committed transactions.

Clusters started from a backup or copy, standbys and upgraded clusters keep
their own logs beneath the same base. A copy of a stopped cluster holds the log
in its own `pg_wal`, and a cluster started from it moves the log to its own
directory.

## Checkpoint and revert a server

On Linux, `CheckpointAsync` saves a running server's processes and memory with
[CRIU](https://criu.org), along with a copy of the data directory and write-ahead
log from the same moment. `RevertAsync` brings all of it back, under the same
postmaster start, so a test can return to a known state without restarting the
server:

```csharp
await using PostgresTestCluster cluster = await PostgresTestCluster.StartAsync(new PostgresTestClusterOptions
{
    Installation = installation,
    Checkpointable = true,
}, context.CancellationToken);
await using PostgresTestProcessCheckpoint checkpoint = await cluster.CheckpointAsync(context.CancellationToken);
// Changes made here, including the WAL they write, are gone after the revert.
await cluster.RevertAsync(checkpoint, context.CancellationToken);
```

`Checkpointable` starts the server in an IPC namespace of its own, because CRIU
saves System V shared memory only from such a namespace, and it sets
`dynamic_shared_memory_type = sysv` so that the checkpoint holds dynamic shared
memory as well. CRIU and `unshare` run as root through `sudo -n`, so the test
account needs passwordless `sudo`. The server itself still runs as its own
account, or as `RunAs`. macOS and Windows throw `PlatformNotSupportedException`.

Connections stay open across a checkpoint and are closed by a revert, so open a
new one afterward. A revert kills the running server's processes, which takes
their shared memory with their namespace, and a stopped cluster can be reverted
as well. A checkpoint can be reverted to more than once, and disposing it
deletes it. The data directory can't hold links other than `pg_wal`, such as a
tablespace's.

A checkpoint takes up to `ShutdownTimeout` and a revert up to `StartupTimeout`.
Stopping CRIU partway would leave the server's processes frozen or half
restored, so once either is canceled or runs out of time, CRIU may finish within
another `ShutdownTimeout` before it's killed. A canceled checkpoint leaves the
server running and deletes its files. A revert canceled before it kills the
server leaves the server as it was, and one canceled later leaves the cluster
stopped with the checkpoint's files, which `StartAsync` recovers as after a
crash.

## Failures and cleanup

Unhandled managed exceptions become PostgreSQL errors. The generated recovery
test uses a savepoint to recover from an expected error and verifies the next
query on the same connection.

Build logs and PostgreSQL logs remain under the extension project's
`bin/ankus-test-logs/` for seven days after their last write; a later run
removes them and leaves any other files in the directory. A failed test's exception carries its session's log
lines and, when its backend died, the server's report about that process. The
cluster and temporary published library are removed on disposal. A failed build or extension load fails initialization and cleans up
the resources it created.

While a test runs, INFO, NOTICE and WARNING messages from the test's own session
that contain `TMSG: ` go to the test's output as they arrive. Use
`PgLog.Info("TMSG: ...")` to trace a backend test; other messages stay in the
server log. pgrx scans the server log instead, so it also echoes LOG-level
messages and messages from other processes.

On Windows, the fixture also collects its server's Windows Event Log messages.
Older PostgreSQL versions use that destination when the test host runs as a
service. The test account needs read access to the Application event log;
each cluster's diagnostics remain separate and are retained in its server log.
Call `ReadServerLog()` to refresh that file while a Windows cluster is running.
Disposing the cluster also collects its shutdown messages.

Test clusters run with `fsync = off`, as PostgreSQL's own test clusters do.
PostgreSQL crash recovery still works, because the operating system keeps the
written WAL; only durability across an operating system crash is given up. Add
`fsync = on` to `PostgreSqlConfiguration` to test behavior that depends on it.

The server log records statements that take longer than a second, without their
parameter values. PostgreSQL formats parameters as text for that log line, and a
value whose text form fails, such as an interval with more than 2^31 hours on
PostgreSQL 13, would otherwise turn the statement into an error.

Set `UseValgrind` on the fixture or cluster options, or run `ankus test
--valgrind`, to run the server under Valgrind's Memcheck on Linux or macOS.

Test clusters create the superuser `postgres`, as `ankus start` does, so one
connection string works against either. Set `UserName` on the cluster options
for another name.

Like pgrx's, test clusters log messages at `info` and statements that take over a
second, and use a C collation with UTF-8 encoding. Unlike pgrx, they do not log
every statement; add `log_statement = 'all'` to `PostgreSqlConfiguration` when a
failure report should list each statement. Settings you supply follow the
defaults, so they win.

`PostgresTestClusterOptions.StartupTimeout` bounds initialization, server start and
creation of the test database together. Extension fixtures use the 180-second
default, which matches PostgreSQL's own TAP test timeout, so a busy shared disk
does not fail an otherwise healthy startup; Valgrind adds another minute. A
startup that runs out of time fails with `InvalidOperationException`, whose
message gives the server log's path and text. `OperationCanceledException`
means your own token was canceled.

If another process takes an automatically selected TCP port during startup, the fixture
retries with a new isolated cluster and port. It allows up to three attempts
within the original startup timeout, retaining each failed attempt's log and
removing its data and sockets. Configuration errors and other startup failures
are reported immediately; cancellation stops further attempts.

On Windows, PostgreSQL starts each server process by reading `pg_control` again,
and a process that starts while another one rewrites the file can read a partial
copy and exit with `incorrect checksum in control file`. A startup that ends that
way is retried with a new cluster under the same three-attempt limit. A
connection the fixture opens is retried up to twice more when its backend exited
that way; other connection failures are reported at once.

PostgreSQL 18 and later use a per-cluster extension search path. For earlier versions,
the fixture makes and removes an isolated copy of the installation.
