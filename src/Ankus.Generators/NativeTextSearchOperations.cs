namespace Ankus.Generators;

/// <summary>
/// Invokes PostgreSQL's text search routines through the native guard, as pgrx 0.20's <c>TsVector</c> and
/// <c>TsQuery</c> call them.
/// </summary>
internal static class NativeTextSearchOperations
{
    /// <summary>
    /// Gets the text search operation signatures and native adapters. Lexemes and query items are read through the
    /// selected headers' layout and sent in network byte order with UTF-8 text, so managed code decodes no private layout.
    /// </summary>
    internal const string Source = """
        #include "libpq/pqformat.h"
        #include "tsearch/ts_cache.h"
        #include "tsearch/ts_type.h"
        #include "utils/fmgrprotos.h"

        enum AnkusTextSearchOperation
        {
            ANKUS_TS_PARSE_VECTOR, ANKUS_TS_PARSE_QUERY, ANKUS_TS_FORMAT_VECTOR, ANKUS_TS_FORMAT_QUERY,
            ANKUS_TS_TO_VECTOR, ANKUS_TS_TO_QUERY, ANKUS_TS_PLAIN_QUERY, ANKUS_TS_PHRASE_QUERY, ANKUS_TS_WEBSEARCH_QUERY,
            ANKUS_TS_MATCH, ANKUS_TS_CONCAT, ANKUS_TS_AND, ANKUS_TS_OR, ANKUS_TS_NOT, ANKUS_TS_FOLLOWED_BY,
            ANKUS_TS_RANK, ANKUS_TS_RANK_NORMALIZED, ANKUS_TS_RANK_WEIGHTED,
            ANKUS_TS_RANK_CD, ANKUS_TS_RANK_CD_NORMALIZED, ANKUS_TS_RANK_CD_WEIGHTED,
            ANKUS_TS_COMPARE_VECTORS, ANKUS_TS_COMPARE_QUERIES, ANKUS_TS_LENGTH, ANKUS_TS_CURRENT_CONFIG, ANKUS_TS_FIND_CONFIG,
            ANKUS_TS_LEXEMES, ANKUS_TS_ITEMS
        };

        static Datum
        ankus_ts_parse_vector(PG_FUNCTION_ARGS)
        {
            return ankus_input_call(tsvectorin, TextDatumGetCString(PG_GETARG_DATUM(0)), InvalidOid, -1);
        }

        static Datum
        ankus_ts_parse_query(PG_FUNCTION_ARGS)
        {
            return ankus_input_call(tsqueryin, TextDatumGetCString(PG_GETARG_DATUM(0)), InvalidOid, -1);
        }

        static Datum
        ankus_ts_format_vector(PG_FUNCTION_ARGS)
        {
            return CStringGetTextDatum(DatumGetCString(DirectFunctionCall1(tsvectorout, PG_GETARG_DATUM(0))));
        }

        static Datum
        ankus_ts_format_query(PG_FUNCTION_ARGS)
        {
            return CStringGetTextDatum(DatumGetCString(DirectFunctionCall1(tsqueryout, PG_GETARG_DATUM(0))));
        }

        static Datum
        ankus_ts_current_config(PG_FUNCTION_ARGS)
        {
            (void) fcinfo;
            return ObjectIdGetDatum(getTSCurrentConfig(true));
        }

        static Datum
        ankus_ts_find_config(PG_FUNCTION_ARGS)
        {
            return DirectFunctionCall1(regconfigin, CStringGetDatum(TextDatumGetCString(PG_GETARG_DATUM(0))));
        }

        /* Sends server-encoded text as a length and its UTF-8 bytes. */
        static void
        ankus_ts_send_text(StringInfo buffer, const char *text, int length)
        {
            char *converted = pg_server_to_any(text, length, PG_UTF8);
            int converted_length = converted == text ? length : (int) strlen(converted);
            (void) pg_verify_mbstr(PG_UTF8, converted, converted_length, false);
            pq_sendint32(buffer, converted_length);
            pq_sendbytes(buffer, converted, converted_length);
            if (converted != text)
                pfree(converted);
        }

        /* Each lexeme in stored order, with its stored positions, each holding a weight and a position. */
        static Datum
        ankus_ts_lexemes(PG_FUNCTION_ARGS)
        {
            TSVector vector = PG_GETARG_TSVECTOR(0);
            WordEntry *entries = ARRPTR(vector);
            StringInfoData buffer;
            pq_begintypsend(&buffer);
            pq_sendint32(&buffer, vector->size);
            for (int index = 0; index < vector->size; index++)
            {
                WordEntry *entry = &entries[index];
                int count = POSDATALEN(vector, entry);
                ankus_ts_send_text(&buffer, STRPTR(vector) + entry->pos, entry->len);
                pq_sendint16(&buffer, (uint16) count);
                if (count > 0)
                {
                    WordEntryPos *positions = POSDATAPTR(vector, entry);
                    for (int position = 0; position < count; position++)
                        pq_sendint16(&buffer, positions[position]);
                }
            }

            PG_RETURN_BYTEA_P(pq_endtypsend(&buffer));
        }

        /* Each query item in stored prefix order: an operand's weights, prefix flag and lexeme, or an operator and its
         * phrase distance. */
        static Datum
        ankus_ts_items(PG_FUNCTION_ARGS)
        {
            TSQuery query = PG_GETARG_TSQUERY(0);
            QueryItem *items = GETQUERY(query);
            char *operands = GETOPERAND(query);
            StringInfoData buffer;
            pq_begintypsend(&buffer);
            pq_sendint32(&buffer, query->size);
            for (int index = 0; index < query->size; index++)
            {
                QueryItem *item = &items[index];
                pq_sendbyte(&buffer, (uint8) item->type);
                if (item->type == QI_VAL)
                {
                    pq_sendbyte(&buffer, item->qoperand.weight);
                    pq_sendbyte(&buffer, item->qoperand.prefix ? 1 : 0);
                    ankus_ts_send_text(&buffer, operands + item->qoperand.distance, item->qoperand.length);
                }
                else
                {
                    pq_sendbyte(&buffer, (uint8) item->qoperator.oper);
                    pq_sendint16(&buffer, item->qoperator.oper == OP_PHRASE ? item->qoperator.distance : 0);
                }
            }

            PG_RETURN_BYTEA_P(pq_endtypsend(&buffer));
        }

        static const AnkusScalarFunction ankus_text_search_functions[] =
        {
            {ANKUS_TS_PARSE_VECTOR, ankus_ts_parse_vector, TSVECTOROID, 1, {TEXTOID}},
            {ANKUS_TS_PARSE_QUERY, ankus_ts_parse_query, TSQUERYOID, 1, {TEXTOID}},
            {ANKUS_TS_FORMAT_VECTOR, ankus_ts_format_vector, TEXTOID, 1, {TSVECTOROID}},
            {ANKUS_TS_FORMAT_QUERY, ankus_ts_format_query, TEXTOID, 1, {TSQUERYOID}},
            {ANKUS_TS_TO_VECTOR, to_tsvector_byid, TSVECTOROID, 2, {OIDOID, TEXTOID}},
            {ANKUS_TS_TO_QUERY, to_tsquery_byid, TSQUERYOID, 2, {OIDOID, TEXTOID}},
            {ANKUS_TS_PLAIN_QUERY, plainto_tsquery_byid, TSQUERYOID, 2, {OIDOID, TEXTOID}},
            {ANKUS_TS_PHRASE_QUERY, phraseto_tsquery_byid, TSQUERYOID, 2, {OIDOID, TEXTOID}},
            {ANKUS_TS_WEBSEARCH_QUERY, websearch_to_tsquery_byid, TSQUERYOID, 2, {OIDOID, TEXTOID}},
            {ANKUS_TS_MATCH, ts_match_vq, BOOLOID, 2, {TSVECTOROID, TSQUERYOID}},
            {ANKUS_TS_CONCAT, tsvector_concat, TSVECTOROID, 2, {TSVECTOROID, TSVECTOROID}},
            {ANKUS_TS_AND, tsquery_and, TSQUERYOID, 2, {TSQUERYOID, TSQUERYOID}},
            {ANKUS_TS_OR, tsquery_or, TSQUERYOID, 2, {TSQUERYOID, TSQUERYOID}},
            {ANKUS_TS_NOT, tsquery_not, TSQUERYOID, 1, {TSQUERYOID}},
            {ANKUS_TS_FOLLOWED_BY, tsquery_phrase_distance, TSQUERYOID, 3, {TSQUERYOID, TSQUERYOID, INT4OID}},
            {ANKUS_TS_RANK, ts_rank_tt, FLOAT4OID, 2, {TSVECTOROID, TSQUERYOID}},
            {ANKUS_TS_RANK_NORMALIZED, ts_rank_ttf, FLOAT4OID, 3, {TSVECTOROID, TSQUERYOID, INT4OID}},
            {ANKUS_TS_RANK_WEIGHTED, ts_rank_wttf, FLOAT4OID, 4, {FLOAT4ARRAYOID, TSVECTOROID, TSQUERYOID, INT4OID}},
            {ANKUS_TS_RANK_CD, ts_rankcd_tt, FLOAT4OID, 2, {TSVECTOROID, TSQUERYOID}},
            {ANKUS_TS_RANK_CD_NORMALIZED, ts_rankcd_ttf, FLOAT4OID, 3, {TSVECTOROID, TSQUERYOID, INT4OID}},
            {ANKUS_TS_RANK_CD_WEIGHTED, ts_rankcd_wttf, FLOAT4OID, 4, {FLOAT4ARRAYOID, TSVECTOROID, TSQUERYOID, INT4OID}},
            {ANKUS_TS_COMPARE_VECTORS, tsvector_cmp, INT4OID, 2, {TSVECTOROID, TSVECTOROID}},
            {ANKUS_TS_COMPARE_QUERIES, tsquery_cmp, INT4OID, 2, {TSQUERYOID, TSQUERYOID}},
            {ANKUS_TS_LENGTH, tsvector_length, INT4OID, 1, {TSVECTOROID}},
            {ANKUS_TS_CURRENT_CONFIG, ankus_ts_current_config, OIDOID, 0, {InvalidOid}},
            {ANKUS_TS_FIND_CONFIG, ankus_ts_find_config, OIDOID, 1, {TEXTOID}},
            {ANKUS_TS_LEXEMES, ankus_ts_lexemes, BYTEAOID, 1, {TSVECTOROID}},
            {ANKUS_TS_ITEMS, ankus_ts_items, BYTEAOID, 1, {TSQUERYOID}}
        };

        static void
        ankus_text_search_operation(AnkusRequest *request, AnkusResult *result)
        {
            ankus_call_scalar(ankus_text_search_functions, lengthof(ankus_text_search_functions), request, result);
        }
        """;
}
