using System.Net;
using System.Security.Cryptography;
using System.Text;
using Truvio.Commerce.Serializer.AdminUI.Queries;
using Truvio.Commerce.Serializer.AdminUI.Screens;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.AdminUI;

public sealed class SerializerReleaseReviewTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("review-test-");

    [Fact]
    public void Review_frame_is_private_and_does_not_interpret_editor_text_as_script()
    {
        var fragment = SerializerReleaseReviewScreen.Frame(new()
        {
            Payload = """[{"label":"</script><script>alert(1)</script>"}]""",
            Notice = "\"></iframe><img src=\"https://example.invalid/\">"
        });
        var decoded = WebUtility.HtmlDecode(fragment);
        Assert.Contains("sandbox=\"allow-scripts allow-downloads\"", fragment);
        Assert.DoesNotContain("allow-same-origin", fragment);
        Assert.Contains("default-src 'none'", decoded);
        Assert.DoesNotContain("<script>alert(1)", decoded);
        Assert.DoesNotContain("<img src=", decoded);
        Assert.DoesNotContain("__SNAPSHOTS__", decoded);
        Assert.Contains("Deployment comparison", decoded);
        Assert.Contains("Download selection", decoded);
    }

    [Fact]
    public void Absent_or_invalid_configuration_does_not_expose_content_or_paths()
    {
        Assert.Contains("review.json", ReviewInputs.Open(_temp.FullName).Notice);
        var profile = _temp.CreateSubdirectory("demo");
        File.WriteAllText(Path.Combine(profile.FullName, "review.json"), "invalid-private-data");
        var result = ReviewInputs.Open(_temp.FullName);
        Assert.Equal("[]", result.Payload);
        Assert.DoesNotContain("private-data", result.Notice);
        Assert.DoesNotContain(_temp.FullName, result.Notice);
        Assert.Contains("could not be loaded", result.Notice);
    }

    [Fact]
    public void Selection_digest_pins_relative_paths_and_bytes_in_ordinal_order()
    {
        static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        var tree = _temp.CreateSubdirectory("_content");
        var page = tree.CreateSubdirectory("Swift 2");
        var body = Path.Combine(page.FullName, "page.yml");
        File.WriteAllText(Path.Combine(tree.FullName, "templates.manifest.yml"), "[]");
        File.WriteAllText(body, "test\r\n");
        File.WriteAllText(Path.Combine(_temp.FullName, "export.log"), "ignored");
        var expected = Hash(Hash("test\r\n") + "  _content/Swift 2/page.yml\n" +
            Hash("[]") + "  _content/templates.manifest.yml\n");
        Assert.Equal(expected, ReviewInputs.Digest(_temp.FullName));
        File.WriteAllText(body, "test\n");
        Assert.NotEqual(expected, ReviewInputs.Digest(_temp.FullName));
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
