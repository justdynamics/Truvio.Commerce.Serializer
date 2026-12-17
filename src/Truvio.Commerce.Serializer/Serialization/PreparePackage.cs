using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Truvio.Commerce.Serializer.Configuration;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Truvio.Commerce.Serializer.Serialization;

/// <summary>The selected files and the dependency closure, relative to the merge root.</summary>
public sealed record PreparedPackage(string Archive, string Sha256, IReadOnlyList<string> Selected,
    IReadOnlyList<string> Dependencies)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParagraphChange? ParagraphChange { get; init; }
}

/// <summary>
/// Offline preparation for existing pages. A create keeps existing records. Updating
/// or deleting a paragraph requires a separate, explicitly reviewed baseline.
/// </summary>
public static class PreparePackage
{
    private static readonly DocumentHeader Keep = DocumentHeader.For(SerializerMode.Merge, ExistingDocumentLifecycle.Keep);
    private const string Templates = "_content/" + TemplateAssetManifest.ManifestFileName;

    /// <summary>Publishes merge/ and merge.zip together, only after validation. Never edits an export.</summary>
    public static PreparedPackage Build(string root, int areaId, IEnumerable<string> selected,
        string output, DateTimeOffset? timestamp = null) =>
        Build(root, areaId, selected, output, "create", null, timestamp);

