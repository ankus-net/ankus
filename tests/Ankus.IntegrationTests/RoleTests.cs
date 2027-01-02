using System.Globalization;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Finds roles and checks their membership and privileges through <c>PgRole</c>, and compares each answer with
/// PostgreSQL's own <c>pg_has_role</c>, <c>has_table_privilege</c>, <c>has_column_privilege</c>,
/// <c>has_parameter_privilege</c> and <c>row_security_active</c>. Roles are created inside each test's transaction,
/// which rolls back.
/// </summary>
/// <param name="context">The current cancellation and diagnostic context.</param>
[TestClass]
public sealed class RoleTests(TestContext context)
{
    private const string Recovered = "|42";
    private static readonly string[] s_roleChecks = ["member", "privileges", "set"];
    private static readonly string[] s_relationChecks = ["table", "column", "ordinal", "security", "maintain"];

    /// <summary>
    /// Roles are found by their exact name or OID, and report their name and whether they are superusers.
    /// </summary>
    [TestMethod]
    public async Task FindsRolesByNameAndOid()
        => await RunAsync(async (connection, prefix, token) =>
        {
            string unicode = prefix + "_Rôle_é🐘";
            string longest = prefix + new string('x', 63 - prefix.Length);
            await ExecuteAsync(connection, $"""
                CREATE ROLE {prefix}_plain;
                CREATE ROLE "{unicode}";
                CREATE ROLE {longest};
                CREATE ROLE {prefix}_dropped;
                """, token);
            uint plain = await RoleAsync(connection, prefix + "_plain", token);
            uint named = await RoleAsync(connection, unicode, token);
            uint truncated = await RoleAsync(connection, longest, token);
            uint dropped = await RoleAsync(connection, prefix + "_dropped", token);
            uint superuser = await ScalarAsync<uint>(connection, "SELECT oid FROM pg_roles WHERE rolname = current_user", token);
            string superuserName = await ScalarAsync<string>(connection, "SELECT current_user::text", token);
            await ExecuteAsync(connection, $"DROP ROLE {prefix}_dropped", token);

            Assert.AreEqual(plain, await ScalarAsync<uint>(connection, $"SELECT role_check.find('{prefix}_plain')", token));
            Assert.AreEqual(named, await ScalarAsync<uint>(connection, $"SELECT role_check.find('{unicode}')", token));
            Assert.AreEqual(truncated, await ScalarAsync<uint>(connection, $"SELECT role_check.find('{longest}')", token));
            // Names are matched exactly, without the case folding and truncation that SQL identifiers get.
            foreach (string missing in new[] { prefix.ToUpperInvariant() + "_PLAIN", prefix + "_rôle_é🐘", longest + "x", prefix + "_dropped", "" })
            {
                Assert.IsTrue(await ScalarAsync<bool>(connection, $"SELECT role_check.find('{missing}') IS NULL", token), missing);
            }

            Assert.AreEqual(named, await ScalarAsync<uint>(connection, $"SELECT role_check.find_oid({named})", token));
            foreach (uint missing in new[] { 0U, dropped, uint.MaxValue })
            {
                Assert.IsTrue(await ScalarAsync<bool>(connection, $"SELECT role_check.find_oid({missing}) IS NULL", token));
            }

            Assert.AreEqual(unicode + "|False", await ScalarAsync<string>(connection, $"SELECT role_check.describe({named})", token));
            Assert.AreEqual(superuserName + "|True", await ScalarAsync<string>(connection, $"SELECT role_check.describe({superuser})", token));
            Assert.AreEqual(superuserName + "|" + superuserName, await ScalarAsync<string>(connection, "SELECT role_check.users()", token));
        });

