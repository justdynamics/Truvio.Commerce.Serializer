using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using Truvio.Commerce.Serializer.Providers.SqlTable;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.StringHandling;

/// <summary>
/// Page names, website names and row names are free text; file names are not. No name may make a
/// document overwrite another, land outside its folder or stop the run.
/// </summary>
public class FileNameTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "names_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FileSystemStore _store = new();

    public FileNameTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static SerializedArea Area(string name, params SerializedPage[] pages) =>
        new() { AreaId = Guid.NewGuid(), Name = name, SortOrder = 1, Pages = pages.ToList() };

    private static SerializedPage Page(string name, int sort = 1) => new()
    {
        PageUniqueId = Guid.NewGuid(), Name = name, MenuText = name, UrlName = "page", SortOrder = sort
    };

    [Theory]
    [InlineData("Acme Inc.", "Acme Inc")]        // Windows drops the trailing dot: one folder for two pages
    [InlineData("Jo\u00e3o", "Joa\u0303o")]      // the same name, composed and decomposed
    [InlineData("...", "..")]
    [InlineData("What?", "What*")]
    public void TwoSiblings_NeverShareAFolder(string first, string second)
    {
        _store.WriteTree(Area("Site", Page(first, 1), Page(second, 2)), _root);

        var read = _store.ReadTree(_root, "Site");

        Assert.Equal(new[] { first, second }, read.Pages.OrderBy(p => p.SortOrder).Select(p => p.Name));
        var folders = Directory.GetDirectories(Path.Combine(_root, "Site")).Select(d => Path.GetFileName(d).Normalize()).ToList();
        Assert.Equal(2, folders.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("...")]
    [InlineData("nul")]
    [InlineData("CON")]
    [InlineData("com1.old")]
    [InlineData("no \ufffe character")]
    public void ANameWindowsTreatsSpecially_GetsAnOrdinaryFolderInsideItsWebsite(string name)
    {
        _store.WriteTree(Area("Site", Page(name)), _root);

        var folder = Path.GetFileName(Assert.Single(Directory.GetDirectories(Path.Combine(_root, "Site"))));
        Assert.True(File.Exists(Path.Combine(_root, "Site", folder, "page.yml")));
        Assert.False(File.Exists(Path.Combine(_root, "page.yml")));
        var stem = folder.Split('.')[0].TrimEnd(' ');
        Assert.DoesNotContain(stem, new[] { "", "CON", "NUL", "COM1" }, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(name, Assert.Single(_store.ReadTree(_root, "Site").Pages).Name);
    }

    [Fact]
    public void TwoParagraphsWithTheSameSortInOneColumn_AreBothWritten()
    {
        var column = new SerializedGridColumn
        {
            Id = 1,
            Width = 12,
            Paragraphs = new List<SerializedParagraph>
            {
                new() { ParagraphUniqueId = Guid.NewGuid(), SortOrder = 0, Header = "first" },
                new() { ParagraphUniqueId = Guid.NewGuid(), SortOrder = 0, Header = "second" }
            }
        };
        var page = Page("Home") with
        {
            GridRows = new List<SerializedGridRow> { new() { Id = Guid.NewGuid(), SortOrder = 1, Columns = new List<SerializedGridColumn> { column } } }
        };
        _store.WriteTree(Area("Site", page), _root);

        var row = Assert.Single(Assert.Single(_store.ReadTree(_root, "Site").Pages).GridRows);

        Assert.Equal(new[] { "first", "second" }, row.Columns[0].Paragraphs.Select(p => p.Header).Order());
        Assert.True(File.Exists(Path.Combine(_root, "Site", "Home", "grid-row-1", "paragraph-c1-0.yml")));
    }

    [Fact]
    public void AChildPageNamedLikeAGridRowFolder_IsReadBack()
    {
        var page = Page("Home") with
        {
            GridRows = new List<SerializedGridRow> { new() { Id = Guid.NewGuid(), SortOrder = 1 } },
            Children = new List<SerializedPage> { Page("grid-row-1") }
        };
        _store.WriteTree(Area("Site", page), _root);

        var home = Assert.Single(_store.ReadTree(_root, "Site").Pages);

        Assert.Single(home.GridRows);
        Assert.Equal("grid-row-1", Assert.Single(home.Children).Name);
    }

    [Fact]
    public void Website_WhoseNameIsNotAFolderName_IsReadBack_NotTheFirstOne()
    {
        _store.WriteTree(Area("Alpha", Page("A")), _root);
        _store.WriteTree(Area("Shop: EU", Page("B")), _root);
        _store.WriteTree(Area("Acme Inc.", Page("C")), _root);

        Assert.Equal("Shop: EU", _store.ReadTree(_root, "Shop: EU").Name);
        Assert.Equal("Acme Inc.", _store.ReadTree(_root, "Acme Inc.").Name);
    }

    [Fact]
    public void Website_ThatIsNotThere_IsAnError_WhenThereIsMoreThanOneToConfuseItWith()
    {
        _store.WriteTree(Area("Alpha"), _root);
        _store.WriteTree(Area("Beta"), _root);

        var ex = Assert.Throws<InvalidOperationException>(() => _store.ReadTree(_root, "Gamma"));
        Assert.Contains("Gamma", ex.Message);
    }

    [Fact]
    public void Website_ThatIsNotThere_StillReadsTheOnlyOne()
    {
        // A tree exported from one website and delivered to another whose name differs.
        _store.WriteTree(Area("Alpha"), _root);

        Assert.Equal("Alpha", _store.ReadTree(_root, "Renamed").Name);
    }

    [Fact]
    public void LongPageName_IsNeverCutThroughAnEmoji()
    {
        var name = string.Concat(Enumerable.Repeat("\U0001F600", 200));
        for (var pad = 0; pad < 2; pad++)
        {
            var root = Path.Combine(_root, "p" + pad);
            _store.WriteTree(Area("Site", Page(new string('x', pad) + name)), root);
            var folder = Path.GetFileName(Assert.Single(Directory.GetDirectories(Path.Combine(root, "Site"))));
            Assert.DoesNotContain('\ufffd', System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(folder)));
        }
    }

    // --- table rows ---------------------------------------------------------------------------

    private List<string> WriteRows(params string[] identities)
    {
        var store = new FlatFileStore();
        store.WriteMeta(_root, "T", new TableMetadata
        {
            TableName = "T", NameColumn = "", CompareColumns = "", KeyColumns = new List<string> { "Id" },
            IdentityColumns = new List<string>(), AllColumns = new List<string> { "Id" }
        });
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var identity in identities)
            store.WriteRow(_root, "T", identity, new Dictionary<string, object?> { ["Id"] = identity }, used);
        return store.ReadAllRows(_root, "T").Select(r => (string)r["Id"]!).ToList();
    }

    [Fact]
    public void ARowNamedMeta_DoesNotReplaceTheTableDescription()
    {
        Assert.Equal(new[] { "_meta" }, WriteRows("_meta"));
        Assert.Equal("T", new FlatFileStore().ReadMeta(_root, "T").TableName);
    }

    [Fact]
    public void ARowWithAVeryLongName_IsWritten_AndTwoOfThemStayTwo()
    {
        // A table without a key is named by all its columns together, so a long text ends up here.
        var a = new string('x', 300) + "a";
        var b = new string('x', 300) + "b";

        Assert.Equal(new[] { a, b }, WriteRows(a, b).Order(StringComparer.Ordinal));
        Assert.All(Directory.GetFiles(Path.Combine(_root, "_sql", "T")), f => Assert.True(Path.GetFileName(f).Length <= 255));
    }

    [Fact]
    public void ARowNamedAfterADevice_GetsAnOrdinaryFileName()
    {
        Assert.Equal(new[] { "CON" }, WriteRows("CON"));
        Assert.False(File.Exists(Path.Combine(_root, "_sql", "T", "CON.yml")));
    }

    [Theory]
    [InlineData("Dealer 12")]
    [InlineData("a.b.c")]
    [InlineData("Straße & Søn (EU)")]
    [InlineData("EUR$$ENU")]
    [InlineData("Ends with a dot.")]
    public void OrdinaryRowNames_KeepTheirFileName(string name)
    {
        WriteRows(name);
        Assert.True(File.Exists(Path.Combine(_root, "_sql", "T", name + ".yml")));
    }
}
