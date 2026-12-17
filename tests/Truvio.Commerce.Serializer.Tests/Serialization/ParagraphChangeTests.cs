using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using Truvio.Commerce.Serializer.Providers;
using Truvio.Commerce.Serializer.Reporting;
using Truvio.Commerce.Serializer.Serialization;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.Serialization;

public sealed class ParagraphChangeTests
{
    private readonly SerializedParagraph _before = new()
    {
        ParagraphUniqueId = Guid.NewGuid(), Header = "Large orders", ItemType = "Swift-v2_Text",
        SortOrder = 4, ColumnId = 1, Template = "TextLeft.cshtml",
        Fields = new() { ["Title"] = "Orders", ["Text"] = "Call\nfirst", ["Subtitle"] = "" }
    };

    private SerializedParagraph After => _before with
    {
        Header = "Collection",
        Fields = new(_before.Fields) { ["Title"] = "Collect orders", ["Text"] = "Call us" }
    };

    private ParagraphChange Change(string operation) => new()
    {
        Operation = operation, ParagraphId = _before.ParagraphUniqueId, PageId = Guid.NewGuid(),
        RowId = Guid.NewGuid(), Path = "_content/Shop/Orders/grid-row-2/paragraph-c1-4.yml",
        BeforeSha256 = ParagraphChange.Fingerprint(_before)
    };

    private ProviderDeserializeResult Evaluate(string operation, SerializedParagraph? live,
        bool referenced = false, SerializedParagraph? wanted = null, bool deleted = false)
    {
        var record = PreparedParagraphReceiver.Decide(Change(operation),
            wanted ?? (operation == "delete" ? _before : After), live, referenced, deleted);
        Assert.Equal("Paragraph", record.Kind);
        Assert.Equal(_before.ParagraphUniqueId, record.Id);
        var result = PreparedParagraphReceiver.Result(record);
        Assert.Equal(record, Assert.Single(result.Records));
        Assert.Equal(1, result.Updated + result.Deleted + result.Skipped + result.Failed);
        Assert.Equal(0, result.Created);
        return result;
    }

    [Fact]
    public void Update_uses_portable_reviewed_values_and_retry_is_a_no_op()
    {
        var otherSite = _before with
        {
            SourceParagraphId = 8999, SortOrder = 193, UpdatedDate = DateTime.UtcNow,
            Fields = new(_before.Fields) { ["Text"] = "Call\r\nfirst" }
        };
        Assert.Equal(1, Evaluate("update", otherSite).Updated);
        var retry = Evaluate("update", After);
        Assert.Equal(1, retry.Skipped);
        Assert.Equal("Preserved", retry.Records[0].Action);
        Assert.False(retry.HasErrors);
    }

    [Fact]
    public void Delete_is_explicit_and_retry_never_recreates_a_missing_paragraph()
    {
        var deleted = Evaluate("delete", _before);
        Assert.Equal(1, ProviderCounts.From(deleted).Deleted);
        Assert.Equal("Deleted", deleted.Records[0].Action);
        Assert.Equal(1, Evaluate("delete", _before, deleted: true).Skipped);
        Assert.Equal(1, Evaluate("delete", After, deleted: true).Failed);
        Assert.Equal(1, Evaluate("delete", null).Failed);
        Assert.Equal(1, Evaluate("update", After, deleted: true).Failed);
        Assert.Equal(1, Evaluate("update", null).Failed);
    }

    [Fact]
    public void Swift_requires_the_exact_paragraph_template_under_its_item_type()
    {
        var files = Directory.CreateTempSubdirectory();
        try
        {
            var folder = files.CreateSubdirectory("Templates/Designs/Swift-v2/Paragraph/Swift-v2_Text");
            File.WriteAllText(Path.Combine(folder.FullName, "TextLeft.cshtml"), "test");
            PreparedParagraphReceiver.ValidateTemplate(files.FullName, "TextLeft.cshtml");
            foreach (var name in new[] { null, "", "Missing.cshtml", "../TextLeft.cshtml", "/TextLeft.cshtml", "text.txt" })
                Assert.Throws<InvalidDataException>(() => PreparedParagraphReceiver.ValidateTemplate(files.FullName, name));
        }
        finally
        {
            files.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public void Editor_changes_between_preview_and_write_block_the_whole_mutation(string operation)
    {
        Assert.False(Evaluate(operation, _before).HasErrors);
        foreach (var changed in new[]
        {
            _before with { Header = "Editor heading" },
            _before with { Fields = new(_before.Fields) { ["Title"] = "Editor title" } },
            _before with { Fields = new(_before.Fields) { ["Text"] = "Editor text" } },
            _before with { Fields = new(_before.Fields) { ["Subtitle"] = "Editor subtitle" } },
            _before with { Template = "TextRight.cshtml" },
            _before with { ColumnId = 2 },
            _before with { ParagraphUniqueId = Guid.NewGuid() }
        })
        {
            var conflict = Evaluate(operation, changed);
            Assert.True(conflict.HasErrors);
            Assert.Equal(1, conflict.Failed);
            var error = Assert.Single(conflict.Errors);
            Assert.StartsWith("Conflict:", error);
            Assert.DoesNotContain("Editor", error);
        }
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    public void Reject_back_references_before_mutating_any_record(string operation)
    {
        var result = Evaluate(operation, _before, referenced: true);
        Assert.Equal(1, result.Failed);
        Assert.Contains("linked", Assert.Single(result.Errors));
    }

    [Fact]
    public void Reject_changes_to_unreviewed_fields_and_unsupported_profiles()
    {
        var extra = After with { Fields = new(After.Fields) { ["Subtitle"] = "Changed" } };
        Assert.Equal(1, Evaluate("update", _before, wanted: extra).Failed);
        Assert.Equal(1, Evaluate("update", _before, wanted: After with { Template = "Other.cshtml" }).Failed);
        foreach (var invalid in new[]
        {
            _before with { ItemType = "Other" },
            _before with { ModuleSystemName = "Other" },
            _before with { ModuleSettings = "<settings />" },
            _before with { Fields = new() { ["Title"] = "Missing body" } },
            _before with { Fields = new(_before.Fields) { ["Test"] = "Other field" } },
            _before with { Fields = new(_before.Fields) { ["Title"] = new Dictionary<string, string>() } }
        })
            Assert.Throws<InvalidDataException>(() => ParagraphChange.Fingerprint(invalid));
    }
}
