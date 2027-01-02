namespace Ankus;

/// <summary>
/// Selects a privilege on a configuration parameter, as <c>has_parameter_privilege</c> names them.
/// </summary>
public enum PgParameterPrivilege
{
    /// <summary>
    /// Sets the parameter in a session with <c>SET</c>, or as a startup option, when only superusers could otherwise.
    /// </summary>
    Set,

    /// <summary>
    /// Sets the parameter with <c>ALTER SYSTEM</c>.
    /// </summary>
    AlterSystem,
}
