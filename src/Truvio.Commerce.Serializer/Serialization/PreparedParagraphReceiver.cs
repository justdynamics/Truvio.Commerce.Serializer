using System.Diagnostics;
using Dynamicweb.Content;
using Dynamicweb.Data;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using Truvio.Commerce.Serializer.Providers;
using Truvio.Commerce.Serializer.Reporting;

namespace Truvio.Commerce.Serializer.Serialization;

/// <summary>A reviewed mutation is a single command. Never route its preimage through ordinary merge.</summary>
internal static class PreparedParagraphReceiver
{
    internal static OrchestratorResult Execute(Manifest manifest, ParagraphChange change, string root,
        bool preview, Action<string>? log)
    {
        var watch = Stopwatch.StartNew();
        var entry = (ContentEntry)manifest.Entries.Single();
        ContentRecord record;
        try
        {
            var (wanted, row) = change.ReadTarget(manifest, root);
            var content = Path.Combine(root, "_content");
            ContentDeserializer.ValidatePreparedTarget(entry, content);
            var tree = new FileSystemStore().ReadTree(content, entry.AreaName);
            var templates = new TemplateAssetManifest();
            var dependencies = templates.Read(content) ?? throw new InvalidDataException("Missing template manifest.");
            var required = new TemplateReferenceScanner().Scan(tree.Pages);
            if (required.Count != dependencies.Count ||
                required.Any(t => dependencies.Count(d => d.Kind == t.Kind && d.Path == t.Path) != 1))
                throw new InvalidDataException("Template manifest differs from the reviewed dependencies.");
            var files = Dynamicweb.Core.SystemInformation.MapPath("/Files");
            var missing = templates.CollectMissing(files, dependencies);
            if (missing.Count != 0) throw new InvalidDataException(string.Join(" ", missing));
            ValidateTemplate(files, wanted.Template);
            if (Dynamicweb.Content.Items.ItemManager.Metadata.GetItemType(wanted.ItemType!) == null)
                throw new InvalidDataException("Missing Swift-v2_Text item type on target.");

            record = Apply(change, wanted, row, entry.AreaId, preview);
        }
        catch (Exception ex)
        {
            record = new ContentRecord("Paragraph", change.ParagraphId, "Failed", ex.Message);
        }
        log?.Invoke($"{(preview ? "[DRY-RUN] " : "")}{record.Action} paragraph {record.Id} {record.Reason}");
        return new OrchestratorResult
        {
            EntryOutcomes = [EntryOutcome.From(entry, Result(record), watch.Elapsed)]
        };
    }

