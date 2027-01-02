---
title: Roles and privileges
description: Check what a given role may do on a table, column or configuration parameter, and whether row-level security applies to it, with PostgreSQL's own checks.
---

PostgreSQL checks each statement's privileges for the current user. `PgRole`
asks the same questions for any role, which an extension needs when the role
that matters is another one: the caller of a `SECURITY DEFINER` function, or
the remote role a background worker applies changes for. Each check calls the
function PostgreSQL uses itself, such as `pg_class_aclcheck` or
`check_enable_rls`, so grants, inheritance, `PUBLIC`, superusers and predefined
roles count as they do for a query.

pgrx has no equivalent. A pgrx extension calls those `pg_sys` functions itself
and guards each one against the error a missing role or table raises.

## Finding roles

A `PgRole` is a role's OID:

```csharp
PgRole session = PgRole.SessionUser;
PgRole current = PgRole.CurrentUser;
PgRole? spoke = PgRole.Find("spoke_east");
string name = session.Name;
bool superuser = session.IsSuperuser;
```

`SessionUser` and `CurrentUser` match SQL's `session_user` and `current_user`.
The session user is the role that connected, or the one `SET SESSION
AUTHORIZATION` chose. `SET ROLE` changes only the current user, and so does a
`SECURITY DEFINER` function, whose current user is its owner while it runs.

`Find` takes the exact name stored in `pg_authid`, without the case folding and
truncation that SQL identifiers get, and returns null when no role has it.
`Find(uint)` returns null for an OID no role has. A `PgRole` holds no reference
to its role, so a role dropped after it was found raises `42704` when checked.

## Checking the caller of a SECURITY DEFINER function

Ankus APIs that write tables, such as [`PgRelationWriter`](/applying-changes/),
check the current user, which inside a `SECURITY DEFINER` function is its
owner. To act only within the caller's rights, check the session user first:

```csharp
[PgFunction(SecurityDefiner = true)]
public static void Upload(uint relationOid, byte[] changes)
{
    PgRole caller = PgRole.SessionUser;
    if (!caller.HasTablePrivilege(relationOid, PgTablePrivilege.Insert) ||
        caller.IsRowLevelSecurityActive(relationOid))
    {
        throw new PgException(PgSqlStates.InsufficientPrivilege, "permission denied to upload rows");
    }

    // Write the rows with the owner's privileges.
}
```

PostgreSQL refuses `SET ROLE` inside a `SECURITY DEFINER` function, so the
session user stays the same until the function returns. A caller that ran
`SET ROLE` before the call is still checked as its session user.

## Membership

```csharp
bool member = spoke.IsMemberOf(group);
bool inherits = spoke.HasPrivilegesOf(group);
bool canSet = spoke.CanSetRole(group);
```

`IsMemberOf` follows every grant, directly or through other roles, as
`pg_has_role(..., 'MEMBER')` does. `HasPrivilegesOf` follows only grants that
pass on privileges, as `pg_has_role(..., 'USAGE')` does, and is what decides
the privileges a role holds. Before PostgreSQL 16, a member inherits through
every grant unless it was created `NOINHERIT`. From PostgreSQL 16, each grant
has its own `INHERIT` option, which defaults to that attribute.

`CanSetRole` reports whether the role may `SET ROLE` to the other. PostgreSQL 16
added a `SET` option to each grant; earlier versions let every member set the
role, so there it matches `IsMemberOf`. A superuser is a member of every role,
and a role is a member of itself.

## Table and column privileges

```csharp
bool insert = spoke.HasTablePrivilege(relationOid, PgTablePrivilege.Insert);
bool update = spoke.HasColumnPrivilege(relationOid, "price", PgColumnPrivilege.Update);
bool select = spoke.HasColumnPrivilege(relationOid, ordinal: 2, PgColumnPrivilege.Select);
```

