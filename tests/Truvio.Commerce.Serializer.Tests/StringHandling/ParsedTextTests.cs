using System.Reflection;
using Truvio.Commerce.Serializer.AdminUI.Models;
using Truvio.Commerce.Serializer.Configuration;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using Truvio.Commerce.Serializer.Serialization;
using Xunit;

namespace Truvio.Commerce.Serializer.Tests.StringHandling;

/// <summary>Text the engine picks apart: links, where clauses, embedded XML and its own log files.</summary>
public class ParsedTextTests
{
    // --- links --------------------------------------------------------------------------------

    [Theory]
    [InlineData("Default.aspx?ID=99999999999")]
    [InlineData("Default.aspx?ID=\u0661\u0662")]                  // Arabic digits are \d and are no page id
    [InlineData("{\"SelectedValue\": \"99999999999\"}")]
    [InlineData("{\"SelectedValue\": \"\u0661\u0662\"}")]
    public void AnIdThatIsNoPageId_IsLeftAsItIs_AndDoesNotStopTheRun(string text) =>
        Assert.Equal(text, new InternalLinkResolver(new Dictionary<int, int> { [12] = 99 }).ResolveLinks(text));

    [Fact]
    public void AnAnchorThatIsNoParagraphId_KeepsTheAnchor_AndStillMapsThePage()
    {
        var log = new List<string>();
        var resolver = new InternalLinkResolver(new Dictionary<int, int> { [12] = 99 }, log.Add);

        Assert.Equal("Default.aspx?ID=99#99999999999", resolver.ResolveLinks("Default.aspx?ID=12#99999999999"));
        Assert.Contains(log, l => l.Contains("WARNING: Unresolvable paragraph ID 99999999999"));
    }

    [Fact]
    public void AnIdOutOfRange_IsReportedAsUnresolvable()
    {
        var log = new List<string>();
        new InternalLinkResolver(new Dictionary<int, int>(), log.Add).ResolveLinks("Default.aspx?ID=99999999999");

        Assert.Contains(log, l => l.Contains("WARNING: Unresolvable page ID 99999999999"));
    }

    [Fact]
    public void AnOptionListOfOtherDigits_IsLeftAsItIs() =>
        Assert.Equal("\u0661\u0662", new InternalLinkResolver(new Dictionary<int, int> { [12] = 99 })
            .ResolveOptionReference("\u0661\u0662", ReferenceKind.Page));

    // --- where clauses ------------------------------------------------------------------------

    private static readonly HashSet<string> Columns = new(StringComparer.OrdinalIgnoreCase) { "Active", "Customer Name" };

    [Theory]
    [InlineData("Active = 1) OR (1 = 1")]                          // closes the configured filter it is ANDed with
    [InlineData("(Active = 1")]
    [InlineData("1=1\u00a0UNION\u00a0ALL\u00a0SELECT\u00a02")]     // SQL Server takes each of these as a space
    [InlineData("1=1\fUNION\fALL\fSELECT\f2")]
    [InlineData("1=1\u3000UNION\u3000ALL\u3000SELECT\u30002")]
    [InlineData("1=1UNION")]                                       // a number ends where a letter starts
    [InlineData("[Secret] = 1")]
    [InlineData("\"Secret\" = 1")]
    [InlineData("[dbo].[Leak](1) = 1")]
    [InlineData("[Active = 1")]
    [InlineData("@@VERSION = 1")]
    public void AWhereClauseSqlServerReadsDifferently_IsRejected(string clause) =>
        Assert.Throws<InvalidOperationException>(() => new SqlWhereClauseValidator().Validate(clause, Columns));

    [Theory]
    [InlineData('[')]
    [InlineData('"')]
    [InlineData('(')]
    [InlineData('\'')]
    public void ALongClauseThatNeverCloses_IsRefusedInOnePass(char opening)
    {
        var clause = "Active = 1 " + new string(opening, 200_001);
        var refused = Task.Run(() => Record.Exception(() => new SqlWhereClauseValidator().Validate(clause, Columns)));

        Assert.True(refused.Wait(TimeSpan.FromSeconds(10)), "took over ten seconds");
        Assert.IsType<InvalidOperationException>(refused.Result);
    }

