using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Ankus.Postgres;

namespace Ankus.AuthenticationExtension;

/// <summary>
/// Holds, rejects and inspects logins from a <c>ClientAuthentication_hook</c>, as a preloaded extension that holds
/// sessions while it recovers does. The application name a client sends selects what the hook does.
/// </summary>
public static partial class LoginHook
{
    private static readonly PgAtomic<bool> s_holding = new("ankus_authentication.holding");
    private static readonly PgAtomic<int> s_held = new("ankus_authentication.held");
    private static readonly PgAtomic<long> s_logins = new("ankus_authentication.logins");
    private static ClientAuthentication_hook_type s_previous;
    private static bool s_installed;
    private static string? s_preloadRegistration;
    private static string? s_login;
    private static string? s_parameterError;
    private static PgWaitEvent? s_holdEvent;

    /// <summary>
    /// Supplies the hook with the selected PostgreSQL headers' exact signature.
    /// </summary>
    [PgNativeCallback(nameof(Authenticate))]
    private static partial ClientAuthentication_hook_type Hook { get; }

    /// <summary>
    /// Gets whether the login skipped the hold. Only superusers and roles granted <c>SET</c> on it may set it, which
    /// PostgreSQL checks when it applies startup options after the hook returns.
    /// </summary>
    [PgGucBool("ankus_authentication.skip_hold", false, "Skip the authentication hold", Context = PgGucContext.SuperuserSet)]
    public static partial bool SkipHold { get; }

    /// <summary>
    /// Reserves the shared state and installs the hook once per process, while PostgreSQL loads
    /// <c>shared_preload_libraries</c>.
    /// </summary>
    [PgModuleLoad]
    public static void Register()
    {
        if (s_installed)
        {
            return;
        }

        PgSharedMemory.Initialize(s_holding);
        PgSharedMemory.Initialize(s_held);
        PgSharedMemory.Initialize(s_logins);
        try
        {
            _ = PgWaitEvent.RegisterExtension("AnkusAuthenticationPreload");
            s_preloadRegistration = "registered";
        }
        catch (PgException error)
        {
            s_preloadRegistration = error.SqlState + ": " + error.Message;
        }

        ClientAuthentication_hook_type hook = Hook;
        unsafe
        {
            s_previous = NativeGlobals.ClientAuthentication_hook;
            NativeGlobals.ClientAuthentication_hook = hook;
        }

        s_installed = true;
    }

    /// <summary>
    /// Gets what the hook saw when it authenticated this backend's client.
    /// </summary>
    /// <returns>The client's fields and the checks the hook made, or null when the hook did not run here.</returns>
    [PgFunction(Name = "auth_login")]
    public static string? Login() => s_login;

    /// <summary>
    /// Gets the error the hook's parameter privilege check raised.
    /// </summary>
    /// <returns>The SQLSTATE, message, detail and hint separated by bars, or null when the check did not fail here.</returns>
    [PgFunction(Name = "auth_parameter_error")]
    public static string? ParameterError() => s_parameterError;

    /// <summary>
    /// Gets how many logins the hook has seen since the server started.
    /// </summary>
    /// <returns>The count.</returns>
    [PgFunction(Name = "auth_logins")]
    public static long Logins() => s_logins.Value;

    /// <summary>
    /// Gets what registering a custom wait event did while PostgreSQL loaded <c>shared_preload_libraries</c>.
    /// </summary>
    /// <returns>The outcome.</returns>
    [PgFunction(Name = "auth_preload_registration")]
    public static string? PreloadRegistration() => s_preloadRegistration;

    /// <summary>
    /// Holds each later login whose application name is <c>ankus-auth-hold</c>.
    /// </summary>
    [PgFunction(Name = "auth_hold")]
    public static void Hold()
    {
        s_held.Value = 0;
        s_holding.Value = true;
    }

    /// <summary>
    /// Gets the process ID of the login the hook holds, published before the hook waits.
    /// </summary>
    /// <returns>The process ID, or zero.</returns>
    [PgFunction(Name = "auth_held")]
    public static int Held() => s_held.Value;

    /// <summary>
    /// Ends the hold and wakes the held login.
    /// </summary>
    /// <returns>Whether a held process was found.</returns>
    [PgFunction(Name = "auth_release")]
    public static bool Release()
    {
        s_holding.Value = false;
        int held = s_held.Value;
        return held != 0 && PgLatch.Set(held);
    }

    /// <summary>
    /// Registers a custom wait event.
    /// </summary>
    /// <param name="name">The event's name.</param>
    /// <returns>The event's <c>wait_event_info</c> value.</returns>
    [PgFunction(Name = "auth_register_wait_event")]
    public static long RegisterWaitEvent(string name) => PgWaitEvent.RegisterExtension(name).Info;

    /// <summary>
    /// Waits on this backend's latch under a wait event.
    /// </summary>
    /// <param name="name">A custom event's name, or null for <c>Extension</c>.</param>
    /// <param name="timeout">The timeout in milliseconds, or null to wait until the latch is set.</param>
    /// <returns>Whether the latch was set.</returns>
    [PgFunction(Name = "auth_wait")]
    public static bool Wait(string? name, int? timeout)
    {
        PgWaitEvent waitEvent = name is null ? PgWaitEvent.Extension : PgWaitEvent.RegisterExtension(name);
        return PgLatch.Wait(waitEvent, timeout is null ? null : TimeSpan.FromMilliseconds(timeout.Value));
    }

    /// <summary>
    /// Waits on this backend's latch under the default value of <see cref="PgWaitEvent"/>, which names no event.
    /// </summary>
    /// <returns>Never returns.</returns>
    [PgFunction(Name = "auth_wait_default")]
    public static bool WaitDefault() => PgLatch.Wait(default, TimeSpan.Zero);