    /// <summary>
    /// Membership follows every grant, while privileges pass only through memberships that inherit, through any number
    /// of roles, and <c>SET ROLE</c> follows each grant's <c>SET</c> option from PostgreSQL 16. Each answer matches
    /// <c>pg_has_role</c>, and table privileges reach members the same way.
    /// </summary>
    [TestMethod]
    public async Task MembershipFollowsInheritance()
        => await RunAsync(async (connection, prefix, token) =>
        {
            int version = await VersionAsync(connection, token);
            await ExecuteAsync(connection, $"""
                CREATE ROLE {prefix}_group;
                CREATE ROLE {prefix}_inherit INHERIT;
                CREATE ROLE {prefix}_noinherit NOINHERIT;
                CREATE ROLE {prefix}_middle NOINHERIT;
                CREATE ROLE {prefix}_top;
                CREATE ROLE {prefix}_passing;
                CREATE ROLE {prefix}_through;
                CREATE ROLE {prefix}_unrelated;
                GRANT {prefix}_group TO {prefix}_inherit, {prefix}_noinherit, {prefix}_middle, {prefix}_passing;
                GRANT {prefix}_middle TO {prefix}_top;
                GRANT {prefix}_passing TO {prefix}_through;
                CREATE TABLE tests.{prefix}_table(id integer);
                GRANT DELETE ON tests.{prefix}_table TO {prefix}_group;
                """, token);
            List<(string Member, string Role, string Expected)> cases =
            [
                (prefix + "_group", prefix + "_group", "True|True|True"),
                (prefix + "_inherit", prefix + "_group", "True|True|True"),
                (prefix + "_noinherit", prefix + "_group", "True|False|True"),
                (prefix + "_top", prefix + "_middle", "True|True|True"),
                (prefix + "_top", prefix + "_group", "True|False|True"),
                (prefix + "_through", prefix + "_group", "True|True|True"),
                (prefix + "_group", prefix + "_inherit", "False|False|False"),
                (prefix + "_unrelated", prefix + "_group", "False|False|False"),
            ];
            if (version >= 160000)
            {
                // PostgreSQL 16 gives each grant its own INHERIT and SET options.
                await ExecuteAsync(connection, $"""
                    CREATE ROLE {prefix}_uninherited INHERIT;
                    CREATE ROLE {prefix}_inherited NOINHERIT;
                    CREATE ROLE {prefix}_unset;
                    GRANT {prefix}_group TO {prefix}_uninherited WITH INHERIT FALSE;
                    GRANT {prefix}_group TO {prefix}_inherited WITH INHERIT TRUE;
                    GRANT {prefix}_group TO {prefix}_unset WITH SET FALSE;
                    """, token);
                cases.Add((prefix + "_uninherited", prefix + "_group", "True|False|True"));
                cases.Add((prefix + "_inherited", prefix + "_group", "True|True|True"));
                cases.Add((prefix + "_unset", prefix + "_group", "True|True|False"));
            }

            string setPrivilege = version >= 160000 ? "SET" : "MEMBER";
            string superuser = await ScalarAsync<string>(connection, "SELECT current_user::text", token);
            cases.Add((superuser, prefix + "_group", "True|True|True"));
            foreach ((string member, string role, string expected) in cases)
            {
                string answers = await ScalarAsync<string>(connection, $"""
                    SELECT initcap(role_check.is_member(m.oid, r.oid)::text) || '|' ||
                           initcap(role_check.has_privileges_of(m.oid, r.oid)::text) || '|' ||
                           initcap(role_check.can_set_role(m.oid, r.oid)::text) || '/' ||
                           initcap(pg_has_role(m.oid, r.oid, 'MEMBER')::text) || '|' ||
                           initcap(pg_has_role(m.oid, r.oid, 'USAGE')::text) || '|' ||
                           initcap(pg_has_role(m.oid, r.oid, '{setPrivilege}')::text)
                    FROM pg_roles AS m, pg_roles AS r
                    WHERE m.rolname = '{member}' AND r.rolname = '{role}'
                    """, token);
                Assert.AreEqual(expected + "/" + expected, answers, $"{member} in {role}");
            }

            Assert.AreEqual("", await MismatchesAsync(connection, $"""
                SELECT coalesce(string_agg(r.rolname, ', ' ORDER BY r.rolname), '')
                FROM pg_roles AS r
                WHERE r.rolname LIKE '{prefix}%'
                  AND role_check.table_privilege(r.oid, 'tests.{prefix}_table'::regclass::oid, 'DELETE')
                      <> has_table_privilege(r.oid, 'tests.{prefix}_table'::regclass::oid, 'DELETE')
                """, token));
            foreach ((string role, bool expected) in new[]
            {
                (prefix + "_inherit", true), (prefix + "_noinherit", false), (prefix + "_top", false), (prefix + "_through", true),
                (prefix + "_unrelated", false), (superuser, true),
            })
            {
                Assert.AreEqual(expected, await TableAsync(connection, role, $"tests.{prefix}_table", "DELETE", token), role);
            }
        });

