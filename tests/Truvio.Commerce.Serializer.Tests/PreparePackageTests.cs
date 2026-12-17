using System.IO.Compression;
using Truvio.Commerce.Serializer.Configuration;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Serialization;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests;

public sealed class PreparePackageTests : IDisposable
{
    private const string Area = "_content/Test";
    private const string Page = Area + "/Shop/Orders";
    private const string Grid = Page + "/grid-row-2";
    private const string Text = Grid + "/paragraph-c1-2.yml";
    private const string Second = Grid + "/paragraph-c1-3.yml";
    private const string Loose = Page + "/paragraph-p1.yml";
    private const string Templates = "_content/templates.manifest.yml";
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    public PreparePackageTests()
    {
        Put(Area + "/area.yml", $"areaId: {Guid.NewGuid()}\nname: Test\nsortOrder: 1\nproperties:\n  Private: secret");
        Put(Area + "/Shop/page.yml", $"pageUniqueId: {Guid.NewGuid()}\nname: Shop\nmenuText: Shop\nisStructuralStub: true");
        Put(Page + "/page.yml", $"pageUniqueId: {Guid.NewGuid()}\nname: Orders\nmenuText: Orders\nfields:\n  Title: secret");
        Put(Grid + "/grid-row.yml", $"id: {Guid.NewGuid()}\nsortOrder: 2\ndefinitionId: Single\ncolumns:\n- id: 1");
        Put(Text, $"ownership:\n  mode: replace\nparagraphUniqueId: {Guid.NewGuid()}\nsourceParagraphId: 41\n" +
            "sortOrder: 2\ncolumnId: 1\nheader: New\nitemType: Banner\nfields:\n  Title: New\n  Id: secret");
        Put(Second, $"paragraphUniqueId: {Guid.NewGuid()}\nsortOrder: 3\ncolumnId: 1\nheader: Sibling");
        Put(Loose, $"paragraphUniqueId: {Guid.NewGuid()}\nsortOrder: 1\nheader: Direct");
        Put(Templates, "- kind: grid-row\n  path: Single\n- kind: item-type\n  path: Banner\n- kind: item-type\n  path: Unrelated");
    }

