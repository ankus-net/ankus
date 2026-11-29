using System;
using System.Collections.Generic;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Owns a PostgreSQL tsvector, a sorted set of lexemes with their positions, as the bytes PostgreSQL stores, as pgrx's
/// <c>TsVectorBuf</c> does. The default value is the empty tsvector.
/// </summary>
/// <remarks>
/// Equality compares the stored bytes, which PostgreSQL keeps sorted and unique, so values it built are equal when it
/// considers them equal. Parsing, formatting, matching, ranking and ordering call PostgreSQL, so they need a backend
/// callback.
/// </remarks>
public readonly record struct PgTsVector : IComparable<PgTsVector>
{
    // An empty tsvector stores only its zero lexeme count.
    private static readonly byte[] s_empty = new byte[4];
    private readonly byte[]? _payload;

    internal PgTsVector(byte[] payload) => _payload = payload;

    /// <summary>
    /// Gets the stored bytes without the varlena header.
    /// </summary>
    internal ReadOnlySpan<byte> Payload => _payload ?? s_empty;

    /// <summary>
    /// Gets the number of lexemes, as <c>length(tsvector)</c> does.
    /// </summary>
    public int Count => NativeBackend.TextSearch<int>(TextSearchOperation.Length, [SpiParameter.Create(this)]);

    /// <summary>
    /// Parses a tsvector's text, as a cast to <c>tsvector</c> does, without normalizing words.
    /// </summary>
    /// <param name="text">Lexemes such as <c>'fat':2 'rat':3</c>.</param>
    /// <returns>The tsvector.</returns>
    /// <exception cref="PgException">The text isn't a tsvector.</exception>
    public static PgTsVector Parse(string text)
        => NativeBackend.TextSearch<PgTsVector>(TextSearchOperation.ParseVector, [SpiParameter.Create(text)]);

    /// <summary>
    /// Normalizes a document with the current configuration, as <c>to_tsvector</c> does.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>The document's lexemes.</returns>
    public static PgTsVector FromText(string document) => FromText(PgTsConfig.Current, document);

    /// <summary>
    /// Normalizes a document with a configuration, as <c>to_tsvector(config, document)</c> does.
    /// </summary>
    /// <param name="config">The configuration.</param>
    /// <param name="document">The document.</param>
    /// <returns>The document's lexemes.</returns>
    public static PgTsVector FromText(PgTsConfig config, string document)
        => NativeBackend.TextSearch<PgTsVector>(TextSearchOperation.ToVector, [SpiParameter.Create(config.Oid), SpiParameter.Create(document)]);

    /// <summary>
    /// Tests whether this document matches a query, as <c>@@</c> does.
    /// </summary>
    /// <param name="query">The query.</param>
    /// <returns>Whether the document matches.</returns>
    public bool Matches(PgTsQuery query)
        => NativeBackend.TextSearch<bool>(TextSearchOperation.Match, [SpiParameter.Create(this), SpiParameter.Create(query)]);

    /// <summary>
    /// Concatenates two documents, as <c>||</c> does, shifting the second's positions past the first's.
    /// </summary>
    /// <param name="other">The document that follows.</param>
    /// <returns>The concatenation.</returns>
    public PgTsVector Concat(PgTsVector other)
        => NativeBackend.TextSearch<PgTsVector>(TextSearchOperation.Concat, [SpiParameter.Create(this), SpiParameter.Create(other)]);

    /// <summary>
    /// Ranks this document for a query by the frequency of its matching lexemes, as <c>ts_rank</c> does.
    /// </summary>
    /// <param name="query">The query.</param>
    /// <returns>The rank.</returns>
    public float Rank(PgTsQuery query)
        => NativeBackend.TextSearch<float>(TextSearchOperation.Rank, [SpiParameter.Create(this), SpiParameter.Create(query)]);

    /// <summary>
    /// Ranks this document for a query with label weights and a normalization, as <c>ts_rank(weights, ...)</c> does.
    /// </summary>
    /// <param name="query">The query.</param>
    /// <param name="weights">The label weights, or null for PostgreSQL's defaults.</param>
    /// <param name="normalization">How the rank is normalized by document length.</param>
    /// <returns>The rank.</returns>
    public float Rank(PgTsQuery query, PgTsRankWeights? weights, PgTsRankNormalization normalization)
        => Rank(query, weights, normalization, TextSearchOperation.RankNormalized, TextSearchOperation.RankWeighted);

    /// <summary>
    /// Ranks this document for a query by the proximity of its matching lexemes, as <c>ts_rank_cd</c> does. The document
    /// needs positions.
    /// </summary>
    /// <param name="query">The query.</param>
    /// <returns>The rank.</returns>
    public float RankCoverDensity(PgTsQuery query)
        => NativeBackend.TextSearch<float>(TextSearchOperation.RankCoverDensity, [SpiParameter.Create(this), SpiParameter.Create(query)]);

    /// <summary>
    /// Ranks this document for a query by proximity, with label weights and a normalization, as
    /// <c>ts_rank_cd(weights, ...)</c> does.
    /// </summary>
    /// <param name="query">The query.</param>
    /// <param name="weights">The label weights, or null for PostgreSQL's defaults.</param>
    /// <param name="normalization">How the rank is normalized by document length.</param>
    /// <returns>The rank.</returns>
    public float RankCoverDensity(PgTsQuery query, PgTsRankWeights? weights, PgTsRankNormalization normalization)
        => Rank(query, weights, normalization, TextSearchOperation.RankCoverDensityNormalized, TextSearchOperation.RankCoverDensityWeighted);

    /// <summary>
    /// Reads the lexemes in stored order, each with its positions and labels, as pgrx's <c>TsVector::lexemes</c> does.
    /// </summary>
    /// <returns>The lexemes.</returns>
    public IReadOnlyList<PgTsLexeme> GetLexemes()
        => TextSearchPayload.Lexemes(NativeBackend.TextSearch<byte[]>(TextSearchOperation.Lexemes, [SpiParameter.Create(this)]));

    /// <summary>
    /// Orders two tsvectors as PostgreSQL's comparison operators do.
    /// </summary>
    /// <param name="other">The other tsvector.</param>
    /// <returns>A negative, zero or positive comparison.</returns>
    public int CompareTo(PgTsVector other)
        => NativeBackend.TextSearch<int>(TextSearchOperation.CompareVectors, [SpiParameter.Create(this), SpiParameter.Create(other)]);

    /// <summary>
    /// Compares the stored bytes.
    /// </summary>
    /// <param name="other">The other tsvector.</param>
    /// <returns>Whether both store the same bytes.</returns>
    public bool Equals(PgTsVector other) => Payload.SequenceEqual(other.Payload);

    /// <summary>
    /// Hashes the stored bytes, consistent with equality.
    /// </summary>
    /// <returns>The hash.</returns>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(Payload);
        return hash.ToHashCode();
    }

    /// <summary>
    /// Formats the tsvector as PostgreSQL does, such as <c>'fat':2 'rat':3</c>.
    /// </summary>
    /// <returns>The text.</returns>
    public override string ToString()
        => NativeBackend.TextSearch<string>(TextSearchOperation.FormatVector, [SpiParameter.Create(this)]);

    /// <summary>
    /// Concatenates two documents, as <c>||</c> does.
    /// </summary>
    /// <param name="left">The first document.</param>
    /// <param name="right">The document that follows.</param>
    /// <returns>The concatenation.</returns>
    public static PgTsVector operator |(PgTsVector left, PgTsVector right) => left.Concat(right);

    /// <summary>
    /// Orders two tsvectors as PostgreSQL does.
    /// </summary>
    /// <param name="left">The left tsvector.</param>
    /// <param name="right">The right tsvector.</param>
    /// <returns>Whether the left sorts first.</returns>
    public static bool operator <(PgTsVector left, PgTsVector right) => left.CompareTo(right) < 0;

    /// <summary>
    /// Orders two tsvectors as PostgreSQL does.
    /// </summary>
    /// <param name="left">The left tsvector.</param>
    /// <param name="right">The right tsvector.</param>
    /// <returns>Whether the left sorts last.</returns>
    public static bool operator >(PgTsVector left, PgTsVector right) => left.CompareTo(right) > 0;

    /// <summary>
    /// Orders two tsvectors as PostgreSQL does.
    /// </summary>
    /// <param name="left">The left tsvector.</param>
    /// <param name="right">The right tsvector.</param>
    /// <returns>Whether the left doesn't sort last.</returns>
    public static bool operator <=(PgTsVector left, PgTsVector right) => left.CompareTo(right) <= 0;

    /// <summary>
    /// Orders two tsvectors as PostgreSQL does.
    /// </summary>
    /// <param name="left">The left tsvector.</param>
    /// <param name="right">The right tsvector.</param>
    /// <returns>Whether the left doesn't sort first.</returns>
    public static bool operator >=(PgTsVector left, PgTsVector right) => left.CompareTo(right) >= 0;

    private float Rank(PgTsQuery query, PgTsRankWeights? weights, PgTsRankNormalization normalization, TextSearchOperation normalized,
        TextSearchOperation weighted)
        => weights is PgTsRankWeights labels
            ? NativeBackend.TextSearch<float>(weighted, [SpiParameter.Create(labels.ToArray()), SpiParameter.Create(this), SpiParameter.Create(query),
                SpiParameter.Create((int)normalization)])
            : NativeBackend.TextSearch<float>(normalized, [SpiParameter.Create(this), SpiParameter.Create(query), SpiParameter.Create((int)normalization)]);
}