`HasTablePrivilege` answers as `has_table_privilege` does. The role holds a
privilege as the table's owner, through a grant to it, to `PUBLIC` or to a role
whose privileges it has, as a superuser, or through a predefined role such as
`pg_read_all_data` or `pg_write_all_data`. Only superusers may change system
catalogs. `PgTablePrivilege.Maintain` needs PostgreSQL 17 or later and raises
`0A000` on earlier servers.

`HasColumnPrivilege` answers as `has_column_privilege` does: the role needs the
privilege on that column or on the whole table. An `UPDATE` needs it for each
column it assigns and an `INSERT` for each column it gives a value, so an apply
worker checks the columns a change sets. The ordinal is zero-based, as in
[`PgTupleDescriptor`](/composites/), and names may be system columns such as
`ctid`. A column privilege does not grant the table privilege.

## Parameter privileges

```csharp
bool set = spoke.HasParameterPrivilege("my_extension.skip_checks", PgParameterPrivilege.Set);
bool alter = spoke.HasParameterPrivilege("work_mem", PgParameterPrivilege.AlterSystem);
```

`HasParameterPrivilege` answers as `has_parameter_privilege` does, with
`pg_parameter_aclcheck`. PostgreSQL 15 added `GRANT SET ON PARAMETER` and
`GRANT ALTER SYSTEM ON PARAMETER`; earlier servers raise `0A000`. The role holds
a privilege through a grant to it, to `PUBLIC` or to a role whose privileges it
has, or as a superuser. The name is matched in any case and need not belong to a
defined parameter. Other roles hold only what was granted, so `Set` is false on
`work_mem` even though any user may set it. PostgreSQL checks `Set` when a role
that is not a superuser sets a `superuser` context parameter, with `SET` or as a
startup option.

A [`ClientAuthentication_hook`](/raw-values/#managed-native-callbacks-and-hooks)
cannot check a parameter privilege for a role that is not a superuser, because
the process has not selected a database yet (see [Errors](#errors-and-cost)).
PostgreSQL makes the check itself later. To let only granted roles change what
the hook does through a startup option, give the parameter the `SuperuserSet`
context and have the hook read the option from the `Port`. PostgreSQL applies
startup options after it selects the database and ends the login of a role that
lacks `SET` on the parameter with `42501`. Before PostgreSQL 15 only superusers
may set it:

```csharp
[PgGucBool("my_extension.skip_hold", false, "Skip the login hold",
    Context = PgGucContext.SuperuserSet)]
public static partial bool SkipHold { get; }
```

## Row-level security

`IsRowLevelSecurityActive` reports whether a table's policies apply to the role,
as `row_security_active` does for the current user. They apply when the table
has row-level security enabled, unless the role is a superuser, has
`BYPASSRLS`, or owns the table and the table is not set to
`FORCE ROW LEVEL SECURITY`. `BYPASSRLS` belongs to the role itself and does not
pass through membership, but a member with the owner's privileges counts as the
owner. The answer does not depend on the `row_security` setting.

## Errors and cost

A role, relation or column that does not exist raises a `PgException` from
managed code with `42704`, `42P01` or `42703`, and the extension can catch it and
continue in the same call. A dropped column counts as missing. Everything
except `SessionUser` and `CurrentUser` reads the catalogs and needs a
transaction, raising `25000` without one, as in a commit callback. A background
worker has no user until it connects to a database, so `SessionUser` and
`CurrentUser` raise `55000` before then.

Relation checks read a database's catalogs, and so do parameter checks for a
role that is not a superuser, so they raise `55000` in a process that has not
selected a database. That includes a worker connected without one and a
[`ClientAuthentication_hook`](/raw-values/#managed-native-callbacks-and-hooks),
which PostgreSQL runs inside a transaction before it selects the database. There
a hook can still find the role, read `Name` and `IsSuperuser`, and check
membership, which use catalogs every database shares.

The checks read PostgreSQL's catalog caches and start no subtransaction, so
they are cheap enough to make for every change an apply worker writes. They
take no locks, so another session can revoke a privilege or drop a role right
after a check returns.