    private string FileAt(string path) => Path.Combine(_root, path);
    private void Put(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileAt(path))!);
        File.WriteAllText(FileAt(path), contents);
    }

    private PreparedPackage Build(params string[] selection) =>
        PreparePackage.Build(_root, 42, selection, FileAt("out"), DateTimeOffset.UnixEpoch);

    [Fact]
    public void Zip_round_trips_through_real_readers_with_only_selected_content_and_dependencies()
    {
        var original = File.ReadAllText(FileAt(Text));
        var result = Build(Text);
        Assert.Equal(original, File.ReadAllText(FileAt(Text)));
        Assert.Single(result.Selected);
        Assert.Equal(5, result.Dependencies.Count);
        var modeRoot = FileAt("SerializeRoot/merge");
        var unpacked = PackageUnzipper.Unzip(result.Archive, modeRoot, FileAt("stage"), SerializerMode.Merge);
        Assert.Equal(7, unpacked.FileCount);
        var manifest = Assert.IsType<Manifest>(new ManifestWriter().Read(modeRoot, "merge"));
        ManifestFileValidation.Validate(manifest, modeRoot, SerializerMode.Merge);
        var entry = Assert.IsType<ContentEntry>(Assert.Single(manifest.Entries));
        Assert.Equal(42, entry.AreaId);
        Assert.Equal("/Shop/Orders", entry.Path);
        Assert.Contains(Text, entry.Files);
        Assert.DoesNotContain(Second, entry.Files);
        Assert.DoesNotContain(Loose, entry.Files);
        Assert.DoesNotContain("Unrelated", File.ReadAllText(Path.Combine(modeRoot, Templates)));
        foreach (var path in entry.Files.Where(path => path != Templates))
        {
            var body = File.ReadAllText(Path.Combine(modeRoot, path));
            Assert.DoesNotContain("secret", body);
            Assert.Contains("keep", body);
            Assert.Contains("merge", body);
        }
        var area = new FileSystemStore().ReadTree(Path.Combine(modeRoot, "_content"), "Test");
        var page = Assert.Single(Assert.Single(area.Pages).Children);
        var paragraph = Assert.Single(Assert.Single(Assert.Single(page.GridRows).Columns).Paragraphs);
        Assert.Equal("New", paragraph.Fields["Title"]);
        Assert.Null(paragraph.SourceParagraphId);
    }

    [Fact]
    public void Stable_order_for_multiple_paragraphs_and_shared_row()
    {
        var one = Build(Second, Text, Grid + "/grid-row.yml", Loose);
        var two = PreparePackage.Build(_root, 42, [Loose, Grid + "/grid-row.yml", Text, Second],
            FileAt("different"), DateTimeOffset.UnixEpoch);
        Assert.Equal(one.Sha256, two.Sha256);
        using var zip = ZipFile.OpenRead(one.Archive);
        Assert.Single(zip.Entries, e => e.FullName == Grid + "/grid-row.yml");
        Assert.NotNull(zip.GetEntry(Loose));
    }

    [Theory]
    [InlineData(Area + "/area.yml")]
    [InlineData(Area + "/Shop/page.yml")]
    [InlineData(Page + "/page.yml")]
    [InlineData(Grid + "/grid-row.yml")]
    [InlineData(Text)]
    [InlineData(Templates)]
    public void Absent_dependency_fails_without_publishing(string missing)
    {
        File.Delete(FileAt(missing));
        Assert.Throws<InvalidDataException>(() => Build(Text));
        Assert.False(Directory.Exists(FileAt("out")));
    }

    [Theory]
    [InlineData("../" + Text)]
    [InlineData("_content/../" + Text)]
    [InlineData("/" + Text)]
    [InlineData(Grid + "/grid-row.yml")]
    [InlineData(Page + "/page.yml")]
    [InlineData("C:/" + Text)]
    public void Refuse_unsafe_and_unsupported_selections(string path) =>
        Assert.Throws<InvalidDataException>(() => Build(path));

    [Fact]
    public void Refuse_duplicate_selection_and_guid()
    {
        Assert.Throws<InvalidDataException>(() => Build(Text, Text));
        Put(Second, File.ReadAllText(FileAt(Text)).Replace("sortOrder: 2", "sortOrder: 3"));
        Assert.Throws<InvalidDataException>(() => Build(Text, Second));
    }

    [Fact]
    public void Refuse_missing_template_or_column()
    {
        Put(Templates, "- kind: grid-row\n  path: Single");
        Assert.Throws<InvalidDataException>(() => Build(Text));
        Put(Grid + "/grid-row.yml", File.ReadAllText(FileAt(Grid + "/grid-row.yml")).Replace("id: 1", "id: 2"));
        Assert.Throws<InvalidDataException>(() => Build(Second));
    }

    [Fact]
    public void Refuse_module_or_internal_link()
    {
        File.AppendAllText(FileAt(Text), "\nmoduleSystemName: ProductList");
        Assert.Throws<InvalidDataException>(() => Build(Text));
        File.AppendAllText(FileAt(Loose), "\nfields:\n  Link: Default.aspx?ID=42");
        Assert.Throws<InvalidDataException>(() => Build(Loose));
    }

    [Fact]
    public void Never_reuse_an_output_directory()
    {
        Build(Text);
        Assert.Throws<IOException>(() => Build(Second));
        Assert.False(File.Exists(FileAt("out/merge/" + Second)));
    }

    [Theory]
    [InlineData("Image: /Files/Images/demo.jpg")]
    [InlineData("GlobalRecordPageGuid: 86ac3c12-0544-44f8-9572-6872dd284ba5")]
    [InlineData("Nested: [one, two]")]
    public void Refuse_unsupported_dependencies(string field)
    {
        File.AppendAllText(FileAt(Text), "\n  " + field);
        Assert.Throws<InvalidDataException>(() => Build(Text));
    }

    [Fact]
    public void Two_sibling_pages_share_one_ancestor_and_one_template_inventory()
    {
        var sibling = Area + "/Shop/Contact";
        Put(sibling + "/page.yml", $"pageUniqueId: {Guid.NewGuid()}\nname: Contact\nmenuText: Contact");
        Put(sibling + "/paragraph-p1.yml", File.ReadAllText(FileAt(Loose)));
        var result = Build(Text, sibling + "/paragraph-p1.yml");
        using var zip = ZipFile.OpenRead(result.Archive);
        Assert.Single(zip.Entries, entry => entry.FullName == Area + "/Shop/page.yml");
        Assert.Single(zip.Entries, entry => entry.FullName == Templates);
        var manifest = Assert.IsType<Manifest>(new ManifestWriter().Read(FileAt("out/merge"), "merge"));
        Assert.Equal(2, manifest.Entries.Count);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
