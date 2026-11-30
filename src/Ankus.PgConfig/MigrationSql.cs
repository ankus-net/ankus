using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Ankus.PgConfig;

/// <summary>
/// Finds which objects a migration fragment creates, alters or drops, as pgrx's <c>migrate</c> does.
/// </summary>
/// <remarks>
/// This is not a SQL parser. Comments, string literals and dollar-quoted bodies are understood so that their contents can't
/// be mistaken for statements, and the object named at the start of a <c>CREATE</c>, <c>ALTER</c> or <c>DROP</c> is read.
/// References from inside function bodies, views and dynamic SQL are invisible.
/// </remarks>
internal static class MigrationSql
{
    // Multi-word kinds come before their prefixes.
    private static readonly (string[] Words, string Kind)[] s_kinds =
    [
        (["materialized", "view"], "MATERIALIZED VIEW"),
        (["foreign", "table"], "FOREIGN TABLE"),
        (["event", "trigger"], "EVENT TRIGGER"),
        (["operator", "class"], "OPERATOR CLASS"),
        (["operator", "family"], "OPERATOR FAMILY"),
        (["aggregate"], "AGGREGATE"),
        (["domain"], "DOMAIN"),
        (["function"], "FUNCTION"),
        (["index"], "INDEX"),
        (["operator"], "OPERATOR"),
        (["procedure"], "PROCEDURE"),
        (["schema"], "SCHEMA"),
        (["sequence"], "SEQUENCE"),
        (["table"], "TABLE"),
        (["trigger"], "TRIGGER"),
        (["type"], "TYPE"),
        (["view"], "VIEW"),
    ];

    private static readonly string[] s_modifiers = ["constraint", "global", "local", "recursive", "temp", "temporary", "unique", "unlogged"];

    // SQL's multi-word type names, which can't be told from an argument name by position alone.
    private static readonly string[][] s_multiWordTypes =
    [
        ["timestamp", "without", "time", "zone"],
        ["timestamp", "with", "time", "zone"],
        ["time", "without", "time", "zone"],
        ["time", "with", "time", "zone"],
        ["double", "precision"],
        ["character", "varying"],
        ["bit", "varying"],
    ];

    private static readonly Dictionary<string, string> s_typeAliases = new(StringComparer.Ordinal)
    {
        ["bigint"] = "int8",
        ["bit varying"] = "varbit",
        ["boolean"] = "bool",
        ["char"] = "bpchar",
        ["character"] = "bpchar",
        ["character varying"] = "varchar",
        ["decimal"] = "numeric",
        ["double precision"] = "float8",
        ["float"] = "float8",
        ["int"] = "int4",
        ["integer"] = "int4",
        ["real"] = "float4",
        ["smallint"] = "int2",
        ["time with time zone"] = "timetz",
        ["time without time zone"] = "time",
        ["timestamp with time zone"] = "timestamptz",
        ["timestamp without time zone"] = "timestamp",
    };

    /// <summary>
    /// Finds the objects each top-level statement creates, alters or drops.
    /// </summary>
    /// <param name="sql">The fragment's SQL.</param>
    /// <returns>The objects, in statement order.</returns>
    internal static List<MigrationObject> TouchedObjects(string sql)
        => [.. LexStatements(sql).SelectMany(static tokens => ParseStatement(tokens))];

