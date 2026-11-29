using System;
using System.Text;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Identifies a text search configuration, a <c>regconfig</c>, which decides how documents and queries become lexemes.
/// </summary>
/// <param name="Oid">The configuration's catalog OID.</param>
public readonly record struct PgTsConfig(uint Oid)
{
    /// <summary>
    /// Gets the configuration that the <c>default_text_search_config</c> setting names. PostgreSQL raises an error if it
    /// names none.
    /// </summary>
    /// <exception cref="PgException">The setting names no configuration.</exception>
    public static PgTsConfig Current => new(NativeBackend.TextSearch<uint>(TextSearchOperation.CurrentConfig, []));

    /// <summary>
    /// Looks up a configuration by its possibly schema-qualified name, as the <c>regconfig</c> cast does, as pgrx's
    /// <c>TsConfig::by_name</c> does.
    /// </summary>
    /// <param name="name">The configuration's name, such as <c>english</c> or <c>pg_catalog.simple</c>.</param>
    /// <param name="config">The configuration, when found.</param>
    /// <returns>
    /// Whether the name names a configuration. A malformed name, one the database encoding can't hold, <c>-</c>, or a
    /// string of digits, which the cast reads as an OID, names none.
    /// </returns>
    public static bool TryFind(string name, out PgTsConfig config)
    {
        ArgumentNullException.ThrowIfNull(name);
        config = default;
        if (name == "-" || name.Contains('\0', StringComparison.Ordinal) || name.Length != 0 && !name.AsSpan().ContainsAnyExceptInRange('0', '9'))
        {
            return false;
        }

        try
        {
            config = new PgTsConfig(NativeInputRecovery.Run(() => NativeBackend.TextSearch<uint>(TextSearchOperation.FindConfig,
                [SpiParameter.Create(name)])));
            return true;
        }
        // Before PostgreSQL 16 a missing schema raises 3F000; later versions report the configuration as undefined.
        catch (PgException error) when ((error.NativeFlags & NativeErrorFlags.Unrecovered) == 0 &&
            error.SqlState is "42704" or "3F000" or "42602" or "42601" or "0A000" or "22021")
        {
            return false;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }
}
