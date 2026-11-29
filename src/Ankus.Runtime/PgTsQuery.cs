using System;
using System.Collections.Generic;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Owns a PostgreSQL tsquery, lexemes combined with Boolean and phrase operators, as the bytes PostgreSQL stores, as
/// pgrx's <c>TsQueryBuf</c> does. The default value is the empty tsquery.
/// </summary>
/// <remarks>
/// Equality and hashing follow PostgreSQL's comparison, which ignores an operand's labels and prefix flag, so
/// <c>'a:A'</c> equals <c>'a'</c>, as in SQL and pgrx. Except for identical stored bytes they call PostgreSQL, as parsing,
/// formatting, combining and ordering do, so they need a backend callback.
/// </remarks>
public readonly record struct PgTsQuery : IComparable<PgTsQuery>
{
    // An empty tsquery stores only its zero item count.
    private static readonly byte[] s_empty = new byte[4];
    private readonly byte[]? _payload;

    internal PgTsQuery(byte[] payload) => _payload = payload;

    /// <summary>
    /// Gets the stored bytes without the varlena header.
    /// </summary>
    internal ReadOnlySpan<byte> Payload => _payload ?? s_empty;

    /// <summary>
    /// Parses a tsquery's text, as a cast to <c>tsquery</c> does, without normalizing words.
    /// </summary>
    /// <param name="text">A query such as <c>'fat' &amp; ('rat' | 'cat')</c>.</param>
    /// <returns>The tsquery.</returns>
    /// <exception cref="PgException">The text isn't a tsquery.</exception>
    public static PgTsQuery Parse(string text)
        => NativeBackend.TextSearch<PgTsQuery>(TextSearchOperation.ParseQuery, [SpiParameter.Create(text)]);

    /// <summary>
    /// Parses a query with the current configuration, normalizing its words, as <c>to_tsquery</c> does.
    /// </summary>
    /// <param name="text">A query such as <c>fat &amp; rats</c>.</param>
    /// <returns>The tsquery.</returns>
    /// <exception cref="PgException">The text isn't a query, SQLSTATE 42601.</exception>
    public static PgTsQuery FromText(string text) => FromText(PgTsConfig.Current, text);

    /// <summary>
    /// Parses a query with a configuration, as <c>to_tsquery(config, text)</c> does.
    /// </summary>
    /// <param name="config">The configuration.</param>
    /// <param name="text">The query.</param>
    /// <returns>The tsquery.</returns>
    /// <exception cref="PgException">The text isn't a query, SQLSTATE 42601.</exception>
    public static PgTsQuery FromText(PgTsConfig config, string text) => Construct(TextSearchOperation.ToQuery, config, text);

    /// <summary>
    /// Matches every word of plain text with the current configuration, as <c>plainto_tsquery</c> does.
    /// </summary>
    /// <param name="text">The words.</param>
    /// <returns>The tsquery.</returns>
    public static PgTsQuery FromPlainText(string text) => FromPlainText(PgTsConfig.Current, text);

    /// <summary>
    /// Matches every word of plain text with a configuration, as <c>plainto_tsquery(config, text)</c> does.
    /// </summary>
    /// <param name="config">The configuration.</param>
    /// <param name="text">The words.</param>
    /// <returns>The tsquery.</returns>
    public static PgTsQuery FromPlainText(PgTsConfig config, string text) => Construct(TextSearchOperation.PlainToQuery, config, text);

    /// <summary>
    /// Matches the words of plain text as a phrase with the current configuration, as <c>phraseto_tsquery</c> does.
    /// </summary>
    /// <param name="text">The words.</param>
    /// <returns>The tsquery.</returns>
    public static PgTsQuery FromPhraseText(string text) => FromPhraseText(PgTsConfig.Current, text);

    /// <summary>
    /// Matches the words of plain text as a phrase with a configuration, as <c>phraseto_tsquery(config, text)</c> does.
    /// </summary>
    /// <param name="config">The configuration.</param>
    /// <param name="text">The words.</param>
    /// <returns>The tsquery.</returns>
    public static PgTsQuery FromPhraseText(PgTsConfig config, string text) => Construct(TextSearchOperation.PhraseToQuery, config, text);

    /// <summary>
    /// Parses web search syntax with the current configuration, as <c>websearch_to_tsquery</c> does: quoted phrases,
    /// <c>or</c> and a leading <c>-</c>.
    /// </summary>
    /// <param name="text">The search.</param>
    /// <returns>The tsquery.</returns>
    public static PgTsQuery FromWebSearchText(string text) => FromWebSearchText(PgTsConfig.Current, text);

    /// <summary>
    /// Parses web search syntax with a configuration, as <c>websearch_to_tsquery(config, text)</c> does.
    /// </summary>
    /// <param name="config">The configuration.</param>
    /// <param name="text">The search.</param>
    /// <returns>The tsquery.</returns>
    public static PgTsQuery FromWebSearchText(PgTsConfig config, string text) => Construct(TextSearchOperation.WebSearchToQuery, config, text);

    /// <summary>
    /// Matches documents that match both queries, as <c>&amp;&amp;</c> does.
    /// </summary>
    /// <param name="other">The other query.</param>
    /// <returns>The combined query.</returns>
    public PgTsQuery And(PgTsQuery other) => Combine(TextSearchOperation.And, other);

    /// <summary>
    /// Matches documents that match either query, as <c>||</c> does.
    /// </summary>
    /// <param name="other">The other query.</param>
    /// <returns>The combined query.</returns>
    public PgTsQuery Or(PgTsQuery other) => Combine(TextSearchOperation.Or, other);

    /// <summary>
    /// Matches documents that don't match this query, as <c>!!</c> does.
    /// </summary>
    /// <returns>The negated query.</returns>
    public PgTsQuery Not() => NativeBackend.TextSearch<PgTsQuery>(TextSearchOperation.Not, [SpiParameter.Create(this)]);

    /// <summary>
    /// Matches documents where a match of the other query follows a match of this one, as <c>&lt;-&gt;</c> or
    /// <c>tsquery_phrase(this, other, distance)</c> does.
    /// </summary>
    /// <param name="other">The query that follows.</param>
    /// <param name="distance">How many positions later it follows, from 0 to 16384.</param>
    /// <returns>The phrase query.</returns>
    public PgTsQuery FollowedBy(PgTsQuery other, int distance = 1)
        => NativeBackend.TextSearch<PgTsQuery>(TextSearchOperation.FollowedBy, [SpiParameter.Create(this), SpiParameter.Create(other),
            SpiParameter.Create(distance)]);

    /// <summary>
    /// Reads the items in stored prefix order, as pgrx's <c>TsQuery::items</c> does: each operator precedes its right
    /// operand, then its left.
    /// </summary>
    /// <returns>The items.</returns>
    public IReadOnlyList<PgTsQueryItem> GetItems()
        => TextSearchPayload.Items(NativeBackend.TextSearch<byte[]>(TextSearchOperation.Items, [SpiParameter.Create(this)]));

    /// <summary>
    /// Orders two tsqueries as PostgreSQL's comparison operators do.
    /// </summary>
    /// <param name="other">The other tsquery.</param>
    /// <returns>A negative, zero or positive comparison.</returns>
    public int CompareTo(PgTsQuery other)
        => NativeBackend.TextSearch<int>(TextSearchOperation.CompareQueries, [SpiParameter.Create(this), SpiParameter.Create(other)]);

    /// <summary>
    /// Compares two tsqueries as PostgreSQL's <c>=</c> does.
    /// </summary>
    /// <param name="other">The other tsquery.</param>
    /// <returns>Whether PostgreSQL considers them equal.</returns>
    public bool Equals(PgTsQuery other) => Payload.SequenceEqual(other.Payload) || CompareTo(other) == 0;

    /// <summary>
    /// Hashes the operands' text and the operators in stored order, which PostgreSQL's comparison distinguishes, as
    /// pgrx's hash does.
    /// </summary>
    /// <returns>The hash.</returns>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        IReadOnlyList<PgTsQueryItem> items = GetItems();
        hash.Add(items.Count);
        foreach (PgTsQueryItem item in items)
        {
            hash.Add(item.Operand, StringComparer.Ordinal);
            hash.Add(item.Operator);
            hash.Add(item.Distance);
        }

        return hash.ToHashCode();
    }

    /// <summary>
    /// Formats the tsquery as PostgreSQL does, such as <c>'fat' &amp; 'rat'</c>.
    /// </summary>
    /// <returns>The text.</returns>
    public override string ToString()
        => NativeBackend.TextSearch<string>(TextSearchOperation.FormatQuery, [SpiParameter.Create(this)]);

    /// <summary>
    /// Matches documents that match both queries.
    /// </summary>
    /// <param name="left">The first query.</param>
    /// <param name="right">The second query.</param>
    /// <returns>The combined query.</returns>
    public static PgTsQuery operator &(PgTsQuery left, PgTsQuery right) => left.And(right);

    /// <summary>
    /// Matches documents that match either query.
    /// </summary>
    /// <param name="left">The first query.</param>
    /// <param name="right">The second query.</param>
    /// <returns>The combined query.</returns>
    public static PgTsQuery operator |(PgTsQuery left, PgTsQuery right) => left.Or(right);

    /// <summary>
    /// Matches documents that don't match the query.
    /// </summary>
    /// <param name="query">The query.</param>
    /// <returns>The negated query.</returns>
    public static PgTsQuery operator !(PgTsQuery query) => query.Not();

    /// <summary>
    /// Orders two tsqueries as PostgreSQL does.
    /// </summary>
    /// <param name="left">The left tsquery.</param>
    /// <param name="right">The right tsquery.</param>
    /// <returns>Whether the left sorts first.</returns>
    public static bool operator <(PgTsQuery left, PgTsQuery right) => left.CompareTo(right) < 0;

    /// <summary>
    /// Orders two tsqueries as PostgreSQL does.
    /// </summary>
    /// <param name="left">The left tsquery.</param>
    /// <param name="right">The right tsquery.</param>
    /// <returns>Whether the left sorts last.</returns>
    public static bool operator >(PgTsQuery left, PgTsQuery right) => left.CompareTo(right) > 0;

    /// <summary>
    /// Orders two tsqueries as PostgreSQL does.
    /// </summary>
    /// <param name="left">The left tsquery.</param>
    /// <param name="right">The right tsquery.</param>
    /// <returns>Whether the left doesn't sort last.</returns>
    public static bool operator <=(PgTsQuery left, PgTsQuery right) => left.CompareTo(right) <= 0;

    /// <summary>
    /// Orders two tsqueries as PostgreSQL does.
    /// </summary>
    /// <param name="left">The left tsquery.</param>
    /// <param name="right">The right tsquery.</param>
    /// <returns>Whether the left doesn't sort first.</returns>
    public static bool operator >=(PgTsQuery left, PgTsQuery right) => left.CompareTo(right) >= 0;

    private static PgTsQuery Construct(TextSearchOperation operation, PgTsConfig config, string text)
        => NativeBackend.TextSearch<PgTsQuery>(operation, [SpiParameter.Create(config.Oid), SpiParameter.Create(text)]);

    private PgTsQuery Combine(TextSearchOperation operation, PgTsQuery other)
        => NativeBackend.TextSearch<PgTsQuery>(operation, [SpiParameter.Create(this), SpiParameter.Create(other)]);
}
