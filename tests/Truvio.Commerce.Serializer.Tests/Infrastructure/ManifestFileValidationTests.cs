using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Moq;
using Truvio.Commerce.Serializer.Configuration;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using Truvio.Commerce.Serializer.Providers;
using Truvio.Commerce.Serializer.Serialization;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.Infrastructure;

public sealed class ManifestFileValidationTests : IDisposable
{
    private const string Area = "_content/Shop/area.yml";
    private const string Page = "_content/Shop/Order/page.yml";
    private const string Paragraph = "_content/Shop/Order/grid-row-1/paragraph-c1-2.yml";
    private const string TableRow = "_sql/Countries/DK.yml";
    private readonly string _work = Path.Combine(Path.GetTempPath(), "ser-inventory-" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(_work, "merge");

    public ManifestFileValidationTests()
    {
        foreach (var file in new[] { Area, Page, Paragraph, TableRow })
            Put(file);
    }

    public void Dispose() => Directory.Delete(_work, recursive: true);

    private void Put(string file, string value = "data")
    {
        var path = Path.Combine(Root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
    }

    private static ContentEntry Content(params string[] files) => new()
    {
        AreaId = 3, AreaName = "Shop", EntryId = "content/area-3/Order", Path = "/Order",
        PageId = 0, Files = files
    };

    private static Manifest Fixture(bool prepared = false) => new()
    {
        Mode = "merge", SchemaVersion = ManifestSchema.CurrentVersion,
        Complete = true, WrittenAtUtc = DateTime.UtcNow,
        ExcludeFieldsByItemType = new Dictionary<string, List<string>>(),
        ExcludeXmlElementsByType = new Dictionary<string, List<string>>(),
        Entries = [
            new SqlTableEntry { Table = "Countries", EntryId = "sql/Countries", Files = [TableRow] },
            Content(Area, Page, Paragraph)
        ],
        PreparedFiles = prepared ? new[] { Area, Page, Paragraph, TableRow }.ToDictionary(
            f => f, _ => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("data"))).ToLowerInvariant()) : null
    };

    private void Validate(Manifest manifest) => ManifestFileValidation.Validate(manifest, Root, SerializerMode.Merge);

    [Fact]
    public void Prepared_And_Ordinary_Manifests_Match_The_Mode_Tree()
    {
        Validate(Fixture(prepared: true));
        Validate(Fixture() with { SchemaVersion = 2 });
    }

    [Theory]
    [InlineData("_content/Shop/Order/grid-row-1/paragraph-c1-3.yml", true)]
    [InlineData("_content/Shop/Order/grid-row-1/paragraph-c1-3.yml", false)]
    [InlineData("_sql/Countries/SE.yml", true)]
    [InlineData("_sql/Countries/SE.yml", false)]
    public void Extra_File_Stops_Whole_Mode_Before_Dispatch(string extra, bool preview)
    {
        var provider = new Mock<ISerializationProvider>();
        provider.SetupGet(p => p.ProviderType).Returns("SqlTable");
        var registry = new ProviderRegistry();
        registry.Register(provider.Object);
        Put(extra);
        new ManifestWriter().Write(Root, "merge", Fixture().Entries);
        var engine = new SerializerOrchestrator(registry);

        var ex = Assert.Throws<InvalidOperationException>(() => engine.DeserializeAll(
            Root, SerializerMode.Merge, isDryRun: preview));
        Assert.Contains(extra, ex.Message);
        Assert.DoesNotContain(provider.Invocations, call => call.Method.Name == "Deserialize");
    }

