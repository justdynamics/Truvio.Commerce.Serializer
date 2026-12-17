using Truvio.Commerce.Serializer.AdminUI.Commands;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using Truvio.Commerce.Serializer.Providers;
using Truvio.Commerce.Serializer.Reporting;
using Truvio.Commerce.Serializer.Serialization;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.Serialization;

public class PreparedPreviewTests
{
    private static readonly ContentEntry Entry = new()
    {
        EntryId = "content/area-1/Article", AreaId = 1, AreaName = "News",
        Path = "/Article", PageId = 0, Files = Array.Empty<string>(), IsPrepared = true
    };

    private static readonly DocumentHeader Keep = new() { Mode = "merge", OnExisting = "keep" };
    private readonly SerializedParagraph _paragraph = new()
    {
        ParagraphUniqueId = Guid.NewGuid(), Ownership = Keep, SortOrder = 1,
        Header = "Development heading", Fields = new() { ["Title"] = "Development item title" }
    };
    private readonly SerializedPage _page;
    private readonly SerializedGridRow _row;
    private readonly SerializedArea _area;

    public PreparedPreviewTests()
    {
        _row = new SerializedGridRow
        {
            Id = Guid.NewGuid(), SortOrder = 1, Ownership = Keep,
            Columns = new() { new() { Id = 1, Paragraphs = new() { _paragraph } } }
        };
        _page = new SerializedPage
        {
            PageUniqueId = Guid.NewGuid(), Name = "Article", MenuText = "Article", UrlName = "article",
            SortOrder = 1, GridRows = new() { _row }, Ownership = Keep
        };
        _area = new SerializedArea
        {
            AreaId = Guid.NewGuid(), Name = Entry.AreaName, SortOrder = 1, Ownership = Keep, Pages = new() { _page }
        };
    }

    private ContentDeserializer.WriteContext ExistingPage(bool row, bool paragraph) => new()
    {
        PageGuidCache = new() { [_page.PageUniqueId] = 10 },
        LoadGridRows = id => row ? new() { [_row.Id] = 11 } : new(),
        LoadParagraphs = id => paragraph ? new() { [_paragraph.ParagraphUniqueId] = (12, 11, 1) } : new()
    };

    [Theory]
    [InlineData(true, "Swift-v2_Row", 11, 1, true)]
    [InlineData(true, "Swift-v2_Row", 11, 2, false)]
    [InlineData(true, "Swift-v2_Row", 20, 1, false)]
    [InlineData(true, "CustomRow", 11, 1, false)]
    [InlineData(false, "Swift-v2_Row", 11, 1, false)]
    public void OnlyPreparedSwiftCreatesInTheSameTargetColumnCarryAVisibilityWarning(
        bool prepared, string type, int row, int column, bool warn)
    {
        _page.GridRows[0] = _row with { ItemType = type };
        var ctx = new ContentDeserializer.WriteContext
        {
            PageGuidCache = new() { [_page.PageUniqueId] = 10 },
            LoadGridRows = _ => new() { [_row.Id] = 11 },
            LoadParagraphs = _ => new() { [Guid.NewGuid()] = (12, row, column) }
        };
        new ContentDeserializer(Entry with { IsPrepared = prepared }, ".", isDryRun: true)
            .DeserializePageSafe(_page, ctx);

        var result = ctx.Result();
        Assert.Empty(result.Errors);
        var created = Assert.Single(result.Records, r => r.Action == "Created");
        Assert.Equal(_paragraph.ParagraphUniqueId, created.Id);
        if (warn) Assert.StartsWith("Swift may render only one paragraph in this column.", created.Reason);
        else Assert.Null(created.Reason);
    }

    [Fact]
    public void TwoNewParagraphsInOneNewSwiftColumnWarnWithoutChangingThePlan()
    {
        _page.GridRows[0] = _row with { ItemType = "Swift-v2_Row" };
        _row.Columns[0].Paragraphs.Add(_paragraph with { ParagraphUniqueId = Guid.NewGuid(), SortOrder = 2 });
        var ctx = ExistingPage(row: false, paragraph: false);
        new ContentDeserializer(Entry, ".", isDryRun: true).DeserializePageSafe(_page, ctx);
        var result = ctx.Result();
        Assert.Empty(result.Errors);
        Assert.Equal(3, result.Created);
        Assert.All(result.Records.Where(r => r.Kind == "Paragraph"),
            r => Assert.StartsWith("Swift may render only one paragraph in this column.", r.Reason));
    }

    [Fact]
    public void ReplayingASwiftParagraphKeepsItsOriginalReasonInPreviewAndApply()
    {
        _page.GridRows[0] = _row with { ItemType = "Swift-v2_Row" };
        foreach (bool preview in new[] { true, false })
        {
            var ctx = ExistingPage(row: true, paragraph: true);
            new ContentDeserializer(Entry, ".", isDryRun: preview).DeserializePageSafe(_page, ctx);
            var result = ctx.Result();
            Assert.Empty(result.Errors);
            Assert.Equal(3, result.Skipped);
            Assert.Equal(new ContentRecord("Paragraph", _paragraph.ParagraphUniqueId, "Preserved", "onExisting: keep"),
                result.Records.Last());
        }
    }

    [Fact]
    public void NewRowUnderExistingPage_IncludesItsParagraphInThePreview()
    {
        var ctx = ExistingPage(row: false, paragraph: false);
        var preview = new ContentDeserializer(Entry, ".", isDryRun: true);
        preview.DeserializePageSafe(_page, ctx);

        var result = ctx.Result();
        Assert.Empty(result.Errors);
        Assert.Equal(2, result.Created);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(new[]
        {
            new ContentRecord("Page", _page.PageUniqueId, "Preserved", "onExisting: keep"),
            new ContentRecord("GridRow", _row.Id, "Created"),
            new ContentRecord("Paragraph", _paragraph.ParagraphUniqueId, "Created")
        }, result.Records);
    }

