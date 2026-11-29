# Migration fragments

This extension ports pgrx's `migration_fragments` example. Version 1.1.0 is the
latest release, and its upgrade script is in `sql/`. Three changes have merged
since then, each with a fragment in `sql/unreleased/`. Fragment 98 is the oldest,
but it indexes a table that fragment 102 creates, so it declares
`-- depends-on: 102`.

Every object appears twice: in `Greetings.cs`, which `CREATE EXTENSION` installs
from, and as SQL under `sql/`, which `ALTER EXTENSION ... UPDATE` runs.

```console
ankus migrate info
ankus migrate check --deny-mixed-objects
ankus install
```

`ankus install` assembles the fragments into a temporary 1.1.1 upgrade, and a
database on the 1.1.0 release reaches it with
`ALTER EXTENSION ankus_migration_fragments UPDATE`. The installed 1.1.0 schema is
generated from today's code, so `MigrationFragmentsExampleTests` first removes
`shout` and `greeting_log` from a 1.1.0 database to stand in for that release,
then checks that the update ends with the objects a new installation has.

At release, `ankus migrate assemble` writes
`sql/ankus_migration_fragments--1.1.0--1.1.1.sql` and deletes the fragments.

| pgrx | Ankus |
| --- | --- |
| `unreleased-sql-dir` in `[package.metadata.pgrx]` | `AnkusUnreleasedSqlDirectory` in the project |
| `cargo pgrx migrate info`, `check`, `assemble` | `ankus migrate info`, `check`, `assemble` |
| `extension_sql!` | `[PgSql]` |
| `cargo pgrx test` at the temporary version | An `Ankus.Testing` fixture at the temporary version |
