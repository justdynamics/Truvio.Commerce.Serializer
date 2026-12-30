using System.Data;
using Dynamicweb.Data;
using Moq;
using Truvio.Commerce.Serializer.Configuration;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using Truvio.Commerce.Serializer.Providers.SqlTable;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.StringHandling;

/// <summary>
/// Two rows are the same row when their key columns are equal, not when the key values joined into
/// one text happen to be equal; and a row is unchanged when its columns are, by the same rule.
/// </summary>
public class RowIdentityTests : IDisposable
{
    private static readonly TableMetadata Metadata = new()
    {
        TableName = "T", NameColumn = "", CompareColumns = "",
        KeyColumns = new List<string> { "KeyA", "KeyB" },
        IdentityColumns = new List<string>(),
        AllColumns = new List<string> { "KeyA", "KeyB", "One", "Two" }
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "rowid_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static Dictionary<string, object?> Row(object? a, object? b, object? one = null, object? two = null) =>
        new(StringComparer.OrdinalIgnoreCase) { ["KeyA"] = a, ["KeyB"] = b, ["One"] = one, ["Two"] = two };

    [Theory]
    [InlineData("x$$y", "z", "x", "y$$z")]       // both joined to x$$y$$z
    [InlineData("x$", "$y", "x", "$$y")]
    [InlineData(" x", "z", "x", "z")]            // SQL Server keeps a leading space apart
    public void DifferentKeys_AreTwoRows(string a1, string b1, string a2, string b2)
    {
        var written = Deliver(new[] { Row(a1, b1, "first"), Row(a2, b2, "second") }, target: Array.Empty<Dictionary<string, object?>>());

        Assert.Equal(new[] { "first", "second" }, written.Select(r => (string)r["One"]!).Order());
    }

    [Fact]
    public void KeysThatDifferInCaseOrTrailingSpace_AreOneRow_AsInSqlServer()
    {
        var written = Deliver(new[] { Row("ab", "z", "first"), Row("AB ", "z", "second") }, target: Array.Empty<Dictionary<string, object?>>());

        Assert.Equal("second", Assert.Single(written)["One"]);
    }

    [Fact]
    public void ADateKey_FromADocument_IsTheDateInTheDatabase()
    {
        // A document's date is marked UTC when it is read, SQL Server's is not marked.
        var date = new DateTime(2026, 12, 30, 13, 45, 1, 230);

        Assert.Equal(new RowKey(new object?[] { date }), new RowKey(new object?[] { DateTime.SpecifyKind(date, DateTimeKind.Utc) }));
        Assert.NotEqual(new RowKey(new object?[] { date }), new RowKey(new object?[] { date.AddMilliseconds(10) }));
    }

    [Fact]
    public void AChangeThatMovesTextBetweenColumns_IsWritten()
    {
        // Both rows joined to ONE=a|TWO=b|TWO=c, so the row counted as unchanged and was skipped.
        var written = Deliver(
            new[] { Row("k", "k", "a", "b|TWO=c") },
            target: new[] { Row("k", "k", "a|TWO=b", "c") });

        Assert.Equal("b|TWO=c", Assert.Single(written)["Two"]);
    }

    [Fact]
    public void AChangedBinaryValue_IsAChange()
    {
        // Every byte array reads "System.Byte[]" as text.
        var reader = new SqlTableReader(new Mock<ISqlExecutor>().Object);

        Assert.NotEqual(
            reader.CalculateChecksum(Row("k", "k", new byte[] { 1 }), Metadata),
            reader.CalculateChecksum(Row("k", "k", new byte[] { 2 }), Metadata));
        Assert.Equal(
            reader.CalculateChecksum(Row("k", "k", new byte[] { 1 }), Metadata),
            reader.CalculateChecksum(Row("k", "k", new byte[] { 1 }), Metadata));
    }

    [Fact]
    public void UnchangedRow_IsStillSkipped()
    {
        Assert.Empty(Deliver(new[] { Row("k", "k", "a|b", null) }, target: new[] { Row("k", "k", "a|b", null) }));
    }

    private List<Dictionary<string, object?>> Deliver(
        IEnumerable<Dictionary<string, object?>> documents, IEnumerable<Dictionary<string, object?>> target)
    {
        var types = Metadata.AllColumns.ToDictionary(c => c, _ => "nvarchar", StringComparer.OrdinalIgnoreCase);
        var table = new DataTable("T");
        foreach (var column in Metadata.AllColumns)
            table.Columns.Add(column, typeof(string));
        foreach (var row in target)
            table.Rows.Add(Metadata.AllColumns.Select(c => row[c] ?? DBNull.Value).ToArray());

        var executor = new Mock<ISqlExecutor>();
        executor.Setup(x => x.ExecuteReader(It.IsAny<CommandBuilder>())).Returns(() => table.CreateDataReader());
        var metadataReader = new Mock<DataGroupMetadataReader>(executor.Object) { CallBase = false };
        metadataReader.Setup(x => x.GetTableMetadata(It.IsAny<ProviderPredicateDefinition>(), It.IsAny<bool>())).Returns(Metadata);
        metadataReader.Setup(x => x.TableExists(It.IsAny<string>())).Returns(true);
        metadataReader.Setup(x => x.GetColumnTypes(It.IsAny<string>())).Returns(types);
        metadataReader.Setup(x => x.GetNotNullColumns(It.IsAny<string>())).Returns(new HashSet<string>());

        var store = new FlatFileStore();
        var n = 0;
        foreach (var row in documents)
            store.WriteRow(_root, "T", $"row{++n}", row);

        var written = new List<Dictionary<string, object?>>();
        var writer = new Mock<SqlTableWriter>(executor.Object) { CallBase = false };
        writer.Setup(w => w.WriteRow(It.IsAny<Dictionary<string, object?>>(), It.IsAny<TableMetadata>(), It.IsAny<bool>(),
                It.IsAny<Action<string>?>(), It.IsAny<HashSet<string>?>()))
            .Callback((Dictionary<string, object?> row, TableMetadata _, bool _, Action<string>? _, HashSet<string>? _) => written.Add(row))
            .Returns(WriteOutcome.Created);

        new SqlTableProvider(metadataReader.Object, new SqlTableReader(executor.Object), store, writer.Object,
                new TargetSchemaCache(_ => (new HashSet<string>(Metadata.AllColumns, StringComparer.OrdinalIgnoreCase), types)))
            .Deserialize(new SqlTableEntry { EntryId = "sql/T", Files = Array.Empty<string>(), Table = "T" }, _root,
                strategy: ConflictStrategy.SourceWins);
        return written;
    }
}
