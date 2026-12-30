using System.Data;
using Dynamicweb.Data;
using Moq;
using Truvio.Commerce.Serializer.Configuration;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using Truvio.Commerce.Serializer.Providers;
using Truvio.Commerce.Serializer.Providers.SqlTable;
using Truvio.Commerce.Serializer.Serialization;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.StringHandling;

/// <summary>
/// What a text names: a link to a page of this website and not of another host, a website's
/// folder, a user group, a key under the table's own collation, a field in a locator.
/// </summary>
public class LinkAndNameCasesTests
{
    private static Dictionary<int, int> Map() => new() { [5] = 105, [12] = 112 };

    private static (string? Value, List<string> Log) Resolve(string value)
    {
        var log = new List<string>();
        return (new InternalLinkResolver(Map(), log.Add).ResolveLinks(value, allowRawNumericPageIds: false), log);
    }

    // ---- a link to another host is not a link to a page of this website ----

    [Theory]
    [InlineData("https://partner.example/Default.aspx?ID=5")]
    [InlineData("<a href=\"https://partner.example/shop/Default.aspx?ID=5\">Partner</a>")]
    [InlineData("//cdn.example/Default.aspx?ID=5")]
    [InlineData("MyDefault.aspx?ID=5")]
    [InlineData("https://partner.example/Default.aspx?ID=999")]
    public void LinkToAnotherHostOrFile_IsLeftAsItIs_WithoutAWarning(string value)
    {
        var (resolved, log) = Resolve(value);

        Assert.Equal(value, resolved);
        Assert.DoesNotContain(log, l => l.Contains("WARNING"));
    }

    [Theory]
    [InlineData("Default.aspx?ID=5", "Default.aspx?ID=105")]
    [InlineData("/Default.aspx?ID=5", "/Default.aspx?ID=105")]
    [InlineData("<a href=\"/Default.aspx?ID=5\">Home</a>", "<a href=\"/Default.aspx?ID=105\">Home</a>")]
    [InlineData("<a href='Default.aspx?ID=5'>Home</a>", "<a href='Default.aspx?ID=105'>Home</a>")]
    [InlineData("url(Default.aspx?ID=5)", "url(Default.aspx?ID=105)")]
    [InlineData("{\"link\":\"default.aspx?id=5\"}", "{\"link\":\"default.aspx?id=105\"}")]
    [InlineData("/Login?ReturnUrl=%2FDefault.aspx?ID=5", "/Login?ReturnUrl=%2FDefault.aspx?ID=105")]
    public void LinkToThisWebsite_IsStillRewritten(string value, string expected)
    {
        Assert.Equal(expected, Resolve(value).Value);
    }

    [Fact]
    public void OwnAndForeignLinkInOneText_OnlyTheOwnOneIsRewritten()
    {
        var (resolved, _) = Resolve("See https://partner.example/Default.aspx?ID=5 and Default.aspx?ID=5.");

        Assert.Equal("See https://partner.example/Default.aspx?ID=5 and Default.aspx?ID=105.", resolved);
    }

    // ---- the id is the parameter named ID, wherever it stands ----

    [Theory]
    [InlineData("Default.aspx?AreaID=1&ID=12", "Default.aspx?AreaID=1&ID=112")]
    [InlineData("Default.aspx?AreaID=1&amp;ID=12", "Default.aspx?AreaID=1&amp;ID=112")]
    [InlineData("Default.aspx?a=1&b=2&id=12&c=3", "Default.aspx?a=1&b=2&id=112&c=3")]
    [InlineData("Default.aspx?ID=5&ID=12", "Default.aspx?ID=105&ID=12")]
    public void IdAfterAnotherParameter_IsRewritten(string value, string expected)
    {
        Assert.Equal(expected, Resolve(value).Value);
    }

    [Theory]
    [InlineData("Default.aspx?GroupID=5")]
    [InlineData("Default.aspx?AreaID=1&GroupID=5")]
    [InlineData("Default.aspx?q=ID=5")]
    public void AnotherParameterThatEndsInId_IsNoPageId(string value)
    {
        var (resolved, log) = Resolve(value);

        Assert.Equal(value, resolved);
        Assert.DoesNotContain(log, l => l.Contains("WARNING"));
    }

    [Fact]
    public void UnknownIdAfterAnotherParameter_IsReported()
    {
        var (_, log) = Resolve("Default.aspx?AreaID=1&ID=999");

        Assert.Contains(log, l => l.Contains("WARNING: Unresolvable page ID 999"));
    }

    // ---- the check after a serialize reads links the same way ----