    /// <summary>
    /// Splits SQL into statements at top-level semicolons.
    /// </summary>
    internal static List<List<SqlToken>> LexStatements(string sql)
    {
        var statements = new List<List<SqlToken>>();
        var current = new List<SqlToken>();
        int index = 0;
        while (index < sql.Length)
        {
            char character = sql[index];
            char next = index + 1 < sql.Length ? sql[index + 1] : '\0';
            if (character is ' ' or '\t' or '\n' or '\f' or '\r')
            {
                index++;
            }
            else if (character == '-' && next == '-')
            {
                index = EndOfLine(sql, index);
            }
            else if (character == '/' && next == '*')
            {
                index = EndOfBlockComment(sql, index);
            }
            else if (character == '\\' && current.Count == 0)
            {
                // psql meta-commands, such as the \echo guard at the top of a script.
                index = EndOfLine(sql, index);
            }
            else if (character == '\'')
            {
                index = EndOfString(sql, index, backslashEscapes: false);
                current.Add(SqlToken.Literal);
            }
            else if (character == '"')
            {
                (string name, int end) = QuotedIdentifier(sql, index);
                index = end;
                current.Add(new SqlToken(SqlTokenKind.Quoted, name));
            }
            else if (character == '$')
            {
                if (DollarTag(sql, index) is string tag)
                {
                    index = EndOfDollarQuote(sql, index, tag);
                    current.Add(SqlToken.Literal);
                }
                else
                {
                    index++;
                    current.Add(SqlToken.Punctuation('$'));
                }
            }
            else if (character == ';')
            {
                index++;
                if (current.Count != 0)
                {
                    statements.Add(current);
                    current = [];
                }
            }
            else if (character == '@' && PlaceholderEnd(sql, index) is int placeholder)
            {
                current.Add(new SqlToken(SqlTokenKind.Word, Lower(sql[index..placeholder])));
                index = placeholder;
            }
            else if (IsIdentifierStart(character))
            {
                int end = index;
                while (end < sql.Length && IsIdentifierContinue(sql[end]))
                {
                    end++;
                }

                string word = Lower(sql[index..end]);
                index = end;
                if (word == "e" && index < sql.Length && sql[index] == '\'')
                {
                    index = EndOfString(sql, index, backslashEscapes: true);
                    current.Add(SqlToken.Literal);
                }
                else
                {
                    current.Add(new SqlToken(SqlTokenKind.Word, word));
                }
            }
            else if (char.IsAsciiDigit(character))
            {
                while (index < sql.Length && (char.IsAsciiLetterOrDigit(sql[index]) || sql[index] is '.' or '_'))
                {
                    index++;
                }

                current.Add(SqlToken.Literal);
            }
            else
            {
                index++;
                current.Add(SqlToken.Punctuation(character));
            }
        }

        if (current.Count != 0)
        {
            statements.Add(current);
        }

        return statements;
    }

    private static bool IsIdentifierStart(char character) => char.IsAsciiLetter(character) || character == '_' || character > 0x7F;

    private static bool IsIdentifierContinue(char character) => IsIdentifierStart(character) || char.IsAsciiDigit(character) || character == '$';

    private static string Lower(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (char character in text)
        {
            builder.Append(char.IsAsciiLetterUpper(character) ? (char)(character + ('a' - 'A')) : character);
        }

        return builder.ToString();
    }

    private static int EndOfLine(string sql, int start)
    {
        int newline = sql.IndexOf('\n', start);
        return newline < 0 ? sql.Length : newline;
    }

    // Block comments nest in PostgreSQL.
    private static int EndOfBlockComment(string sql, int start)
    {
        int depth = 0;
        int index = start;
        while (index < sql.Length)
        {
            char next = index + 1 < sql.Length ? sql[index + 1] : '\0';
            if (sql[index] == '/' && next == '*')
            {
                depth++;
                index += 2;
            }
            else if (sql[index] == '*' && next == '/')
            {
                depth--;
                index += 2;
                if (depth == 0)
                {
                    return index;
                }
            }
            else
            {
                index++;
            }
        }

        return sql.Length;
    }

    private static int EndOfString(string sql, int start, bool backslashEscapes)
    {
        int index = start + 1;
        while (index < sql.Length)
        {
            if (sql[index] == '\\' && backslashEscapes)
            {
                index += 2;
            }
            else if (sql[index] == '\'' && index + 1 < sql.Length && sql[index + 1] == '\'')
            {
                index += 2;
            }
            else if (sql[index] == '\'')
            {
                return index + 1;
            }
            else
            {
                index++;
            }
        }

        return sql.Length;
    }

