using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Truvio.Commerce.Serializer.Models;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using IOPath = System.IO.Path;

namespace Truvio.Commerce.Serializer.Infrastructure;

/// <summary>Explicit operation on one text paragraph and the hash of its reviewed source state.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ParagraphChange
{
    public required string Operation { get; init; }
    public required Guid PageId { get; init; }
    public Guid? RowId { get; init; }
    public required Guid ParagraphId { get; init; }
    public required string Path { get; init; }
    public required string BeforeSha256 { get; init; }

    /// <summary>Use source-independent values. Local item IDs, timestamps and positions can differ per site.</summary>
    public static string Fingerprint(SerializedParagraph paragraph)
    {
        static string Text(object? value) => (value?.ToString() ?? "").ReplaceLineEndings("\n");
        if (paragraph.ItemType != "Swift-v2_Text" || paragraph.ParagraphUniqueId == Guid.Empty ||
            !string.IsNullOrEmpty(paragraph.ModuleSystemName) || !string.IsNullOrEmpty(paragraph.ModuleSettings) ||
            paragraph.Permissions is { Count: > 0 } || paragraph.ItemLists is { Count: > 0 } ||
            paragraph.ItemListOptions is { Count: > 0 } || paragraph.Fields == null ||
            !paragraph.Fields.ContainsKey("Title") || !paragraph.Fields.ContainsKey("Text") ||
            paragraph.Fields.Any(f => f.Key is not ("Title" or "Text" or "Subtitle") || f.Value is not (string or null)))
            throw new InvalidDataException("Review requires a Swift-v2_Text paragraph with only Title, Text and optional Subtitle.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            paragraph.ParagraphUniqueId, paragraph.ColumnId, paragraph.ItemType,
            Template = Text(paragraph.Template), Header = Text(paragraph.Header),
            Title = Text(paragraph.Fields["Title"]), Text = Text(paragraph.Fields["Text"]),
            Subtitle = Text(paragraph.Fields.GetValueOrDefault("Subtitle"))
        });
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    /// <summary>Bind the explicit action to exactly one hashed document and its parent references.</summary>
    internal (SerializedParagraph Paragraph, SerializedGridRow? Row) ReadTarget(Manifest manifest, string root)
    {
        if (Operation is not ("update" or "delete") || ParagraphId == Guid.Empty || PageId == Guid.Empty ||
            RowId == Guid.Empty || BeforeSha256 == null || !Regex.IsMatch(BeforeSha256, @"\A[0-9a-f]{64}\z") ||
            manifest.Entries is not [ContentEntry entry] || manifest.PreparedFiles == null ||
            !ManifestFileValidation.SafePath(Path) || !entry.Files.Contains(Path, StringComparer.Ordinal) ||
            entry.ExcludeFields.Count != 0 || manifest.ExcludeFieldsByItemType.Count != 0 ||
            manifest.ExcludeXmlElementsByType.Count != 0)
            throw new InvalidDataException("A reviewed update or delete requires one prepared Content entry, identities and a before hash.");

        var reader = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithDuplicateKeyChecking().Build();
        var expected = new HashSet<string>(StringComparer.Ordinal) { "_content/" + TemplateAssetManifest.ManifestFileName };
        T Read<T>(string path)
        {
            if (!expected.Add(path) || !entry.Files.Contains(path, StringComparer.Ordinal))
                throw new InvalidDataException($"Missing or repeated paragraph dependency '{path}'.");
            return reader.Deserialize<T>(File.ReadAllText(IOPath.Combine(root, path)));
        }

        var parts = Path.Split('/');
        if (parts.Length < (RowId.HasValue ? 5 : 4) || parts[1] != entry.AreaName)
            throw new InvalidDataException("The reviewed paragraph is outside the selected area.");
        Read<SerializedArea>($"_content/{entry.AreaName}/area.yml");
        SerializedPage? page = null;
        for (int i = 3; i <= parts.Length - (RowId.HasValue ? 2 : 1); i++)
            page = Read<SerializedPage>(string.Join("/", parts.Take(i)) + "/page.yml");
        var paragraph = Read<SerializedParagraph>(Path);
        var fingerprint = Fingerprint(paragraph);
        if (page?.PageUniqueId != PageId || paragraph.ParagraphUniqueId != ParagraphId ||
            !string.IsNullOrEmpty(paragraph.Template) && !ManifestFileValidation.SafePath(paragraph.Template) ||
            paragraph.Fields.Values.OfType<string>().Any(v => v.Contains("/Files/", StringComparison.OrdinalIgnoreCase)
                || v.Contains("Default.aspx?", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Invalid page, paragraph, template or unsupported linked content in the reviewed payload.");

        SerializedGridRow? row = null;
        if (RowId.HasValue)
        {
            row = Read<SerializedGridRow>(Path[..Path.LastIndexOf('/')] + "/grid-row.yml");
            if (row.Id != RowId || string.IsNullOrWhiteSpace(row.DefinitionId) ||
                row.Columns.Count(c => c.Id == paragraph.ColumnId) != 1 ||
                parts[^1] != $"paragraph-c{paragraph.ColumnId}-{paragraph.SortOrder}.yml")
                throw new InvalidDataException("Reviewed paragraph does not belong to the selected row and column.");
        }
        else if (paragraph.ColumnId is > 0 ||
                 !Regex.IsMatch(parts[^1], $"^paragraph-p{paragraph.SortOrder}(-[0-9a-f]{{6}})?[.]yml$"))
            throw new InvalidDataException("Invalid page-level paragraph path or placement.");

        if (expected.Count != entry.Files.Count || !expected.SetEquals(entry.Files) ||
            (fingerprint == BeforeSha256) != (Operation == "delete"))
            throw new InvalidDataException("The reviewed change must contain only its dependencies and one changed update or unchanged deletion preimage.");
        return (paragraph, row);
    }
}
