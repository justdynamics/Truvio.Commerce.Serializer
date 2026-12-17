using System.Text.Json;
using Truvio.Commerce.Serializer.Serialization;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.Serialization;

public sealed class ReleaseReviewTests : IDisposable
{
    private const string Area = "_content/Shop";
    private const string Page = Area + "/Orders";
    private const string Grid = Page + "/grid-row-1";
    private const string Path1 = Grid + "/paragraph-c1-1.yml";
    private const string Manifest = "_content/templates.manifest.yml";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("review-tests-");
    private readonly Guid _area = Guid.NewGuid(), _page = Guid.NewGuid(), _row = Guid.NewGuid(), _paragraph = Guid.NewGuid();
    private string Before => Path.Combine(_root.FullName, "baseline");
    private string After => Path.Combine(_root.FullName, "candidate");
    private string Stage => Path.Combine(_root.FullName, "staging");
    private string Prod => Path.Combine(_root.FullName, "production");

    public ReleaseReviewTests()
    {
        foreach (var root in new[] { Before, After, Stage, Prod })
        {
            Put(root, Area + "/area.yml", $"areaId: {_area}\nname: Shop\nproperties:\n  Password: privateAreaValue");
            Put(root, Page + "/page.yml", $"pageUniqueId: {_page}\nname: Orders\nmenuText: Orders");
            Put(root, Grid + "/grid-row.yml", $"id: {_row}\nsortOrder: 1\nitemType: Swift-v2_Row\n" +
                "definitionId: Single\ncolumns:\n- id: 1");
            Put(root, Manifest, "- kind: grid-row\n  path: Single\n- kind: item-type\n  path: Swift-v2_Text\n" +
                "- kind: item-type\n  path: Swift-v2_Row");
            Put(root, Path1, Paragraph(root == After ? "After" : "Before"));
        }
    }

    private string Paragraph(string title, int sort = 1, Guid? id = null) =>
        $"paragraphUniqueId: {id ?? _paragraph}\nsourceParagraphId: 15\nsortOrder: {sort}\ncolumnId: 1\n" +
        "itemType: Swift-v2_Text\nheader: Heading\ntemplate: TextLeft.cshtml\nfields:\n" +
        $"  GlobalRecordPageGuid: {_page}\n  Id: 55\n  Sort: 0\n  Title: '{title}'\n  Text: Body\n  Subtitle: ''";

