using Truvio.Commerce.Serializer.Configuration;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Serialization;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests;

public sealed class PrepareParagraphChangeTests : IDisposable
{
    private const string Area = "_content/Shop";
    private const string Page = Area + "/Orders";
    private const string Grid = Page + "/grid-row-2";
    private const string Selected = Grid + "/paragraph-c1-2.yml";
    private const string Templates = "_content/templates.manifest.yml";
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private readonly Guid _pageId = Guid.NewGuid(), _rowId = Guid.NewGuid(), _id = Guid.NewGuid();
    private string Baseline => Path.Combine(_root, "baseline");
    private string Candidate => Path.Combine(_root, "candidate");
    private string Output => Path.Combine(_root, "package");

    public PrepareParagraphChangeTests()
    {
        var area = Guid.NewGuid();
        foreach (var root in new[] { Baseline, Candidate })
        {
            Directory.CreateDirectory(Path.Combine(root, Grid));
            File.WriteAllText(Path.Combine(root, Area, "area.yml"), $"areaId: {area}\nname: Shop\nsortOrder: 1");
            File.WriteAllText(Path.Combine(root, Page, "page.yml"), $"pageUniqueId: {_pageId}\nname: Orders\nmenuText: Orders");
            File.WriteAllText(Path.Combine(root, Grid, "grid-row.yml"),
                $"id: {_rowId}\nsortOrder: 2\ndefinitionId: Single\ncolumns:\n- id: 1");
            File.WriteAllText(Path.Combine(root, Templates),
                "- kind: grid-row\n  path: Single\n- kind: item-type\n  path: Swift-v2_Text");
            var heading = root == Baseline ? "Before" : "After";
            File.WriteAllText(Path.Combine(root, Selected), $"paragraphUniqueId: {_id}\nsourceParagraphId: 41\n" +
                $"sortOrder: 2\ncolumnId: 1\nheader: {heading}\nitemType: Swift-v2_Text\ntemplate: TextLeft.cshtml\n" +
                $"fields:\n  Title: {heading}\n  Text: Original body\n  Subtitle: ''\n  Id: 71");
        }
    }