    /// <summary>
    /// Table privileges match <c>has_table_privilege</c> for owners, grantees, <c>PUBLIC</c>, members, superusers and
    /// the predefined roles that grant them, on tables, views, sequences and system catalogs, and follow revokes.
    /// </summary>
    [TestMethod]
    public async Task TablePrivilegesMatchPostgres()
        => await RunAsync(async (connection, prefix, token) =>
        {
            int version = await VersionAsync(connection, token);
            string table = $"tests.{prefix}_table";
            string view = $"tests.{prefix}_view";
            string sequence = $"tests.{prefix}_sequence";
            await ExecuteAsync(connection, $"""
                CREATE ROLE {prefix}_owner;
                CREATE ROLE {prefix}_spoke;
                CREATE ROLE {prefix}_group;
                CREATE ROLE {prefix}_member;
                CREATE ROLE {prefix}_unrelated;
                CREATE ROLE {prefix}_reader;
                CREATE ROLE {prefix}_writer;
                CREATE ROLE {prefix}_maintainer;
                GRANT {prefix}_group TO {prefix}_member;
                CREATE TABLE {table}(id integer PRIMARY KEY, name text);
                CREATE VIEW {view} AS SELECT id FROM {table};
                CREATE SEQUENCE {sequence};
                ALTER TABLE {table} OWNER TO {prefix}_owner;
                ALTER VIEW {view} OWNER TO {prefix}_owner;
                ALTER SEQUENCE {sequence} OWNER TO {prefix}_owner;
                GRANT SELECT, INSERT, UPDATE ON {table} TO {prefix}_spoke;
                REVOKE INSERT ON {table} FROM {prefix}_spoke;
                GRANT TRIGGER ON {table} TO {prefix}_group;
                GRANT REFERENCES ON {table} TO PUBLIC;
                GRANT SELECT ON {view} TO {prefix}_spoke;
                GRANT USAGE ON SEQUENCE {sequence} TO {prefix}_spoke;
                """, token);
            List<string> privileges = ["SELECT", "INSERT", "UPDATE", "DELETE", "TRUNCATE", "REFERENCES", "TRIGGER"];
            if (version >= 140000)
            {
                await ExecuteAsync(connection, $"GRANT pg_read_all_data TO {prefix}_reader; GRANT pg_write_all_data TO {prefix}_writer", token);
            }

            if (version >= 170000)
            {
                await ExecuteAsync(connection, $"GRANT MAINTAIN ON {table} TO {prefix}_maintainer", token);
                privileges.Add("MAINTAIN");
            }

            string list = string.Join(", ", privileges.Select(static privilege => $"'{privilege}'"));
            Assert.AreEqual("", await MismatchesAsync(connection, $"""
                SELECT coalesce(string_agg(r.rolname || ' ' || c.relation::regclass::text || ' ' || p, ', '), '')
                FROM pg_roles AS r,
                     (VALUES ('{table}'::regclass::oid), ('{view}'::regclass::oid), ('{sequence}'::regclass::oid),
                             ('pg_catalog.pg_class'::regclass::oid)) AS c(relation),
                     unnest(ARRAY[{list}]) AS p
                WHERE (r.rolname LIKE '{prefix}%' OR r.rolname = current_user)
                  AND role_check.table_privilege(r.oid, c.relation, p) <> has_table_privilege(r.oid, c.relation, p)
                """, token));

            string superuser = await ScalarAsync<string>(connection, "SELECT current_user::text", token);
            List<(string Role, string Relation, string Privilege, bool Expected)> expectations =
            [
                (prefix + "_spoke", table, "SELECT", true),
                (prefix + "_spoke", table, "INSERT", false),
                (prefix + "_spoke", table, "UPDATE", true),
                (prefix + "_spoke", table, "DELETE", false),
                (prefix + "_spoke", view, "SELECT", true),
                (prefix + "_spoke", sequence, "SELECT", false),
                (prefix + "_owner", table, "TRUNCATE", true),
                (prefix + "_owner", sequence, "UPDATE", true),
                (prefix + "_member", table, "TRIGGER", true),
                (prefix + "_member", table, "SELECT", false),
                (prefix + "_unrelated", table, "REFERENCES", true),
                (prefix + "_unrelated", table, "SELECT", false),
                (prefix + "_spoke", "pg_catalog.pg_class", "SELECT", true),
                (prefix + "_spoke", "pg_catalog.pg_class", "INSERT", false),
                (superuser, table, "DELETE", true),
                (superuser, "pg_catalog.pg_class", "INSERT", true),
                (prefix + "_reader", table, "SELECT", version >= 140000),
                (prefix + "_reader", table, "INSERT", false),
                (prefix + "_writer", table, "UPDATE", version >= 140000),
                (prefix + "_writer", table, "TRUNCATE", false),
            ];
            if (version >= 170000)
            {
                expectations.Add((prefix + "_maintainer", table, "MAINTAIN", true));
                expectations.Add((prefix + "_spoke", table, "MAINTAIN", false));
                expectations.Add((prefix + "_owner", table, "MAINTAIN", true));
            }
            else
            {
                uint spoke = await RoleAsync(connection, prefix + "_spoke", token);
                Assert.AreEqual("0A000:the MAINTAIN privilege needs PostgreSQL 17 or later" + Recovered,
                    await AttemptAsync(connection, "maintain", spoke, $"'{table}'::regclass::oid", token));
            }

            foreach ((string role, string relation, string privilege, bool expected) in expectations)
            {
                Assert.AreEqual(expected, await TableAsync(connection, role, relation, privilege, token), $"{role} {relation} {privilege}");
            }
        });