    private static (string Name, int End) QuotedIdentifier(string sql, int start)
    {
        var name = new StringBuilder();
        int index = start + 1;
        while (index < sql.Length)
        {
            if (sql[index] != '"')
            {
                name.Append(sql[index]);
                index++;
            }
            else if (index + 1 < sql.Length && sql[index + 1] == '"')
            {
                name.Append('"');
                index += 2;
            }
            else
            {
                return (name.ToString(), index + 1);
            }
        }

        return (name.ToString(), sql.Length);
    }

    // The $tag$ opening a dollar-quoted string; a $ can also be a positional parameter.
    private static string? DollarTag(string sql, int start)
    {
        int tagStart = start + 1;
        if (tagStart < sql.Length && char.IsAsciiDigit(sql[tagStart]))
        {
            return null;
        }

        int end = tagStart;
        while (end < sql.Length && (IsIdentifierStart(sql[end]) || char.IsAsciiDigit(sql[end])))
        {
            end++;
        }

        return end < sql.Length && sql[end] == '$' ? sql[start..(end + 1)] : null;
    }

    private static int EndOfDollarQuote(string sql, int start, string tag)
    {
        int body = start + tag.Length;
        int end = sql.IndexOf(tag, body, StringComparison.Ordinal);
        return end < 0 ? sql.Length : end + tag.Length;
    }

    // An @extschema@-style placeholder, which PostgreSQL substitutes before parsing.
    private static int? PlaceholderEnd(string sql, int start)
    {
        int end = start + 1;
        while (end < sql.Length && (IsIdentifierContinue(sql[end]) || sql[end] == ':'))
        {
            end++;
        }

        return end > start + 1 && end < sql.Length && sql[end] == '@' ? end + 1 : null;
    }

    private static List<MigrationObject> ParseStatement(List<SqlToken> tokens)
    {
        var cursor = new SqlCursor(tokens);
        MigrationVerb verb;
        if (cursor.EatWord("create"))
        {
            verb = cursor.EatWords("or", "replace") ? MigrationVerb.Replace : MigrationVerb.Create;
        }
        else if (cursor.EatWord("alter"))
        {
            verb = MigrationVerb.Alter;
        }
        else if (cursor.EatWord("drop"))
        {
            verb = MigrationVerb.Drop;
        }
        else
        {
            return [];
        }

        // Each modifier, such as UNIQUE or CONCURRENTLY, is eaten in turn.
        bool modifier = true;
        while (modifier)
        {
            modifier = s_modifiers.Any(cursor.EatWord);
        }

        string? kind = null;
        foreach ((string[] words, string name) in s_kinds)
        {
            if (cursor.EatWords(words))
            {
                kind = name;
                break;
            }
        }

        if (kind is null)
        {
            return [];
        }

        cursor.EatWord("concurrently");
        _ = cursor.EatWords("if", "not", "exists") || cursor.EatWords("if", "exists");
        cursor.EatWord("only");
        var objects = new List<MigrationObject>();

        // CREATE INDEX ON t (x) leaves the name to PostgreSQL.
        if (!(kind == "INDEX" && cursor.AtWord("on")))
        {
            while ((kind == "OPERATOR" ? cursor.OperatorName() : cursor.Name()) is string name)
            {
                IReadOnlyList<string>? arguments = kind is "AGGREGATE" or "FUNCTION" or "PROCEDURE" ? RoutineArguments(cursor) : null;
                objects.Add(new MigrationObject(verb, kind, name, arguments));

                // Only DROP takes a list of objects.
                if (verb != MigrationVerb.Drop || !cursor.EatPunctuation(','))
                {
                    break;
                }
            }
        }

        // An index or trigger depends on its table as surely as an ALTER TABLE does.
        if (kind is "INDEX" or "TRIGGER" && cursor.SkipPastWord("on"))
        {
            cursor.EatWord("only");
            if (cursor.Name() is string table)
            {
                objects.Add(new MigrationObject(MigrationVerb.Alter, "TABLE", table, null));
            }
        }

        return objects;
    }

