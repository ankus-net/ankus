using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Verifies tsvector and tsquery values and operations against PostgreSQL's own SQL, as pgrx 0.20's text search tests do.
/// </summary>
/// <param name="context">The per-test cancellation context.</param>
[TestClass]
public sealed class TextSearchTests(TestContext context)
{
    private const string Vectors = "VALUES (''::tsvector), ('a'), ('a:1,3B b:2C'), ('fat:2 rat:3'), ('fat:1A cat:2'), " +
        "(strip('fat:1 rat:2'::tsvector)), (to_tsvector('english', 'The fat rats ate the fat cats')), ('''x y'':4 z')";

    private const string Queries = "VALUES (''::tsquery), ('a'), ('a:A'), ('a:*'), ('fat & rat'), ('fat | !cat'), ('fat <-> rat'), " +
        "('fat <2> cat'), ('rat:*AB')";

    /// <summary>
    /// Arguments and results keep their values, including the empty values, SQL NULL and arrays.
    /// </summary>
    [TestMethod]
    public Task ValuesRoundTrip()
        => TrueAsync("""
            SELECT text_search.vector_echo('a:1,3B b:2C') = 'a:1,3B b:2C'::tsvector
                AND text_search.vector_echo('') = ''::tsvector
                AND text_search.query_echo('a:AB & !b:* | c <2> d') = 'a:AB & !b:* | c <2> d'::tsquery
                AND text_search.query_echo('') = ''::tsquery
                AND text_search.query_is_null(NULL) AND NOT text_search.query_is_null('a')
                AND text_search.vector_array(ARRAY['a:1'::tsvector, '', 'b c']) = ARRAY['a:1'::tsvector, '', 'b c']
                AND text_search.vector_count('') = '0|True' AND text_search.vector_count('a b a') = '2|False'
            """);

    /// <summary>
    /// A toasted tsvector and one stored with a short header arrive whole, as pgrx detoasts and unpacks them.
    /// </summary>
    [TestMethod]
    public async Task ToastedAndPackedArgumentsArriveWhole()
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        await using (var create = new NpgsqlCommand("""
            CREATE TEMP TABLE text_search_values (v tsvector);
            INSERT INTO text_search_values
                SELECT to_tsvector('simple', string_agg(md5(i::text), ' ')) FROM generate_series(1, 4000) AS i;
            INSERT INTO text_search_values VALUES ('a b');
            """, connection))
        {
            await create.ExecuteNonQueryAsync(context.CancellationToken);
        }