    [Fact]
    public void NewGridRow_DoesNotRecreateAnExistingParagraphMovedOnTheSamePage()
    {
        var ctx = ExistingPage(row: false, paragraph: true);
        new ContentDeserializer(Entry, ".", isDryRun: true).DeserializePageSafe(_page, ctx);
        var result = ctx.Result();
        Assert.Empty(result.Errors);
        Assert.Equal(1, result.Created);
        Assert.Equal(2, result.Skipped);
        Assert.Equal(new ContentRecord("Paragraph", _paragraph.ParagraphUniqueId, "Preserved", "onExisting: keep"),
            result.Records.Last());
    }

    [Fact]
    public void Keep_LeavesTheEditorHeadingAndLinkedItemUntouched_OnPreviewAndWrite()
    {
        var preview = new ContentDeserializer(Entry, ".", isDryRun: true);
        var apply = new ContentDeserializer(Entry, ".", isDryRun: false);
        var first = ExistingPage(row: true, paragraph: true);
        var second = ExistingPage(row: true, paragraph: true);
        preview.DeserializePageSafe(_page, first);
        apply.DeserializePageSafe(_page, second);

        Assert.Empty(first.Result().Errors);
        Assert.Empty(second.Result().Errors);
        Assert.Equal(first.Result().Records, second.Result().Records);
        Assert.Equal(3, second.Result().Skipped);
        Assert.All(second.Result().Records, r => Assert.Equal("Preserved", r.Action));
        Assert.Contains(12, apply.Kept.ParagraphIds);
        Assert.Empty(apply.Kept.WrittenParagraphIds);
    }

    [Fact]
    public void PreviewNewPage_IncludesNestedAndGridlessParagraphs_WithoutQueryingASyntheticId()
    {
        var preview = new ContentDeserializer(Entry with { IsPrepared = false }, ".", isDryRun: true);
        var ctx = new ContentDeserializer.WriteContext
        {
            LoadGridRows = _ => throw new InvalidOperationException("No grid cache for a simulated page"),
            LoadParagraphs = _ => throw new InvalidOperationException("No paragraph cache for a simulated page")
        };
        var nested = _page with
        {
            PageUniqueId = Guid.NewGuid(), GridRows = new(),
            Paragraphs = new() { _paragraph with { ParagraphUniqueId = Guid.NewGuid() } }
        };
        preview.DeserializePageSafe(_page with { Children = new() { nested } }, ctx);
        var result = ctx.Result();
        Assert.Empty(result.Errors);
        Assert.Equal(5, result.Created);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(new[] { "Page", "GridRow", "Paragraph", "Page", "Paragraph" },
            result.Records.Select(r => r.Kind));
    }

    [Fact]
    public void PreparedTarget_RequiresTheRightAreaAndEveryPageBeforeWriting()
    {
        var ids = new HashSet<Guid> { _page.PageUniqueId };
        ContentDeserializer.ValidatePreparedReferences(_area, _area.AreaId, ids);
        Assert.Throws<InvalidDataException>(() => ContentDeserializer.ValidatePreparedReferences(_area, null, ids));
        Assert.Throws<InvalidDataException>(() => ContentDeserializer.ValidatePreparedReferences(_area, Guid.NewGuid(), ids));
        var unknown = _page with { PageUniqueId = Guid.NewGuid() };
        var bad = _area with { Pages = new() { _page, unknown } };
        Assert.Throws<InvalidDataException>(() => ContentDeserializer.ValidatePreparedReferences(bad, _area.AreaId, ids));
        var parent = _page with { IsStructuralStub = true, Children = new() { unknown } };
        var nested = _area with { Pages = new() { parent } };
        Assert.Throws<InvalidDataException>(() => ContentDeserializer.ValidatePreparedReferences(nested, _area.AreaId, ids));
    }

    [Fact]
    public void PreparedTarget_RejectsAnOverwriteHeaderOnASelectedParagraph()
    {
        var ids = new HashSet<Guid> { _page.PageUniqueId };
        _row.Columns[0].Paragraphs[0] = _paragraph with { Ownership = new() { Mode = "replace" } };
        Assert.Throws<InvalidDataException>(() => ContentDeserializer.ValidatePreparedReferences(_area, _area.AreaId, ids));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Response_IdentifiesRecordsWithoutFieldValues_AndShowsDeletedCount(bool dryRun)
    {
        var provider = new ProviderDeserializeResult
        {
            Skipped = 1, Records = new[] { new ContentRecord("Paragraph", _paragraph.ParagraphUniqueId, "Preserved", "onExisting: keep") }
        };
        var table = new SqlTableEntry { EntryId = "sql/Labels", Table = "Labels", Files = Array.Empty<string>() };
        var result = new OrchestratorResult
        {
            EntryOutcomes = new()
            {
                EntryOutcome.From(Entry, provider, TimeSpan.Zero),
                EntryOutcome.From(table, new ProviderDeserializeResult { Deleted = 2 }, TimeSpan.Zero)
            }
        };
        var model = DeserializeCommand.BuildResultModel(result, "Replace", dryRun);
        Assert.Equal(dryRun, model.DryRun);
        Assert.Equal(2, model.TotalDeleted);
        Assert.Equal(2, model.Entries[1].Deleted);
        Assert.Equal(provider.Records, model.Entries[0].Records);
        Assert.Empty(model.Entries[1].Records);
        Assert.DoesNotContain("Development", System.Text.Json.JsonSerializer.Serialize(model));
    }
}