    // Reads a parenthesized argument list as normalized type names.
    private static List<string>? RoutineArguments(SqlCursor cursor)
    {
        if (!cursor.EatPunctuation('('))
        {
            return null;
        }

        var arguments = new List<string>();
        var current = new List<SqlToken>();
        int depth = 1;
        while (cursor.Next() is SqlToken token)
        {
            if (token.IsPunctuation('('))
            {
                depth++;
            }
            else if (token.IsPunctuation(')'))
            {
                depth--;
                if (depth == 0)
                {
                    break;
                }
            }
            else if (token.IsPunctuation(',') && depth == 1)
            {
                if (ArgumentType(current) is string type)
                {
                    arguments.Add(type);
                }

                current = [];
            }
            else if (depth == 1)
            {
                // Anything nested is a type modifier, as in numeric(10,2), which isn't part of a routine's identity.
                current.Add(token);
            }
        }

        if (ArgumentType(current) is string last)
        {
            arguments.Add(last);
        }

        return arguments;
    }

    // Normalizes one argument declaration to its type, or null if PostgreSQL leaves it out of the routine's identity.
    private static string? ArgumentType(List<SqlToken> tokens)
    {
        var words = new List<string>();
        int dimensions = 0;
        foreach (SqlToken token in tokens)
        {
            if (token.IsWord("default") || token.IsPunctuation('='))
            {
                break;
            }

            if (token.Kind is SqlTokenKind.Word or SqlTokenKind.Quoted)
            {
                words.Add(token.Text);
            }
            else if (token.IsPunctuation('.'))
            {
                // The schema of a qualified type.
                if (words.Count != 0)
                {
                    words.RemoveAt(words.Count - 1);
                }
            }
            else if (token.IsPunctuation('['))
            {
                dimensions++;
            }
        }

        if (tokens.Count != 0 && tokens[0].IsWord("out"))
        {
            return null;
        }

        if (tokens.Count != 0 && tokens[0].Kind == SqlTokenKind.Word && tokens[0].Text is "in" or "inout" or "variadic" && words.Count != 0)
        {
            words.RemoveAt(0);
        }

        string[]? multiWord = s_multiWordTypes.FirstOrDefault(name => words.Count >= name.Length && words[^name.Length..].SequenceEqual(name));
        string? typeName = multiWord is not null ? string.Join(' ', multiWord) : words.Count != 0 ? words[^1] : null;
        if (typeName is null)
        {
            return null;
        }

        string canonical = s_typeAliases.GetValueOrDefault(typeName, typeName);
        return canonical + string.Concat(Enumerable.Repeat("[]", dimensions));
    }

    private sealed class SqlCursor(List<SqlToken> tokens)
    {
        private int _position;

        internal SqlToken? Next() => _position < tokens.Count ? tokens[_position++] : null;

        internal bool EatWord(string word) => EatWords(word);

        // Consumes the words only if all of them come next.
        internal bool EatWords(params string[] words)
        {
            if (tokens.Count - _position < words.Length)
            {
                return false;
            }

            for (int index = 0; index < words.Length; index++)
            {
                if (!tokens[_position + index].IsWord(words[index]))
                {
                    return false;
                }
            }

            _position += words.Length;
            return true;
        }

        internal bool EatPunctuation(char punctuation)
        {
            if (_position < tokens.Count && tokens[_position].IsPunctuation(punctuation))
            {
                _position++;
                return true;
            }

            return false;
        }

        internal bool AtWord(string word) => _position < tokens.Count && tokens[_position].IsWord(word);

        // Moves just past the next occurrence of the word, if there is one.
        internal bool SkipPastWord(string word)
        {
            for (int index = _position; index < tokens.Count; index++)
            {
                if (tokens[index].IsWord(word))
                {
                    _position = index + 1;
                    return true;
                }
            }

            return false;
        }

        internal string? Identifier()
        {
            if (_position < tokens.Count && tokens[_position].Kind is SqlTokenKind.Word or SqlTokenKind.Quoted)
            {
                return tokens[_position++].Text;
            }

            return null;
        }