        await using var command = new NpgsqlCommand("""
            SELECT bool_and(text_search.vector_echo(v) = v) AND bool_and(text_search.lexemes(v) = (SELECT string_agg(lexeme || ':' ||
                (SELECT string_agg(p || upper(w::text), ',' ORDER BY n) FROM unnest(positions, weights) WITH ORDINALITY AS x(p, w, n)), ' ')
                FROM unnest(v)))
            FROM text_search_values
            """, connection);
        Assert.IsTrue((bool)(await command.ExecuteScalarAsync(context.CancellationToken))!);
    }

    /// <summary>
    /// Text parses and formats as PostgreSQL does, and invalid text reports PostgreSQL's error.
    /// </summary>
    [TestMethod]
    public Task TextParsesAndFormats()
        => TrueAsync("""
            SELECT text_search.formats('a:1,3B b:2C', 'a:AB & !b:* | (c <2> d)') = 'a:1,3B b:2C'::tsvector::text || '|' ||
                'a:AB & !b:* | (c <2> d)'::tsquery::text
                AND text_search.formats('a:', 'a &') = '42601|42601'
                AND text_search.formats('', '') = '|'
            """);

    /// <summary>
    /// Documents and each kind of query build with a configuration as <c>to_tsvector</c> and the query functions do, and
    /// a configuration lookup that fails leaves the session usable.
    /// </summary>
    [TestMethod]
    public Task ConfigurationsBuildDocumentsAndQueries()
        => TrueAsync("""
            SELECT text_search.construct('english', 'fat & rats') = concat_ws(E'\t', to_tsvector('english', 'fat & rats'),
                    to_tsquery('english', 'fat & rats'), plainto_tsquery('english', 'fat & rats'),
                    phraseto_tsquery('english', 'fat & rats'), websearch_to_tsquery('english', 'fat & rats'))
                AND text_search.construct('simple', 'The "quick fox" or -dog') = concat_ws(E'\t',
                    to_tsvector('simple', 'The "quick fox" or -dog'), '42601', plainto_tsquery('simple', 'The "quick fox" or -dog'),
                    phraseto_tsquery('simple', 'The "quick fox" or -dog'), websearch_to_tsquery('simple', 'The "quick fox" or -dog'))
                AND text_search.construct('missing', 'a') = 'missing'
                AND text_search.configurations() = 'english'::regconfig::oid || ',' || 'simple'::regconfig::oid ||
                    ',none,none,none,none,none,none,True'
            """);

    /// <summary>
    /// Matching, concatenation and every ranking form agree with <c>@@</c>, <c>||</c>, <c>ts_rank</c> and
    /// <c>ts_rank_cd</c> on every pair of sample documents and queries.
    /// </summary>
    [TestMethod]
    public Task OperationsMatchSql()
        => TrueAsync($$"""
            WITH v(v) AS ({{Vectors}}), q(q) AS ({{Queries}}),
            r AS (SELECT l.v, u.v AS u, q.q, string_to_array(text_search.operate(l.v, u.v, q.q), E'\t') AS p FROM v AS l, v AS u, q)
            SELECT bool_and(p[1]::boolean = (v @@ q) AND p[2]::tsvector = (v || u)
                AND p[3]::real = ts_rank(v, q)
                AND p[4]::real = ts_rank('{0.05,0.3,0.5,0.9}', v, q, 1 | 32)
                AND p[5]::real = ts_rank(v, q, 2)
                AND p[6]::real = ts_rank_cd(v, q)
                AND p[7]::real = ts_rank_cd('{0.05,0.3,0.5,0.9}', v, q, 1 | 32))
            FROM r
            """);

    /// <summary>
    /// Combining queries agrees with <c>&amp;&amp;</c>, <c>||</c>, <c>!!</c>, <c>&lt;-&gt;</c> and
    /// <c>tsquery_phrase</c> on every pair of sample queries.
    /// </summary>
    [TestMethod]
    public Task CombinationsMatchSql()
        => TrueAsync($$"""
            WITH q(q) AS ({{Queries}}),
            r AS (SELECT l.q AS l, o.q AS o, string_to_array(text_search.combine(l.q, o.q), E'\t') AS p FROM q AS l, q AS o)
            SELECT bool_and(p[1]::tsquery = (l && o) AND p[2]::tsquery = (l || o) AND p[3]::tsquery = !!l
                AND p[4]::tsquery = (l <-> o) AND p[5]::tsquery = tsquery_phrase(l, o, 3))
            FROM r
            """);

    /// <summary>
    /// Ordering, equality and hashing agree with PostgreSQL's comparison operators on every pair, including documents
    /// built differently and queries that differ only in labels or prefix flags.
    /// </summary>
    [TestMethod]
    public Task ComparisonsMatchSql()
        => TrueAsync($$"""
            WITH v(v) AS ({{Vectors}} UNION ALL VALUES ('a:1'::tsvector || 'b:1'), ('a:1 b:2'), (to_tsvector('simple', 'a b'))),
            q(q) AS ({{Queries}} UNION ALL VALUES ('a:B'::tsquery), ('a:*A'), ('rat:*BA')),
            r AS (SELECT l.v AS lv, o.v AS ov, lq.q AS lq, oq.q AS oq,
                string_to_array(text_search.compare(l.v, o.v, lq.q, oq.q), E'\t') AS p FROM v AS l, v AS o, q AS lq, q AS oq)
            SELECT bool_and(p[1]::int = CASE WHEN lv < ov THEN -1 WHEN lv = ov THEN 0 ELSE 1 END AND p[2]::boolean = (lv = ov)
                AND p[3]::boolean AND p[4]::int = CASE WHEN lq < oq THEN -1 WHEN lq = oq THEN 0 ELSE 1 END
                AND p[5]::boolean = (lq = oq) AND p[6]::boolean)
            FROM r
            """);

    /// <summary>
    /// Lexemes, positions and labels agree with <c>unnest(tsvector)</c>, including a stripped document.
    /// </summary>
    [TestMethod]
    public Task LexemesMatchUnnest()
        => TrueAsync($$"""
            WITH v(v) AS ({{Vectors}} UNION ALL VALUES ('héllo:2A 日本:1')),
            e AS (SELECT v, coalesce((SELECT string_agg(lexeme || ':' || coalesce((SELECT string_agg(p || upper(w::text), ',' ORDER BY n)
                FROM unnest(positions, weights) WITH ORDINALITY AS x(p, w, n)), ''), ' ') FROM unnest(v)), '') AS expected FROM v)
            SELECT bool_and(text_search.lexemes(v) = expected) FROM e
            """);

    /// <summary>
    /// Query items read in stored prefix order, as pgrx's <c>items</c> reads them.
    /// </summary>
    [TestMethod]
    public Task ItemsFollowStoredPrefixOrder()
        => TrueAsync("""
            SELECT text_search.items('a:AB & !b:* | (c <2> d) & e <-> f') = '| & <1> f: e: <2> d: c: & ! b:* a:AB'
                AND text_search.items('') = ''
                AND text_search.items('héllo | 日本') = '| 日本: héllo:'
            """);

    /// <summary>
    /// A tsvector read through SPI outlives the SPI connection.
    /// </summary>
    [TestMethod]
    public Task ValuesOutliveSpi() => TrueAsync("SELECT text_search.outlives_spi()");

    private async Task TrueAsync(string sql)
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        Assert.IsTrue((bool)(await command.ExecuteScalarAsync(context.CancellationToken))!);
    }
}
