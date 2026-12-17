using System.Text.Json;
using System.Text.RegularExpressions;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Truvio.Commerce.Serializer.Serialization;

public sealed record ReleaseField(string Name, string? Before, string? After);
public sealed record ReleaseDependency(string Path, string Reason);
public sealed record ReleaseTarget(string Action, string Reason, IReadOnlyDictionary<string, string?>? Values = null);
public sealed record ReleaseChange(
    Guid Id, string Operation, string Path, string Label, string Area, string Page, string Breadcrumb,
    string ItemType, Guid PageId, Guid? RowId, int? ColumnId, IReadOnlyList<ReleaseField> Fields,
    IReadOnlyList<ReleaseDependency> Dependencies, IReadOnlyList<string> Blockers, IReadOnlyList<string> Warnings,
    ReleaseTarget Staging, ReleaseTarget Production, bool SwiftRow);

/// <summary>
/// Offline comparison of trusted, fixed export roots containing _content. A proposed delete still needs
/// explicit selection and approval. Snapshot predictions cannot replace a live, strict merge preview.
/// Render all returned strings as text, including HTML in the editorial fields.
/// </summary>
public static class ReleaseReview
{
    private const int MaxChanges = 100;
    private const int MaxDisplay = 4096;
    private const string Hidden = "[hidden]";
    private static readonly Regex Sensitive = new(
        @"(?:password|passwd|secret|token|api[-_ ]?key|connectionstring|authorization|signature|[?&]sig)\s*[:=]|\bbearer\s+\S+|-----BEGIN .*PRIVATE KEY|://[^/\s]+:[^/\s]+@",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex Link = new(
        @"(?:href|src)\s*=|https?://|mailto:|/Files/|Default\.aspx\?", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    public static IReadOnlyList<ReleaseChange> Compare(string baseline, string candidate,
        string? staging, string? production, int areaId)
    {
        if (areaId < 1) throw new ArgumentOutOfRangeException(nameof(areaId));
        var before = Load(baseline, "baseline");
        var next = Load(candidate, "candidate");
        var changes = new List<(Item? Old, Item? New, string Operation)>();
        foreach (var id in before.Items.Keys.Union(next.Items.Keys))
        {
            var old = before.Items.GetValueOrDefault(id);
            var current = next.Items.GetValueOrDefault(id);
            var operation = old == null ? "create" : current == null ? "delete" :
                Moved(old, current) ? "move" : Equivalent(old.Data, current.Data) ? null : "update";
            if (operation == null) continue;
            changes.Add((old, current, operation));
            if (changes.Count > MaxChanges)
                throw new InvalidDataException($"More than {MaxChanges} paragraph changes. Split the review into smaller exports of the same scope.");
        }
        if (changes.Count == 0) return [];

        var stage = TargetSnapshot(staging);
        var prod = TargetSnapshot(production);
        return changes.OrderBy(c => (c.New ?? c.Old!).Path, StringComparer.Ordinal).ThenBy(c => c.Operation)
            .Select(c => Review(c.Old, c.New, c.Operation, before, next, stage, prod, areaId)).ToArray();
    }

    private static ReleaseChange Review(Item? old, Item? current, string operation,
        Snapshot baseline, Snapshot candidate, Snapshot? staging, Snapshot? production, int areaId)
    {
        var item = current ?? old!;
        var id = item.Data.ParagraphUniqueId;
        var blockers = new List<string>();
        var warnings = new List<string>();
        var before = old?.Values();
        var after = current?.Values();
        var fields = (after ?? before!).Keys.Select(name =>
            new ReleaseField(name, before?.GetValueOrDefault(name), after?.GetValueOrDefault(name))).ToArray();
        if (operation == "move")
            blockers.Add("The paragraph moved or changed placement. Review the old and new locations separately.");
        if (operation == "create" && baseline.Paths.Contains(item.Path)
            || operation == "delete" && candidate.Paths.Contains(item.Path))
            blockers.Add("A different paragraph GUID occupies this path. Review the identity change separately.");
        if (fields.Any(f => f.Before == Hidden || f.After == Hidden) || item.Data.Fields.Keys.Any(IsSensitiveKey))
            blockers.Add("Potentially sensitive values are hidden. Remove them from the export before preparing a release.");
        if (item.Data.Fields.Values.OfType<string>().Any(s => Link.IsMatch(s)))
            warnings.Add("Review linked content and assets separately. The package cannot verify external references.");
        if (item.Data.Fields.Keys.Any(k => k is not ("Title" or "Subtitle" or "Text")))
            warnings.Add("Additional field values are hidden. Review the selected YML in Git for links and private data.");
        if (operation == "delete")
            warnings.Add("Confirm the same export scope and explicitly approve removal. Check references outside this export.");
        if (operation is "update" or "delete" && item.Data.ItemType == "Swift-v2_Text" &&
            (string.IsNullOrWhiteSpace(item.Data.Template) || item.Data.Template.Contains('/') ||
             !item.Data.Template.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase)))
            blockers.Add("A reviewed Swift text change requires a paragraph template filename ending in .cshtml.");

        PreparedPackage? package = null;
        if (blockers.Count == 0)
        {
            try
            {
                var scratch = Directory.CreateTempSubdirectory("serializer-review-");
                try
                {
                    package = PreparePackage.Build(candidate.Root, areaId, [item.Path],
                        Path.Combine(scratch.FullName, "package"), operation,
                        operation == "create" ? null : baseline.Root, DateTimeOffset.UnixEpoch);
                }
                finally
                {
                    // Only remove the private, generated directory. No export or supplied path is a cleanup target.
                    scratch.Delete(recursive: true);
                }
            }
            catch (Exception e) when (InputError(e))
            {
                blockers.Add(PreparationFailure(e));
            }
        }

        var dependencies = package?.Dependencies.Select(path => new ReleaseDependency(path, Path.GetFileName(path) switch
        {
            "area.yml" => "Match the existing website by its area GUID.",
            "page.yml" when path == item.PagePath + "/page.yml" => "Identify the existing page without changing its content.",
            "page.yml" => "Resolve the ancestor page by GUID.",
            "grid-row.yml" => "Resolve the grid row, definition and target column.",
            "templates.manifest.yml" => "Check required item types and grid definitions. Deploy template files separately.",
            _ => "Required by the prepared merge."
        })).ToArray() ?? [];

        var parts = item.PagePath.Split('/');
        var label = new[] { item.Data.Header, item.Field("Title"), item.Data.ItemType }
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "Paragraph";
        return new ReleaseChange(id, operation, item.Path, Display(label, 160)!, parts[1], parts[^1],
            string.Join(" › ", parts.Skip(1)), Display(item.Data.ItemType, 160) ?? "", item.PageId,
            item.Row?.Id, item.Data.ColumnId, fields, dependencies, blockers, warnings,
            Predict("Staging", staging), Predict("Production", production), item.Row?.ItemType == "Swift-v2_Row");

        ReleaseTarget Predict(string name, Snapshot? target)
        {
            if (target == null) return new("unknown", "No readable snapshot. Obtain a fresh target export.");
            var found = target.Items.GetValueOrDefault(id);
            ReleaseTarget Result(string action, string reason) => new(action, reason, found?.Values());
            if (package == null) return Result("unknown", "Resolve the source blockers before previewing this target.");
            var area = target.Areas.FirstOrDefault(a => a.Value == item.AreaId).Key;
            if (area == null) return Result("conflict", "The expected area GUID is missing from this snapshot.");
            foreach (var path in package.Dependencies.Where(p => p.EndsWith("/page.yml", StringComparison.Ordinal)))
            {
                var pageId = candidate.Pages[Parent(path)];
                if (!target.Pages.Any(p => p.Value == pageId && p.Key.StartsWith(area + "/", StringComparison.Ordinal)))
                    return Result("conflict", "A required page or ancestor is missing from this target area.");
            }
            if (found != null && (found.AreaId != item.AreaId || found.PageId != item.PageId))
                return Result("conflict", "The paragraph GUID is on another page or area.");
            var missingRow = false;
            if (item.Row is { } row)
            {
                var rowOnTarget = target.Rows.FirstOrDefault(r => r.Value.Id == row.Id);
                missingRow = rowOnTarget.Value == null;
                if (missingRow && operation != "create")
                    return Result("conflict", "The reviewed grid row is missing on this target.");
                if (rowOnTarget.Value is { } grid &&
                    (target.Pages.GetValueOrDefault(Parent(rowOnTarget.Key)) != item.PageId ||
                    grid.DefinitionId != row.DefinitionId || grid.ItemType != row.ItemType ||
                    grid.Columns.Count(c => c.Id == item.Data.ColumnId) != 1))
                    return Result("conflict", "The grid row, definition or column differs on this target.");
            }
            if (operation == "create")
            {
                if (found != null)
                    return Result("preserved", Equivalent(item.Data, found.Data) && item.Row?.Id == found.Row?.Id
                        ? "The paragraph already exists. Merge keeps it."
                        : "This GUID already exists with different content or placement. Merge keeps the target version.");
                if (item.Row?.ItemType == "Swift-v2_Row" && target.Items.Values.Any(p =>
                    p.Row?.Id == item.Row.Id && p.Data.ColumnId == item.Data.ColumnId))
                {
                    const string warning = "The Swift column is occupied. Only one paragraph may be visible. Select an empty column or a new row.";
                    warnings.Add($"{name}: {warning}");
                    return Result("conflict", warning);
                }
                return Result("create", missingRow ? "Create the missing grid row and the paragraph." :
                    "Create the paragraph and preserve existing content.");
            }

            if (found == null)
                return operation == "delete"
                    ? Result("unknown", "The paragraph is absent. A snapshot cannot confirm a matching recycle-bin record.")
                    : Result("conflict", "The reviewed paragraph is missing from this target.");
            if (found.Row?.Id != item.Row?.Id || found.Data.ColumnId != item.Data.ColumnId ||
                item.Row == null && (found.Data.Container ?? "") != (item.Data.Container ?? ""))
                return Result("conflict", "The paragraph placement has changed on this target.");
            try
            {
                // Same fingerprint and decision as the receiver. Snapshot exports cannot prove
                // service metadata, inbound references, approval state or a recycle-bin entry.
                var record = PreparedParagraphReceiver.Decide(package.ParagraphChange!, item.Data, found.Data, referenced: false);
                return record.Action switch
                {
                    "Updated" => Result("update", "The target matches the reviewed original. Apply the selected text changes."),
                    "Deleted" => Result("delete", "The target matches the reviewed original. Explicit deletion would remove it."),
                    "Preserved" => Result("preserved", "The target already contains the requested values."),
                    _ => Result("conflict", "Target fields differ from the reviewed original. Reconcile with the editor.")
                };
            }
            catch (InvalidDataException)
            {
                return Result("conflict", "This target no longer matches the supported text paragraph schema.");
            }
        }
    }

    // Keep errors actionable without returning arbitrary YAML, file contents or filesystem paths.
    private static string PreparationFailure(Exception e)
    {
        if (e is not InvalidDataException) return "Preparation failed. Check the selected documents and their dependencies.";
        var message = e.Message;
        if (message.Contains("grid-row.yml") || message.StartsWith("Column or sort order", StringComparison.Ordinal))
            return "Check the required grid row, definition and column. Review row changes separately.";
        if (message.Contains("template", StringComparison.OrdinalIgnoreCase))
            return "Check the paragraph template and required references in templates.manifest.yml.";
        if (message.Contains("page.yml") || message.Contains("page identity"))
            return "A required page or ancestor is missing or its identity changed.";
        if (message.Contains("area.yml") || message.Contains("area identity"))
            return "The area reference is missing or its GUID changed.";
        if (message.Contains("Swift-v2_Text"))
            return "Update and delete support a Swift-v2_Text paragraph with Title, Text and optional unchanged Subtitle.";
        if (message.Contains("heading, title"))
            return "Only the heading, item title and text may be updated. Review other field changes separately.";
        if (message.Contains("still present") || message.Contains("before deleting"))
            return "The paragraph is still present or referenced in the candidate. Resolve references before deletion.";
        if (message.Contains("Unsupported") || message.Contains("another page"))
            return "Check for unsupported linked content, nested fields, file references, permissions or module settings.";
        return "PreparePackage rejected this selection. Check its path, GUIDs and required references.";
    }

    private static string Parent(string path) => path[..path.LastIndexOf('/')];

    private static bool Moved(Item old, Item current) =>
        old.Path != current.Path || old.Data.ColumnId != current.Data.ColumnId ||
        old.PageId != current.PageId && old.PageId != Guid.Empty && current.PageId != Guid.Empty ||
        old.Row != null && current.Row != null && old.Row.Id != current.Row.Id ||
        (old.Data.Container ?? "") != (current.Data.Container ?? "");

    private static bool Equivalent(SerializedParagraph before, SerializedParagraph after) =>
        JsonSerializer.Serialize(before) == JsonSerializer.Serialize(after);

    private static bool IsSensitiveKey(string key) => Sensitive.IsMatch(key + "=");

    private static string? Display(string? value, int limit = MaxDisplay)
    {
        if (value == null) return null;
        if (Sensitive.IsMatch(value)) return Hidden;
        if (value.Length <= limit) return value;
        return value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)] + "…";
    }

    private sealed record Item(string Path, string PagePath, Guid AreaId, Guid PageId, SerializedGridRow? Row,
        SerializedParagraph Data)
    {
        public string? Field(string name) => Data.Fields.GetValueOrDefault(name) as string;
        public Dictionary<string, string?> Values() => new()
        {
            ["Heading"] = Display(Data.Header),
            ["Title"] = Display(Field("Title")),
            ["Text"] = Display(Field("Text")),
            ["Subtitle"] = Display(Field("Subtitle")),
            ["Template"] = Display(Data.Template),
            ["Item type"] = Display(Data.ItemType),
            ["Column"] = Data.ColumnId?.ToString(),
            ["Path"] = Path
        };
    }

    private sealed class Snapshot(string root)
    {
        public string Root { get; } = root;
        public Dictionary<string, Guid> Areas { get; } = new();
        public Dictionary<string, Guid> Pages { get; } = new();
        public Dictionary<string, SerializedGridRow> Rows { get; } = new();
        public Dictionary<Guid, Item> Items { get; } = new();
        public HashSet<string> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static Snapshot? TargetSnapshot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        try { return Load(root, "target"); }
        catch (InvalidDataException) { return null; }
    }

    private static bool InputError(Exception e) => e is InvalidDataException or IOException or UnauthorizedAccessException
        or YamlException or JsonException or ArgumentException or InvalidOperationException or FormatException;

    private static Snapshot Load(string root, string name)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(root);
            var snapshot = new Snapshot(Path.GetFullPath(root));
            var content = new DirectoryInfo(Path.Combine(snapshot.Root, "_content"));
            for (var dir = content; dir != null; dir = dir.Parent)
                if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException();

            var reader = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
                .WithDuplicateKeyChecking().Build();
            var paragraphs = new List<(string Path, SerializedParagraph Data)>();
            var identities = new HashSet<Guid>();
            Guid Identity(Guid value) => value != Guid.Empty && identities.Add(value) ? value :
                throw new InvalidDataException();

            var pending = new Stack<DirectoryInfo>();
            pending.Push(content);
            long bytes = 0;
            int files = 0;
            while (pending.TryPop(out var folder))
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in folder.EnumerateFileSystemInfos())
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || !names.Add(entry.Name))
                        throw new InvalidDataException();
                    var path = Path.GetRelativePath(snapshot.Root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                    if (!ManifestFileValidation.SafePath(path) || Sensitive.IsMatch(path))
                        throw new InvalidDataException();
                    if (entry is DirectoryInfo directory)
                    {
                        pending.Push(directory);
                        continue;
                    }
                    if (entry is not FileInfo file || !file.Extension.Equals(".yml", StringComparison.OrdinalIgnoreCase)) continue;
                    if (++files > 20_000 || file.Length > 16L * 1024 * 1024 || (bytes += file.Length) > 256L * 1024 * 1024)
                        throw new InvalidDataException();

                    T Read<T>() where T : class => reader.Deserialize<T>(File.ReadAllText(file.FullName)) ??
                        throw new InvalidDataException();

                    if (file.Name == "area.yml")
                        snapshot.Areas.Add(Parent(path), Identity(Read<SerializedArea>().AreaId));
                    else if (file.Name == "page.yml")
                        snapshot.Pages.Add(Parent(path), Identity(Read<SerializedPage>().PageUniqueId));
                    else if (file.Name == "grid-row.yml")
                    {
                        var row = Read<SerializedGridRow>();
                        if (row.Columns == null || row.Columns.Any(c => c == null)) throw new InvalidDataException();
                        Identity(row.Id);
                        snapshot.Rows.Add(Parent(path), row);
                    }
                    else if (file.Name.StartsWith("paragraph-", StringComparison.OrdinalIgnoreCase))
                    {
                        var paragraph = Read<SerializedParagraph>();
                        Identity(paragraph.ParagraphUniqueId);
                        if (paragraph.Fields == null || paragraph.Permissions == null || path.Count(c => c == '/') < 3)
                            throw new InvalidDataException();
                        paragraphs.Add((path, paragraph));
                        snapshot.Paths.Add(path);
                    }
                }
            }

            foreach (var (path, paragraph) in paragraphs)
            {
                var folder = Parent(path);
                var grid = Path.GetFileName(path).StartsWith("paragraph-c", StringComparison.OrdinalIgnoreCase);
                var page = grid ? Parent(folder) : folder;
                var area = "_content/" + path.Split('/')[1];
                var pageId = snapshot.Pages.GetValueOrDefault(page);

                // Source instance IDs and audit fields are local metadata. Keep every other
                // field for comparison, including unsupported fields that must block an update.
                var fields = paragraph.Fields.Where(f => f.Key is not ("Id" or "Sort" or "ItemInstanceType"))
                    .Where(f => f.Key != "GlobalRecordPageGuid" || !string.IsNullOrWhiteSpace(f.Value?.ToString())
                        && (!Guid.TryParse(f.Value?.ToString(), out var owner) || owner != pageId))
                    .OrderBy(f => f.Key, StringComparer.Ordinal).ToDictionary(f => f.Key, f => f.Value);
                var data = paragraph with
                {
                    Ownership = null, SourceParagraphId = null, CreatedBy = null, UpdatedBy = null,
                    CreatedDate = null, UpdatedDate = null, Fields = fields
                };
                snapshot.Items.Add(paragraph.ParagraphUniqueId, new Item(path, page,
                    snapshot.Areas.GetValueOrDefault(area), pageId, grid ? snapshot.Rows.GetValueOrDefault(folder) : null, data));
            }
            return snapshot;
        }
        catch (Exception e) when (InputError(e))
        {
            throw new InvalidDataException($"Cannot read the {name} export. Check _content, valid YML, unique GUIDs and unlinked paths. " +
                "Split large snapshots into matching scopes of at most 20,000 YML files, 16 MiB per file and 256 MiB total.");
        }
    }
}