    private static SerializedPage Page(int sourceId, string field) => new()
    {
        PageUniqueId = Guid.NewGuid(), SourcePageId = sourceId, Name = "P", MenuText = "P", UrlName = "P", SortOrder = 1,
        Fields = new Dictionary<string, object> { ["Text"] = field }
    };

    [Fact]
    public void Sweep_LinkToAnotherHost_IsNotAMissingPage()
    {
        var result = new BaselineLinkSweeper().Sweep(new List<SerializedPage>
        {
            Page(5, "<a href=\"https://partner.example/Default.aspx?ID=999\">Partner</a>")
        });

        Assert.Empty(result.Unresolved);
    }

    [Fact]
    public void Sweep_IdAfterAnotherParameter_IsChecked()
    {
        var result = new BaselineLinkSweeper().Sweep(new List<SerializedPage> { Page(5, "Default.aspx?AreaID=1&ID=999") });

        Assert.Equal(999, Assert.Single(result.Unresolved).UnresolvablePageId);
    }

    // ---- a link left for the end of the run is found again ----

    [Theory]
    [InlineData("Default.aspx?ID=12", "Default.aspx?ID=112")]
    [InlineData("Default.aspx?AreaID=1&ID=12", "Default.aspx?AreaID=1&ID=112")]
    [InlineData("Default.aspx?ID=12#7", "Default.aspx?ID=112#7")]
    [InlineData("Default.aspx?ID=123", "Default.aspx?ID=123")]
    [InlineData("https://partner.example/Default.aspx?ID=12", "https://partner.example/Default.aspx?ID=12")]
    [InlineData("12", "112")]
    [InlineData("3,12,40", "3,112,40")]
    public void DeferredLink_ReplacesExactlyTheRecordedId(string value, string expected)
    {
        Assert.Equal(expected, DeferredLinkLedger.ReplaceSourceId(value, 12, 112));
    }

    [Theory]
    [InlineData("item|Swift_Poster|12|Link", new[] { "item", "Swift_Poster", "12", "Link" })]
    [InlineData("item|Swift_Poster|12|My|Field", new[] { "item", "Swift_Poster", "12", "My|Field" })]
    [InlineData("propitem|7|A|B", new[] { "propitem", "7", "A|B" })]
    [InlineData("shortcut|7", new[] { "shortcut", "7" })]
    [InlineData("modulesettings|9", new[] { "modulesettings", "9" })]
    public void Locator_FieldNameIsTakenWhole(string locator, string[] expected)
    {
        Assert.Equal(expected, DeferredLinkLedger.SplitLocator(locator));
    }

    // ---- two websites, one folder ----

    private static ContentEntry Website(int areaId, string name, string path = "/") => new()
    {
        EntryId = $"content/area-{areaId}{path}", Files = Array.Empty<string>(),
        AreaId = areaId, AreaName = name, Path = path, PageId = 0
    };

    [Theory]
    [InlineData("Shop/EU", "Shop:EU")]
    [InlineData("Shop", "Shop")]
    [InlineData("Shop", "shop")]
    [InlineData("Shop", "Shop.")]
    public void TwoWebsitesWithOneFolder_AreReported(string first, string second)
    {
        var message = Assert.Single(SerializerOrchestrator.SharedWebsiteFolders(new[] { Website(1, first), Website(2, second) }));

        Assert.Contains($"'{first}' (area 1)", message);
        Assert.Contains($"'{second}' (area 2)", message);
    }

    [Fact]
    public void OneWebsiteInTwoPredicates_OrTwoNames_IsNotReported()
    {
        Assert.Empty(SerializerOrchestrator.SharedWebsiteFolders(new[]
        {
            Website(1, "Shop", "/Home"), Website(1, "Shop", "/About"), Website(2, "Shop EU")
        }));
    }

    [Fact]
    public void SerializeAll_TwoWebsitesWithOneFolder_FailsTheRun()
    {
        var provider = new Mock<ISerializationProvider>();
        provider.Setup(p => p.ProviderType).Returns("Content");
        provider.Setup(p => p.Serialize(It.IsAny<ProviderPredicateDefinition>(), It.IsAny<string>(), It.IsAny<Action<string>?>(),
                It.IsAny<IReadOnlyDictionary<string, List<string>>?>(), It.IsAny<IReadOnlyDictionary<string, List<string>>?>()))
            .Returns((ProviderPredicateDefinition p, string _, Action<string>? _, IReadOnlyDictionary<string, List<string>>? _,
                    IReadOnlyDictionary<string, List<string>>? _) =>
                new SerializeResult { TableName = "Content", Entry = Website(p.AreaId, p.AreaId == 1 ? "Shop/EU" : "Shop:EU") });
        var registry = new ProviderRegistry();
        registry.Register(provider.Object);

        var result = new SerializerOrchestrator(registry).SerializeAll(
            new List<ProviderPredicateDefinition>
            {
                new() { Name = "One", ProviderType = "Content", AreaId = 1, Path = "/" },
                new() { Name = "Two", ProviderType = "Content", AreaId = 2, Path = "/" }
            },
            Path.Combine(Path.GetTempPath(), "shared_" + Guid.NewGuid().ToString("N")),
            SerializerMode.Replace, ConflictStrategy.SourceWins);

        Assert.Contains(result.Errors, e => e.Contains("write to the same folder 'Shop_EU'"));
    }

