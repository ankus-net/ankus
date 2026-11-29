namespace Ankus;

/// <summary>
/// Selects a PostgreSQL text search routine within the native guard, in the native table's order.
/// </summary>
internal enum TextSearchOperation
{
    /// <summary>
    /// Parses text with <c>tsvectorin</c>.
    /// </summary>
    ParseVector,

    /// <summary>
    /// Parses text with <c>tsqueryin</c>.
    /// </summary>
    ParseQuery,

    /// <summary>
    /// Formats a tsvector with <c>tsvectorout</c>.
    /// </summary>
    FormatVector,

    /// <summary>
    /// Formats a tsquery with <c>tsqueryout</c>.
    /// </summary>
    FormatQuery,

    /// <summary>
    /// Normalizes a document with <c>to_tsvector</c> and a configuration.
    /// </summary>
    ToVector,

    /// <summary>
    /// Parses a query with <c>to_tsquery</c> and a configuration.
    /// </summary>
    ToQuery,

    /// <summary>
    /// Matches every word of text with <c>plainto_tsquery</c>.
    /// </summary>
    PlainToQuery,

    /// <summary>
    /// Matches the words of text as a phrase with <c>phraseto_tsquery</c>.
    /// </summary>
    PhraseToQuery,

    /// <summary>
    /// Parses web search syntax with <c>websearch_to_tsquery</c>.
    /// </summary>
    WebSearchToQuery,

    /// <summary>
    /// Matches a tsvector against a tsquery, as <c>@@</c> does.
    /// </summary>
    Match,

    /// <summary>
    /// Concatenates two tsvectors, as <c>||</c> does.
    /// </summary>
    Concat,

    /// <summary>
    /// Combines two queries with <c>&amp;</c>.
    /// </summary>
    And,

    /// <summary>
    /// Combines two queries with <c>|</c>.
    /// </summary>
    Or,

    /// <summary>
    /// Negates a query with <c>!</c>.
    /// </summary>
    Not,

    /// <summary>
    /// Combines two queries with <c>&lt;N&gt;</c>.
    /// </summary>
    FollowedBy,

    /// <summary>
    /// Ranks a document with <c>ts_rank</c>.
    /// </summary>
    Rank,

    /// <summary>
    /// Ranks a document with <c>ts_rank</c> and a normalization.
    /// </summary>
    RankNormalized,

    /// <summary>
    /// Ranks a document with <c>ts_rank</c>, label weights and a normalization.
    /// </summary>
    RankWeighted,

    /// <summary>
    /// Ranks a document with <c>ts_rank_cd</c>.
    /// </summary>
    RankCoverDensity,

    /// <summary>
    /// Ranks a document with <c>ts_rank_cd</c> and a normalization.
    /// </summary>
    RankCoverDensityNormalized,

    /// <summary>
    /// Ranks a document with <c>ts_rank_cd</c>, label weights and a normalization.
    /// </summary>
    RankCoverDensityWeighted,

    /// <summary>
    /// Orders two tsvectors with <c>tsvector_cmp</c>.
    /// </summary>
    CompareVectors,

    /// <summary>
    /// Orders two tsqueries with <c>tsquery_cmp</c>.
    /// </summary>
    CompareQueries,

    /// <summary>
    /// Counts a tsvector's lexemes with <c>length</c>.
    /// </summary>
    Length,

    /// <summary>
    /// Reads the configuration that <c>default_text_search_config</c> names.
    /// </summary>
    CurrentConfig,

    /// <summary>
    /// Looks up a configuration by name with <c>regconfigin</c>.
    /// </summary>
    FindConfig,

    /// <summary>
    /// Reads a tsvector's lexemes and positions.
    /// </summary>
    Lexemes,

    /// <summary>
    /// Reads a tsquery's items.
    /// </summary>
    Items,
}
