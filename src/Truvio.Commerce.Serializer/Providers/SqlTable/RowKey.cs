using System.Globalization;

namespace Truvio.Commerce.Serializer.Providers.SqlTable;

/// <summary>
/// The identity of a table row: its key values, compared one by one. Joined into one text,
/// ("x$$y", "z") and ("x", "y$$z") were the same row, and the second one was lost. Two values are
/// equal as they are for SQL Server's usual collations: case and trailing spaces do not count, a
/// leading space does.
/// </summary>
public sealed class RowKey : IEquatable<RowKey>
{
    private const string LabelSeparator = "$$";
    private readonly string[] _values;

    private readonly StringComparer _comparer;

    /// <param name="caseSensitive">
    /// True when a key column has a case-sensitive or binary collation
    /// (<see cref="Models.TableMetadata.CaseSensitiveColumns"/>): "ABC" and "abc" are then two rows.
    /// </param>
    public RowKey(IEnumerable<object?> values, bool caseSensitive = false)
    {
        _values = values.Select(ValueText).ToArray();
        _comparer = caseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
    }

    public bool Equals(RowKey? other) =>
        other is not null && _values.Select(Comparable).SequenceEqual(other._values.Select(Comparable), _comparer);

    public override bool Equals(object? obj) => Equals(obj as RowKey);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var value in _values)
            hash.Add(Comparable(value), _comparer);
        return hash.ToHashCode();
    }

    /// <summary>The values joined with <c>$$</c>: a label for a log line or a file name, not an identity.</summary>
    public override string ToString() => string.Join(LabelSeparator, _values.Select(v => v.Trim()));

    private static string Comparable(string value) => value.TrimEnd(' ');

    /// <summary>
    /// A column value as text, the same on every host: dates and numbers do not follow the host's
    /// language, and binary is its content (every array reads "System.Byte[]" otherwise).
    /// </summary>
    internal static string ValueText(object? value) => value switch
    {
        null or DBNull => "",
        string text => text,
        byte[] bytes => Convert.ToHexString(bytes),
        // Without the kind: a date from a document is marked UTC, the same date from SQL Server is not.
        DateTime date => date.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
        DateTimeOffset moment => moment.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };
}
