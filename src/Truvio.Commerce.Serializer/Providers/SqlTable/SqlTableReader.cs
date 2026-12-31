using System.Security.Cryptography;
using System.Text;
using Truvio.Commerce.Serializer.Models;
using Dynamicweb.Data;

namespace Truvio.Commerce.Serializer.Providers.SqlTable;

/// <summary>
/// Reads all rows from a SQL table via ISqlExecutor and provides identity resolution
/// and checksum calculation following DW Deployment tool patterns.
/// </summary>
public class SqlTableReader
{
    private readonly ISqlExecutor _sqlExecutor;

    public SqlTableReader(ISqlExecutor sqlExecutor) => _sqlExecutor = sqlExecutor;

    /// <summary>
    /// Read all rows from the specified table, mapping DBNull to null.
    /// <para>
    /// Phase 37-03 (FILTER-01): when <paramref name="whereClause"/> is non-empty, the SELECT
    /// is composed as <c>SELECT * FROM [{table}] WHERE {whereClause}</c>. The whereClause
    /// MUST have already passed <see cref="Configuration.SqlWhereClauseValidator"/>; this
    /// method trusts its caller and composes the clause literally. Identifier values cannot
    /// be parameterized in T-SQL so validation is the only defense.
    /// </para>
    /// </summary>
    public IEnumerable<Dictionary<string, object?>> ReadAllRows(string tableName, string? whereClause = null)
    {
        var cb = new CommandBuilder();
        if (string.IsNullOrWhiteSpace(whereClause))
            cb.Add($"SELECT * FROM [{tableName}]");
        else
            cb.Add($"SELECT * FROM [{tableName}] WHERE {whereClause}");

        using var reader = _sqlExecutor.ExecuteReader(cb);
        while (reader.Read())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < reader.FieldCount; i++)
            {
                var value = reader.GetValue(i);
                row[reader.GetName(i)] = value == DBNull.Value ? null : value;
            }