    /// <summary>
    /// Parameter privileges match <c>has_parameter_privilege</c> for grantees, members that inherit and those that do
    /// not, <c>PUBLIC</c> and superusers, in any case and for parameters nobody defined. PostgreSQL 13 and 14 have no
    /// parameter privileges.
    /// </summary>
    [TestMethod]
    public async Task ParameterPrivilegesMatchPostgres()
        => await RunAsync(async (connection, prefix, token) =>
        {
            int version = await VersionAsync(connection, token);
            await ExecuteAsync(connection, $"""
                CREATE ROLE {prefix}_group;
                CREATE ROLE {prefix}_inherit INHERIT;
                CREATE ROLE {prefix}_noinherit NOINHERIT;
                CREATE ROLE {prefix}_unrelated;
                GRANT {prefix}_group TO {prefix}_inherit;
                GRANT {prefix}_group TO {prefix}_noinherit;
                """, token);
            uint group = await RoleAsync(connection, prefix + "_group", token);
            if (version < 150000)
            {
                Assert.AreEqual("0A000:parameter privileges need PostgreSQL 15 or later" + Recovered,
                    await AttemptAsync(connection, "parameter", group, "0", token));
                await ExpectErrorAsync(connection, $"SELECT role_check.parameter_privilege({group}, 'work_mem', 'SET')", "0A000",
                    "parameter privileges need PostgreSQL 15 or later", token);
                return;
            }

            await ExecuteAsync(connection, $"""
                GRANT SET ON PARAMETER {prefix}.setting TO {prefix}_group;
                GRANT ALTER SYSTEM ON PARAMETER work_mem TO {prefix}_group;
                GRANT SET ON PARAMETER {prefix}.open TO PUBLIC;
                """, token);
            string[] parameters = [$"{prefix}.setting", $"{prefix.ToUpperInvariant()}.Setting", "work_mem", "WORK_MEM", $"{prefix}.open",
                $"{prefix}.undefined"];
            string list = string.Join(", ", parameters.Select(static parameter => $"'{parameter}'"));
            Assert.AreEqual("", await MismatchesAsync(connection, $"""
                SELECT coalesce(string_agg(r.rolname || ' ' || n || ' ' || p, ', '), '')
                FROM pg_roles AS r, unnest(ARRAY[{list}]) AS n, unnest(ARRAY['SET', 'ALTER SYSTEM']) AS p
                WHERE (r.rolname LIKE '{prefix}%' OR r.rolname = current_user)
                  AND role_check.parameter_privilege(r.oid, n, p) <> has_parameter_privilege(r.oid, n, p)
                """, token));

            string superuser = await ScalarAsync<string>(connection, "SELECT current_user::text", token);
            (string Role, string Parameter, string Privilege, bool Expected)[] expectations =
            [
                (prefix + "_group", $"{prefix}.setting", "SET", true),
                (prefix + "_group", $"{prefix.ToUpperInvariant()}.SETTING", "SET", true),
                (prefix + "_group", $"{prefix}.setting", "ALTER SYSTEM", false),
                (prefix + "_group", "work_mem", "ALTER SYSTEM", true),
                (prefix + "_group", "work_mem", "SET", false),
                (prefix + "_inherit", $"{prefix}.setting", "SET", true),
                (prefix + "_inherit", "work_mem", "ALTER SYSTEM", true),
                (prefix + "_noinherit", $"{prefix}.setting", "SET", false),
                (prefix + "_noinherit", "work_mem", "ALTER SYSTEM", false),
                (prefix + "_unrelated", $"{prefix}.setting", "SET", false),
                (prefix + "_unrelated", $"{prefix}.open", "SET", true),
                (prefix + "_unrelated", $"{prefix}.open", "ALTER SYSTEM", false),
                (prefix + "_unrelated", $"{prefix}.undefined", "SET", false),
                (superuser, $"{prefix}.undefined", "SET", true),
                (superuser, "work_mem", "ALTER SYSTEM", true),
            ];
            foreach ((string role, string parameter, string privilege, bool expected) in expectations)
            {
                Assert.AreEqual(expected, await ScalarAsync<bool>(connection,
                    $"SELECT role_check.parameter_privilege(oid, '{parameter}', '{privilege}') FROM pg_roles WHERE rolname = '{role}'", token),
                    $"{role} {parameter} {privilege}");
            }

            await ExecuteAsync(connection, $"REVOKE SET ON PARAMETER {prefix}.setting FROM {prefix}_group", token);
            Assert.IsFalse(await ScalarAsync<bool>(connection, $"SELECT role_check.parameter_privilege({group}, '{prefix}.setting', 'SET')", token));
            Assert.AreEqual("False" + Recovered, await AttemptAsync(connection, "parameter", group, "0", token));
        });

