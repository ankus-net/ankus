using System;
using System.Globalization;
using System.Text;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Identifies a PostgreSQL role by its OID and checks what that role may do, with the checks PostgreSQL itself makes.
/// </summary>
/// <param name="Oid">The role's OID in <c>pg_authid</c>.</param>
/// <remarks>
/// <para>
/// PostgreSQL checks privileges for the current user, which a <c>SECURITY DEFINER</c> function changes to its owner.
/// These checks take the role as an argument instead, so an extension can ask what another role may do, such as the
/// session user that called a <c>SECURITY DEFINER</c> function, or the role a background worker acts for. They call
/// <c>pg_class_aclcheck</c>, <c>pg_attribute_aclcheck</c>, <c>has_privs_of_role</c>, <c>is_member_of_role</c> and
/// <c>check_enable_rls</c>, which read the system caches, and start no subtransaction.
/// </para>
/// <para>
/// A role, relation or column that does not exist raises <see cref="PgException"/> with PostgreSQL's SQLSTATE from
/// managed code, so the caller can catch it and keep using the backend. Checks other than <see cref="SessionUser"/>
/// and <see cref="CurrentUser"/> read the catalogs and need a transaction. The value is a plain OID: it holds no
/// reference to the role, which can be dropped while a copy of the value lives on.
/// </para>
/// </remarks>
public readonly record struct PgRole(uint Oid)
{
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Gets the session user, the role that connected or that <c>SET SESSION AUTHORIZATION</c> chose, as
    /// <c>session_user</c> reports it. <c>SET ROLE</c> and <c>SECURITY DEFINER</c> functions leave it unchanged.
    /// </summary>
    /// <exception cref="PgException">The process has not connected to a database, so it has no user.</exception>
    public static PgRole SessionUser => new(unchecked((uint)Invoke(1, 0, 0)._value));

    /// <summary>
    /// Gets the current user, whose privileges PostgreSQL checks, as <c>current_user</c> reports it. <c>SET ROLE</c>
    /// changes it, and inside a <c>SECURITY DEFINER</c> function it is the function's owner.
    /// </summary>
    /// <exception cref="PgException">The process has not connected to a database, so it has no user.</exception>
    public static PgRole CurrentUser => new(unchecked((uint)Invoke(2, 0, 0)._value));

    /// <summary>
    /// Gets the role's name.
    /// </summary>
    /// <exception cref="PgException">The role does not exist, or there is no transaction.</exception>
    public string Name
    {
        get
        {
            NativeMemoryResult result = Invoke(5, Oid, 0);
            unsafe
            {
                return s_utf8.GetString((byte*)result._data, checked((int)result._length));
            }
        }
    }

    /// <summary>
    /// Gets whether the role is a superuser, which passes every privilege check.
    /// </summary>
    /// <exception cref="PgException">The role does not exist, or there is no transaction.</exception>
    public bool IsSuperuser => Invoke(6, Oid, 0)._value != 0;

    /// <summary>
    /// Finds a role by its exact name.
    /// </summary>
    /// <param name="name">The role's name as <c>pg_authid</c> stores it. It is not case folded, unquoted or truncated.</param>
    /// <returns>The role, or null when no role has the name.</returns>
    /// <exception cref="ArgumentException">The name contains a zero character or is not valid UTF-16.</exception>
    /// <exception cref="PgException">There is no transaction, or the database encoding cannot hold the name.</exception>
    public static PgRole? Find(string name)
    {
        nint oid = Invoke(3, 0, 0, text: Encode(name, nameof(name)))._value;
        return oid == 0 ? null : new PgRole(unchecked((uint)oid));
    }

    /// <summary>
    /// Finds a role by its OID.
    /// </summary>
    /// <param name="oid">The role's OID.</param>
    /// <returns>The role, or null when no role has the OID.</returns>
    /// <exception cref="PgException">There is no transaction.</exception>
    public static PgRole? Find(uint oid) => Invoke(4, oid, 0)._value == 0 ? null : new PgRole(oid);

    /// <summary>
    /// Gets whether this role is a member of another, directly or through roles it is a member of, whether or not
    /// those memberships pass on privileges, as <c>pg_has_role(..., 'MEMBER')</c> answers. A role is a member of
    /// itself, and a superuser of every role.
    /// </summary>
    /// <param name="role">The role that may have this one as a member.</param>
    /// <returns>Whether this role is a member.</returns>
    /// <remarks>
    /// Membership alone gives no privileges; use <see cref="HasPrivilegesOf"/> to decide what this role may do.
    /// PostgreSQL 14 and later make the owner of the current database a member of <c>pg_database_owner</c>.
    /// </remarks>
    /// <exception cref="PgException">Either role does not exist, or there is no transaction.</exception>
    public bool IsMemberOf(PgRole role) => Invoke(7, Oid, role.Oid)._value != 0;

    /// <summary>
    /// Gets whether this role has another role's privileges without <c>SET ROLE</c>, as
    /// <c>pg_has_role(..., 'USAGE')</c> answers. A role has its own privileges, and a superuser has every role's.
    /// </summary>
    /// <param name="role">The role whose privileges this one may have.</param>
    /// <returns>Whether this role has the other's privileges.</returns>
    /// <remarks>
    /// Privileges pass only through memberships that inherit. Before PostgreSQL 16, a member inherits through every
    /// membership unless the member role has <c>NOINHERIT</c>. From PostgreSQL 16, each grant has its own
    /// <c>INHERIT</c> option, which defaults to the member's <c>INHERIT</c> or <c>NOINHERIT</c> attribute.
    /// </remarks>
    /// <exception cref="PgException">Either role does not exist, or there is no transaction.</exception>
    public bool HasPrivilegesOf(PgRole role) => Invoke(8, Oid, role.Oid)._value != 0;

    /// <summary>
    /// Gets whether this role may <c>SET ROLE</c> to another, as <c>SET ROLE</c> checks the session user. A role may
    /// set itself, and a superuser any role.
    /// </summary>
    /// <param name="role">The role to set.</param>
    /// <returns>Whether this role may set the other.</returns>
    /// <remarks>
    /// PostgreSQL 16 and later follow each grant's <c>SET</c> option, as <c>pg_has_role(..., 'SET')</c> does. Earlier
    /// versions let any member set the role, so this matches <see cref="IsMemberOf"/> there.
    /// </remarks>
    /// <exception cref="PgException">Either role does not exist, or there is no transaction.</exception>
    public bool CanSetRole(PgRole role) => Invoke(9, Oid, role.Oid)._value != 0;

    /// <summary>
    /// Gets whether the role holds a privilege on a relation, as <c>has_table_privilege</c> answers.
    /// </summary>
    /// <param name="relationOid">The table's OID, or that of a view, sequence or another relation.</param>
    /// <param name="privilege">The privilege.</param>
    /// <returns>Whether the role holds the privilege.</returns>
    /// <remarks>
    /// The role holds it as the owner, through a grant to it, to <c>PUBLIC</c> or to a role whose privileges it has, as a
    /// superuser, or through the predefined roles that grant it, such as <c>pg_read_all_data</c>. Only a superuser may
    /// change a system catalog. A column privilege does not count; use <see cref="HasColumnPrivilege(uint, string, PgColumnPrivilege)"/>.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The privilege is not a defined value.</exception>
    /// <exception cref="PgException">
    /// The role or relation does not exist, there is no transaction, or <see cref="PgTablePrivilege.Maintain"/> is
    /// checked before PostgreSQL 17.
    /// </exception>
    public bool HasTablePrivilege(uint relationOid, PgTablePrivilege privilege)
    {
        if (!Enum.IsDefined(privilege))
        {
            throw new ArgumentOutOfRangeException(nameof(privilege), privilege, "Unknown table privilege.");
        }

        return Invoke(10, Oid, relationOid, value: (nint)privilege)._value != 0;
    }

    /// <summary>
    /// Gets whether the role holds a privilege on a column, either for the whole relation or for that column, as
    /// <c>has_column_privilege</c> answers.
    /// </summary>
    /// <param name="relationOid">The relation's OID.</param>
    /// <param name="column">The column's exact name, which may name a system column such as <c>ctid</c>.</param>
    /// <param name="privilege">The privilege.</param>
    /// <returns>Whether the role holds the privilege.</returns>
    /// <remarks>
    /// An <c>UPDATE</c> needs this for every column it assigns, unless the role may update the whole table, and an
    /// <c>INSERT</c> for every column it gives a value.
    /// </remarks>
    /// <exception cref="ArgumentException">The name contains a zero character or is not valid UTF-16.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The privilege is not a defined value.</exception>
    /// <exception cref="PgException">The role, relation or column does not exist, or there is no transaction.</exception>
    public bool HasColumnPrivilege(uint relationOid, string column, PgColumnPrivilege privilege)
        => Invoke(12, Oid, relationOid, value: ToTablePrivilege(privilege), text: Encode(column, nameof(column)), column: column)._value != 0;

    /// <summary>
    /// Gets whether the role holds a privilege on a column, either for the whole relation or for that column, as
    /// <c>has_column_privilege</c> answers.
    /// </summary>
    /// <param name="relationOid">The relation's OID.</param>
    /// <param name="ordinal">
    /// The column's zero-based physical ordinal, as <see cref="PgTupleDescriptor"/> and <see cref="PgHeapTuple"/>
    /// number columns. PostgreSQL's attribute number is one more.
    /// </param>
    /// <param name="privilege">The privilege.</param>
    /// <returns>Whether the role holds the privilege.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The ordinal is negative or too large, or the privilege is not a defined value.</exception>
    /// <exception cref="PgException">
    /// The role or relation does not exist, there is no column at the ordinal or it was dropped, or there is no
    /// transaction.
    /// </exception>
    public bool HasColumnPrivilege(uint relationOid, int ordinal, PgColumnPrivilege privilege)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ordinal, short.MaxValue);
        return Invoke(11, Oid, relationOid, value: ToTablePrivilege(privilege), data: ordinal + 1)._value != 0;
    }

    /// <summary>
    /// Gets whether row-level security policies apply to the role on a relation, as <c>row_security_active</c> answers
    /// for the current user.
    /// </summary>
    /// <param name="relationOid">The relation's OID.</param>
    /// <returns>Whether the relation's policies apply.</returns>
    /// <remarks>
    /// Policies apply when the relation has row-level security enabled, unless the role is a superuser, has
    /// <c>BYPASSRLS</c>, or has the owner's privileges and the relation is not set to <c>FORCE ROW LEVEL SECURITY</c>.
    /// <c>BYPASSRLS</c> is an attribute of the role itself and does not pass through membership. With
    /// <c>row_security</c> off PostgreSQL raises an error for such a query; this still reports that the policies apply.
    /// </remarks>
    /// <exception cref="PgException">The role or relation does not exist, or there is no transaction.</exception>
    public bool IsRowLevelSecurityActive(uint relationOid) => Invoke(13, Oid, relationOid)._value != 0;

    private static nint ToTablePrivilege(PgColumnPrivilege privilege) => privilege switch
    {
        PgColumnPrivilege.Select => (nint)PgTablePrivilege.Select,
        PgColumnPrivilege.Insert => (nint)PgTablePrivilege.Insert,
        PgColumnPrivilege.Update => (nint)PgTablePrivilege.Update,
        PgColumnPrivilege.References => (nint)PgTablePrivilege.References,
        _ => throw new ArgumentOutOfRangeException(nameof(privilege), privilege, "Unknown column privilege."),
    };

    private static byte[] Encode(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (value.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("PostgreSQL names cannot contain a zero character.", parameterName);
        }

        byte[] bytes = new byte[s_utf8.GetByteCount(value) + 1];
        s_utf8.GetBytes(value, bytes);
        return bytes;
    }

    /// <summary>
    /// Runs one role operation and raises the error its status reports.
    /// </summary>
    private static unsafe NativeMemoryResult Invoke(int operation, uint role, uint other, nint value = 0, nint data = 0,
        byte[]? text = null, string? column = null)
    {
        NativeMemoryResult result;
        fixed (byte* address = text)
        {
            NativeMemoryRequest request = new()
            {
                _operation = NativeMemoryOperation.Role,
                _flags = operation,
                _context = unchecked((nint)role),
                _other = unchecked((nint)other),
                _pointer = (nint)address,
                _value = value,
                _data = data,
            };
            NativeMemoryContext.Invoke(ref request, out result);
        }

        return (int)result._context switch
        {
            0 => result,
            1 => throw new PgException(PgSqlStates.InvalidTransactionState, "role and privilege checks need a transaction"),
            2 => throw new PgException(PgSqlStates.ObjectNotInPrerequisiteState,
                "the process has no user until it connects to a database"),
            3 => throw MissingRole(role),
            4 => throw MissingRole(other),
            5 => throw new PgException(PgSqlStates.UndefinedTable,
                string.Create(CultureInfo.InvariantCulture, $"relation with OID {other} does not exist")),
            6 => throw new PgException(PgSqlStates.UndefinedColumn, column is null
                ? string.Create(CultureInfo.InvariantCulture, $"relation with OID {other} has no column at ordinal {data - 1}")
                : string.Create(CultureInfo.InvariantCulture, $"column \"{column}\" of relation with OID {other} does not exist")),
            7 => throw new PgException(PgSqlStates.FeatureNotSupported, "the MAINTAIN privilege needs PostgreSQL 17 or later"),
            _ => throw new InvalidOperationException("Invalid role check status."),
        };
    }

    private static PgException MissingRole(uint oid)
        => new(PgSqlStates.UndefinedObject, string.Create(CultureInfo.InvariantCulture, $"role with OID {oid} does not exist"));
}
