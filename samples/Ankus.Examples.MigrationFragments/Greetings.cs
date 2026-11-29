[assembly: PgSql("greeting_log", """
    CREATE TABLE greeting_log (
        greeting text NOT NULL,
        shouted boolean NOT NULL DEFAULT false
    );
    CREATE INDEX greeting_log_shouted ON greeting_log (shouted);
    """)]

namespace Ankus.Examples.MigrationFragments;

/// <summary>
/// Holds what a new installation gets, which the SDK generates from this code. An existing database only gets what the
/// upgrade scripts add, so every change appears twice: here, and as SQL under <c>sql/</c>.
/// </summary>
public static class Greetings
{
    /// <summary>
    /// Greets someone; part of the first release, 1.0.0.
    /// </summary>
    /// <param name="name">The name to greet.</param>
    /// <returns>The greeting.</returns>
    [PgFunction]
    public static string Greet(string name) => $"Hello, {name}!";

    /// <summary>
    /// Says goodbye; released in 1.1.0, which existing databases get from <c>sql/ankus_migration_fragments--1.0.0--1.1.0.sql</c>.
    /// </summary>
    /// <param name="name">The name to bid farewell.</param>
    /// <returns>The farewell.</returns>
    [PgFunction]
    public static string Farewell(string name) => $"Goodbye, {name}!";

    /// <summary>
    /// Shouts a message; not released yet, so existing databases get it from <c>sql/unreleased/101.add_shout.sql</c>.
    /// The <c>greeting_log</c> table and its index come from fragments 102 and 98.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <returns>The message in upper case.</returns>
    [PgFunction]
    public static string Shout(string message) => message.ToUpperInvariant();
}