    /// <summary>
    /// Column privileges match <c>has_column_privilege</c> by name and by ordinal, from column grants, table grants and
    /// inherited grants, including system columns, and a missing or dropped column raises an error.
    /// </summary>
    [TestMethod]
    public async Task ColumnPrivilegesMatchPostgres()
        => await RunAsync(async (connection, prefix, token) =>
        {
            string table = $"tests.{prefix}_table";
            await ExecuteAsync(connection, $"""
                CREATE ROLE {prefix}_owner;
                CREATE ROLE {prefix}_spoke;
                CREATE ROLE {prefix}_group;
                CREATE ROLE {prefix}_member;
                CREATE ROLE {prefix}_noinherit NOINHERIT;
                CREATE ROLE {prefix}_unrelated;
                GRANT {prefix}_group TO {prefix}_member, {prefix}_noinherit;
                CREATE TABLE {table}(id integer, gone integer, name text, note text);
                ALTER TABLE {table} DROP COLUMN gone;
                ALTER TABLE {table} OWNER TO {prefix}_owner;
                GRANT UPDATE (name), INSERT (id, name), SELECT (note) ON {table} TO {prefix}_spoke;
                GRANT REFERENCES ON {table} TO {prefix}_spoke;
                GRANT SELECT (id) ON {table} TO {prefix}_group;
                """, token);
            const string Privileges = "'SELECT', 'INSERT', 'UPDATE', 'REFERENCES'";
            Assert.AreEqual("", await MismatchesAsync(connection, $"""
                SELECT coalesce(string_agg(r.rolname || ' ' || c || ' ' || p, ', '), '')
                FROM pg_roles AS r, unnest(ARRAY['id', 'name', 'note', 'ctid', 'xmin']) AS c, unnest(ARRAY[{Privileges}]) AS p
                WHERE (r.rolname LIKE '{prefix}%' OR r.rolname = current_user)
                  AND role_check.column_privilege(r.oid, '{table}'::regclass::oid, c, p)
                      <> has_column_privilege(r.oid, '{table}'::regclass::oid, c, p)
                """, token));
            Assert.AreEqual("", await MismatchesAsync(connection, $"""
                SELECT coalesce(string_agg(r.rolname || ' ' || a.attname || ' ' || p, ', '), '')
                FROM pg_roles AS r, pg_attribute AS a, unnest(ARRAY[{Privileges}]) AS p
                WHERE (r.rolname LIKE '{prefix}%' OR r.rolname = current_user)
                  AND a.attrelid = '{table}'::regclass AND a.attnum > 0 AND NOT a.attisdropped
                  AND role_check.column_ordinal_privilege(r.oid, a.attrelid, a.attnum - 1, p)
                      <> has_column_privilege(r.oid, a.attrelid, a.attnum, p)
                """, token));

            foreach ((string role, string column, string privilege, bool expected) in new[]
            {
                (prefix + "_spoke", "name", "UPDATE", true),
                (prefix + "_spoke", "id", "UPDATE", false),
                (prefix + "_spoke", "id", "INSERT", true),
                (prefix + "_spoke", "note", "INSERT", false),
                (prefix + "_spoke", "note", "SELECT", true),
                (prefix + "_spoke", "id", "SELECT", false),
                (prefix + "_spoke", "note", "REFERENCES", true),
                (prefix + "_spoke", "ctid", "SELECT", false),
                (prefix + "_member", "id", "SELECT", true),
                (prefix + "_noinherit", "id", "SELECT", false),
                (prefix + "_unrelated", "name", "SELECT", false),
                (prefix + "_owner", "note", "UPDATE", true),
                (prefix + "_owner", "ctid", "SELECT", true),
            })
            {
                Assert.AreEqual(expected, await ScalarAsync<bool>(connection,
                    $"SELECT role_check.column_privilege(oid, '{table}'::regclass::oid, '{column}', '{privilege}') FROM pg_roles WHERE rolname = '{role}'",
                    token), $"{role} {column} {privilege}");
            }

            uint spoke = await RoleAsync(connection, prefix + "_spoke", token);
            uint relation = await ScalarAsync<uint>(connection, $"SELECT '{table}'::regclass::oid", token);
            Assert.IsTrue(await ScalarAsync<bool>(connection, $"SELECT role_check.column_ordinal_privilege({spoke}, {relation}, 2, 'UPDATE')", token));
            Assert.IsFalse(await ScalarAsync<bool>(connection, $"SELECT role_check.table_privilege({spoke}, {relation}, 'UPDATE')", token));
            await ExpectErrorAsync(connection, $"SELECT role_check.column_ordinal_privilege({spoke}, {relation}, 1, 'SELECT')", "42703",
                $"relation with OID {relation} has no column at ordinal 1", token);
            await ExpectErrorAsync(connection, $"SELECT role_check.column_privilege({spoke}, {relation}, 'Name', 'SELECT')", "42703",
                $"column \"Name\" of relation with OID {relation} does not exist", token);
            await ExpectErrorAsync(connection, $"SELECT role_check.column_privilege({spoke}, {relation}, '........pg.dropped.2........', 'SELECT')",
                "42703", $"column \"........pg.dropped.2........\" of relation with OID {relation} does not exist", token);
        });