    [Fact]
    public void Scope_Narrowing_Cannot_Hide_A_Stray_Paragraph()
    {
        Put("_content/Shop/Order/extra.yml");
        new ManifestWriter().Write(Root, "merge", Fixture().Entries);
        var scope = new ProviderPredicateDefinition { Name = "Countries", ProviderType = "SqlTable", Table = "Countries" };
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new SerializerOrchestrator(new ProviderRegistry()).DeserializeScope(scope, Root, SerializerMode.Merge));
        Assert.Contains("extra.yml", ex.Message);
    }

    [Fact]
    public void Both_Ordinary_And_Prepared_Manifests_Require_All_Declared_Files()
    {
        File.Delete(Path.Combine(Root, Paragraph));
        foreach (var prepared in new[] { true, false })
            Assert.Contains(Paragraph, Assert.Throws<InvalidOperationException>(() => Validate(Fixture(prepared))).Message);
    }

    [Theory]
    [InlineData("deferred-links.json")]
    [InlineData("deferred-permissions.json")]
    [InlineData("_content/export.log")]
    [InlineData("_content/_assets/Images/logo.png")]
    public void Prepared_Manifests_Reject_Extra_Sidecars(string sidecar)
    {
        Put(sidecar);
        Validate(Fixture());
        Assert.Contains(sidecar, Assert.Throws<InvalidOperationException>(() => Validate(Fixture(true))).Message);
    }

    [Theory]
    [InlineData("_content/../Shop/area.yml")]
    [InlineData("_content/./Shop/area.yml")]
    [InlineData("_content//Shop/area.yml")]
    [InlineData("_content/Shop./area.yml")]
    [InlineData("_content/Shop /area.yml")]
    [InlineData("_content/Shop/area.yml:other.yml")]
    [InlineData("/_content/Shop/area.yml")]
    [InlineData(@"_content\Shop\area.yml")]
    [InlineData("C:/Shop/area.yml")]
    public void Rejects_Ambiguous_Paths(string file)
    {
        Assert.False(ManifestFileValidation.SafePath(file));
    }

    [Fact]
    public void Only_Ancestors_Can_Be_Shared_Between_Two_Entries()
    {
        var original = Fixture();
        var second = Content(Area, Page) with { EntryId = "content/area-3/Order/Details" };
        Validate(original with { Entries = [.. original.Entries, second] });

        var repeated = second with { Files = [Area, Page, Paragraph] };
        Assert.Throws<InvalidOperationException>(() => Validate(original with { Entries = [.. original.Entries, repeated] }));
        Assert.Throws<InvalidOperationException>(() => Validate(original with { Entries = [.. original.Entries, second, second] }));
    }

    [Fact]
    public void Rejects_Case_Duplicates_And_Wrong_Provider()
    {
        var sql = Fixture().Entries.First();
        foreach (var extra in new[] { Page, Page.ToUpperInvariant(), TableRow })
            Assert.Throws<InvalidOperationException>(() =>
                Validate(Fixture() with { Entries = [sql, Content(Area, Page, Paragraph, extra)] }));
    }

    [Fact]
    public void Prepared_Hash_Index_And_Physical_Bytes_Must_Both_Match()
    {
        var manifest = Fixture(true);
        var hashes = new Dictionary<string, string>(manifest.PreparedFiles!);
        hashes.Remove(Paragraph);
        hashes.Add("unrelated.yml", "abc");
        Assert.Throws<InvalidOperationException>(() => Validate(manifest with { PreparedFiles = hashes }));
        Put(Paragraph, "different");
        Assert.Contains("SHA-256", Assert.Throws<InvalidOperationException>(() => Validate(manifest)).Message);
    }

    [Fact]
    public void Duplicate_Json_Keys_Do_Not_Override_The_Selection()
    {
        var json = JsonSerializer.Serialize(Fixture(true), ManifestSchema.ManifestJsonOptions);
        Put("merge-manifest.json", json.Replace("\"preparedFiles\":", "\"preparedFiles\": {}, \"preparedFiles\":"));
        Assert.Throws<JsonException>(() => new ManifestWriter().Read(Root, "merge"));
    }

    [Fact]
    public void Rejected_Archive_Leaves_Installed_Folder_Intact()
    {
        var target = Path.Combine(_work, "old");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "previous.txt"), "old");
        Put("merge-manifest.json", JsonSerializer.Serialize(Fixture(true), ManifestSchema.ManifestJsonOptions));
        Put("_sql/Countries/SE.yml");
        var zip = Path.Combine(_work, "package.zip");
        ZipFile.CreateFromDirectory(Root, zip);
        var ex = Assert.Throws<PackageRejectedException>(() => PackageUnzipper.Unzip(zip, target, _work, SerializerMode.Merge));
        Assert.Contains("SE.yml", ex.Message);
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "previous.txt")));
        Assert.Empty(Directory.GetDirectories(_work, ".unzip-*"));
    }

    [Fact]
    public void Case_Duplicate_Zip_Entry_Cannot_Overwrite_The_First_File()
    {
        var zip = Path.Combine(_work, "package.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntry(Paragraph);
            archive.CreateEntry(Paragraph.ToUpperInvariant());
        }

        var ex = Assert.Throws<PackageRejectedException>(() => PackageUnzipper.Unzip(zip, Root, _work, SerializerMode.Merge));
        Assert.Contains("duplicate", ex.Message);
    }
}
