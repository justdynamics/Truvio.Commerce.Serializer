using System.Text;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Providers.SqlTable;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.StringHandling;

/// <summary>
/// A text must come back from YAML as it went in. A literal block (the readable <c>|</c> form)
/// cannot carry every multi-line text: some came back changed, and some made the document
/// unreadable, which fails the whole table or website it belongs to.
/// </summary>
public class YamlStringRoundTripTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yamlstr_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string? RoundTrip(string value)
    {
        var store = new FlatFileStore();
        var table = "T" + Guid.NewGuid().ToString("N");
        store.WriteRow(_root, table, "row", new Dictionary<string, object?> { ["Value"] = value, ["After"] = "x" });
        var row = Assert.Single(store.ReadAllRows(_root, table));
        Assert.Equal("x", row["After"]);
        return (string?)row["Value"];
    }

    [Theory]
    [InlineData("    \n<p>Hello</p>")]          // blank first line deeper than the text: document unreadable
    [InlineData("   \n")]
    [InlineData("\n")]                           // came back as ""
    [InlineData("one\ntwo\u0085three")]          // next-line character came back as a line feed
    [InlineData("one\n\0two")]                   // control characters
    [InlineData("one\ntwo\u0007")]
    [InlineData("one\ntwo\0")]
    public void MultiLineTextALiteralBlockCannotCarry_RoundTrips(string value) =>
        Assert.Equal(value, RoundTrip(value));

    [Fact]
    public void EveryShortCombinationOfAwkwardCharacters_RoundTrips()
    {
        var atoms = new[]
        {
            "a", " ", "    ", "\n", "\r", "\t", "\0", "\u0007", "\u001b", "\u007f", "\u0085", "\u00a0", "\u2028",
            "\u2029", "\u200b", "\u202e", "\ufeff", "\ufffe", "\U0001F600", "e\u0301", "#", ":", "\"", "'", "\\", "-", "%", "|", ">"
        };
        var serializer = YamlConfiguration.BuildSerializer();
        var deserializer = YamlConfiguration.BuildDeserializer();
        var failures = new List<string>();

        // Three of any, and five of the ones that decide how a block is laid out.
        IEnumerable<string> Combine(string[] parts, int length) => length == 0
            ? new[] { "" }
            : Combine(parts, length - 1).SelectMany(head => parts.Select(part => head + part));

        foreach (var value in Combine(atoms, 3).Concat(Combine(new[] { "a", " ", "\n", "\t", "\u2028" }, 5)))
        {
            string? back;
            try
            {
                var yaml = serializer.Serialize(new Dictionary<string, object?> { ["v"] = value, ["w"] = "x" });
                back = (string?)deserializer.Deserialize<Dictionary<string, object?>>(yaml)["v"];
            }
            catch (Exception ex)
            {
                back = ex.GetType().Name;
            }
            if (!string.Equals(value, back, StringComparison.Ordinal))
                failures.Add(string.Join(" ", value.Select(ch => ((int)ch).ToString("X4"))));
        }

        Assert.True(failures.Count == 0, $"{failures.Count} text(s) changed, first: {string.Join(" | ", failures.Take(5))}");
    }

    [Theory]
    [InlineData("Big sale ", 0xD83D, "")]        // an emoji cut in half by a column length
    [InlineData("", 0xDE00, " sale")]
    [InlineData("line\nBig sale ", 0xD83D, "")]
    public void HalfAnEmoji_BecomesTheReplacementCharacter_AndDoesNotStopTheRun(string before, int half, string after) =>
        Assert.Equal(before + '\ufffd' + after, RoundTrip(before + (char)half + after));

    [Fact]
    public void OrdinaryMultiLineText_StaysAReadableBlock()
    {
        var yaml = YamlConfiguration.BuildSerializer().Serialize(
            new Dictionary<string, object?> { ["v"] = "<p>\n  Hello\u00a0\U0001F600 café\n\n</p>\n" });

        Assert.Contains("|", yaml);
        Assert.Contains("  Hello\u00a0\U0001F600 café", yaml);
    }

    [Fact]
    public void BinaryColumn_IsWrittenAsBase64_WhichTheColumnReadsBack()
    {
        // Written as a list of numbers before, which no binary column could be filled from.
        var bytes = new byte[] { 1, 2, 255 };
        var store = new FlatFileStore();
        store.WriteRow(_root, "T", "row", new Dictionary<string, object?> { ["Bin"] = bytes });

        var row = Assert.Single(store.ReadAllRows(_root, "T"));

        Assert.Equal(Convert.ToBase64String(bytes), row["Bin"]);
        Assert.Equal(bytes, Schema().Coerce("T", "Bin", row["Bin"]));
    }

    [Fact]
    public void BinaryColumn_WrittenAsAListByAnEarlierVersion_IsStillRead()
    {
        var store = new FlatFileStore();
        var dir = Path.Combine(_root, "_sql", "T");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "row.yml"), "\"Bin\":\n- 1\n- 2\n- 255\n", Encoding.UTF8);

        var row = Assert.Single(store.ReadAllRows(_root, "T"));

        Assert.Equal(new byte[] { 1, 2, 255 }, Schema().Coerce("T", "Bin", row["Bin"]));
    }

    [Fact]
    public void DateTimeOffsetColumn_RoundTripsAsOneValue()
    {
        // Written as a mapping of every property (year, ticks, dayOfWeek) before.
        var value = new DateTimeOffset(2026, 12, 30, 13, 45, 1, 234, TimeSpan.FromHours(1));
        var store = new FlatFileStore();
        store.WriteRow(_root, "T", "row", new Dictionary<string, object?> { ["Moment"] = value });

        var row = Assert.Single(store.ReadAllRows(_root, "T"));

        Assert.Equal(value, Schema().Coerce("T", "Moment", row["Moment"]));
    }

    private static TargetSchemaCache Schema() => new(_ =>
        (new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Bin", "Moment" },
         new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Bin"] = "varbinary", ["Moment"] = "datetimeoffset" }));
}