    /// <summary>
    /// A <c>SECURITY DEFINER</c> function sees the role that called it as the session user and its owner as the current
    /// user, checks each one's privileges apart, and cannot change role. Outside it, <c>SET ROLE</c> and
    /// <c>SET SESSION AUTHORIZATION</c> change the users as <c>current_user</c> and <c>session_user</c> report them.
    /// </summary>
    [TestMethod]
    public async Task SecurityDefinerFunctionsSeeTheSessionUser()
        => await RunAsync(async (connection, prefix, token) =>
        {
            string table = $"tests.{prefix}_table";
            await ExecuteAsync(connection, $"""
                CREATE ROLE {prefix}_spoke NOINHERIT;
                CREATE ROLE {prefix}_owner;
                GRANT {prefix}_owner TO {prefix}_spoke;
                CREATE TABLE {table}(id integer);
                GRANT INSERT ON {table} TO {prefix}_owner;
                GRANT USAGE ON SCHEMA role_check TO {prefix}_spoke, {prefix}_owner;
                ALTER FUNCTION role_check.definer_users(oid) OWNER TO {prefix}_owner;
                """, token);
            uint relation = await ScalarAsync<uint>(connection, $"SELECT '{table}'::regclass::oid", token);
            string superuser = await ScalarAsync<string>(connection, "SELECT current_user::text", token);
            string definer = $"SELECT role_check.definer_users({relation})";
            Assert.AreEqual($"{superuser}|{prefix}_owner|True|True|42501|True", await ScalarAsync<string>(connection, definer, token));

            await ExecuteAsync(connection, $"SET LOCAL ROLE {prefix}_spoke", token);
            await AssertUsersAsync(connection, $"{superuser}|{prefix}_spoke", token);
            // SET ROLE before the call leaves the session user, so the function still sees the superuser.
            Assert.AreEqual($"{superuser}|{prefix}_owner|True|True|42501|True", await ScalarAsync<string>(connection, definer, token));
            await ExecuteAsync(connection, $"RESET ROLE; SET LOCAL SESSION AUTHORIZATION {prefix}_spoke", token);
            await AssertUsersAsync(connection, $"{prefix}_spoke|{prefix}_spoke", token);
            Assert.AreEqual($"{prefix}_spoke|{prefix}_owner|False|True|42501|True", await ScalarAsync<string>(connection, definer, token));
            await ExecuteAsync(connection, $"SET LOCAL ROLE {prefix}_owner", token);
            await AssertUsersAsync(connection, $"{prefix}_spoke|{prefix}_owner", token);
            Assert.AreEqual($"{prefix}_spoke|{prefix}_owner|False|True|42501|True", await ScalarAsync<string>(connection, definer, token));
        });

    /// <summary>
    /// Row-level security applies as <c>row_security_active</c> reports it for each role: to roles without
    /// <c>BYPASSRLS</c>, which membership does not pass on, and to the owner and its members only when forced, never to a
    /// superuser, and also with <c>row_security</c> off.
    /// </summary>
    [TestMethod]
    public async Task RowLevelSecurityMatchesPostgres()
        => await RunAsync(async (connection, prefix, token) =>
        {
            string table = $"tests.{prefix}_secured";
            string plain = $"tests.{prefix}_plain";
            await ExecuteAsync(connection, $"""
                CREATE ROLE {prefix}_owner;
                CREATE ROLE {prefix}_spoke;
                CREATE ROLE {prefix}_bypass BYPASSRLS;
                CREATE ROLE {prefix}_bypass_member;
                CREATE ROLE {prefix}_owner_member;
                GRANT {prefix}_bypass TO {prefix}_bypass_member;
                GRANT {prefix}_owner TO {prefix}_owner_member;
                CREATE TABLE {table}(id integer);
                CREATE TABLE {plain}(id integer);
                ALTER TABLE {table} OWNER TO {prefix}_owner;
                ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;
                CREATE POLICY visible ON {table} USING (id > 0);
                """, token);
            string superuser = await ScalarAsync<string>(connection, "SELECT current_user::text", token);
            string[] roles = [prefix + "_owner", prefix + "_spoke", prefix + "_bypass", prefix + "_bypass_member", prefix + "_owner_member", superuser];
            await AssertRowSecurityAsync(connection, roles, table, [false, true, false, true, false, false], token);
            await AssertRowSecurityAsync(connection, roles, plain, [false, false, false, false, false, false], token);
            await AssertRowSecurityAsync(connection, roles, "pg_catalog.pg_class", [false, false, false, false, false, false], token);
            await ExecuteAsync(connection, $"ALTER TABLE {table} FORCE ROW LEVEL SECURITY", token);
            await AssertRowSecurityAsync(connection, roles, table, [true, true, false, true, true, false], token);
            await ExecuteAsync(connection, "SET LOCAL row_security = off", token);
            await AssertRowSecurityAsync(connection, roles, table, [true, true, false, true, true, false], token);
        });

