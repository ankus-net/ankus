namespace Ankus.Generators;

/// <summary>
/// Finds roles and checks what a given role may do, with the checks PostgreSQL makes for the current user.
/// </summary>
internal static class NativeRoleBridge
{
    /// <summary>
    /// Implements operation 50, the guarded role operations behind <c>PgRole</c>.
    /// </summary>
    /// <remarks>
    /// Operations: 1 reads the session user, 2 the current user, 3 finds a role by the UTF-8 name in <c>pointer</c>, 4
    /// finds one by OID, 5 reads a name, 6 reads whether the role is a superuser, 7 checks membership, 8 having another
    /// role's privileges and 9 being able to set another role, 10 checks a table privilege, 11 a column privilege by
    /// attribute number in <c>data</c>, 12 a column privilege by the UTF-8 name in <c>pointer</c>, 13 whether row-level
    /// security applies, and 14 a privilege on the parameter named in <c>pointer</c>. <c>context</c> holds the role,
    /// <c>other</c> the second role or the relation, and <c>value</c> the <c>PgTablePrivilege</c> or
    /// <c>PgParameterPrivilege</c>. The answer returns in <c>value</c> and a name in <c>data</c> and <c>length</c>. A
    /// missing role, relation or column, a missing transaction, user or database, and a privilege this version lacks
    /// return a status in <c>context</c> without raising an error, so managed code reports them as errors the caller can
    /// catch.
    /// </remarks>
    internal const string Source = """

        #include "access/attnum.h"
        #include "access/xact.h"
        #include "catalog/pg_attribute.h"
        #include "catalog/pg_authid.h"
        #include "mb/pg_wchar.h"
        #include "miscadmin.h"
        #include "utils/acl.h"
        #include "utils/lsyscache.h"
        #include "utils/rls.h"
        #include "utils/syscache.h"

        #define ANKUS_ROLE_NO_TRANSACTION 1
        #define ANKUS_ROLE_NO_USER 2
        #define ANKUS_ROLE_MISSING 3
        #define ANKUS_ROLE_OTHER_MISSING 4
        #define ANKUS_ROLE_RELATION_MISSING 5
        #define ANKUS_ROLE_COLUMN_MISSING 6
        #define ANKUS_ROLE_UNSUPPORTED 7
        #define ANKUS_ROLE_PARAMETER_UNSUPPORTED 8
        #define ANKUS_ROLE_NO_DATABASE 9

        static MemoryContext ankus_role_context = NULL;

        static bool
        ankus_role_exists(Oid role)
        {
            return OidIsValid(role) && SearchSysCacheExists1(AUTHOID, ObjectIdGetDatum(role));
        }

        /* Converts a name to the database encoding. A name too long for the catalog's name type matches nothing. */
        static char *
        ankus_role_text(intptr_t pointer)
        {
            const char *utf8 = (const char *) pointer;
            char *name;
            if (utf8 == NULL)
                ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("invalid role check request")));
            name = pg_any_to_server(utf8, (int) strlen(utf8), PG_UTF8);
            return strlen(name) < NAMEDATALEN ? name : NULL;
        }

        /* Maps a PgTablePrivilege value, which managed code also uses for column privileges. */
        static bool
        ankus_role_mode(intptr_t privilege, AclMode *mode)
        {
            switch (privilege)
            {
                case 0:
                    *mode = ACL_SELECT;
                    break;
                case 1:
                    *mode = ACL_INSERT;
                    break;
                case 2:
                    *mode = ACL_UPDATE;
                    break;
                case 3:
                    *mode = ACL_DELETE;
                    break;
                case 4:
                    *mode = ACL_TRUNCATE;
                    break;
                case 5:
                    *mode = ACL_REFERENCES;
                    break;
                case 6:
                    *mode = ACL_TRIGGER;
                    break;
                case 7:
        #if PG_VERSION_NUM >= 170000
                    *mode = ACL_MAINTAIN;
                    break;
        #else
                    return false;
        #endif
                default:
                    ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("unknown privilege")));
            }

            return true;
        }

        #if PG_VERSION_NUM < 140000
        static bool
        ankus_role_column_exists(Oid relation, AttrNumber column)
        {
            HeapTuple tuple = SearchSysCache2(ATTNUM, ObjectIdGetDatum(relation), Int16GetDatum(column));
            bool exists;
            if (!HeapTupleIsValid(tuple))
                return false;
            exists = !((Form_pg_attribute) GETSTRUCT(tuple))->attisdropped;
            ReleaseSysCache(tuple);
            return exists;
        }
        #endif

        /* Checks the column, when there is one, then the whole relation, as has_column_privilege does from PostgreSQL 14,
         * whose checks also report an object that does not exist. PostgreSQL 13 lacks those, so each object is looked up
         * just before its check, as has_column_privilege does there, since no cache flush can come between the two. */
        static int
        ankus_role_privilege(Oid role, Oid relation, AttrNumber column, AclMode mode, bool *granted)
        {
        #if PG_VERSION_NUM >= 140000
            bool missing = false;
            if (column != InvalidAttrNumber)
            {
                if (pg_attribute_aclcheck_ext(relation, column, role, mode, &missing) == ACLCHECK_OK)
                {
                    *granted = true;
                    return 0;
                }

                if (missing)
                    return SearchSysCacheExists1(RELOID, ObjectIdGetDatum(relation)) ?
                        ANKUS_ROLE_COLUMN_MISSING : ANKUS_ROLE_RELATION_MISSING;
            }

            *granted = pg_class_aclcheck_ext(relation, role, mode, &missing) == ACLCHECK_OK;
            return missing ? ANKUS_ROLE_RELATION_MISSING : 0;
        #else
            if (column != InvalidAttrNumber && !ankus_role_column_exists(relation, column))
                return ANKUS_ROLE_COLUMN_MISSING;
            if (!SearchSysCacheExists1(RELOID, ObjectIdGetDatum(relation)))
                return ANKUS_ROLE_RELATION_MISSING;
            if (pg_class_aclcheck(relation, role, mode) == ACLCHECK_OK)
            {
                *granted = true;
                return 0;
            }

            if (column == InvalidAttrNumber)
                return 0;
            if (!ankus_role_column_exists(relation, column))
                return ANKUS_ROLE_COLUMN_MISSING;
            *granted = pg_attribute_aclcheck(relation, column, role, mode) == ACLCHECK_OK;
            return 0;
        #endif
        }

        static void
        ankus_role_execute(AnkusMemoryRequest *request, AnkusMemoryResult *result, Oid role, Oid other)
        {
            AclMode mode = 0;
            AttrNumber column = InvalidAttrNumber;
            bool granted = false;
            switch (request->flags)
            {
                case 3:
                {
                    char *name = ankus_role_text(request->pointer);
                    result->value = name == NULL ? 0 : (intptr_t) get_role_oid(name, true);
                    return;
                }
                case 4:
                    result->value = ankus_role_exists(role) ? (intptr_t) role : 0;
                    return;
                case 5:
                {
                    HeapTuple tuple = SearchSysCache1(AUTHOID, ObjectIdGetDatum(role));
                    char *name;
                    if (!HeapTupleIsValid(tuple))
                    {
                        result->context = ANKUS_ROLE_MISSING;
                        return;
                    }

                    /* In a UTF-8 database the conversion returns its input, here the cached name that ReleaseSysCache
                     * gives back, so the name is copied first. */
                    name = pstrdup(NameStr(((Form_pg_authid) GETSTRUCT(tuple))->rolname));
                    ReleaseSysCache(tuple);
                    name = pg_server_to_any(name, (int) strlen(name), PG_UTF8);
                    result->data = (intptr_t) name;
                    result->length = (uintptr_t) strlen(name);
                    return;
                }
                default:
                    break;
            }

            if (!ankus_role_exists(role))
            {
                result->context = ANKUS_ROLE_MISSING;
                return;
            }

            if (request->flags == 6)
            {
                result->value = superuser_arg(role);
                return;
            }

            if (request->flags >= 7 && request->flags <= 9)
            {
                if (!ankus_role_exists(other))
                    result->context = ANKUS_ROLE_OTHER_MISSING;
                else if (request->flags == 7)
                    result->value = is_member_of_role(role, other);
                else if (request->flags == 8)
                    result->value = has_privs_of_role(role, other);
                else
                {
        #if PG_VERSION_NUM >= 160000
                    result->value = member_can_set_role(role, other);
        #else
                    /* Before PostgreSQL 16 gave each grant a SET option, SET ROLE needed only membership. */
                    result->value = is_member_of_role(role, other);
        #endif
                }

                return;
            }

            if (request->flags == 14)
            {
        #if PG_VERSION_NUM >= 150000
                const char *utf8 = (const char *) request->pointer;
                if (utf8 == NULL || (request->value != 0 && request->value != 1))
                    ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("invalid parameter privilege check")));
                /* A superuser passes without reading a catalog. Other roles' grants are in pg_parameter_acl, which is not
                 * among the shared catalogs a process can open before it selects a database, as it has not while it
                 * authenticates a client, and opening it then ends the process. */
                if (!OidIsValid(MyDatabaseId) && !superuser_arg(role))
                {
                    result->context = ANKUS_ROLE_NO_DATABASE;
                    return;
                }

                result->value = pg_parameter_aclcheck(pg_any_to_server(utf8, (int) strlen(utf8), PG_UTF8), role,
                    request->value == 0 ? ACL_SET : ACL_ALTER_SYSTEM) == ACLCHECK_OK;
        #else
                result->context = ANKUS_ROLE_PARAMETER_UNSUPPORTED;
        #endif
                return;
            }

            if (request->flags < 10 || request->flags > 13)
                ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("unknown role operation")));
            /* pg_class belongs to a database, and a process that has not selected one ends when it opens it. */
            if (!OidIsValid(MyDatabaseId))
            {
                result->context = ANKUS_ROLE_NO_DATABASE;
                return;
            }

            if (!SearchSysCacheExists1(RELOID, ObjectIdGetDatum(other)))
            {
                result->context = ANKUS_ROLE_RELATION_MISSING;
                return;
            }

            /* check_enable_rls reports no policies for a relation it cannot find, so the lookup above comes first. */
            if (request->flags == 13)
            {
                result->value = check_enable_rls(other, role, true) == RLS_ENABLED;
                return;
            }

            if (!ankus_role_mode(request->value, &mode))
            {
                result->context = ANKUS_ROLE_UNSUPPORTED;
                return;
            }

            if (request->flags == 11)
            {
                if (request->data < 1 || request->data > MaxAttrNumber)
                    ereport(ERROR, (errcode(ERRCODE_INVALID_PARAMETER_VALUE), errmsg("invalid attribute number")));
                column = (AttrNumber) request->data;
            }
            else if (request->flags == 12)
            {
                char *name = ankus_role_text(request->pointer);
                column = name == NULL ? InvalidAttrNumber : get_attnum(other, name);
                if (column == InvalidAttrNumber)
                {
                    result->context = ANKUS_ROLE_COLUMN_MISSING;
                    return;
                }
            }

            result->context = ankus_role_privilege(role, other, column, mode, &granted);
            result->value = granted;
        }

        static void
        ankus_memory_role(AnkusMemoryRequest *request, AnkusMemoryResult *result)
        {
            MemoryContext previous;
            if (request->flags == 1 || request->flags == 2)
            {
                Oid current;
                int security;
                /* GetUserId and GetSessionUserId assert that the process has a user, which a worker that has not connected
                 * to a database lacks. Reading the current user this way does not. */
                GetUserIdAndSecContext(&current, &security);
                if (!OidIsValid(current))
                    result->context = ANKUS_ROLE_NO_USER;
                else
                    result->value = (intptr_t) (request->flags == 1 ? GetSessionUserId() : current);
                return;
            }

            if (!IsTransactionState())
            {
                result->context = ANKUS_ROLE_NO_TRANSACTION;
                return;
            }

            /* Converted names and detoasted ACLs are freed on the next call, since the current context can last as long
             * as the transaction or the process. */
            if (ankus_role_context == NULL)
                ankus_role_context = AllocSetContextCreate(TopMemoryContext, "Ankus role checks", ALLOCSET_SMALL_SIZES);
            MemoryContextReset(ankus_role_context);
            previous = MemoryContextSwitchTo(ankus_role_context);
            ankus_role_execute(request, result, (Oid) request->context, (Oid) request->other);
            MemoryContextSwitchTo(previous);
        }

        """;
}