    [Theory]
    [InlineData("Active = 1 AND (Active <> 0 OR Active IS NULL)")]
    [InlineData("[Active] = 1")]
    [InlineData("[Customer Name] LIKE 'O''Neill (%'")]
    [InlineData("Active >= -1.5")]
    [InlineData("Active = 0x1F")]
    [InlineData("Active < 1e5\r\n\tAND Active & 4 = 4")]
    public void AnOrdinaryWhereClause_IsAccepted(string clause) =>
        new SqlWhereClauseValidator().Validate(clause, Columns);

    [Fact]
    public void AScopeWhereThatClosesTheConfiguredFilter_IsRejected()
    {
        // "(CountryRegion = 'EU') AND (CountryCode = 'DK') OR (1 = 1)" reads every country.
        var config = new SerializerConfiguration
        {
            OutputDirectory = "Serializer",
            Predicates = new List<ProviderPredicateDefinition>
            {
                new() { Name = "Countries", ProviderType = "SqlTable", Mode = SerializerMode.Replace, Table = "EcomCountries", Where = "CountryRegion = 'EU'" }
            }
        };
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CountryRegion", "CountryCode" };
        var validator = new SqlIdentifierValidator(() => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "EcomCountries" }, _ => columns);

        var resolution = InlineScopeResolver.Resolve(
            new InlineScope { Table = "EcomCountries", Where = "CountryCode = 'DK') OR (1 = 1" }, SerializerMode.Replace, config, validator, false, null);

        Assert.False(resolution.IsValid);
    }

    // --- embedded XML -------------------------------------------------------------------------

    [Theory]
    [InlineData("<Settings><Parameter name=\"Separator\"> </Parameter></Settings>")]
    [InlineData("<a><b>\t</b></a>")]
    public void AnXmlValueOfOnlySpaces_SurvivesFormatting(string xml) =>
        Assert.Equal(xml, XmlFormatter.Compact(XmlFormatter.PrettyPrint(xml)));

    [Fact]
    public void XmlIndentation_IsStillRemoved()
    {
        const string pretty = "<a>\n  <b>x</b>\n  <c />\n</a>";
        Assert.Equal("<a><b>x</b><c /></a>", XmlFormatter.Compact(pretty));
        Assert.Equal(pretty, XmlFormatter.PrettyPrint("<a><b>x</b><c /></a>"));
        Assert.Equal("<a>\n  <c />\n</a>", XmlFormatter.RemoveElements(pretty, new[] { "b" }));
    }

    // --- log files ----------------------------------------------------------------------------

    [Fact]
    public void ALogSummaryThatQuotesItsOwnMarker_IsStillRead()
    {
        var file = Path.GetTempFileName();
        try
        {
            LogFileWriter.WriteSummaryHeader(file, new LogFileSummary { Operation = "x === END SUMMARY === y" });
            Assert.Equal("x === END SUMMARY === y", LogFileWriter.ParseSummaryHeader(file)?.Operation);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void TheLogViewer_OpensOnlyFilesOfTheLogFolder()
    {
        var root = Directory.CreateTempSubdirectory("logview_").FullName;
        try
        {
            var logs = Directory.CreateDirectory(Path.Combine(root, "Log")).FullName;
            File.WriteAllText(Path.Combine(logs, "run.log"), "a log line");
            File.WriteAllText(Path.Combine(root, "settings.config"), "a secret");

            Assert.Equal("a log line", Open(logs, "run.log"));
            Assert.Equal("", Open(logs, "../settings.config"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        static string Open(string logDir, string fileName)
        {
            var model = new LogViewerModel { SelectedFileName = fileName };
            typeof(LogViewerModel).GetField("_logDir", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(model, logDir);
            model.ReloadSelectedFile();
            return model.RawLogText;
        }
    }
}
