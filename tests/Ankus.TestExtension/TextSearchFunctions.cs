using System.Globalization;
using System.Text;

namespace Ankus.TestExtension;

/// <summary>
/// Exercises tsvector and tsquery values and operations, as pgrx 0.20's text search tests do.
/// </summary>
[PgSchema("text_search")]
public static class TextSearchFunctions
{
    /// <summary>
    /// Returns a tsvector argument unchanged.
    /// </summary>
    /// <param name="value">The tsvector, which may be toasted or packed.</param>
    /// <returns>The same tsvector.</returns>
    [PgFunction]
    public static PgTsVector VectorEcho(PgTsVector value) => value;

    /// <summary>
    /// Returns a tsquery argument unchanged.
    /// </summary>
    /// <param name="value">The tsquery.</param>
    /// <returns>The same tsquery.</returns>
    [PgFunction]
    public static PgTsQuery QueryEcho(PgTsQuery value) => value;

    /// <summary>
    /// Tests a nullable tsquery for SQL NULL.
    /// </summary>
    /// <param name="value">The tsquery or NULL.</param>
    /// <returns>Whether it is NULL.</returns>
    [PgFunction]
    public static bool QueryIsNull(PgTsQuery? value) => value is null;

    /// <summary>
    /// Returns a tsvector array unchanged.
    /// </summary>
    /// <param name="values">The tsvectors.</param>
    /// <returns>The same tsvectors.</returns>
    [PgFunction]
    public static PgTsVector[] VectorArray(PgTsVector[] values) => values;

    /// <summary>
    /// Counts a tsvector's lexemes and tests it for emptiness.
    /// </summary>
    /// <param name="value">The tsvector.</param>
    /// <returns>The count and whether it equals the default tsvector.</returns>
    [PgFunction]
    public static string VectorCount(PgTsVector value) => $"{value.Count}|{value == default}";

    /// <summary>
    /// Parses and formats a tsvector and a tsquery, and reports their parse errors.
    /// </summary>
    /// <param name="vector">The tsvector text.</param>
    /// <param name="query">The tsquery text.</param>
    /// <returns>Each formatted value, or its parse error's SQLSTATE.</returns>
    [PgFunction]
    public static string Formats(string vector, string query)
        => Attempt(() => PgTsVector.Parse(vector).ToString()) + "|" + Attempt(() => PgTsQuery.Parse(query).ToString());

    /// <summary>
    /// Normalizes a document and builds each kind of query from text with a named configuration.
    /// </summary>
    /// <param name="config">The configuration's name.</param>
    /// <param name="text">The document and query text.</param>
    /// <returns>The tsvector and the four queries, separated by tabs, since a query's text holds bars.</returns>
    [PgFunction]
    public static string Construct(string config, string text)
    {
        if (!PgTsConfig.TryFind(config, out PgTsConfig found))
        {
            return "missing";
        }

        return string.Join("\t", PgTsVector.FromText(found, text), Attempt(() => PgTsQuery.FromText(found, text).ToString()),
            PgTsQuery.FromPlainText(found, text), PgTsQuery.FromPhraseText(found, text), PgTsQuery.FromWebSearchText(found, text));
    }

    /// <summary>
    /// Looks up configurations by name, keeps working after each failed lookup, and compares the current one with SQL.
    /// </summary>
    /// <returns>Each lookup's result, then whether the current configuration is the setting's.</returns>
    [PgFunction]
    public static string Configurations()
    {
        var results = new StringBuilder();
        foreach (string name in new[] { "english", "pg_catalog.simple", "missing", "nope.english", "-", "3748", "a.b.c", "" })
        {
            results.Append(PgTsConfig.TryFind(name, out PgTsConfig found) ? found.Oid.ToString(CultureInfo.InvariantCulture) : "none").Append(',');
        }

        uint current = Spi.ExecuteScalar<uint>("SELECT current_setting('default_text_search_config')::regconfig::oid");
        return results.ToString() + (PgTsConfig.Current.Oid == current);
    }