    public static PreparedPackage Build(string root, int areaId, IEnumerable<string> selected,
        string output, string operation, string? baseline, DateTimeOffset? timestamp = null)
    {
        if (areaId < 1) throw new ArgumentOutOfRangeException(nameof(areaId));
        if (operation is not ("create" or "update" or "delete"))
            throw new ArgumentException("Choose create, update or delete.");
        if (operation == "create" ? baseline != null : string.IsNullOrWhiteSpace(baseline))
            throw new ArgumentException("Supply a reviewed baseline only for update or delete.");
        var source = Path.GetFullPath(root);
        var previous = baseline == null ? null : Path.GetFullPath(baseline);
        var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        if (Path.Exists(destination))
            throw new IOException("Use a fresh output directory.");
        if (new[] { source, previous }.Any(dir => dir != null &&
            destination.StartsWith(Path.Combine(dir, "_content") + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Output must be outside _content.");
        var paths = selected.Select(path => path.Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
        if (paths.Length == 0 || paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
            throw new InvalidDataException("Select one or more distinct paragraphs.");
        if (previous != null && paths.Length != 1)
            throw new InvalidDataException("Select exactly one paragraph for update or delete.");
        var stage = destination + ".partial-" + Guid.NewGuid().ToString("N");
        var merge = Path.Combine(stage, "merge");
        try
        {
            var builder = new Selection(source, areaId, merge, operation, previous);
            var manifest = builder.Compose(paths, timestamp ?? DateTimeOffset.UtcNow);
            File.WriteAllText(Path.Combine(merge, "merge-manifest.json"),
                JsonSerializer.Serialize(manifest, ManifestSchema.ManifestJsonOptions));
            ManifestFileValidation.Validate(manifest, merge, SerializerMode.Merge);

            string zip = Path.Combine(stage, "merge.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                foreach (var file in manifest.PreparedFiles!.Keys.Append("merge-manifest.json"))
                {
                    var entry = archive.CreateEntry(file, CompressionLevel.Optimal);
                    entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    using var writer = entry.Open();
                    using var reader = File.OpenRead(Path.Combine(merge, file));
                    reader.CopyTo(writer);
                }
            }
            var result = new PreparedPackage(Path.Combine(destination, "merge.zip"), Digest(zip), paths,
                manifest.PreparedFiles.Keys.Except(paths, StringComparer.Ordinal).ToArray())
                { ParagraphChange = manifest.ParagraphChange };
            Directory.Move(stage, destination);
            return result;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    private static string Digest(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
    }

    private sealed class Selection(string root, int areaId, string merge, string operation, string? baseline)
    {
        private readonly IDeserializer _reader = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance).WithDuplicateKeyChecking().Build();
        private readonly ISerializer _writer = YamlConfiguration.BuildSerializer();
        private readonly Dictionary<Guid, string> _identities = new();
        private readonly SortedDictionary<string, string> _digests = new(StringComparer.Ordinal);
        private readonly HashSet<string> _written = new(StringComparer.OrdinalIgnoreCase);
        private ParagraphChange? _change;

        public Manifest Compose(string[] paths, DateTimeOffset timestamp)
        {
            foreach (var path in paths)
            {
                if (!ManifestFileValidation.SafePath(path) || !path.StartsWith("_content/", StringComparison.Ordinal)
                    || path.Count(c => c == '/') < 3)
                    throw new InvalidDataException($"Expected a relative _content path, got '{path}'.");
            }
            // A row may be named explicitly by a Git diff. A row alone never implies
            // "include all paragraphs under it".
            var paragraphs = paths.Where(p => !p.EndsWith("/grid-row.yml", StringComparison.Ordinal)).ToArray();
            var pages = paragraphs.GroupBy(PageDirectory).ToArray();
            if (pages.Length == 0 || pages.Select(g => g.Key.Split('/')[1]).Distinct().Count() != 1)
                throw new InvalidDataException("Choose paragraphs from one area.");
            var areaDir = pages[0].Key.Split('/')[1];
            var areaPath = $"_content/{areaDir}/area.yml";
            var area = Read<SerializedArea>(areaPath);
            if (baseline != null && Read<SerializedArea>(areaPath, baseline).AreaId != area.AreaId)
                throw new InvalidDataException("The area identity changed since review.");
            Identity(area.AreaId, areaPath);
            if (string.IsNullOrWhiteSpace(area.Name))
                throw new InvalidDataException("Missing area name.");
            Write(areaPath, new { Ownership = Keep, area.AreaId, area.Name, area.SortOrder });
            var entries = new List<ManifestEntry>();
            foreach (var page in pages)
            {
                if (pages.Any(other => other.Key.StartsWith(page.Key + "/", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Select nested pages in separate packages.");
                var files = new SortedSet<string>(StringComparer.Ordinal) { areaPath, Templates };
                var key = page.Key[("_content/" + areaDir).Length..];
                var parent = "_content/" + areaDir;
                Guid pageId = default;
                foreach (var folder in key[1..].Split('/'))
                {
                    parent += "/" + folder;
                    var path = parent + "/page.yml";
                    files.Add(path);
                    if (_digests.ContainsKey(path)) continue;
                    var reference = Read<SerializedPage>(path);
                    if (baseline != null && Read<SerializedPage>(path, baseline).PageUniqueId != reference.PageUniqueId)
                        throw new InvalidDataException($"The page identity changed at {path}.");
                    Identity(reference.PageUniqueId, path);
                    pageId = reference.PageUniqueId;
                    if (string.IsNullOrWhiteSpace(reference.Name) || (parent == page.Key && reference.IsStructuralStub))
                        throw new InvalidDataException($"Incomplete page reference at {path}.");
                    // The page is an identity reference. No source item fields, layout,
                    // access rules, numeric IDs, editorial content or website settings.
                    Write(path, new
                    {
                        Ownership = Keep, reference.PageUniqueId, reference.Name, reference.MenuText,
                        reference.SortOrder, reference.IsFolder, IsStructuralStub = parent != page.Key
                    });
                }
                foreach (var path in page) IncludeParagraph(path, page.Key, pageId, files);
                entries.Add(new ContentEntry
                {
                    AreaId = areaId, AreaName = area.Name, Path = key, PageId = 0,
                    EntryId = $"content/area-{areaId}{key}", Files = files.ToArray()
                });
            }
            if (paths.Any(p => !_digests.ContainsKey(p)))
                throw new InvalidDataException("A selected row requires at least one selected paragraph in that row.");

            // Re-read the exact projection using the same tree reader as Deserialize.
            var contentRoot = Path.Combine(merge, "_content");
            var tree = new FileSystemStore().ReadTree(contentRoot, area.Name);
            var references = new TemplateReferenceScanner().Scan(tree.Pages);
            var existing = Read<List<TemplateReference>>(Templates);
            var reviewed = baseline == null ? null : Read<List<TemplateReference>>(Templates, baseline);
            foreach (var item in references)
            {
                if (existing.Count(r => r.Kind == item.Kind && r.Path == item.Path) != 1 ||
                    (reviewed != null && reviewed.Count(r => r.Kind == item.Kind && r.Path == item.Path) != 1))
                    throw new InvalidDataException($"Missing or ambiguous {item.Kind} reference '{item.Path}' in {Templates}.");
            }
            new TemplateAssetManifest().Write(contentRoot, references);
            _digests.Add(Templates, Digest(Path.Combine(merge, Templates)));
            return new Manifest
            {
                SchemaVersion = ManifestSchema.CurrentVersion, Mode = "merge", Complete = true,
                WrittenAtUtc = timestamp.UtcDateTime, Entries = entries, PreparedFiles = _digests, ParagraphChange = _change,
                ExcludeFieldsByItemType = new Dictionary<string, List<string>>(),
                ExcludeXmlElementsByType = new Dictionary<string, List<string>>()
            };
        }

        private void IncludeParagraph(string path, string page, Guid pageId, ISet<string> files)
        {
            var before = baseline == null ? null : ProjectParagraph(Read<SerializedParagraph>(path, baseline), pageId, path);
            var paragraph = operation == "delete" ? before! : ProjectParagraph(Read<SerializedParagraph>(path), pageId, path);
            Identity(paragraph.ParagraphUniqueId, path);
            var parent = path[..path.LastIndexOf('/')];
            Guid? rowId = null;
            if (parent != page)
            {
                if (paragraph.ColumnId is null || path != $"{parent}/paragraph-c{paragraph.ColumnId}-{paragraph.SortOrder}.yml")
                    throw new InvalidDataException($"Column or sort order does not match {path}.");
                var grid = parent + "/grid-row.yml";
                var row = Read<SerializedGridRow>(grid);
                rowId = row.Id;
                if (baseline != null && _writer.Serialize(Read<SerializedGridRow>(grid, baseline)) != _writer.Serialize(row))
                    throw new InvalidDataException($"Review row changes separately at {grid}.");
                if (string.IsNullOrWhiteSpace(row.DefinitionId) || row.Permissions.Count != 0 ||
                    !string.IsNullOrWhiteSpace(row.BackgroundImage) || row.Columns.Any(c => c.Paragraphs.Count != 0) ||
                    row.Columns.Select(c => c.Id).Distinct().Count() != row.Columns.Count ||
                    !row.Columns.Any(c => c.Id == paragraph.ColumnId))
                    throw new InvalidDataException($"Invalid row definition, column, image or embedded data at {grid}.");
                if (files.Add(grid))
                {
                    Identity(row.Id, grid);
                    Write(grid, row with { Ownership = Keep, Fields = Fields(row.Fields, pageId) });
                }
            }
            else if (paragraph.ColumnId is > 0 || !Regex.IsMatch(Path.GetFileName(path),
                $"^paragraph-p{paragraph.SortOrder}(-[0-9a-f]{{6}})?[.]yml$"))
                throw new InvalidDataException($"Page paragraph metadata does not match {path}.");
            files.Add(path);
            if (before != null)
                _change = ReviewChange(before, paragraph, path, pageId, rowId);
            Write(path, paragraph);
        }

        private ParagraphChange ReviewChange(SerializedParagraph before, SerializedParagraph after,
            string path, Guid pageId, Guid? rowId)
        {
            var expected = ParagraphChange.Fingerprint(before);
            var candidate = ParagraphChange.Fingerprint(after);
            if (operation == "delete")
            {
                if (Path.Exists(Path.Combine(root, path)))
                    throw new InvalidDataException("Remove the selected paragraph from the reviewed candidate before deleting it.");
                // A rename or a remaining reference in the checkout must not become a deletion.
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint
                };
                foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "_content"), "*.yml", options))
                    if (File.ReadLines(file).Any(line =>
                            line.Contains(before.ParagraphUniqueId.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
                            line.Contains(before.ParagraphUniqueId.ToString("N"), StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("The paragraph is still present or referenced in the candidate.");
            }
            else
            {
                if (candidate == expected)
                    throw new InvalidDataException("The update must change the heading, title or text.");
                // Compare the entire projected document except the three editable values.
                var fields = new Dictionary<string, object>(before.Fields)
                    { ["Title"] = after.Fields["Title"], ["Text"] = after.Fields["Text"] };
                if (_writer.Serialize(before with { Header = after.Header, Fields = fields }) != _writer.Serialize(after))
                    throw new InvalidDataException("Only the heading, title and text may change in this operation.");
            }
            return new ParagraphChange
            {
                Operation = operation, PageId = pageId, RowId = rowId, ParagraphId = before.ParagraphUniqueId,
                BeforeSha256 = expected, Path = path
            };
        }

        private static SerializedParagraph ProjectParagraph(SerializedParagraph paragraph, Guid pageId, string path)
        {
            if (!string.IsNullOrWhiteSpace(paragraph.Template) && !ManifestFileValidation.SafePath(paragraph.Template))
                throw new InvalidDataException($"Invalid paragraph template at {path}.");
            if (paragraph.Permissions.Count != 0 || paragraph.ItemLists?.Count > 0 ||
                paragraph.ItemListOptions?.Count > 0 || !string.IsNullOrEmpty(paragraph.ModuleSystemName) ||
                !string.IsNullOrEmpty(paragraph.ModuleSettings))
                throw new InvalidDataException($"Unsupported permissions, module or item list at {path}.");
            return paragraph with
            {
                Ownership = Keep, SourceParagraphId = null, Fields = Fields(paragraph.Fields, pageId),
                CreatedBy = null, UpdatedBy = null, CreatedDate = null, UpdatedDate = null
            };
        }

        private static Dictionary<string, object> Fields(Dictionary<string, object> source, Guid pageId)
        {
            var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in source.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (name is "Id" or "Sort" or "ItemInstanceType") continue;
                if (name == "GlobalRecordPageGuid")
                {
                    if (!string.IsNullOrWhiteSpace(value?.ToString()) &&
                        (!Guid.TryParse(value.ToString(), out var owner) || owner != pageId))
                        throw new InvalidDataException("Paragraph refers to another page.");
                    continue;
                }
                if (value is System.Collections.IEnumerable and not string ||
                    (value is string text && (text.Contains("Default.aspx?", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("/Files/", StringComparison.OrdinalIgnoreCase))))
                    throw new InvalidDataException($"Unsupported nested field, file or internal link in '{name}'.");
                result.Add(name, value);
            }
            return result;
        }

        private static string PageDirectory(string path)
        {
            var parent = path[..path.LastIndexOf('/')];
            if (Path.GetFileName(path).StartsWith("paragraph-p", StringComparison.Ordinal)) return parent;
            if (Path.GetFileName(path).StartsWith("paragraph-c", StringComparison.Ordinal) &&
                Path.GetFileName(parent).StartsWith("grid-row-", StringComparison.Ordinal) && parent.Count(c => c == '/') >= 3)
                return parent[..parent.LastIndexOf('/')];
            throw new InvalidDataException($"Select a paragraph document, got {path}.");
        }

        private T Read<T>(string path, string? directory = null) where T : class
        {
            var file = directory ?? root;
            foreach (var part in path.Split('/'))
            {
                var next = Path.Combine(file, part);
                if (!Path.Exists(next) || File.GetAttributes(next).HasFlag(FileAttributes.ReparsePoint) ||
                    !Directory.EnumerateFileSystemEntries(file, part).Any(entry => Path.GetFileName(entry) == part))
                    throw new InvalidDataException($"Missing, misnamed or linked dependency '{path}'.");
                file = next;
            }
            var yaml = File.ReadAllText(file);
            return _reader.Deserialize<T>(yaml) ?? throw new InvalidDataException($"Empty document at '{path}'.");
        }

        private void Identity(Guid id, string path)
        {
            if (id == Guid.Empty || !_identities.TryAdd(id, path))
                throw new InvalidDataException($"Missing or repeated identity at '{path}'.");
        }

        private void Write(string path, object document)
        {
            if (!_written.Add(path)) throw new InvalidDataException($"Ambiguous output path '{path}'.");
            var file = Path.Combine(merge, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, _writer.Serialize(document).ReplaceLineEndings("\n"));
            _digests.Add(path, Digest(file));
        }
    }
}