    private PreparedPackage Build(string operation = "update") =>
        PreparePackage.Build(Candidate, 1, [Selected], Output, operation, Baseline, DateTimeOffset.UnixEpoch);

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public void Change_round_trips_with_guards_and_exact_dependencies(string operation)
    {
        if (operation == "delete") File.Delete(Path.Combine(Candidate, Selected));
        var package = Build(operation);
        var modeRoot = Path.Combine(_root, "upload", "merge");
        PackageUnzipper.Unzip(package.Archive, modeRoot, Path.Combine(_root, "temp"), SerializerMode.Merge);
        var manifest = Assert.IsType<Manifest>(new ManifestWriter().Read(modeRoot, "merge"));
        ManifestFileValidation.Validate(manifest, modeRoot, SerializerMode.Merge);
        var change = Assert.IsType<ParagraphChange>(manifest.ParagraphChange);
        Assert.Equal(change, package.ParagraphChange);
        Assert.Equal(operation, change.Operation);
        Assert.Equal(_pageId, change.PageId);
        Assert.Equal(_rowId, change.RowId);
        Assert.Equal(_id, change.ParagraphId);
        Assert.Equal(Selected, change.Path);
        Assert.Matches("^[0-9a-f]{64}$", change.BeforeSha256);
        Assert.Contains(Grid + "/grid-row.yml", package.Dependencies);
        Assert.Contains(Page + "/page.yml", package.Dependencies);
        Assert.Contains(Templates, package.Dependencies);
        var area = new FileSystemStore().ReadTree(Path.Combine(modeRoot, "_content"), "Shop");
        var paragraph = Assert.Single(Assert.Single(Assert.Single(Assert.Single(area.Pages).GridRows).Columns).Paragraphs);
        Assert.Equal(operation == "delete" ? "Before" : "After", paragraph.Header);
        Assert.Equal(operation == "delete", change.BeforeSha256 == ParagraphChange.Fingerprint(paragraph));
        Assert.Null(paragraph.SourceParagraphId);
        Assert.DoesNotContain("Id", paragraph.Fields.Keys);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public void Changing_existing_records_requires_baseline_and_single_selection(string operation)
    {
        Assert.Throws<ArgumentException>(() => PreparePackage.Build(Candidate, 1, [Selected], Output, operation, null));
        Assert.Throws<InvalidDataException>(() => PreparePackage.Build(Candidate, 1,
            [Selected, Grid + "/grid-row.yml"], Output, operation, Baseline));
        Assert.False(Directory.Exists(Output));
    }

    [Fact]
    public void Cannot_supply_baseline_for_create_or_invent_operations()
    {
        Assert.Throws<ArgumentException>(() => Build("create"));
        Assert.Throws<ArgumentException>(() => Build("replace"));
    }

    [Fact]
    public void Missing_file_never_infers_a_delete()
    {
        var file = Path.Combine(Candidate, Selected);
        Assert.Throws<InvalidDataException>(() => Build("delete"));
        File.Delete(file);
        Assert.Throws<InvalidDataException>(() => Build("update"));
        Assert.Throws<InvalidDataException>(() => PreparePackage.Build(Candidate, 1, [Selected], Output));
        Assert.False(Directory.Exists(Output));
    }

    [Theory]
    [InlineData("D")]
    [InlineData("N")]
    public void Delete_refuses_a_moved_or_referenced_record(string format)
    {
        File.Delete(Path.Combine(Candidate, Selected));
        File.WriteAllText(Path.Combine(Candidate, Grid, "paragraph-c1-3.yml"),
            $"paragraphUniqueId: {Guid.NewGuid()}\nfields:\n  Reference: {_id.ToString(format)}");
        Assert.Throws<InvalidDataException>(() => Build("delete"));
        Assert.False(Directory.Exists(Output));
    }

    [Theory]
    [InlineData(Area + "/area.yml")]
    [InlineData(Page + "/page.yml")]
    [InlineData(Grid + "/grid-row.yml")]
    [InlineData(Templates)]
    public void Refuse_missing_dependencies_on_either_side(string path)
    {
        var file = Path.Combine(Baseline, path);
        var original = File.ReadAllText(file);
        File.Delete(file);
        Assert.Throws<InvalidDataException>(() => Build());
        File.WriteAllText(file, original);
        File.Delete(Path.Combine(Candidate, Selected));
        File.Delete(Path.Combine(Candidate, path));
        Assert.Throws<InvalidDataException>(() => Build("delete"));
        Assert.False(Directory.Exists(Output));
    }

    [Theory]
    [InlineData("itemType: Swift-v2_Text", "itemType: Another")]
    [InlineData("template: TextLeft.cshtml", "template: Other.cshtml")]
    [InlineData("Subtitle: ''", "Subtitle: changed")]
    [InlineData("Original body", "Default.aspx?ID=45")]
    [InlineData("Original body", "/Files/unreviewed.png")]
    [InlineData("Original body", "[one, two]")]
    public void Reject_unreviewed_dependencies_or_unsupported_edits(string previous, string replacement)
    {
        var file = Path.Combine(Candidate, Selected);
        File.WriteAllText(file, File.ReadAllText(file).Replace(previous, replacement));
        Assert.Throws<InvalidDataException>(() => Build());
        Assert.False(Directory.Exists(Output));
    }

    [Theory]
    [InlineData("paragraph")]
    [InlineData("row")]
    [InlineData("page")]
    public void Reject_identity_changes(string kind)
    {
        var (path, id) = kind switch
        {
            "paragraph" => (Selected, _id),
            "row" => (Grid + "/grid-row.yml", _rowId),
            _ => (Page + "/page.yml", _pageId)
        };
        var file = Path.Combine(Candidate, path);
        File.WriteAllText(file, File.ReadAllText(file).Replace(id.ToString(), Guid.NewGuid().ToString()));
        Assert.Throws<InvalidDataException>(() => Build());
    }

    [Fact]
    public void Reject_no_op_and_ignore_environment_specific_item_ids()
    {
        var file = Path.Combine(Candidate, Selected);
        File.WriteAllText(file, File.ReadAllText(Path.Combine(Baseline, Selected)).Replace("Id: 71", "Id: 123"));
        Assert.Throws<InvalidDataException>(() => Build());
        File.WriteAllText(file, File.ReadAllText(file).Replace("Original body", "Another body"));
        Assert.Equal(_id, Build().ParagraphChange!.ParagraphId);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
