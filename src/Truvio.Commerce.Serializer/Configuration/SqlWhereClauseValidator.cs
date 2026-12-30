using System.Text.RegularExpressions;
using Truvio.Commerce.Serializer.Infrastructure;

namespace Truvio.Commerce.Serializer.Configuration;

/// <summary>
/// Tokenizes a WHERE-clause string and validates it against a set of allowed column
/// names. Rejects SQL injection patterns (<c>;</c>, <c>--</c>, <c>/*</c>, <c>xp_</c>,
/// <c>sp_executesql</c>, subselects) and DDL/DML keywords. Scope: single-table WHERE
/// clauses with literal values. No joins, subqueries, or function calls.
/// Per SEED-002 + FILTER-01.
/// </summary>
public class SqlWhereClauseValidator
{
    // Literal substrings rejected unconditionally (case-insensitive substring match).
    private static readonly string[] BannedTokens =
    {
        ";", "--", "/*", "*/", "xp_", "sp_executesql"
    };

    // Whole-word keyword bans (case-insensitive).
    private static readonly HashSet<string> BannedKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "UPDATE", "DELETE", "INSERT", "MERGE", "EXEC", "EXECUTE", "DROP",
        "TRUNCATE", "ALTER", "CREATE", "GRANT", "REVOKE", "UNION", "INTO",
        "WAITFOR", "SHUTDOWN"
    };

    // Whole-word keywords that are SAFE inside a where clause and therefore not
    // required to appear in the allowedColumns set.
    private static readonly HashSet<string> SafeOperatorKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "AND", "OR", "NOT", "IN", "IS", "NULL", "LIKE", "BETWEEN", "TRUE", "FALSE"
    };

    /// <summary>
    /// Validate the given WHERE clause against the predicate table's allowed column set.
    /// Throws <see cref="InvalidOperationException"/> with a message naming the bad token
    /// on any violation. Returns silently on success.
    /// </summary>
    public void Validate(string whereClause, IReadOnlySet<string> allowedColumns)
    {
        if (string.IsNullOrWhiteSpace(whereClause))
            throw new InvalidOperationException("WHERE clause is empty.");

        // 1. Literal banned-token scan over the raw clause (catches ;, --, /*, xp_, sp_executesql
        //    even when hidden inside string literals — conservative, safer than silent allow).
        foreach (var banned in BannedTokens)
        {
            if (whereClause.Contains(banned, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"WHERE clause contains banned token '{banned}': {whereClause}");
        }

        // 2. Read the clause the way SQL Server does and check every word in it.
        foreach (Match match in Tokens.Matches(whereClause))
        {
            var token = match.Value;
            if (match.Groups["other"].Success)
                throw new InvalidOperationException(token == "'"
                    ? "Unterminated string literal in WHERE clause."
                    : $"WHERE clause is not supported from '{FileNames.Cut(whereClause[match.Index..], 20)}' (U+{(int)token[0]:X4}): {whereClause}");

            if (match.Groups["name"].Success)
            {
                // [Name] or "Name" is always an identifier, whatever word is inside.
                var close = token[^1];
                CheckColumn(token[1..^1].Replace($"{close}{close}", close.ToString()), whereClause, allowedColumns);
            }
            else if (match.Groups["word"].Success)
            {
                if (BannedKeywords.Contains(token))
                    throw new InvalidOperationException(
                        $"WHERE clause contains banned keyword '{token}': {whereClause}");
                if (!SafeOperatorKeywords.Contains(token))
                    CheckColumn(token, whereClause, allowedColumns);
            }
        }

        if (!HasBalancedParentheses(whereClause))
            throw new InvalidOperationException($"WHERE clause has unbalanced parentheses: {whereClause}");
    }

    /// <summary>
    /// True when every parenthesis outside a string literal or a quoted name is closed, in order.
    /// A clause that closes one it did not open escapes the filter it is combined with. False as
    /// well for a clause that cannot be read to its end.
    /// </summary>
    internal static bool HasBalancedParentheses(string whereClause)
    {
        var depth = 0;
        foreach (Match match in Tokens.Matches(whereClause))
        {
            if (match.Groups["other"].Success) return false;
            if (match.Value == "(") depth++;
            else if (match.Value == ")" && --depth < 0) return false;
        }
        return depth == 0;
    }

    /// <summary>
    /// A clause cut into the pieces SQL Server cuts it into. Splitting on a list of separators
    /// missed the ones not on the list: it takes a no-break space, a form feed or nothing at all
    /// (<c>1=1UNION</c>) between two words. Here whatever is not recognised is "other" and refused.
    /// </summary>
    private static readonly Regex Tokens = new(
        @"(?<space>[ \t\r\n]+)
        | (?<literal>'(?:[^']|'')*')
        | (?<name>\[(?:[^\]]|\]\])+\]|""(?:[^""]|"""")+"")
        | (?<word>[\p{L}_@\#][\p{L}\p{Nd}_@\#$]*)
        | (?<number>(?:0[xX][0-9a-fA-F]+|(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?)(?![\p{L}\p{Nd}_@\#$]))
        | (?<symbol>[()=<>!,.+\-*/%&|^~])
        | (?<other>.)",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant);

    private static void CheckColumn(string name, string whereClause, IReadOnlySet<string> allowedColumns)
    {
        if (!allowedColumns.Contains(name))
            throw new InvalidOperationException(
                $"WHERE clause references unknown identifier '{name}'. " +
                $"Not a column on the target table. Check INFORMATION_SCHEMA. Clause: {whereClause}");
    }
}
