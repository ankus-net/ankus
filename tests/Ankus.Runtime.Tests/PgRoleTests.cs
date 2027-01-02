using System.Runtime.InteropServices;
using System.Text;

namespace Ankus.Runtime.Tests;

/// <summary>
/// Checks how <see cref="PgRole"/> encodes each request and reports each native status, against a scripted native ABI.
/// </summary>
[TestClass]
public sealed unsafe class PgRoleTests
{
    /// <summary>
    /// Each check sends its operation, both OIDs, its privilege and its text, and reads the answer.
    /// </summary>
    [TestMethod]
    public void ChecksEncodeTheirRequests()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        nint name = Marshal.StringToCoTaskMemUTF8("rôle 🐘");
        try
        {
            List<string?> texts = [];
            fixture.Handler = request =>
            {
                Assert.AreEqual(NativeMemoryOperation.Role, request._operation);
                texts.Add(request._pointer == 0 ? null : Marshal.PtrToStringUTF8(request._pointer));
                return request._flags switch
                {
                    1 => new NativeMemoryResult { _value = 10 },
                    2 => new NativeMemoryResult { _value = unchecked((nint)uint.MaxValue) },
                    3 => new NativeMemoryResult { _value = texts[^1] == "found" ? 77 : 0 },
                    4 => new NativeMemoryResult { _value = request._context == 5 ? 5 : 0 },
                    5 => new NativeMemoryResult { _data = name, _length = (nuint)Encoding.UTF8.GetByteCount("rôle 🐘") },
                    _ => new NativeMemoryResult { _value = request._value == 3 ? 0 : 1 },
                };
            };

            Assert.AreEqual(new PgRole(10), PgRole.SessionUser);
            Assert.AreEqual(new PgRole(uint.MaxValue), PgRole.CurrentUser);
            Assert.AreEqual(new PgRole(77), PgRole.Find("found"));
            Assert.IsNull(PgRole.Find("rôle 🐘"));
            Assert.AreEqual(new PgRole(5), PgRole.Find(5U));
            Assert.IsNull(PgRole.Find(6U));
            PgRole role = new(uint.MaxValue);
            Assert.AreEqual("rôle 🐘", role.Name);
            Assert.IsTrue(role.IsSuperuser);
            Assert.IsTrue(role.IsMemberOf(new PgRole(8)));
            Assert.IsTrue(role.HasPrivilegesOf(new PgRole(8)));
            Assert.IsTrue(role.CanSetRole(new PgRole(8)));
            Assert.IsFalse(role.HasTablePrivilege(uint.MaxValue, PgTablePrivilege.Delete));
            Assert.IsTrue(role.HasTablePrivilege(9, PgTablePrivilege.Maintain));
            Assert.IsTrue(role.HasColumnPrivilege(9, "naïve", PgColumnPrivilege.Update));
            Assert.IsTrue(role.HasColumnPrivilege(9, 32766, PgColumnPrivilege.References));
            Assert.IsTrue(role.HasColumnPrivilege(9, 0, PgColumnPrivilege.Insert));
            Assert.IsTrue(role.IsRowLevelSecurityActive(9));
            Assert.IsTrue(role.HasParameterPrivilege("Ankus.Réglage", PgParameterPrivilege.Set));
            Assert.IsTrue(role.HasParameterPrivilege("work_mem", PgParameterPrivilege.AlterSystem));

            Assert.AreSequenceEqual([1, 2, 3, 3, 4, 4, 5, 6, 7, 8, 9, 10, 10, 12, 11, 11, 13, 14, 14], fixture.Requests.Select(static request => request._flags));
            Assert.AreSequenceEqual([null, null, "found", "rôle 🐘", null, null, null, null, null, null, null, null, null, "naïve", null, null, null,
                "Ankus.Réglage", "work_mem"], texts);
            NativeMemoryRequest[] requests = [.. fixture.Requests];
            Assert.AreEqual(5, requests[4]._context);
            Assert.AreEqual(unchecked((nint)uint.MaxValue), requests[6]._context);
            Assert.AreEqual(8, requests[8]._other);
            Assert.AreEqual(unchecked((nint)uint.MaxValue), requests[11]._other);
            Assert.AreSequenceEqual([3, 7, 2, 5, 1], requests[11..16].Select(static request => request._value));
            Assert.AreSequenceEqual([0, 0, 0, 32767, 1], requests[11..16].Select(static request => request._data));
            Assert.AreEqual(9, requests[16]._other);
            Assert.AreSequenceEqual([0, 1], requests[17..].Select(static request => request._value));
            Assert.IsTrue(requests[17..].All(static request => request._context == unchecked((nint)uint.MaxValue) && request._other == 0));
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }

    /// <summary>
    /// Text is passed as UTF-8 with a terminating zero.
    /// </summary>
    [TestMethod]
    public void NamesEndWithZero()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        byte[]? sent = null;
        fixture.Handler = request =>
        {
            sent = new ReadOnlySpan<byte>((void*)request._pointer, Encoding.UTF8.GetByteCount("é🐘") + 1).ToArray();
            return default;
        };
        Assert.IsNull(PgRole.Find("é🐘"));
        Assert.AreSequenceEqual([.. Encoding.UTF8.GetBytes("é🐘"), (byte)0], sent!);
    }

    /// <summary>
    /// Invalid arguments are refused before any request reaches the backend.
    /// </summary>
    [TestMethod]
    public void ArgumentsAreValidatedFirst()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        PgRole role = new(10);
        Assert.ThrowsExactly<ArgumentNullException>(() => PgRole.Find(null!));
        Assert.ThrowsExactly<ArgumentException>(() => PgRole.Find("a\0b"));
        Assert.ThrowsExactly<EncoderFallbackException>(() => PgRole.Find("\ud800"));
        Assert.ThrowsExactly<ArgumentNullException>(() => role.HasColumnPrivilege(1, null!, PgColumnPrivilege.Select));
        Assert.ThrowsExactly<ArgumentException>(() => role.HasColumnPrivilege(1, "a\0", PgColumnPrivilege.Select));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => role.HasColumnPrivilege(1, "a", (PgColumnPrivilege)4));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => role.HasColumnPrivilege(1, -1, PgColumnPrivilege.Select));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => role.HasColumnPrivilege(1, 32767, PgColumnPrivilege.Select));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => role.HasColumnPrivilege(1, 0, (PgColumnPrivilege)(-1)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => role.HasTablePrivilege(1, (PgTablePrivilege)8));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => role.HasTablePrivilege(1, (PgTablePrivilege)(-1)));
        Assert.ThrowsExactly<ArgumentNullException>(() => role.HasParameterPrivilege(null!, PgParameterPrivilege.Set));
        Assert.ThrowsExactly<ArgumentException>(() => role.HasParameterPrivilege("a\0", PgParameterPrivilege.Set));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => role.HasParameterPrivilege("a", (PgParameterPrivilege)2));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => role.HasParameterPrivilege("a", (PgParameterPrivilege)(-1)));
        Assert.IsEmpty(fixture.Requests);
    }

    /// <summary>
    /// Each status the bridge returns becomes an error with PostgreSQL's SQLSTATE and the OID or name it concerns.
    /// </summary>
    /// <param name="status">The native status.</param>
    /// <param name="sqlState">The expected SQLSTATE.</param>
    /// <param name="message">The expected message.</param>
    [TestMethod]
    [DataRow(1, "25000", "role and privilege checks need a transaction")]
    [DataRow(2, "55000", "the process has no user until it connects to a database")]
    [DataRow(3, "42704", "role with OID 4294967295 does not exist")]
    [DataRow(4, "42704", "role with OID 12 does not exist")]
    [DataRow(5, "42P01", "relation with OID 12 does not exist")]
    [DataRow(6, "42703", "relation with OID 12 has no column at ordinal 4")]
    [DataRow(7, "0A000", "the MAINTAIN privilege needs PostgreSQL 17 or later")]
    [DataRow(8, "0A000", "parameter privileges need PostgreSQL 15 or later")]
    [DataRow(9, "55000", "this check reads catalogs of a database, and the process has not selected one")]
    public void StatusesBecomeErrors(int status, string sqlState, string message)
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        fixture.Handler = _ => new NativeMemoryResult { _context = status, _value = 1 };
        PgRole role = new(uint.MaxValue);
        PgException error = Assert.ThrowsExactly<PgException>(() => status switch
        {
            4 => role.IsMemberOf(new PgRole(12)),
            5 => role.HasTablePrivilege(12, PgTablePrivilege.Select),
            6 => role.HasColumnPrivilege(12, 4, PgColumnPrivilege.Select),
            8 => role.HasParameterPrivilege("ankus.setting", PgParameterPrivilege.Set),
            9 => role.HasTablePrivilege(12, PgTablePrivilege.Select),
            _ => role.IsSuperuser,
        });
        Assert.AreEqual(sqlState, error.SqlState);
        Assert.AreEqual(message, error.Message);
    }

    /// <summary>
    /// A parameter check without a database says why it cannot run, and where PostgreSQL makes the check itself.
    /// </summary>
    [TestMethod]
    public void ParameterChecksWithoutADatabaseExplainTheLimit()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        fixture.Handler = _ => new NativeMemoryResult { _context = 9 };
        PgException error = Assert.ThrowsExactly<PgException>(
            () => new PgRole(12).HasParameterPrivilege("ankus.setting", PgParameterPrivilege.Set));
        Assert.AreEqual("55000", error.SqlState);
        Assert.AreEqual(
            "parameter privileges of a role that is not a superuser cannot be checked before the process selects a database",
            error.Message);
        Assert.AreEqual("PostgreSQL opens pg_parameter_acl through the pg_class of the selected database.", error.Detail);
        Assert.AreEqual(
            "PostgreSQL checks SET on a superuser context parameter itself when it applies startup options after authentication.",
            error.Hint);
    }

    /// <summary>
    /// A missing column found by name is reported by name, and an unknown status is a broken bridge.
    /// </summary>
    [TestMethod]
    public void MissingColumnsAndUnknownStatuses()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        fixture.Handler = _ => new NativeMemoryResult { _context = 6 };
        PgException error = Assert.ThrowsExactly<PgException>(() => new PgRole(1).HasColumnPrivilege(12, "naïve \"name\"", PgColumnPrivilege.Select));
        Assert.AreEqual("42703", error.SqlState);
        Assert.AreEqual("column \"naïve \"name\"\" of relation with OID 12 does not exist", error.Message);
        fixture.Handler = _ => new NativeMemoryResult { _context = 10 };
        Assert.ThrowsExactly<InvalidOperationException>(() => PgRole.SessionUser);
    }
}