    private static void Put(string root, string path, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, path))!);
        File.WriteAllText(Path.Combine(root, path), value);
    }

    private IReadOnlyList<ReleaseChange> Review() => ReleaseReview.Compare(Before, After, Stage, Prod, 1);
    private ReleaseChange Single() => Assert.Single(Review());
    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void UpdateIncludesOnlyItsRealDependenciesAndPredictsEachTargetIndependently()
    {
        var sibling = Paragraph("Unchanged", 2, Guid.NewGuid());
        foreach (var root in new[] { Before, After }) Put(root, Grid + "/paragraph-c1-2.yml", sibling);
        Put(Prod, Path1, Paragraph("Local edit"));
        var inventory = Directory.GetFiles(_root.FullName, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);
        var item = Single();
        Assert.Equal("update", item.Operation);
        Assert.Equal(_paragraph, item.Id);
        Assert.Equal("Shop › Orders", item.Breadcrumb);
        Assert.Equal("Orders", item.Page);
        Assert.Equal(_page, item.PageId);
        Assert.Equal(_row, item.RowId);
        Assert.Equal(new ReleaseField("Title", "Before", "After"), item.Fields.Single(f => f.Name == "Title"));
        Assert.Empty(item.Blockers);
        Assert.Equal("update", item.Staging.Action);
        Assert.Equal("conflict", item.Production.Action);
        Assert.Equal("Local edit", item.Production.Values!["Title"]);
        Assert.Equal(new[] { Area + "/area.yml", Page + "/page.yml", Grid + "/grid-row.yml", Manifest }.Order(),
            item.Dependencies.Select(d => d.Path).Order());
        Assert.All(item.Dependencies, d => Assert.NotEmpty(d.Reason));
        var json = JsonSerializer.Serialize(item);
        Assert.DoesNotContain("privateAreaValue", json);
        Assert.DoesNotContain(_root.Name, json);
        Assert.Equal(inventory, Directory.GetFiles(_root.FullName, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText));
    }

    [Fact]
    public void TargetAlreadyMatchesAndMissingSnapshotAreDifferent()
    {
        Put(Stage, Path1, Paragraph("After").Replace("Id: 55", "Id: 84"));
        var item = Assert.Single(ReleaseReview.Compare(Before, After, Stage, Path.Combine(Prod, "absent"), 1));
        Assert.Equal("preserved", item.Staging.Action);
        Assert.Equal("unknown", item.Production.Action);
    }

    [Fact]
    public void DeleteRequiresAnExistingMatchingTargetAndAbsenceDoesNotProveReplay()
    {
        File.Delete(Path.Combine(After, Path1));
        File.Delete(Path.Combine(Prod, Path1));
        var item = Single();
        Assert.Equal("delete", item.Operation);
        Assert.Empty(item.Blockers);
        Assert.Equal("delete", item.Staging.Action);
        Assert.Equal("unknown", item.Production.Action);
        Assert.Contains("recycle", item.Production.Reason);
        Assert.All(item.Fields, field => Assert.Null(field.After));
    }

    [Fact]
    public void DeletionWithRemainingReferenceFailsTheActualPackageGuard()
    {
        File.Delete(Path.Combine(After, Path1));
        Put(After, Page + "/note.yml", $"reference: {_paragraph:N}");
        var item = Single();
        Assert.Contains("referenced", Assert.Single(item.Blockers));
        Assert.Equal("unknown", item.Staging.Action);
    }

    [Fact]
    public void CreateOnOccupiedSwiftColumnWarnsWhileAMissingRowCanBeCreated()
    {
        File.Delete(Path.Combine(Before, Path1));
        File.Delete(Path.Combine(Stage, Path1));
        Put(Stage, Grid + "/paragraph-c1-2.yml", Paragraph("Occupied", 2, Guid.NewGuid()));
        File.Delete(Path.Combine(Prod, Path1));
        File.Delete(Path.Combine(Prod, Grid, "grid-row.yml"));
        var item = Single();
        Assert.Empty(item.Blockers);
        Assert.Equal("create", item.Operation);
        Assert.Equal("conflict", item.Staging.Action);
        Assert.Contains("occupied", item.Staging.Reason);
        Assert.Contains("Staging", Assert.Single(item.Warnings));
        Assert.Equal("create", item.Production.Action);
        Assert.Contains("missing grid row", item.Production.Reason);
    }

    [Fact]
    public void ExistingEditorContentIsKeptOnCreateAndMissingPageConflicts()
    {
        File.Delete(Path.Combine(Before, Path1));
        File.Delete(Path.Combine(Prod, Page, "page.yml"));
        var item = Single();
        Assert.Equal("preserved", item.Staging.Action);
        Assert.Equal("Before", item.Staging.Values!["Title"]);
        Assert.Equal("conflict", item.Production.Action);
    }

    [Theory]
    [InlineData(Grid + "/grid-row.yml")]
    [InlineData(Page + "/page.yml")]
    [InlineData(Manifest)]
    public void IncompleteSourceIsBlockedWithNoInventedDependencyClosure(string missing)
    {
        File.Delete(Path.Combine(After, missing));
        var item = Single();
        Assert.NotEmpty(item.Blockers);
        Assert.Equal("unknown", item.Staging.Action);
        Assert.Empty(item.Dependencies);
    }

    [Fact]
    public void MissingGridTemplateIsReportedAsAnInventoryProblem()
    {
        Put(After, Manifest, "- kind: item-type\n  path: Swift-v2_Text\n- kind: item-type\n  path: Swift-v2_Row");
        Assert.Contains("templates.manifest.yml", Assert.Single(Single().Blockers));
    }

    [Fact]
    public void MissingTargetRowAndEditedHeadingStopMutations()
    {
        File.Delete(Path.Combine(Stage, Grid, "grid-row.yml"));
        Put(Prod, Path1, Paragraph("Before").Replace("header: Heading", "header: Editor"));
        var item = Single();
        Assert.Equal("conflict", item.Staging.Action);
        Assert.Contains("row", item.Staging.Reason);
        Assert.Equal("conflict", item.Production.Action);
        Assert.Equal("Editor", item.Production.Values!["Heading"]);
    }

    [Fact]
    public void SameGuidAtANewPathIsOneBlockedMove()
    {
        File.Delete(Path.Combine(After, Path1));
        Put(After, Grid + "/paragraph-c1-2.yml", Paragraph("Before", 2));
        var item = Single();
        Assert.Equal("move", item.Operation);
        Assert.NotEmpty(item.Blockers);
        Assert.Equal("unknown", item.Production.Action);
    }

    [Fact]
    public void ReplacedIdentityDoesNotAuthorizeADeleteAndCreate()
    {
        Put(After, Path1, Paragraph("After", id: Guid.NewGuid()));
        var changes = Review();
        Assert.Equal(2, changes.Count);
        Assert.All(changes, item => Assert.NotEmpty(item.Blockers));
    }

    [Fact]
    public void AuditAndLocalItemIdsAreIgnored()
    {
        Put(After, Path1, Paragraph("Before").Replace("Id: 55", "Id: 63").Replace("Id: 15", "Id: 100") +
            "\nupdatedBy: Another local editor");
        Assert.Empty(Review());
    }

    [Fact]
    public void SensitiveMaterialIsBlockedAndNeverReturned()
    {
        Put(After, Path1, Paragraph("token=privateTitle") + "\n  ApiKey: privateCustomValue");
        Put(Prod, Path1, Paragraph("Authorization: Bearer privateProdValue"));
        var item = Single();
        Assert.NotEmpty(item.Blockers);
        var json = JsonSerializer.Serialize(item);
        Assert.DoesNotContain("privateTitle", json);
        Assert.DoesNotContain("privateCustomValue", json);
        Assert.DoesNotContain("privateProdValue", json);
    }

    [Fact]
    public void UnsupportedFieldAndLinkedContentRequireSeparateReview()
    {
        Put(After, Path1, Paragraph("https://example.invalid/") + "\n  Other: customValue");
        var item = Single();
        Assert.Contains(item.Warnings, warning => warning.Contains("external references"));
        Assert.NotEmpty(item.Blockers);
        Assert.DoesNotContain("customValue", JsonSerializer.Serialize(item));
    }

    [Fact]
    public void MalformedTargetDoesNotMaskValidStageAndMalformedSourceHasNoPrivateDetails()
    {
        Put(Prod, Path1, "secretText: [");
        var item = Single();
        Assert.Equal("update", item.Staging.Action);
        Assert.Equal("unknown", item.Production.Action);
        Put(Before, Path1, "secretText: [");
        var error = Assert.Throws<InvalidDataException>(() => Review());
        Assert.DoesNotContain("secretText", error.ToString());
        Assert.DoesNotContain(_root.Name, error.ToString());
    }

    [Fact]
    public void SplitExcessiveChangesBeforePreparingAnySelection()
    {
        for (var i = 2; i <= 101; i++)
            Put(After, Grid + $"/paragraph-c1-{i}.yml", Paragraph("New", i, Guid.NewGuid()));
        var error = Assert.Throws<InvalidDataException>(() => Review());
        Assert.Contains("100", error.Message);
        Assert.Contains("Split", error.Message);
    }
}
