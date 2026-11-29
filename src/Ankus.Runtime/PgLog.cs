using System;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Reports through PostgreSQL's client and server diagnostics on the active backend thread.
/// </summary>
public static partial class PgLog
{
    /// <summary>
    /// Tests PostgreSQL's current reporting thresholds before formatting a message.
    /// </summary>
    /// <param name="level">The reporting severity.</param>
    /// <returns>Whether PostgreSQL would process this level for either destination.</returns>
    public static bool IsEnabled(PgLogLevel level)
    {
        ValidateLevel(level);
        return NativeLog.IsEnabled(level);
    }

    /// <summary>
    /// Reports literal text. ERROR throws PgException; FATAL and PANIC unwind to the generated native boundary before reporting.
    /// </summary>
    /// <param name="level">The reporting severity.</param>
    /// <param name="message">The primary message.</param>
    public static void Write(PgLogLevel level, string message) => Write(level, new PgDiagnostic(message));

    /// <summary>
    /// Reports an interpolated message, evaluating and formatting its expressions only when PostgreSQL would report
    /// the level, as pgrx's logging macros do. ERROR throws PgException; FATAL and PANIC unwind to the generated native
    /// boundary before reporting.
    /// </summary>
    /// <param name="level">The reporting severity.</param>
    /// <param name="message">The interpolated primary message.</param>
    public static void Write(PgLogLevel level, [InterpolatedStringHandlerArgument(nameof(level))] ref PgLogInterpolatedStringHandler message)
    {
        if (message.IsEnabled)
        {
            Write(level, message.ToStringAndClear());
        }
    }

    /// <summary>
    /// Reports structured diagnostics using PostgreSQL's filtering and routing rules.
    /// Terminal reports remain pending until the native boundary even if extension code catches their managed exception.
    /// </summary>
    /// <remarks>
    /// Messages below ERROR defer PostgreSQL interrupts while the native reporter emits the message.
    /// Call <see cref="PgInterrupts.Check"/> periodically in loops that otherwise only report messages.
    /// Reporting failures still follow the ordinary native error recovery contract.
    /// </remarks>
    /// <param name="level">The reporting severity.</param>
    /// <param name="diagnostic">The message and optional diagnostic fields.</param>
    public static void Write(PgLogLevel level, PgDiagnostic diagnostic)
    {
        if (IsErrorOrAbove(level))
        {
            throw CreateTerminal(level, diagnostic);
        }

        ValidateDiagnostic(level, diagnostic);
        NativeLog.Report(level, diagnostic);
    }

    /// <summary>
    /// Creates an error after validating its capability and retains terminal intent before managed unwinding.
    /// </summary>
    /// <param name="level">ERROR, FATAL or PANIC.</param>
    /// <param name="diagnostic">The owned message and exact diagnostic fields.</param>
    /// <returns>The exception to throw without a normally returning terminal-report path.</returns>
    private static Exception CreateTerminal(PgLogLevel level, PgDiagnostic diagnostic)
    {
        ValidateDiagnostic(level, diagnostic);
        if (level == PgLogLevel.Error)
        {
            return diagnostic.ToException();
        }

        var terminal = new PgTerminalException(level, diagnostic);
        NativeLog.RecordTerminal(terminal);
        return terminal;
    }

    /// <summary>
    /// Validates a report before filtering, native encoding or managed error construction.
    /// </summary>
    /// <param name="level">The reporting severity.</param>
    /// <param name="diagnostic">The message and optional SQLSTATE.</param>
    private static void ValidateDiagnostic(PgLogLevel level, PgDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        ValidateLevel(level);
        NativeLog.CheckAccess(terminal: IsErrorOrAbove(level));
        if (diagnostic.SqlState is string state &&
            (state.Length != 5 || state.Any(static value => value is not (>= '0' and <= '9' or >= 'A' and <= 'Z')) ||
            (IsErrorOrAbove(level) && state == "00000")))
        {
            throw new ArgumentException("SQLSTATE must contain five uppercase ASCII letters or digits; errors cannot use 00000.",
                nameof(diagnostic));
        }
    }

    /// <summary>
    /// Reports whether a severity ends the statement or the session, which <see cref="PgLogLevel.WarningClientOnly"/>
    /// doesn't although it follows <see cref="PgLogLevel.Panic"/>.
    /// </summary>
    /// <param name="level">A validated severity.</param>
    /// <returns>Whether the level is ERROR or above.</returns>
    internal static bool IsErrorOrAbove(PgLogLevel level) => level is >= PgLogLevel.Error and not PgLogLevel.WarningClientOnly;

    /// <summary>
    /// Reports whether a severity ends the session or the cluster.
    /// </summary>
    /// <param name="level">A validated severity.</param>
    /// <returns>Whether the level is FATAL, FATAL_CLIENT_ONLY or PANIC.</returns>
    internal static bool IsTerminal(PgLogLevel level) => level is PgLogLevel.Fatal or PgLogLevel.FatalClientOnly or PgLogLevel.Panic;

    private static void ValidateLevel(PgLogLevel level)
    {
        if (level is < PgLogLevel.Debug5 or > PgLogLevel.FatalClientOnly)
        {
            throw new ArgumentOutOfRangeException(nameof(level));
        }

        // A server without the level would report it as another, so it is rejected instead.
        int required = level switch
        {
            PgLogLevel.WarningClientOnly => 14,
            PgLogLevel.FatalClientOnly => 19,
            _ => 0,
        };
        if (required != 0 && NativeBackend.GetPostgresMajor() < required)
        {
            throw new ArgumentOutOfRangeException(nameof(level), level,
                string.Create(CultureInfo.InvariantCulture, $"{level} requires PostgreSQL {required} or later."));
        }
    }
}
