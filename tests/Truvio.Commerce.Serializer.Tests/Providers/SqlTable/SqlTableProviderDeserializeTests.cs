using System.Data;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using Truvio.Commerce.Serializer.Providers.SqlTable;
using Dynamicweb.Data;
using Moq;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.Providers.SqlTable;

[Trait("Category", "Phase13")]
public class SqlTableProviderDeserializeTests
{
    private static readonly TableMetadata TestMetadata = new()
    {
        TableName = "EcomOrderFlow",
        NameColumn = "OrderFlowName",
        KeyColumns = new List<string> { "OrderFlowId" },
        IdentityColumns = new List<string> { "OrderFlowId" },
        AllColumns = new List<string> { "OrderFlowId", "OrderFlowName", "OrderFlowDescription" }
    };

    // Phase 44 / CONVERGE-03: ported from predicate fixture to SqlTableEntry literal.
    private static readonly SqlTableEntry TestEntry = new()
    {
        EntryId = "sql/EcomOrderFlow",
        Files = Array.Empty<string>(),
        Table = "EcomOrderFlow",
        NameColumn = "OrderFlowName"
    };

    [Fact]
    public void Deserialize_SkipsUnchangedRows()
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 1,
            ["OrderFlowName"] = "Checkout",
            ["OrderFlowDescription"] = "Main flow"
        };

        // Same row in DB — checksum will match, so it should be skipped
        var (provider, executor, writer, inputRoot) = CreateProviderWithFiles(
            yamlRows: new[] { row },
            existingDbRows: new[] { row });

        var result = provider.Deserialize(TestEntry, inputRoot);

        Assert.Equal(0, result.Created);
        Assert.Equal(0, result.Updated);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.Failed);
    }

    [Fact]
    public void Deserialize_CreatesNewRows()
    {
        var yamlRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 99,
            ["OrderFlowName"] = "NewFlow",
            ["OrderFlowDescription"] = "Brand new"
        };

        // No existing rows in DB
        var (provider, executor, writer, inputRoot) = CreateProviderWithFiles(
            yamlRows: new[] { yamlRow },
            existingDbRows: Array.Empty<Dictionary<string, object?>>());

        writer.Setup(w => w.WriteRow(It.IsAny<Dictionary<string, object?>>(), It.IsAny<TableMetadata>(), false, It.IsAny<Action<string>?>(), It.IsAny<HashSet<string>?>()))
            .Returns(WriteOutcome.Created);

        var result = provider.Deserialize(TestEntry, inputRoot);

        Assert.Equal(1, result.Created);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, result.Updated);
    }

    [Fact]
    public void Deserialize_UpdatesChangedRows()
    {
        var yamlRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 1,
            ["OrderFlowName"] = "Checkout",
            ["OrderFlowDescription"] = "Updated description"
        };

        var existingRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 1,
            ["OrderFlowName"] = "Checkout",
            ["OrderFlowDescription"] = "Old description"
        };

        var (provider, executor, writer, inputRoot) = CreateProviderWithFiles(
            yamlRows: new[] { yamlRow },
            existingDbRows: new[] { existingRow });

        writer.Setup(w => w.WriteRow(It.IsAny<Dictionary<string, object?>>(), It.IsAny<TableMetadata>(), false, It.IsAny<Action<string>?>(), It.IsAny<HashSet<string>?>()))
            .Returns(WriteOutcome.Updated);

        var result = provider.Deserialize(TestEntry, inputRoot);

        Assert.Equal(0, result.Created);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(1, result.Updated);
    }

    // #73: the write sets the columns the document carries and no others, so a column the
    // table has and the document lacks (auto-excluded on serialize, or added to the table by
    // a later platform version) is not a difference.
    [Fact]
    public void Deserialize_SkipsARow_WhoseDocumentLacksAColumnTheTableHas()
    {
        var yamlRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 1,
            ["OrderFlowName"] = "Checkout"
        };

        var existingRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 1,
            ["OrderFlowName"] = "Checkout",
            ["OrderFlowDescription"] = "Set on the target, not in the document"
        };

        var (provider, executor, writer, inputRoot) = CreateProviderWithFiles(
            yamlRows: new[] { yamlRow },
            existingDbRows: new[] { existingRow });

        var result = provider.Deserialize(TestEntry, inputRoot);

        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.Updated);
        writer.Verify(w => w.WriteRow(It.IsAny<Dictionary<string, object?>>(), It.IsAny<TableMetadata>(), It.IsAny<bool>(), It.IsAny<Action<string>?>(), It.IsAny<HashSet<string>?>()), Times.Never);
    }

    [Fact]
    public void Deserialize_UpdatesARow_WhenAColumnTheDocumentCarriesDiffers()
    {
        var yamlRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 1,
            ["OrderFlowName"] = "Checkout, renamed in the release"
        };

        var existingRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 1,
            ["OrderFlowName"] = "Checkout",
            ["OrderFlowDescription"] = "Set on the target, not in the document"
        };

        var (provider, executor, writer, inputRoot) = CreateProviderWithFiles(
            yamlRows: new[] { yamlRow },
            existingDbRows: new[] { existingRow });

        writer.Setup(w => w.WriteRow(It.IsAny<Dictionary<string, object?>>(), It.IsAny<TableMetadata>(), false, It.IsAny<Action<string>?>(), It.IsAny<HashSet<string>?>()))
            .Returns(WriteOutcome.Updated);

        var result = provider.Deserialize(TestEntry, inputRoot);

        Assert.Equal(0, result.Skipped);
        Assert.Equal(1, result.Updated);
    }

    [Fact]
    public void Deserialize_DryRun_NoSqlWrites()
    {
        var yamlRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 99,
            ["OrderFlowName"] = "NewFlow",
            ["OrderFlowDescription"] = "Brand new"
        };

        var (provider, executor, writer, inputRoot) = CreateProviderWithFiles(
            yamlRows: new[] { yamlRow },
            existingDbRows: Array.Empty<Dictionary<string, object?>>());

        writer.Setup(w => w.WriteRow(It.IsAny<Dictionary<string, object?>>(), It.IsAny<TableMetadata>(), true, It.IsAny<Action<string>?>(), It.IsAny<HashSet<string>?>()))
            .Returns(WriteOutcome.Created);

        var result = provider.Deserialize(TestEntry, inputRoot, isDryRun: true);

        Assert.Equal(1, result.Created);
        // Verify WriteRow was called with isDryRun=true
        writer.Verify(w => w.WriteRow(It.IsAny<Dictionary<string, object?>>(), It.IsAny<TableMetadata>(), true, It.IsAny<Action<string>?>(), It.IsAny<HashSet<string>?>()), Times.Once);
        // ExecuteNonQuery should never have been called (dry run)
        executor.Verify(x => x.ExecuteNonQuery(It.IsAny<CommandBuilder>()), Times.Never);
    }

    [Fact]
    public void Deserialize_ReportsAccurateCounts()
    {
        // 3 rows: 1 new, 1 changed, 1 unchanged
        var newRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 99,
            ["OrderFlowName"] = "NewFlow",
            ["OrderFlowDescription"] = "Brand new"
        };
        var changedRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 1,
            ["OrderFlowName"] = "Checkout",
            ["OrderFlowDescription"] = "Updated description"
        };
        var unchangedRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 2,
            ["OrderFlowName"] = "Return",
            ["OrderFlowDescription"] = "Return flow"
        };

        var existingRows = new[]
        {
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["OrderFlowId"] = 1,
                ["OrderFlowName"] = "Checkout",
                ["OrderFlowDescription"] = "Old description"
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["OrderFlowId"] = 2,
                ["OrderFlowName"] = "Return",
                ["OrderFlowDescription"] = "Return flow"
            }
        };

        var yamlRows = new[] { newRow, changedRow, unchangedRow };

        var (provider, executor, writer, inputRoot) = CreateProviderWithFiles(
            yamlRows: yamlRows,
            existingDbRows: existingRows);

        // New row => Created, Changed row => Updated
        writer.Setup(w => w.WriteRow(
                It.Is<Dictionary<string, object?>>(r => r["OrderFlowName"]!.ToString() == "NewFlow"),
                It.IsAny<TableMetadata>(), false, It.IsAny<Action<string>?>(), It.IsAny<HashSet<string>?>()))
            .Returns(WriteOutcome.Created);
        writer.Setup(w => w.WriteRow(
                It.Is<Dictionary<string, object?>>(r => r["OrderFlowName"]!.ToString() == "Checkout"),
                It.IsAny<TableMetadata>(), false, It.IsAny<Action<string>?>(), It.IsAny<HashSet<string>?>()))
            .Returns(WriteOutcome.Updated);

        var result = provider.Deserialize(TestEntry, inputRoot);

        Assert.Equal(1, result.Created);
        Assert.Equal(1, result.Updated);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.Failed);
    }

    [Fact]
    [Trait("Category", "Phase29")]
    public void ExcludedFields_YamlRoundTrip_ColumnsStayAbsent()
    {
        // Simulate YAML row that was serialized with excludeFields=["OrderFlowDescription"]
        // -- the column is simply absent from the YAML file.
        // This proves the skip guard chain: absent columns in YAML stay absent when read back,
        // so BuildMergeCommand (tested separately) never includes them in the MERGE SQL.
        var yamlRow = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 99,
            ["OrderFlowName"] = "Test"
            // No OrderFlowDescription -- simulates excludeFields exclusion during serialize
        };

        var fileStore = new FlatFileStore();
        var tempDir = Path.Combine(Path.GetTempPath(), $"contentsync_skipguard_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // Write the partial row to YAML (as serialize would after excludeFields filtering)
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            fileStore.WriteRow(tempDir, TestMetadata.TableName, "99-Test", yamlRow, usedNames);

            // Read it back (as deserialize would)
            var readRows = fileStore.ReadAllRows(tempDir, TestMetadata.TableName).ToList();

            Assert.Single(readRows);
            Assert.False(readRows[0].ContainsKey("OrderFlowDescription"),
                "Row read from YAML should NOT contain excluded column 'OrderFlowDescription'");
            Assert.True(readRows[0].ContainsKey("OrderFlowId"));
            Assert.True(readRows[0].ContainsKey("OrderFlowName"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "Phase29")]
    public void BuildMergeCommand_OmitsColumnsNotInRow()
    {
        // Row missing OrderFlowDescription -- simulates excludeFields during serialize
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OrderFlowId"] = 99,
            ["OrderFlowName"] = "Test"
            // No OrderFlowDescription
        };

        var mockExecutor = new Mock<ISqlExecutor>();
        var writer = new SqlTableWriter(mockExecutor.Object);

        var command = writer.BuildMergeCommand(row, TestMetadata);

        // The generated SQL should NOT reference OrderFlowDescription
        var sql = command.ToString();
        Assert.DoesNotContain("OrderFlowDescription", sql);
        Assert.Contains("OrderFlowId", sql);
        Assert.Contains("OrderFlowName", sql);
    }

    #region Helper Methods

    /// <summary>
    /// Create a fully wired provider with YAML files written to a temp directory.
    /// Returns the provider, mocks, and the input root path.
    /// </summary>
    private static (SqlTableProvider provider, Mock<ISqlExecutor> executor, Mock<SqlTableWriter> writer, string inputRoot)
        CreateProviderWithFiles(
            IEnumerable<Dictionary<string, object?>> yamlRows,
            IEnumerable<Dictionary<string, object?>> existingDbRows)
    {
        var mockExecutor = new Mock<ISqlExecutor>();

        // DataGroupMetadataReader mock
        // NOTE (Phase 44 / CONVERGE-03): DataGroupMetadataReader.GetTableMetadata keeps its
        // predicate-typed signature -- internal helper, no public-API surface. SqlTableProvider.Deserialize
        // synthesises a transient predicate to call it. The mock setup mirrors that internal contract.
        var mockMetadataReader = new Mock<DataGroupMetadataReader>(mockExecutor.Object) { CallBase = false };
        mockMetadataReader.Setup(x => x.GetTableMetadata(It.IsAny<ProviderPredicateDefinition>(), It.IsAny<bool>()))
            .Returns(TestMetadata);
        mockMetadataReader.Setup(x => x.TableExists(It.IsAny<string>())).Returns(true);
        mockMetadataReader.Setup(x => x.GetColumnTypes(It.IsAny<string>()))
            .Returns(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        mockMetadataReader.Setup(x => x.GetNotNullColumns(It.IsAny<string>()))
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        // Set up ReadAllRows to return existing DB rows via mock reader
        var existingList = existingDbRows.ToList();
        var dbReaderMock = CreateMockDataReader(
            new[] { "OrderFlowId", "OrderFlowName", "OrderFlowDescription" },
            existingList.Select(r => new object[]
            {
                r.GetValueOrDefault("OrderFlowId") ?? DBNull.Value,
                r.GetValueOrDefault("OrderFlowName") ?? DBNull.Value,
                r.GetValueOrDefault("OrderFlowDescription") ?? DBNull.Value
            }).ToArray());
        mockExecutor.Setup(x => x.ExecuteReader(It.IsAny<CommandBuilder>()))
            .Returns(dbReaderMock.Object);

        var tableReader = new SqlTableReader(mockExecutor.Object);
        var fileStore = new FlatFileStore();

        // Write YAML files to temp directory
        var tempDir = Path.Combine(Path.GetTempPath(), $"contentsync_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var mockExecForIdentity = new Mock<ISqlExecutor>();
        var identityReader = new SqlTableReader(mockExecForIdentity.Object);

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in yamlRows)
        {
            var identity = identityReader.GenerateRowIdentity(row, TestMetadata);
            fileStore.WriteRow(tempDir, TestMetadata.TableName, identity, row, usedNames);
        }
        fileStore.WriteMeta(tempDir, TestMetadata.TableName, TestMetadata);

        // SqlTableWriter mock — pass required constructor arg
        var writerMock = new Mock<SqlTableWriter>(mockExecutor.Object) { CallBase = false };

        // Phase 37-02: schema cache uses a fixture loader that mirrors the mock metadata —
        // prevents the default loader from hitting the live Database in unit tests. Returning
        // an empty set for unknown tables means the existing behavior (no column filtering) is
        // preserved for these legacy tests.
        var schemaCache = new TargetSchemaCache(_ =>
            (new HashSet<string>(TestMetadata.AllColumns, StringComparer.OrdinalIgnoreCase),
             new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));
        var provider = new SqlTableProvider(
            mockMetadataReader.Object, tableReader, fileStore, writerMock.Object, schemaCache);

        return (provider, mockExecutor, writerMock, tempDir);
    }

    private static Mock<IDataReader> CreateMockDataReader(string[] columns, object[][] rows)
    {
        var mock = new Mock<IDataReader>();
        var rowIndex = -1;

        mock.Setup(r => r.Read()).Returns(() =>
        {
            rowIndex++;
            return rowIndex < rows.Length;
        });

        mock.Setup(r => r.FieldCount).Returns(columns.Length);
        for (int i = 0; i < columns.Length; i++)
        {
            var idx = i;
            mock.Setup(r => r.GetName(idx)).Returns(columns[idx]);
            mock.Setup(r => r.GetValue(idx)).Returns(() =>
                rowIndex >= 0 && rowIndex < rows.Length ? rows[rowIndex][idx] : DBNull.Value);
        }

        mock.Setup(r => r[It.IsAny<string>()]).Returns((string col) =>
        {
            var colIndex = Array.IndexOf(columns, col);
            return rowIndex >= 0 && rowIndex < rows.Length && colIndex >= 0
                ? rows[rowIndex][colIndex]
                : DBNull.Value;
        });

        mock.Setup(r => r.Dispose());
        return mock;
    }

    #endregion
}