    /// <summary>
    /// A role, relation or column that does not exist, and a privilege the server lacks, raise errors that the caller
    /// can catch and keep using the backend in the same call, or that reach the client as ordinary errors.
    /// </summary>
    [TestMethod]
    public async Task MissingObjectsRaiseRecoverableErrors()
        => await RunAsync(async (connection, prefix, token) =>
        {
            int version = await VersionAsync(connection, token);
            await ExecuteAsync(connection, $"""
                CREATE ROLE {prefix}_spoke;
                CREATE ROLE {prefix}_dropped;
                CREATE TABLE tests.{prefix}_table(id integer);
                CREATE TABLE tests.{prefix}_dropped(id integer);
                """, token);
            uint spoke = await RoleAsync(connection, prefix + "_spoke", token);
            uint dropped = await RoleAsync(connection, prefix + "_dropped", token);
            uint table = await ScalarAsync<uint>(connection, $"SELECT 'tests.{prefix}_table'::regclass::oid", token);
            uint droppedTable = await ScalarAsync<uint>(connection, $"SELECT 'tests.{prefix}_dropped'::regclass::oid", token);
            await ExecuteAsync(connection, $"DROP ROLE {prefix}_dropped; DROP TABLE tests.{prefix}_dropped", token);

            string missingRole = $"42704:role with OID {dropped} does not exist" + Recovered;
            foreach ((string check, uint other) in new[]
            {
                ("name", 0U), ("superuser", 0U), ("member", spoke), ("privileges", spoke), ("set", spoke), ("table", table),
                ("column", table), ("ordinal", table), ("security", table), ("maintain", table), ("parameter", 0U),
            })
            {
                Assert.AreEqual(missingRole, await AttemptAsync(connection, check, dropped, other.ToString(CultureInfo.InvariantCulture), token), check);
            }

            Assert.AreEqual("42704:role with OID 0 does not exist" + Recovered, await AttemptAsync(connection, "name", 0, "0", token));
            foreach (string check in s_roleChecks)
            {
                Assert.AreEqual(missingRole, await AttemptAsync(connection, check, spoke, dropped.ToString(CultureInfo.InvariantCulture), token), check);
            }

            foreach (string check in s_relationChecks)
            {
                Assert.AreEqual($"42P01:relation with OID {droppedTable} does not exist" + Recovered,
                    await AttemptAsync(connection, check, spoke, droppedTable.ToString(CultureInfo.InvariantCulture), token), check);
                Assert.AreEqual("42P01:relation with OID 0 does not exist" + Recovered, await AttemptAsync(connection, check, spoke, "0", token), check);
            }

            Assert.AreEqual($"42703:column \"missing_column\" of relation with OID {table} does not exist" + Recovered,
                await AttemptAsync(connection, "column", spoke, table.ToString(CultureInfo.InvariantCulture), token));
            Assert.AreEqual($"42703:relation with OID {table} has no column at ordinal 1599" + Recovered,
                await AttemptAsync(connection, "ordinal", spoke, table.ToString(CultureInfo.InvariantCulture), token));
            Assert.AreEqual(version >= 170000 ? "False" + Recovered : "0A000:the MAINTAIN privilege needs PostgreSQL 17 or later" + Recovered,
                await AttemptAsync(connection, "maintain", spoke, table.ToString(CultureInfo.InvariantCulture), token));

            await ExpectErrorAsync(connection, $"SELECT role_check.describe({dropped})", "42704", $"role with OID {dropped} does not exist", token);
            await ExpectErrorAsync(connection, $"SELECT role_check.is_member({spoke}, {dropped})", "42704", $"role with OID {dropped} does not exist", token);
            await ExpectErrorAsync(connection, $"SELECT role_check.table_privilege({spoke}, {droppedTable}, 'SELECT')", "42P01",
                $"relation with OID {droppedTable} does not exist", token);
            await ExpectErrorAsync(connection, $"SELECT role_check.row_security_active({spoke}, {droppedTable})", "42P01",
                $"relation with OID {droppedTable} does not exist", token);
        });