    /// <summary>
    /// Sets another process's latch.
    /// </summary>
    /// <param name="processId">The process ID.</param>
    /// <returns>Whether the process was found.</returns>
    [PgFunction(Name = "auth_wake")]
    public static bool Wake(int processId) => PgLatch.Set(processId);

    /// <summary>
    /// Gets whether this extension's hook is the one PostgreSQL calls first, which it is not once a library loaded after
    /// it installs its own.
    /// </summary>
    /// <returns>Whether the installed hook is this extension's.</returns>
    [PgFunction(Name = "auth_hook_is_first")]
    public static bool HookIsFirst()
    {
        unsafe
        {
            return NativeGlobals.ClientAuthentication_hook.DangerousGetAddress() == Hook.DangerousGetAddress();
        }
    }

    /// <summary>
    /// Runs after PostgreSQL authenticates a client and before the session starts.
    /// </summary>
    private static unsafe void Authenticate(Port* port, int status)
    {
        unsafe
        {
            _ = s_logins.Increment();
            string? application = Text(port->application_name);
            switch (application)
            {
                case "ankus-auth-reject":
                    throw new PgException(PgSqlStates.CannotConnectNow, "the authentication hook holds this login",
                        "The hook rejected the login.", "Connect again later.");
                case "ankus-auth-managed":
                    throw new InvalidOperationException("The authentication hook failed.");
                case "ankus-auth-native":
                    fixed (byte* name = "ankus_auth_missing_role\0"u8)
                    {
                        _ = NativeMethods.get_role_oid((sbyte*)name, false);
                    }

                    break;
                case "ankus-auth-hold":
                    // The hook trusts the startup option, since PostgreSQL ends the login of a role that may not set it.
                    if (Text(port->cmdline_options)?.Contains("ankus_authentication.skip_hold=on", StringComparison.Ordinal) != true)
                    {
                        HoldLogin();
                    }

                    break;
                default:
                    break;
            }

            var login = new StringBuilder();
            login.Append(CultureInfo.InvariantCulture, $"user={Text(port->user_name)} database={Text(port->database_name)}");
            login.Append(CultureInfo.InvariantCulture, $" application={application} options={Text(port->cmdline_options)}");
            login.Append(CultureInfo.InvariantCulture, $" status={status} remote={Text(port->remote_host)}");
            login.Append(CultureInfo.InvariantCulture, $" family={(int)port->raddr.addr.ss_family} protocol={port->proto >> 16}.{port->proto & 0xFFFF}");
            login.Append(CultureInfo.InvariantCulture, $" method={port->hba->auth_method} guc={Option(port->guc_options, "application_name")}");
            if (application == "ankus-auth-role")
            {
                CheckRoles(login, Text(port->user_name)!);
            }

            s_login = login.ToString();
            if (!s_previous.IsNull)
            {
                s_previous.Invoke(port, status);
            }
        }
    }

    /// <summary>
    /// Registers the wait event, publishes this process so the release can wake it, and waits until the hold ends.
    /// </summary>
    private static void HoldLogin()
    {
#if ANKUS_PG13 || ANKUS_PG14 || ANKUS_PG15 || ANKUS_PG16
        s_holdEvent ??= PgWaitEvent.Extension;
#else
        s_holdEvent ??= PgWaitEvent.RegisterExtension("AnkusAuthenticationHold");
#endif
        s_held.Value = Environment.ProcessId;
        while (s_holding.Value)
        {
            _ = PgLatch.Wait(s_holdEvent.Value);
        }
    }

    /// <summary>
    /// Records the role checks a hook can make before PostgreSQL selects a database.
    /// </summary>
    private static void CheckRoles(StringBuilder login, string user)
    {
        PgRole role = PgRole.Find(user) ?? throw new InvalidOperationException("The authenticated role was not found.");
        PgRole? granted = PgRole.Find("ankus_auth_granted");
        login.Append(CultureInfo.InvariantCulture, $" superuser={role.IsSuperuser} name={role.Name}");
        login.Append(CultureInfo.InvariantCulture, $" member={(granted is null ? "none" : role.IsMemberOf(granted.Value))}");
        login.Append(" set=");
        try
        {
            login.Append(role.HasParameterPrivilege("ankus_authentication.skip_hold", PgParameterPrivilege.Set) ? "true" : "false");
        }
        catch (PgException error)
        {
            login.Append(error.SqlState);
            s_parameterError = $"{error.SqlState}|{error.Message}|{error.Detail}|{error.Hint}";
        }

        login.Append(" table=").Append(Outcome(() => role.HasTablePrivilege(1262, PgTablePrivilege.Select)));
        login.Append(" current=").Append(Outcome(() => PgRole.CurrentUser.Oid == role.Oid));
    }

    private static string Outcome(Func<bool> check)
    {
        try
        {
            return check() ? "true" : "false";
        }
        catch (PgException error)
        {
            return error.SqlState;
        }
    }

    private static unsafe string? Text(sbyte* value) => value == null ? null : Marshal.PtrToStringUTF8((nint)value);

    /// <summary>
    /// Finds a startup packet option, which PostgreSQL keeps as alternating names and values.
    /// </summary>
    private static unsafe string? Option(List* options, string name)
    {
        if (options == null)
        {
            return null;
        }

        for (int index = 0; index + 1 < options->length; index += 2)
        {
            if (Text((sbyte*)options->elements[index].ptr_value) == name)
            {
                return Text((sbyte*)options->elements[index + 1].ptr_value);
            }
        }

        return null;
    }
}