    /// <summary>
    /// Matches, concatenates and ranks with the managed operations.
    /// </summary>
    /// <param name="vector">The document.</param>
    /// <param name="other">A document to concatenate.</param>
    /// <param name="query">The query.</param>
    /// <returns>The match, the concatenation, and the four ranks with and without options.</returns>
    [PgFunction]
    public static string Operate(PgTsVector vector, PgTsVector other, PgTsQuery query)
    {
        var weights = new PgTsRankWeights(0.9f, 0.5f, 0.3f, 0.05f);
        PgTsRankNormalization normalization = PgTsRankNormalization.LogLength | PgTsRankNormalization.RankPlusOne;
        return string.Join("\t", vector.Matches(query), vector | other, Format(vector.Rank(query)),
            Format(vector.Rank(query, weights, normalization)), Format(vector.Rank(query, null, PgTsRankNormalization.Length)),
            Format(vector.RankCoverDensity(query)), Format(vector.RankCoverDensity(query, weights, normalization)));
    }

    /// <summary>
    /// Combines two queries with the managed operators.
    /// </summary>
    /// <param name="left">The left query.</param>
    /// <param name="right">The right query.</param>
    /// <returns>The and, or, not, phrase and distance-three phrase queries.</returns>
    [PgFunction]
    public static string Combine(PgTsQuery left, PgTsQuery right)
        => string.Join("\t", left & right, left | right, !left, left.FollowedBy(right), left.FollowedBy(right, 3));

    /// <summary>
    /// Compares two tsvectors and two tsqueries with the managed ordering, equality and hashing.
    /// </summary>
    /// <param name="leftVector">The left tsvector.</param>
    /// <param name="rightVector">The right tsvector.</param>
    /// <param name="leftQuery">The left tsquery.</param>
    /// <param name="rightQuery">The right tsquery.</param>
    /// <returns>Each pair's sign, equality, and whether equal values hash alike.</returns>
    [PgFunction]
    public static string Compare(PgTsVector leftVector, PgTsVector rightVector, PgTsQuery leftQuery, PgTsQuery rightQuery)
        => string.Join("\t", Math.Sign(leftVector.CompareTo(rightVector)), leftVector == rightVector,
            leftVector != rightVector || leftVector.GetHashCode() == rightVector.GetHashCode(), Math.Sign(leftQuery.CompareTo(rightQuery)),
            leftQuery == rightQuery, leftQuery != rightQuery || leftQuery.GetHashCode() == rightQuery.GetHashCode());

    /// <summary>
    /// Lists a tsvector's lexemes with their positions and labels.
    /// </summary>
    /// <param name="value">The tsvector.</param>
    /// <returns>Each lexeme and its positions, such as <c>a:1D,3B</c>, separated by spaces.</returns>
    [PgFunction]
    public static string Lexemes(PgTsVector value)
        => string.Join(" ", value.GetLexemes().Select(static lexeme => lexeme.Text + ":" +
            string.Join(",", lexeme.Positions.Select(static position => position.Position.ToString(CultureInfo.InvariantCulture) + position.Weight))));

    /// <summary>
    /// Lists a tsquery's items in stored prefix order.
    /// </summary>
    /// <param name="value">The tsquery.</param>
    /// <returns>Each operand with its labels and prefix flag, or operator with its distance, separated by spaces.</returns>
    [PgFunction]
    public static string Items(PgTsQuery value)
        => string.Join(" ", value.GetItems().Select(static item => item.Operator switch
        {
            null => item.Operand + ":" + Letters(item.Weights) + (item.IsPrefix ? "*" : string.Empty),
            PgTsOperator.Not => "!",
            PgTsOperator.And => "&",
            PgTsOperator.Or => "|",
            _ => "<" + item.Distance.ToString(CultureInfo.InvariantCulture) + ">",
        }));

    /// <summary>
    /// Keeps a tsvector read from SPI after the connection closes and matches it afterward.
    /// </summary>
    /// <returns>Whether the retained tsvector still matches.</returns>
    [PgFunction]
    public static bool OutlivesSpi()
    {
        PgTsVector vector = Spi.ExecuteScalar<PgTsVector>("SELECT to_tsvector('simple', 'the quick fox')");
        return vector.Matches(PgTsQuery.Parse("quick & fox"));
    }

    private static string Letters(PgTsWeights weights)
        => (weights.HasFlag(PgTsWeights.A) ? "A" : string.Empty) + (weights.HasFlag(PgTsWeights.B) ? "B" : string.Empty) +
            (weights.HasFlag(PgTsWeights.C) ? "C" : string.Empty) + (weights.HasFlag(PgTsWeights.D) ? "D" : string.Empty);

    private static string Format(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string Attempt(Func<string> action)
    {
        try
        {
            // A caught error needs its subtransaction rolled back before the backend does more work.
            return PgTransaction.RunInSubtransaction(action);
        }
        catch (PgException error)
        {
            return error.SqlState;
        }
    }
}