    // The shared scanner lists item types and grid definitions. The Swift renderer also
    // needs the selected paragraph template in the design's item-specific folder.
    internal static void ValidateTemplate(string files, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || !ManifestFileValidation.SafePath(name) ||
            name.Contains('/') || !name.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(files, "Templates", "Designs", "Swift-v2", "Paragraph", "Swift-v2_Text", name)))
            throw new InvalidDataException("Missing or invalid Swift-v2_Text paragraph template.");
    }

    internal static ProviderDeserializeResult Result(ContentRecord record) => new()
    {
        TableName = "Content",
        Updated = record.Action == "Updated" ? 1 : 0,
        Deleted = record.Action == "Deleted" ? 1 : 0,
        Skipped = record.Action == "Preserved" ? 1 : 0,
        Failed = record.Action == "Failed" ? 1 : 0,
        Errors = record.Action == "Failed" ? [record.Reason ?? "Paragraph change failed."] : [],
        Records = [record]
    };

    internal static ContentRecord Decide(ParagraphChange change, SerializedParagraph wanted,
        SerializedParagraph? live, bool referenced, bool deleted = false)
    {
        ContentRecord Record(string action, string? reason = null) =>
            new("Paragraph", change.ParagraphId, action, reason);
        if (referenced)
            return Record("Failed", "Conflict: paragraph is global, linked to a language version or shares its item.");
        if (live == null || deleted && change.Operation != "delete")
            return Record("Failed", "Conflict: reviewed paragraph is absent.");
        var current = ParagraphChange.Fingerprint(live);
        if (change.Operation == "update" && current == ParagraphChange.Fingerprint(wanted))
            return Record("Preserved", "Already applied.");
        if (change.BeforeSha256 != current)
            return Record("Failed", "Conflict: live paragraph differs from the reviewed preimage. Review changes again.");
        if (change.Operation == "delete")
            return deleted ? Record("Preserved", "Matching paragraph already in the recycle bin.") : Record("Deleted");
        var allowed = live with
        {
            Header = wanted.Header,
            Fields = new(live.Fields) { ["Title"] = wanted.Fields["Title"], ["Text"] = wanted.Fields["Text"] }
        };
        if (change.Operation != "update" || ParagraphChange.Fingerprint(allowed) != ParagraphChange.Fingerprint(wanted))
            return Record("Failed", "Only heading, Title and Text may change.");
        return Record("Updated");
    }

    private static ContentRecord Apply(ParagraphChange change, SerializedParagraph wanted, SerializedGridRow? row,
        int areaId, bool preview)
    {
        // The write takes its own locked snapshot even if a preview just succeeded.
        // Hold paragraph, dependency and item locks until the normal DW services have saved and been verified.
        int? invalidate = null;
        try
        {
            using var scope = preview ? null : Helpers.CreateTransactionScope();
            var target = Read(change, wanted, row, areaId, !preview);
            var record = Decide(change, wanted, target?.Snapshot, target?.Referenced == true, target?.Deleted == true);
            if (preview || target == null || record.Action is "Preserved" or "Failed")
            {
                scope?.Complete();
                return record;
            }
            var paragraph = target.Paragraph!;
            invalidate = paragraph.ID;
            if (record.Action == "Deleted")
                Services.Paragraphs.Delete(paragraph.ID);
            else
            {
                var item = Services.Items.GetItem(paragraph.ItemType!, paragraph.ItemId!)
                    ?? throw new InvalidDataException("Missing text item.");
                item.DeserializeFrom(new Dictionary<string, object?>
                    { ["Title"] = wanted.Fields["Title"], ["Text"] = wanted.Fields["Text"] });
                using (var context = new Dynamicweb.Content.Items.ItemContext())
                    item.Save(context);
                paragraph.Header = wanted.Header ?? "";
                DerivedColumnGuard.ForHost().SaveParagraph(paragraph);
            }
            var after = Read(change, wanted, row, areaId, true);
            if (after == null || after.Deleted != (record.Action == "Deleted") ||
                ParagraphChange.Fingerprint(after.Snapshot) != ParagraphChange.Fingerprint(wanted))
                throw new InvalidDataException("The stored paragraph did not match the reviewed result.");
            scope!.Complete();
            return record;
        }
        finally
        {
            // ClearCache can read the database. Dispose the transaction first, including
            // on rollback, so a completed ambient scope cannot turn a commit into an error.
            if (invalidate is int id) Services.Paragraphs.ClearCache(id);
        }
    }

    private sealed record Target(Paragraph? Paragraph, SerializedParagraph Snapshot, bool Referenced, bool Deleted);

    private static Target? Read(ParagraphChange change, SerializedParagraph wanted, SerializedGridRow? row,
        int areaId, bool write)
    {
        // Read by identity across the site. A move must fail instead of looking like an already applied delete.
        // Only fixed SQL identifiers and lock hints are composed here. The GUID is a bound parameter.
        var hint = write ? " WITH (UPDLOCK,HOLDLOCK)" : "";
        var sql = """
            SELECT p.ParagraphID, p.ParagraphHeader, p.ParagraphItemId, t.[Id], t.[Title], t.[Text], t.[Subtitle],
                CASE WHEN p.ParagraphGlobalID > 0 OR p.ParagraphMasterParagraphID > 0 OR EXISTS (
                    SELECT 1 FROM [Paragraph] r/*lock*/ WHERE r.ParagraphID <> p.ParagraphID AND
                        (r.ParagraphGlobalID = p.ParagraphID OR r.ParagraphMasterParagraphID = p.ParagraphID OR
                         (r.ParagraphItemType = p.ParagraphItemType AND r.ParagraphItemId = p.ParagraphItemId)))
                    THEN 1 ELSE 0 END,
                p.ParagraphDeleted, p.ParagraphTemplate, p.ParagraphGridRowId, p.ParagraphGridRowColumn,
                p.ParagraphContainer, pg.PageUniqueId, pg.PageAreaId, g.GridRowUniqueId,
                g.GridRowDefinitionId, g.GridRowItemType
            FROM [Paragraph] p/*lock*/
            LEFT JOIN [ItemType_Swift-v2_Text] t/*lock*/ ON t.Id = TRY_CONVERT(int,p.ParagraphItemId)
                AND p.ParagraphItemType = 'Swift-v2_Text'
            LEFT JOIN [Page] pg/*lock*/ ON pg.PageID = p.ParagraphPageID AND pg.PageDeleted = 0
            LEFT JOIN [GridRow] g/*lock*/ ON g.GridRowId = p.ParagraphGridRowId
                AND g.GridRowPageId = pg.PageID AND g.GridRowDeleted = 0
            WHERE p.ParagraphUniqueId = {0}
            """.Replace("/*lock*/", hint);
        int id;
        string itemId;
        bool referenced, deleted;
        SerializedParagraph snapshot;
        using (var reader = Database.CreateDataReader(CommandBuilder.Create(sql, change.ParagraphId.ToString("D"))))
        {
            if (!reader.Read()) return null;
            if (reader.IsDBNull(3)) throw new InvalidDataException("Conflict: missing Swift-v2_Text item.");
            string Value(int column) => reader.GetValue(column).ToString() ?? "";
            id = reader.GetInt32(0);
            itemId = Value(2);
            referenced = reader.GetInt32(7) != 0;
            deleted = Convert.ToBoolean(reader["ParagraphDeleted"]);
            // Resolve placement in the same transaction as the fields, including for a retry
            // after a soft delete. The normal paragraph cache excludes recycled records.
            string Column(string name) => reader[name].ToString() ?? "";
            if (!Guid.TryParse(Column("PageUniqueId"), out var pageId) || pageId != change.PageId ||
                Convert.ToInt32(reader["PageAreaId"]) != areaId || Column("ParagraphTemplate") != wanted.Template)
                throw new InvalidDataException("Conflict: target page, area or template changed.");
            if (row == null)
            {
                if (Column("ParagraphGridRowId") is not ("" or "0") ||
                    Column("ParagraphContainer") != (wanted.Container ?? ""))
                    throw new InvalidDataException("Conflict: page-level paragraph placement changed.");
            }
            else if (!Guid.TryParse(Column("GridRowUniqueId"), out var rowId) || rowId != row.Id ||
                Column("GridRowDefinitionId") != row.DefinitionId || Column("GridRowItemType") != (row.ItemType ?? "") ||
                Convert.ToInt32(reader["ParagraphGridRowColumn"]) != wanted.ColumnId)
                throw new InvalidDataException("Conflict: paragraph row, definition or column changed.");
            snapshot = wanted with
            {
                Header = Value(1),
                Fields = new() { ["Title"] = Value(4), ["Text"] = Value(5), ["Subtitle"] = Value(6) }
            };
            if (reader.Read()) throw new InvalidDataException("Conflict: duplicate paragraph identity.");
        }
        if (deleted) return new Target(null, snapshot, referenced, true);
        if (write) Services.Paragraphs.ClearCache(id);
        var paragraph = Services.Paragraphs.GetParagraph(id);
        if (paragraph == null || paragraph.UniqueId != change.ParagraphId || paragraph.ItemId != itemId ||
            paragraph.Page?.UniqueId != change.PageId || paragraph.Page.AreaId != areaId ||
            paragraph.Page.ApprovalType != 0 || paragraph.ItemType != wanted.ItemType ||
            (paragraph.Template ?? "") != (wanted.Template ?? "") ||
            !string.IsNullOrEmpty(paragraph.ModuleSystemName) || !string.IsNullOrEmpty(paragraph.ModuleSettings))
            throw new InvalidDataException("Conflict: paragraph page, approval, schema, module or template changed.");
        return new Target(paragraph, snapshot, referenced, false);
    }
}
