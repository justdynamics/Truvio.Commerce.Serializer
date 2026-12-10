using System.Reflection;
using Dynamicweb.Content;
using Truvio.Commerce.Serializer.Configuration;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using Truvio.Commerce.Serializer.Serialization;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.Serialization;

/// <summary>
/// Phase 39 D-01..D-11, D-19 structural + helper-level coverage for
/// <see cref="ContentDeserializer"/>'s Merge-mode field-level merge branch.
///
/// Full end-to-end integration tests of the DestinationWins UPDATE path require a
/// live DW runtime (see <c>tests/Truvio.Commerce.Serializer.IntegrationTests/Deserialization/
/// CustomerCenterDeserializationTests.cs</c>). These unit tests verify the wiring:
/// (a) legacy row-skip is removed, (b) new merge helpers exist with the right
/// signatures, (c) the pure helper <see cref="ContentDeserializer.FillPage"/> fills what a page
/// does not hold and leaves every value it has, a flag or a number included, on real
/// <see cref="Page"/> instances, (d) the <c>Merge-fill:</c> log format is
/// present and the old <c>Merge-skip:</c> line is gone (D-11), (e) permissions are
/// not touched from the Merge branch (D-06).
/// </summary>
[Trait("Category", "Phase39")]
public class ContentDeserializerMergeModeTests
{
    private static readonly string ContentDeserializerSource = File.ReadAllText(
        Path.Combine(FindRepoRoot(), "src", "Truvio.Commerce.Serializer", "Serialization", "ContentDeserializer.cs"));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Truvio.Commerce.Serializer.sln")))
            dir = dir.Parent;
        if (dir == null)
            throw new InvalidOperationException("Could not locate repo root from " + AppContext.BaseDirectory);
        return dir.FullName;
    }

    private static SerializerConfiguration MinimalConfig() => new()
    {
        OutputDirectory = Path.GetTempPath()
    };

    // -----------------------------------------------------------------------
    // D-11: Legacy row-skip removed; new Merge-fill: log format present.
    // -----------------------------------------------------------------------

    [Fact]
    public void MergeMode_NoWholeRowSkipLogLine_InSource()
    {
        // D-11 regression guard: the merge branch fills field-by-field; it does not emit a
        // whole-row skip line.
        Assert.DoesNotContain("Merge-skip:", ContentDeserializerSource);
    }

    [Fact]
    public void MergeMode_EmitsMergeFillLogFormat_SourceContainsNewPrefix()
    {
        // D-11: log format "Merge-fill: ... N filled, M left".
        Assert.Contains("Merge-fill:", ContentDeserializerSource);
    }

    [Fact]
    public void MergeMode_EmitsFilledAndLeftInLog_D11Format()
    {
        // D-11 shape: "N filled, M left" counter phrasing.
        Assert.Contains("filled", ContentDeserializerSource);
        Assert.Contains("left", ContentDeserializerSource);
    }

    // -----------------------------------------------------------------------
    // D-06: Permissions are NOT reachable from the Merge-mode field-level fill branch.
    // -----------------------------------------------------------------------

    [Fact]
    public void MergeMode_Permissions_NotTouched_MarkerPresent()
    {
        // D-06: An explicit code comment marker anchors the permissions-bypass test.
        // The comment lives inside the DestinationWins merge branch so that a future
        // accidental re-introduction of _permissionMapper.ApplyPermissions there will
        // fail this assertion.
        Assert.Contains("Permissions NOT applied on Merge", ContentDeserializerSource);
    }

    [Fact]
    public void MergeMode_Permissions_BypassMarker_PresentForPageRowAndParagraph()
    {
        // The Merge-bypass marker guards the UPDATE path of every permission-carrying
        // entity: page, grid row, and paragraph.
        Assert.True(
            CountOccurrences(ContentDeserializerSource, "Permissions NOT applied on Merge") >= 3,
            "Expected the Merge-bypass marker on the page, grid row, and paragraph update paths.");
    }

    [Fact]
    public void MergeMode_GridRowPermissionApply_GuardedByDestinationWins()
    {
        // The grid-row UPDATE apply sits immediately behind the DestinationWins guard.
        Assert.Contains(
            "DestinationWins) _permissionMapper.ApplyPermissions(existingGridRowId, \"GridRow\", dto.Permissions)",
            NormalizeWhitespace(ContentDeserializerSource));
    }

    [Fact]
    public void MergeMode_ParagraphPermissionApply_GuardedByDestinationWins()
    {
        // The paragraph UPDATE apply sits immediately behind the DestinationWins guard.
        Assert.Contains(
            "DestinationWins) _permissionMapper.ApplyPermissions(existingParagraphId, \"Paragraph\", dto.Permissions)",
            NormalizeWhitespace(ContentDeserializerSource));
    }

    // -----------------------------------------------------------------------
    // D-08 / D-14: MergePredicate contract consumed by ContentDeserializer.
    // -----------------------------------------------------------------------

    [Fact]
    public void MergeMode_PageFill_IsOneList_ForTheLiveRunAndTheDryRun()
    {
        // Engine issue #79: the dry run named fewer fills than the live run made. Both read FillPage now.
        Assert.Contains("FillPage(existingPage, dto, write: true, ref left)", ContentDeserializerSource);
        Assert.Contains("FillPage(existing, dto, write: false, ref left)", ContentDeserializerSource);
    }

    [Fact]
    public void MergeMode_ImportsMergePredicateNamespace()
    {
        // Shared helper lives in Truvio.Commerce.Serializer.Infrastructure; importing namespace ensures
        // the call sites compile. (Infrastructure was already a using; re-check just in case.)
        Assert.Contains("using Truvio.Commerce.Serializer.Infrastructure;", ContentDeserializerSource);
    }

    // -----------------------------------------------------------------------
    // Structural: new merge methods exist with the right signatures.
    // -----------------------------------------------------------------------

    [Fact]
    public void MergeMode_MergeItemFieldsMethod_Exists()
    {
        var t = typeof(ContentDeserializer);
        var flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        var m = t.GetMethod("MergeItemFields", flags);
        Assert.NotNull(m);
    }

    [Fact]
    public void MergeMode_MergePropertyItemFieldsMethod_Exists()
    {
        var t = typeof(ContentDeserializer);
        var flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        var m = t.GetMethod("MergePropertyItemFields", flags);
        Assert.NotNull(m);
    }

    [Fact]
    public void MergeMode_LogMergeFillDryRunMethod_Exists()
    {
        var t = typeof(ContentDeserializer);
        var flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
        var m = t.GetMethod("LogMergeFillDryRun", flags);
        Assert.NotNull(m);
    }

    // -----------------------------------------------------------------------
    // Pure helper behaviour: FillPage on a real Page instance.
    // -----------------------------------------------------------------------

    [Fact]
    public void FillPage_EmptyMenuText_IsFilled()
    {
        var existing = new Page { MenuText = "" };
        int left = 0;

        var filled = ContentDeserializer.FillPage(existing, MakeDto(menuText: "Swift Menu"), write: true, ref left);

        Assert.Equal("Swift Menu", existing.MenuText);
        Assert.Contains(filled, f => f.Name == "MenuText" && f.Value == "Swift Menu");
    }

    [Fact]
    public void FillPage_MenuTextTheTargetSet_IsKept()
    {
        var existing = new Page { MenuText = "Customer Tweak" };
        int left = 0;

        ContentDeserializer.FillPage(existing, MakeDto(menuText: "YAML Default"), write: true, ref left);

        Assert.Equal("Customer Tweak", existing.MenuText);
        Assert.True(left >= 1, $"Expected at least 1 left; got {left}");
    }

    [Fact]
    public void FillPage_PageSwitchedOff_StaysOff()
    {
        // Engine issue #79: false counted as not set, so every run switched the page on again.
        var existing = new Page { MenuText = "About us", UrlName = "about-us", Active = false };
        int left = 0;

        var filled = ContentDeserializer.FillPage(existing, MakeDto(menuText: "About us", isActive: true), write: true, ref left);

        Assert.False(existing.Active);
        Assert.Empty(filled);
    }

    [Fact]
    public void FillPage_PageSwitchedOn_StaysOn()
    {
        var existing = new Page { Active = true };
        int left = 0;

        ContentDeserializer.FillPage(existing, MakeDto(menuText: "x", isActive: false), write: true, ref left);

        Assert.True(existing.Active);
    }

    [Fact]
    public void FillPage_FlagsAndNumbersThePageHolds_AreValues_AlsoWhenFalseOrZero()
    {
        var existing = new Page
        {
            MenuText = "x", UrlName = "x", Sort = 0, Hidden = false, Allowclick = false, Allowsearch = false,
            ShowInSitemap = false, ShowInLegend = false, SslMode = 0, Noindex = false, Nofollow = false,
            HideForPhones = false, IsFolder = false, LayoutApplyToSubPages = false
        };
        var dto = MakeDto(menuText: "x", isActive: true) with
        {
            SortOrder = 7, Hidden = true, Allowclick = true, Allowsearch = true, ShowInSitemap = true, ShowInLegend = true,
            SslMode = 2, IsFolder = true, LayoutApplyToSubPages = true,
            Seo = new SerializedSeoSettings { Noindex = true, Nofollow = true },
            Visibility = new SerializedVisibilitySettings { HideForPhones = true }
        };
        int left = 0;

        var filled = ContentDeserializer.FillPage(existing, dto, write: true, ref left);

        Assert.Empty(filled);
        Assert.Equal(0, existing.Sort);
        Assert.False(existing.Hidden);
        Assert.False(existing.Allowclick);
        Assert.False(existing.Allowsearch);
        Assert.False(existing.ShowInSitemap);
        Assert.False(existing.ShowInLegend);
        Assert.Equal(0, existing.SslMode);
        Assert.False(existing.Noindex);
        Assert.False(existing.Nofollow);
        Assert.False(existing.HideForPhones);
        Assert.False(existing.IsFolder);
        Assert.False(existing.LayoutApplyToSubPages);
    }

    [Fact]
    public void FillPage_EmptyMetaTitle_IsFilled()
    {
        var existing = new Page();   // MetaTitle defaults to empty
        var dto = MakeDto(menuText: "x") with
        {
            Seo = new SerializedSeoSettings { MetaTitle = "Swift Title", Description = "" }
        };
        int left = 0;

        ContentDeserializer.FillPage(existing, dto, write: true, ref left);

        Assert.Equal("Swift Title", existing.MetaTitle);
    }

    [Fact]
    public void FillPage_SeoIsFilledPerValue_NotAsAWhole()
    {
        var existing = new Page { MetaTitle = "Keep Title", Description = "" };
        var dto = MakeDto(menuText: "x") with
        {
            Seo = new SerializedSeoSettings { MetaTitle = "YAML Default Title", Description = "YAML Description" }
        };
        int left = 0;

        ContentDeserializer.FillPage(existing, dto, write: true, ref left);

        Assert.Equal("Keep Title", existing.MetaTitle);
        Assert.Equal("YAML Description", existing.Description);
        Assert.True(left >= 1);
    }

    [Fact]
    public void FillPage_NothingToFillWith_IsNoFill()
    {
        // A fill counts only when it puts a value in: an empty value in the document fills nothing,
        // so a run on a host that is already as the document says reports nothing.
        var existing = new Page { MenuText = "x", UrlName = "x" };
        var dto = MakeDto(menuText: "x") with { Seo = new SerializedSeoSettings { MetaTitle = "", Description = "" } };
        int left = 0;

        Assert.Empty(ContentDeserializer.FillPage(existing, dto, write: true, ref left));
    }

    [Fact]
    public void FillPage_DryRun_NamesWhatTheLiveRunFills_AndWritesNothing()
    {
        Page Host() => new() { MenuText = "", UrlName = "x", Description = "", Active = false };
        var dto = MakeDto(menuText: "Menu", isActive: true) with
        {
            ExactUrl = "/about", TopImage = "/Files/Images/top.jpg",
            Seo = new SerializedSeoSettings { Description = "About us" }
        };
        int left = 0;

        var dry = Host();
        var would = ContentDeserializer.FillPage(dry, dto, write: false, ref left);
        var live = Host();
        var did = ContentDeserializer.FillPage(live, dto, write: true, ref left);

        Assert.Equal(did, would);
        Assert.Equal(new[] { "MenuText", "ExactUrl", "TopImage", "Description" }, would.Select(f => f.Name).ToArray());
        Assert.Equal("", dry.MenuText);
        Assert.True(string.IsNullOrEmpty(dry.ExactUrl));
        Assert.Equal("", dry.Description);
        Assert.Equal("Menu", live.MenuText);
        Assert.Equal("/about", live.ExactUrl);
        Assert.False(live.Active);
    }

    // -----------------------------------------------------------------------
    // D-09 idempotency: re-run fills nothing once all fields are set.
    // -----------------------------------------------------------------------

    [Fact]
    public void FillPage_AllValuesAlreadySet_FillsNothing()
    {
        var existing = new Page
        {
            MenuText = "x", UrlName = "x", Active = true, Sort = 1, ItemType = "Item",
            LayoutTemplate = "Layout", LayoutApplyToSubPages = true, IsFolder = true, TreeSection = "Tree"
        };
        var dto = MakeDto(menuText: "other", isActive: true) with
        {
            UrlName = "other", SortOrder = 2, ItemType = "Other", Layout = "OtherLayout",
            LayoutApplyToSubPages = true, IsFolder = true, TreeSection = "Other"
        };
        int left = 0;

        var filled = ContentDeserializer.FillPage(existing, dto, write: true, ref left);

        Assert.Empty(filled);
        Assert.True(left > 0);
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static SerializedPage MakeDto(string menuText, bool isActive = false)
    {
        return new SerializedPage
        {
            PageUniqueId = Guid.NewGuid(),
            Name = menuText,
            MenuText = menuText,
            UrlName = "urlname",
            SortOrder = 1,
            IsActive = isActive
        };
    }

    private static string NormalizeWhitespace(string source) =>
        System.Text.RegularExpressions.Regex.Replace(source, @"\s+", " ");

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0;
        int idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }
}