    // ---- two user groups, one name ----

    [Fact]
    public void GroupsWithOneName_AreListedAsShared_AndTheFirstKeepsTheName()
    {
        var (byName, shared) = PermissionMapper.GroupIdsByName(new (string?, int)[]
        {
            ("Dealers", 5), ("Staff", 7), ("dealers", 9), (null, 11), ("", 12)
        });

        Assert.Equal(5, byName["DEALERS"]);
        Assert.Equal(7, byName["Staff"]);
        Assert.Equal(2, byName.Count);
        Assert.Equal(new[] { 5, 9 }, Assert.Single(shared).Value);
    }

    // ---- a key under the table's own collation ----

    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", false)]
    [InlineData("Danish_Norwegian_CI_AS", false)]
    [InlineData("Latin1_General_100_CI_AS_SC", false)]
    [InlineData("Latin1_General_CS_AS", true)]
    [InlineData("Latin1_General_100_CS_AS_KS_WS_SC_UTF8", true)]
    [InlineData("Latin1_General_BIN", true)]
    [InlineData("Latin1_General_100_BIN2", true)]
    public void Collation_IsCaseSensitive(string collation, bool expected)
    {
        Assert.Equal(expected, DataGroupMetadataReader.IsCaseSensitive(collation));
    }

    private static TableMetadata Table(params string[] caseSensitive) => new()
    {
        TableName = "T", KeyColumns = new List<string> { "Code" }, IdentityColumns = new List<string>(),
        AllColumns = new List<string> { "Code", "Name" }, CaseSensitiveColumns = new HashSet<string>(caseSensitive, StringComparer.OrdinalIgnoreCase)
    };

    private static RowKey Key(TableMetadata table, string code) =>
        new SqlTableReader(new Mock<ISqlExecutor>().Object).GetRowKey(new Dictionary<string, object?> { ["Code"] = code, ["Name"] = "n" }, table);

    [Fact]
    public void KeysThatDifferInCase_AreTwoRows_WhenTheKeyColumnIsCaseSensitive()
    {
        var table = Table("Code");

        Assert.NotEqual(Key(table, "ABC"), Key(table, "abc"));
        Assert.Equal(Key(table, "ABC"), Key(table, "ABC  "));
        Assert.Equal(2, new HashSet<RowKey> { Key(table, "ABC"), Key(table, "abc") }.Count);
    }

    [Fact]
    public void KeysThatDifferInCase_AreOneRow_WhenOnlyAnotherColumnIsCaseSensitive()
    {
        Assert.Equal(Key(Table(), "ABC"), Key(Table(), "abc"));
        Assert.Equal(Key(Table("Name"), "ABC"), Key(Table("Name"), "abc"));
    }

    [Fact]
    public void TableMetadata_ReadsTheCaseSensitiveColumnsFromTheTable()
    {
        static IDataReader Rows(string[] columns, params object[][] rows)
        {
            var table = new DataTable();
            foreach (var column in columns) table.Columns.Add(column, typeof(string));
            foreach (var row in rows) table.Rows.Add(row);
            return table.CreateDataReader();
        }

        var executor = new Mock<ISqlExecutor>();
        executor.Setup(x => x.ExecuteReader(It.IsAny<CommandBuilder>())).Returns((CommandBuilder cb) =>
            cb.ToString().Contains("COLLATION_NAME")
                ? Rows(new[] { "COLUMN_NAME", "COLLATION_NAME" },
                    new object[] { "Code", "Latin1_General_CS_AS" }, new object[] { "Name", "Latin1_General_CI_AS" })
                : Rows(new[] { "COLUMN_NAME" }, new object[] { "Code" }));

        var metadata = new DataGroupMetadataReader(executor.Object).GetTableMetadata(
            new ProviderPredicateDefinition { Name = "T", ProviderType = "SqlTable", Table = "T" });

        Assert.Equal(new[] { "Code" }, metadata.CaseSensitiveColumns);
    }
}