            yield return row;
        }
    }

    /// <summary>
    /// Engine issue #27 (serialize side): <c>PageUniqueId</c> for each of <paramref name="pageIds"/>
    /// that exists in <c>[Page]</c>. Ids with no page row are absent from the result.
    /// </summary>
    public virtual Dictionary<int, Guid> ReadPageUniqueIds(IReadOnlyCollection<int> pageIds)
    {
        var result = new Dictionary<int, Guid>();
        var ids = pageIds.Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0) return result;

        var cb = new CommandBuilder();
        cb.Add("SELECT [PageID], [PageUniqueId] FROM [Page] WHERE [PageID] IN (");
        for (int i = 0; i < ids.Count; i++)
        {
            if (i > 0) cb.Add(",");
            cb.Add("{0}", ids[i]);
        }
        cb.Add(")");

        using var reader = _sqlExecutor.ExecuteReader(cb);
        while (reader.Read())
        {
            var id = Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture);
            var raw = reader.GetValue(1);
            if (raw is Guid g) result[id] = g;
            else if (Guid.TryParse(raw?.ToString(), out var parsed)) result[id] = parsed;
        }
        return result;
    }

    /// <summary>
    /// Engine issue #27 (deserialize side): this host's <c>PageID</c> for the page whose
    /// <c>PageUniqueId</c> is <paramref name="pageUniqueId"/>, or null when no such page exists.
    /// </summary>
    public virtual int? FindPageIdByUniqueId(Guid pageUniqueId)
    {
        if (pageUniqueId == Guid.Empty) return null;

        var cb = new CommandBuilder();
        cb.Add("SELECT TOP 1 [PageID] FROM [Page] WHERE [PageUniqueId] = {0}", pageUniqueId);

        using var reader = _sqlExecutor.ExecuteReader(cb);
        if (!reader.Read()) return null;
        var value = reader.GetValue(0);
        return value is null or DBNull ? null : Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The row's FILE NAME stem, following DW Deployment tool patterns (D-10/D-11): the
    /// NameColumn value when one is set, otherwise <see cref="GenerateKeyIdentity"/>.
    /// Engine issue #38: this is a label, never an identity. Two rows can share a name (the
    /// serializer then writes <c>New.yml</c>, <c>New [03c2e7-1].yml</c>); matching, the same-identity
    /// merge and skip-on-unchanged use <see cref="GenerateKeyIdentity"/>.
    /// </summary>
    public string GenerateRowIdentity(Dictionary<string, object?> row, TableMetadata metadata)
    {
        if (!string.IsNullOrEmpty(metadata.NameColumn))
        {
            return row.TryGetValue(metadata.NameColumn, out var nameValue)
                ? RowKey.ValueText(nameValue).Trim()
                : "";
        }

        return GenerateKeyIdentity(row, metadata);
    }

    /// <summary>
    /// Engine issue #38: the row's identity, from its key columns only. The key columns are the
    /// resolved match key (<see cref="KeyResolution"/>: primary key, declared <c>keyColumns</c>,
    /// unique index, or the full column tuple), sorted alphabetically (OrdinalIgnoreCase).
    /// NameColumn plays no part: it names the file and nothing else, so two rows with the same
    /// name and different keys are two rows. With no key columns at all, every column is the
    /// identity.
    /// </summary>
    public RowKey GetRowKey(Dictionary<string, object?> row, TableMetadata metadata)
    {
        var columns = metadata.KeyColumns.Count > 0 ? metadata.KeyColumns : metadata.AllColumns;
        return new(
            columns.OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .Select(c => row.TryGetValue(c, out var value) ? value : null),
            caseSensitive: columns.Any(metadata.CaseSensitiveColumns.Contains));
    }

    /// <summary><see cref="GetRowKey"/> as a label, for a file name. Not unique: compare the key itself.</summary>
    public string GenerateKeyIdentity(Dictionary<string, object?> row, TableMetadata metadata) =>
        GetRowKey(row, metadata).ToString();

    /// <summary>
    /// Calculate MD5 checksum for change detection (D-15).
    /// Uses CompareColumns if specified, otherwise all columns except identity columns.
    /// With <paramref name="carried"/>, only the columns that document row carries count: a
    /// write sets those and no others, so a column the document does not carry can never be
    /// a difference (#73).
    /// </summary>
    public string CalculateChecksum(
        Dictionary<string, object?> row, TableMetadata metadata, Dictionary<string, object?>? carried = null)
    {
        IEnumerable<string> columnsToUse;

        if (!string.IsNullOrEmpty(metadata.CompareColumns))
        {
            columnsToUse = metadata.CompareColumns
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim());
        }
        else
        {
            var identitySet = new HashSet<string>(metadata.IdentityColumns, StringComparer.OrdinalIgnoreCase);
            columnsToUse = metadata.AllColumns.Where(c => !identitySet.Contains(c));
        }

        if (carried != null)
        {
            // Not through carried.ContainsKey: the document row's comparer is the caller's.
            var carriedColumns = new HashSet<string>(carried.Keys, StringComparer.OrdinalIgnoreCase);
            columnsToUse = columnsToUse.Where(carriedColumns.Contains);
        }

        var sortedColumns = columnsToUse.OrderBy(c => c, StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        foreach (var col in sortedColumns)
        {
            // The length before each value keeps "a|TWO=b" in one column apart from "a" and "b" in two.
            var value = row.TryGetValue(col, out var v) ? NormalizeValue(v) : "";
            sb.Append(col.ToUpperInvariant()).Append('=').Append(value.Length).Append(':').Append(value);
        }

        return Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    /// <summary>
    /// Normalize a value to a stable string for checksum comparison.
    /// Handles type differences between DB reads (C# bool True) and YAML reads (string "true").
    /// </summary>
    private static string NormalizeValue(object? v)
    {
        if (v is bool b) return b ? "true" : "false";
        // Whole seconds: a column type on the target can hold a coarser fraction than the source.
        if (v is DateTime d) v = d.AddTicks(-(d.Ticks % TimeSpan.TicksPerSecond));
        if (v is DateTimeOffset o) v = o.AddTicks(-(o.Ticks % TimeSpan.TicksPerSecond));
        // Whitespace-only strings normalize to empty (matches DW Deployment tool)
        var s = RowKey.ValueText(v);
        return string.IsNullOrWhiteSpace(s) ? "" : s;
    }
}