    /// <summary>
    /// A commit callback, which runs after its transaction has ended, still reads the session and current users, and a
    /// check that reads the catalogs raises an error it can catch.
    /// </summary>
    [TestMethod]
    public async Task ChecksOutsideTransactionsRaiseErrors()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        uint user = await ScalarAsync<uint>(connection, "SELECT oid FROM pg_roles WHERE rolname = current_user", token);
        await ExecuteAsync(connection, "SELECT role_check.register_commit_check()", token);
        Assert.AreEqual($"{user}|{user}|25000:role and privilege checks need a transaction",
            await ScalarAsync<string>(connection, "SELECT role_check.commit_check()", token));
        Assert.AreEqual(1, await ScalarAsync<int>(connection, "SELECT 1", token));
    }

    /// <summary>
    /// The checks start no subtransaction, which PostgreSQL reports at DEBUG5, keep no backend memory across many calls,
    /// and cost a few microseconds each.
    /// </summary>
    [TestMethod]
    public async Task ChecksAreCheap()
        => await RunAsync(async (connection, prefix, token) =>
        {
            int version = await VersionAsync(connection, token);
            string table = $"tests.{prefix}_table";
            await ExecuteAsync(connection, $"""
                CREATE ROLE {prefix}_group;
                CREATE ROLE {prefix}_spoke;
                GRANT {prefix}_group TO {prefix}_spoke;
                CREATE TABLE {table}(id integer, name text);
                ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;
                GRANT INSERT, UPDATE (name) ON {table} TO {prefix}_group;
                """, token);
            uint spoke = await RoleAsync(connection, prefix + "_spoke", token);
            uint group = await RoleAsync(connection, prefix + "_group", token);
            uint relation = await ScalarAsync<uint>(connection, $"SELECT '{table}'::regclass::oid", token);
            string arguments = $"{spoke}, {group}, {relation}";
            await ExecuteAsync(connection, $"SELECT role_check.repeat({arguments}, 10, false)", token);

            await ExecuteAsync(connection, "SET LOCAL client_min_messages = debug5", token);
            List<string> notices = [];
            void Collect(object sender, NpgsqlNoticeEventArgs args) => notices.Add(args.Notice.MessageText);
            connection.Notice += Collect;
            string quiet = await ScalarAsync<string>(connection, $"SELECT role_check.repeat({arguments}, 100, false)", token);
            connection.Notice -= Collect;
            await ExecuteAsync(connection, "SET LOCAL client_min_messages = notice", token);
            Assert.AreEqual(0, notices.Count(static notice => notice.StartsWith("StartSubTransaction", StringComparison.Ordinal)));
            // Each round passes INSERT, the UPDATE column check, row-level security, privileges, membership and a name.
            Assert.EndsWith("|700|600", quiet);

            const int Count = 20000;
            // pg_backend_memory_contexts arrived in PostgreSQL 14.
            string measure = version >= 140000 ? "true" : "false";
            string[] measured = (await ScalarAsync<string>(connection, $"SELECT role_check.repeat({arguments}, {Count}, {measure})", token)).Split('|');
            long early = long.Parse(measured[0], CultureInfo.InvariantCulture);
            long late = long.Parse(measured[1], CultureInfo.InvariantCulture);
            long microseconds = long.Parse(measured[2], CultureInfo.InvariantCulture);
            long checks = long.Parse(measured[3], CultureInfo.InvariantCulture);
            Assert.AreEqual(7L * Count, checks);
            Assert.AreEqual((6L * Count).ToString(CultureInfo.InvariantCulture), measured[4]);
            double perCheck = (double)microseconds / checks;
            context.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{checks} checks took {microseconds} µs, {perCheck:F3} µs each; used memory went from {early} to {late} bytes"));
            Assert.IsLessThan(50.0, perCheck);
            if (version >= 140000)
            {
                Assert.IsGreaterThan(0L, early);
                Assert.IsLessThan(64L * 1024, late - early, $"{early} to {late}");
            }
        });

    private async Task RunAsync(Func<NpgsqlConnection, string, CancellationToken, Task> test)
        => await PostgresFixture.Cluster.RunInTransactionAsync(context.TestName ?? nameof(RoleTests),
            (connection, _, token) => test(connection, "ankus_role_" + Guid.NewGuid().ToString("N")[..12], token), context.CancellationToken);

    private static async Task AssertUsersAsync(NpgsqlConnection connection, string expected, CancellationToken token)
    {
        Assert.AreEqual(expected, await ScalarAsync<string>(connection, "SELECT session_user || '|' || current_user", token));
        Assert.AreEqual(expected, await ScalarAsync<string>(connection, "SELECT role_check.users()", token));
    }

    private static async Task AssertRowSecurityAsync(NpgsqlConnection connection, string[] roles, string relation, bool[] expected,
        CancellationToken token)
    {
        // The other roles cannot look up names in the tests schema, so the relation is passed by OID.
        uint oid = await ScalarAsync<uint>(connection, $"SELECT '{relation}'::regclass::oid", token);
        for (int index = 0; index < roles.Length; index++)
        {
            await ExecuteAsync(connection, $"SET LOCAL ROLE {roles[index]}", token);
            bool reported = await ScalarAsync<bool>(connection, $"SELECT row_security_active({oid}::oid)", token);
            await ExecuteAsync(connection, "RESET ROLE", token);
            bool active = await ScalarAsync<bool>(connection,
                $"SELECT role_check.row_security_active(oid, {oid}) FROM pg_roles WHERE rolname = '{roles[index]}'", token);
            Assert.AreEqual(reported, active, $"{roles[index]} on {relation}");
            Assert.AreEqual(expected[index], active, $"{roles[index]} on {relation}");
        }
    }

    private static async Task<bool> TableAsync(NpgsqlConnection connection, string role, string relation, string privilege, CancellationToken token)
        => await ScalarAsync<bool>(connection,
            $"SELECT role_check.table_privilege(oid, '{relation}'::regclass::oid, '{privilege}') FROM pg_roles WHERE rolname = '{role}'", token);

    private static async Task<string> AttemptAsync(NpgsqlConnection connection, string check, uint role, string other, CancellationToken token)
        => await ScalarAsync<string>(connection, $"SELECT role_check.attempt('{check}', {role}, {other})", token);

    private static async Task<string> MismatchesAsync(NpgsqlConnection connection, string sql, CancellationToken token)
        => await ScalarAsync<string>(connection, sql, token);

    private static async Task<uint> RoleAsync(NpgsqlConnection connection, string name, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT oid FROM pg_roles WHERE rolname = $1", connection);
        command.Parameters.AddWithValue(name);
        return Assert.IsInstanceOfType<uint>(await command.ExecuteScalarAsync(token));
    }

    private static async Task<int> VersionAsync(NpgsqlConnection connection, CancellationToken token)
        => await ScalarAsync<int>(connection, "SELECT current_setting('server_version_num')::integer", token);

    private static async Task ExpectErrorAsync(NpgsqlConnection connection, string sql, string sqlState, string message, CancellationToken token)
    {
        await ExecuteAsync(connection, "SAVEPOINT expected_error", token);
        PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() => ExecuteAsync(connection, sql, token));
        Assert.AreEqual(sqlState, error.SqlState, error.MessageText);
        Assert.AreEqual(message, error.MessageText);
        await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT expected_error", token);
        Assert.AreEqual(1, await ScalarAsync<int>(connection, "SELECT 1", token));
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Assert.IsInstanceOfType<T>(await command.ExecuteScalarAsync(token));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}