        // Reads a possibly schema-qualified name and returns its last component.
        internal string? Name()
        {
            string? name = Identifier();
            while (name is not null && EatPunctuation('.'))
            {
                name = Identifier();
            }

            return name;
        }

        internal string? OperatorName()
        {
            if (Identifier() is not null)
            {
                EatPunctuation('.');
            }

            var name = new StringBuilder();
            while (_position < tokens.Count && tokens[_position].Kind == SqlTokenKind.Punctuation && tokens[_position].Text != "(")
            {
                name.Append(tokens[_position++].Text);
            }

            return name.Length == 0 ? null : name.ToString();
        }
    }
}

/// <summary>
/// Classifies a SQL token.
/// </summary>
internal enum SqlTokenKind
{
    /// <summary>
    /// An unquoted identifier or keyword, folded to lower case as PostgreSQL folds it.
    /// </summary>
    Word,

    /// <summary>
    /// A double-quoted identifier, whose case is significant.
    /// </summary>
    Quoted,

    /// <summary>
    /// One punctuation character.
    /// </summary>
    Punctuation,

    /// <summary>
    /// A string, dollar-quoted string or number.
    /// </summary>
    Literal,
}

/// <summary>
/// Holds one SQL token.
/// </summary>
/// <param name="Kind">The token's kind.</param>
/// <param name="Text">A word's or quoted identifier's text, or a punctuation character.</param>
internal readonly record struct SqlToken(SqlTokenKind Kind, string Text)
{
    /// <summary>
    /// Gets a literal token.
    /// </summary>
    internal static SqlToken Literal => new(SqlTokenKind.Literal, string.Empty);

    /// <summary>
    /// Creates a punctuation token.
    /// </summary>
    internal static SqlToken Punctuation(char character) => new(SqlTokenKind.Punctuation, character.ToString());

    /// <summary>
    /// Tests for a word.
    /// </summary>
    internal bool IsWord(string word) => Kind == SqlTokenKind.Word && Text == word;

    /// <summary>
    /// Tests for a punctuation character.
    /// </summary>
    internal bool IsPunctuation(char character) => Kind == SqlTokenKind.Punctuation && Text.Length == 1 && Text[0] == character;
}

/// <summary>
/// Says how a statement touches an object.
/// </summary>
internal enum MigrationVerb
{
    /// <summary>
    /// <c>CREATE</c>, which proves the object is new.
    /// </summary>
    Create,

    /// <summary>
    /// <c>CREATE OR REPLACE</c>, which can create an object or change one that already exists.
    /// </summary>
    Replace,

    /// <summary>
    /// <c>ALTER</c>.
    /// </summary>
    Alter,

    /// <summary>
    /// <c>DROP</c>.
    /// </summary>
    Drop,
}

/// <summary>
/// Names an object a statement touches.
/// </summary>
/// <param name="Verb">How the statement touches it.</param>
/// <param name="Kind">The object's kind, such as <c>FUNCTION</c>.</param>
/// <param name="Name">The unqualified name; schemas depend on the search path when the script runs, so they aren't compared.</param>
/// <param name="Arguments">A routine's argument types, or null when the statement has no argument list.</param>
internal sealed record MigrationObject(MigrationVerb Verb, string Kind, string Name, IReadOnlyList<string>? Arguments)
{
    /// <summary>
    /// Tests whether two references name the same object; a routine without an argument list matches every overload.
    /// </summary>
    /// <param name="other">The other reference.</param>
    /// <returns>Whether they name the same object.</returns>
    internal bool SameObject(MigrationObject other)
        => Kind == other.Kind && Name == other.Name && (Arguments is null || other.Arguments is null || Arguments.SequenceEqual(other.Arguments));

    /// <inheritdoc />
    public override string ToString() => Kind + " " + Name + (Arguments is null ? string.Empty : "(" + string.Join(", ", Arguments) + ")");
}
