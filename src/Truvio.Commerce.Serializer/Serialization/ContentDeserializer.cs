using Dynamicweb.Content;
using Dynamicweb.Data;
using Truvio.Commerce.Serializer.Configuration;
using Truvio.Commerce.Serializer.Infrastructure;
using Truvio.Commerce.Serializer.Models;
using Truvio.Commerce.Serializer.Providers.SqlTable;

namespace Truvio.Commerce.Serializer.Serialization;

/// <summary>
/// Orchestrates the disk-to-Truvio Commerce deserialization pipeline:
/// reads YAML files via FileSystemStore.ReadTree(), resolves GUID identity against
/// the target database, writes items in dependency order (Area > Pages > GridRows > Paragraphs),
/// supports dry-run mode with field-level diffs, and handles errors with cascade-skip semantics.
///
/// <para>
/// Phase 44 / CONVERGE-01 + D-04: pivoted from <see cref="SerializerConfiguration"/>-driven
/// dispatch (predicate list inside config) to a single <see cref="ContentEntry"/> per call.
/// One area's worth of work per <see cref="Deserialize"/> invocation — the orchestrator
/// invokes this once per <see cref="ContentEntry"/> in the manifest. The synthetic predicate
/// at the previous <c>ContentProvider.Deserialize</c> call site is gone.
/// </para>
/// </summary>
public class ContentDeserializer
{
    private readonly List<PendingEcomLanguageCheck> _pendingEcomLanguageChecks = new();

    /// <summary>
    /// Engine issue #35: language-layer areas whose <c>AreaEcomLanguageID</c> was not on target
    /// when the area was written. The check is not final here: LINK-02 runs Content entries ahead
    /// of the SqlTable entries, so the same package's <c>EcomLanguages</c> rows may land later in
    /// the run. The orchestrator re-checks these after every entry has run and warns only then.
    /// </summary>
    public IReadOnlyList<PendingEcomLanguageCheck> PendingEcomLanguageChecks => _pendingEcomLanguageChecks;

    /// <summary>
    /// Engine issue #13, PR #26 review fix: the host page ids a destination-read link may
    /// legitimately hold. These are the pages whose GUID appears in this run's YAML set (every
    /// area under the content root plus sibling-mode pages) and that exist on the target, so
    /// they cover the map's target ids, pages this run or a prior run of the same composition
    /// wrote, and owned pages without a SourcePageId. Unrelated host pages are NOT included, so
    /// an unresolvable source id that collides with one still warns and escalates under strict.
    /// </summary>
    internal static HashSet<int> OwnedLocalPageIds(
        IEnumerable<SerializedPage> yamlPages,
        IReadOnlyDictionary<Guid, int> guidCache)
    {
        var ids = new HashSet<int>();
        var stack = new Stack<SerializedPage>(yamlPages);
        while (stack.Count > 0)
        {
            var page = stack.Pop();
            if (page.PageUniqueId != Guid.Empty && guidCache.TryGetValue(page.PageUniqueId, out var id))
                ids.Add(id);
            foreach (var child in page.Children)
                stack.Push(child);
        }
        return ids;
    }

    private readonly ContentEntry _entry;
    private readonly string _contentRoot;
    private readonly IReadOnlyDictionary<string, List<string>>? _excludeFieldsByItemType;
    private readonly IContentStore _store;
    private readonly Action<string>? _log;
    private readonly bool _isDryRun;
    private readonly string? _filesRoot;
    private readonly ConflictStrategy _conflictStrategy;
    private readonly TargetSchemaCache _schemaCache;
    private readonly PermissionMapper _permissionMapper;
    private readonly TemplateAssetManifest _templateManifest;
    private readonly StrictModeEscalator _templateEscalator;
    // Phase 38 A.2 (D-38-05): test seam for Area SQL write paths so the
    // SET IDENTITY_INSERT [Area] ON/OFF wrapping can be asserted without a live DB.
    // Production default: DwSqlExecutor (wraps Dynamicweb.Data.Database.ExecuteNonQuery).
    private readonly ISqlExecutor _sqlExecutor;
    // Issue #42: answers "is this item type registered on the host?" for the area item-type
    // guard. Production default reads Dynamicweb's ItemManager metadata; tests inject a fake.
    private readonly Func<string, bool> _itemTypeExists;

    /// <summary>R2: what Merge filled on existing documents; the link pass resolves only that.</summary>
    private readonly MergeLinkScope _mergeLinkScope = new();

    /// <summary>
    /// Content ownership R7: writes the item lists a paragraph or page document carries, by the
    /// document's lifecycle, and remembers the entries it wrote for the link pass.
    /// </summary>
    private readonly ItemListWriter _itemLists;

    /// <summary>
    /// Every paragraph and page save goes through this guard, so the header, menu text and sort
    /// the writer set are what the row holds afterwards (the platform's save re-derives them from
    /// the item title and replaces a sort of 0; see <see cref="DerivedColumnGuard"/>).
    /// </summary>
    private readonly DerivedColumnGuard _derivedColumns;

    /// <summary>
    /// When <see cref="ConflictStrategy.DestinationWins"/> (Merge mode), pages whose
    /// <c>PageUniqueId</c> is already present on target are field-level filled from the Merge
    /// YAML: scalars, sub-object DTO properties, ItemFields, and PropertyItem fields each
    /// honor <see cref="MergePredicate.IsUnsetForMerge(object?)"/>. Only fields
    /// that are NULL or at the type default on target are filled from YAML; destination tweaks
    /// already set on target survive intrinsically. Page permissions are never touched on the
    /// Merge UPDATE path.
    /// </summary>
    /// <param name="entry">Manifest entry for the single area subtree to deserialize.
    /// Carries AreaId, Path, PageId, AcknowledgedOrphanPageIds, ExcludeAreaColumns, and
    /// ExcludeFields (the latter promoted from <c>ProviderPredicateDefinition.ExcludeFields</c>
    /// per Phase 44 D-04 / BLOCKER 2).</param>
    /// <param name="contentRoot">Filesystem root containing the per-area YAML subtrees
    /// (replaces the pre-pivot <c>SerializerConfiguration.OutputDirectory</c>).</param>
    /// <param name="excludeFieldsByItemType">Optional by-ItemType field exclusions threaded
    /// from the orchestrator (envelope-level per MANIFEST-05). Null/empty → no by-type
    /// exclusions; preserved exactly to keep the Replace-side area-creation path's exclusion
    /// semantics identical.</param>
    /// <param name="schemaCache">
    /// Shared target-schema cache used by the Area write path for schema-drift tolerance and
    /// YAML→CLR type coercion (Phase 37-02). Defaults to a new instance backed by the live
    /// INFORMATION_SCHEMA query loader.
    /// </param>
    /// <param name="sqlExecutor">
    /// Phase 38 A.2 (D-38-05): optional test seam for the Area write paths. Production callers
    /// pass <c>null</c> to get a <see cref="DwSqlExecutor"/> wrapping the live Dynamicweb.Data.Database
    /// static API. Tests inject a Moq&lt;ISqlExecutor&gt; to capture CommandBuilder text and
    /// assert on the SET IDENTITY_INSERT [Area] ON/INSERT/OFF ordering.
    /// </param>
    /// <param name="itemTypeExists">
    /// Issue #42: optional test seam for the area item-type guard. Production callers pass
    /// <c>null</c> to check Dynamicweb's registered item types
    /// (<c>ItemManager.Metadata.GetItemType</c>).
    /// </param>
    public ContentDeserializer(
        ContentEntry entry,
        string contentRoot,
        IContentStore? store = null,
        Action<string>? log = null,
        bool isDryRun = false,
        string? filesRoot = null,
        ConflictStrategy conflictStrategy = ConflictStrategy.SourceWins,
        TargetSchemaCache? schemaCache = null,
        // Phase 38 A.2 (D-38-05): test seam for Area write paths.
        ISqlExecutor? sqlExecutor = null,
        // Phase 44 / D-04: envelope-level by-ItemType field exclusions threaded from
        // SerializerOrchestrator (MANIFEST-05). Optional; null/empty = no by-type exclusions.
        IReadOnlyDictionary<string, List<string>>? excludeFieldsByItemType = null,
        Func<string, bool>? itemTypeExists = null,
        // Content ownership R7: test seam for the item list writes. Production callers pass
        // null and get the Dynamicweb item list host.
        IItemListHost? itemListHost = null)
    {
        _entry = entry ?? throw new ArgumentNullException(nameof(entry));
        _contentRoot = contentRoot ?? throw new ArgumentNullException(nameof(contentRoot));
        _excludeFieldsByItemType = excludeFieldsByItemType;
        _store = store ?? new FileSystemStore();
        _log = log;
        _isDryRun = isDryRun;
        _filesRoot = filesRoot;
        _conflictStrategy = conflictStrategy;
        _permissionMapper = new PermissionMapper(log);
        _schemaCache = schemaCache ?? new TargetSchemaCache();
        _templateManifest = new TemplateAssetManifest();
        // Phase 37-05: manifest validation uses a lenient escalator by default — the
        // orchestrator's strict-mode wrapper (Phase 37-04) will intercept the WARNING
        // lines and escalate them at end-of-run when strict mode is active.
        _templateEscalator = new StrictModeEscalator(strict: false, log: _log);
        // Phase 38 A.2 (D-38-05): default SqlExecutor wraps Dynamicweb.Data.Database.
        _sqlExecutor = sqlExecutor ?? new DwSqlExecutor();
        _itemTypeExists = itemTypeExists ?? IsItemTypeRegistered;
        _derivedColumns = DerivedColumnGuard.ForHost(log);

        var entryExcludeFields = _entry.ExcludeFields.Count > 0
            ? new HashSet<string>(_entry.ExcludeFields, StringComparer.OrdinalIgnoreCase)
            : null;
        _itemLists = new ItemListWriter(
            itemListHost ?? new DwItemListHost(log),
            // A list entry's fields are written by the same two writers as a paragraph's.
            (itemType, itemId, fields, protectedFields) => SaveItemFields(itemType, itemId, fields, protectedFields),
            (itemType, itemId, fields, excludedFields) =>
            {
                var left = 0;
                return MergeItemFields(itemType, itemId, fields, excludedFields, ref left);
            },
            itemType => ExclusionMerger.ForItemType(
                entryExcludeFields,
                _excludeFieldsByItemType is { Count: > 0 } ? _excludeFieldsByItemType : null,
                itemType),
            log,
            isDryRun,
            isDryRun ? ResolveLinksForDryRunDiff : null);
    }

    /// <summary>
    /// Owner decision D: a list entry's fields as the link pass would leave them, for the dry-run diff.
    /// </summary>
    private Dictionary<string, object> ResolveLinksForDryRunDiff(string itemType, Dictionary<string, object> fields)
    {
        var referenceFields = ReferenceFieldLookup.For(itemType, null);
        var resolved = ResolveLinkFields(fields.Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value)),
            DryRunTarget().Resolver, _ => string.Empty, referenceFields?.EditorFields, referenceFields?.OptionFields);
        if (resolved.Count == 0)
            return fields;
        var copy = new Dictionary<string, object>(fields, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in resolved)
            if (value is not null)
                copy[name] = value;
        return copy;
    }

    /// <summary>
    /// Content ownership R7: delivers the item lists a paragraph or page document carries onto
    /// that document's item, by the document's lifecycle. Returns how much the host changed
    /// (0 when the lists were already as delivered). A document without <c>itemLists</c>
    /// (every document written through 1.0.9-beta) is left to the fields alone.
    /// </summary>
    private ItemListWriteResult ApplyItemLists(
        string? itemType,
        string? itemId,
        string ownerKey,
        string ownerLabel,
        Dictionary<string, SerializedItemList>? lists,
        Dictionary<string, SerializedItemListOptions>? options,
        ItemListLifecycle lifecycle)
    {
        if (lists is null || lists.Count == 0)
            return new ItemListWriteResult { CountsOverwrites = _isDryRun };
        if (string.IsNullOrEmpty(itemType) || string.IsNullOrEmpty(itemId))
            throw new InvalidOperationException(
                $"{ownerLabel} carries item lists ({string.Join(", ", lists.Keys)}) but has no item on this host to hold them.");

        return _itemLists.Apply(new ItemListOwner(itemType, itemId, ownerKey, ownerLabel), lists, options, lifecycle);
    }

    /// <summary>Content ownership R7: list counts of documents a dry run would create (the writer never sees them).</summary>
    private ItemListCounts _dryRunCreatedLists = ItemListCounts.Zero;

    /// <summary>Content ownership R7: what this entry did (dry run: would do) to item lists.</summary>
    internal ItemListCounts ItemListTotals => _itemLists.Totals.Add(_dryRunCreatedLists);

    /// <summary>Content ownership R7: what a dry run says about the lists of a document it would create.</summary>
    private void LogDryRunItemListCreate(Dictionary<string, SerializedItemList>? lists)
    {
        if (lists is null) return;
        foreach (var (field, list) in lists)
        {
            var (listCount, entryCount) = CountListTree(list);
            Log($"  [DRY-RUN] would create item list '{field}' with {list?.Entries.Count ?? 0} entr{(list?.Entries.Count == 1 ? "y" : "ies")}" +
                (listCount > 1 ? $" ({listCount} lists and {entryCount} entries with the nested ones)" : ""));
            _dryRunCreatedLists = _dryRunCreatedLists with
            {
                ListsCreated = _dryRunCreatedLists.ListsCreated + listCount,
                EntriesCreated = _dryRunCreatedLists.EntriesCreated + entryCount
            };
        }
    }

    /// <summary>Lists (non-empty ones) and entries of a list, nested lists included.</summary>
    private static (int Lists, int Entries) CountListTree(SerializedItemList? list)
    {
        if (list is null || list.Entries.Count == 0) return (0, 0);
        int lists = 1, entries = list.Entries.Count;
        foreach (var entry in list.Entries)
            foreach (var nested in entry.ItemLists?.Values ?? Enumerable.Empty<SerializedItemList>())
            {
                var (l, e) = CountListTree(nested);
                lists += l; entries += e;
            }
        return (lists, entries);
    }

    private static string PageLabel(SerializedPage dto) => $"page {dto.PageUniqueId} ('{dto.MenuText}')";
    private static string ParagraphLabel(SerializedParagraph dto) => $"paragraph {dto.ParagraphUniqueId}";

    /// <summary>
    /// Issue #42: an item type is usable on this host when Dynamicweb's item metadata knows
    /// it. The metadata is read from <c>System/Items/ItemType_*.xml</c> and cached per
    /// process, so a type delivered without a recycle is not registered yet.
    /// </summary>
    private static bool IsItemTypeRegistered(string systemName)
        => Dynamicweb.Content.Items.ItemManager.Metadata.GetItemType(systemName) != null;

    private void Log(string message) => _log?.Invoke(message);

    /// <summary>
    /// Conflict strategy for one document: the mode in its <see cref="DocumentHeader"/>, or the
    /// pass strategy when the document has no header.
    /// </summary>
    private ConflictStrategy StrategyFor(DocumentHeader? header) => DocumentHeader.StrategyFor(header, _conflictStrategy);

    /// <summary>Content ownership R1: documents this entry kept, consulted by the post-write passes.</summary>
    private readonly KeptDocuments _kept = new();

    /// <summary>Test seam: what this entry kept and wrote.</summary>
    internal KeptDocuments Kept => _kept;

    /// <summary>
    /// Content ownership R1: true when an EXISTING document must be left untouched
    /// (<c>ownership.onExisting: keep</c>). An unknown lifecycle value is a WARNING (strict mode
    /// escalates it) and the document runs as if the key were absent.
    /// </summary>
    private bool ShouldKeep(DocumentHeader? header, string documentLabel)
    {
        if (header?.OnExisting is { } raw && !DocumentHeader.IsValidLifecycle(raw))
            Log($"WARNING: {documentLabel} has ownership.onExisting '{raw}', which is not overwrite, fill or keep; " +
                "the document runs with its mode instead.");
        return DocumentHeader.IsKeep(header);
    }

    // -------------------------------------------------------------------------
    // Write context — carries mutable state through the recursive tree walk
    // -------------------------------------------------------------------------

    internal enum Change { Created, Updated, Preserved, Skipped, Failed }

    internal sealed class WriteContext
    {
        public int TargetAreaId { get; set; }
        public int ParentPageId { get; set; }  // 0 for root pages
        public Dictionary<Guid, int> PageGuidCache { get; set; } = new();
        public HashSet<Guid> FailedParentGuids { get; set; } = new();
        public List<string> Errors { get; set; } = new();
        // A simulated page has no numeric id. Never ask the host for the children
        // of -1. On an existing page use the real paragraph cache even when the
        // package would create a row (editors may have moved a paragraph).
        public Func<int, Dictionary<Guid, int>> LoadGridRows { get; init; } = id =>
            Services.Grids.GetGridRowsByPageId(id).Where(row => row.UniqueId != Guid.Empty)
                .ToDictionary(row => row.UniqueId, row => row.ID);
        public Func<int, Dictionary<Guid, (int Id, int Row, int Column)>> LoadParagraphs { get; init; } = id =>
            Services.Paragraphs.GetParagraphsByPageId(id).Where(p => p.UniqueId != Guid.Empty)
                .ToDictionary(p => p.UniqueId, p => (p.ID, p.GridRowId, p.GridRowColumn));

        private readonly List<ContentRecord> _records = new();
        public void Record(SerializedPage page, Change action, string? reason = null) =>
            _records.Add(new("Page", page.PageUniqueId, action.ToString(), reason));
        public void Record(SerializedGridRow row, Change action, string? reason = null) =>
            _records.Add(new("GridRow", row.Id, action.ToString(), reason));
        public void Record(SerializedParagraph paragraph, Change action, string? reason = null) =>
            _records.Add(new("Paragraph", paragraph.ParagraphUniqueId, action.ToString(), reason));

        public DeserializeResult Result() => new()
        {
            Records = _records,
            Created = _records.Count(r => r.Action == nameof(Change.Created)),
            Updated = _records.Count(r => r.Action == nameof(Change.Updated)),
            Skipped = _records.Count(r => r.Action is nameof(Change.Preserved) or nameof(Change.Skipped)),
            Failed = _records.Count(r => r.Action == nameof(Change.Failed)),
            Errors = Errors
        };

        /// <summary>Fields excluded from serialization — must NOT be nulled out during deserialization.</summary>
        public IReadOnlySet<string>? ExcludeFields { get; set; }
        /// <summary>Per-item-type field exclusions from config-level dictionary.</summary>
        public IReadOnlyDictionary<string, List<string>>? ExcludeFieldsByItemType { get; set; }
    }

    // A prepared release may create its selected rows and paragraphs, but never
    // a missing website or page from a reference-only document. Validate the
    // complete tree before dispatch, and the materialized tree again before use.
    internal static void ValidatePreparedTarget(ContentEntry entry, string contentRoot)
    {
        var area = new FileSystemStore().ReadTree(contentRoot, entry.AreaName);
        var ids = Services.Pages.GetPagesByAreaID(entry.AreaId).Select(p => p.UniqueId).ToHashSet();
        ValidatePreparedReferences(area, Services.Areas.GetArea(entry.AreaId)?.UniqueId, ids);
    }

    internal static void ValidatePreparedReferences(SerializedArea area, Guid? targetAreaId, IReadOnlySet<Guid> pageIds)
    {
        if (area.AreaId == Guid.Empty || area.AreaId != targetAreaId)
            throw new InvalidDataException($"Prepared release requires existing target area {area.AreaId}.");
        if (area.Pages.Count == 0)
            throw new InvalidDataException("Prepared release contains no page references.");

        static void CheckOwnership(DocumentHeader? header)
        {
            if (DocumentHeader.ParseMode(header) != SerializerMode.Merge || !DocumentHeader.IsKeep(header))
                throw new InvalidDataException("Prepared release requires merge ownership and onExisting keep.");
        }
        CheckOwnership(area.Ownership);
        var pending = new Stack<SerializedPage>(area.Pages);
        while (pending.TryPop(out var page))
        {
            if (page.PageUniqueId == Guid.Empty || !pageIds.Contains(page.PageUniqueId))
                throw new InvalidDataException($"Prepared release requires existing page {page.PageUniqueId} in the target area.");
            CheckOwnership(page.Ownership);
            foreach (var row in page.GridRows)
            {
                CheckOwnership(row.Ownership);
                foreach (var paragraph in row.Columns.SelectMany(column => column.Paragraphs))
                    CheckOwnership(paragraph.Ownership);
            }
            foreach (var paragraph in page.Paragraphs)
                CheckOwnership(paragraph.Ownership);
            foreach (var child in page.Children)
                pending.Push(child);
        }
    }

    // -------------------------------------------------------------------------
    // Public entry point
    // -------------------------------------------------------------------------

    /// <summary>
    /// Phase 44 / D-04: deserialize the single <see cref="ContentEntry"/> threaded in via the
    /// constructor. The orchestrator's per-entry switch dispatches one invocation per Content
    /// entry, so this body does one area's worth of work — read its YAML subtree, write pages,
    /// then resolve cross-area links over the content root once.
    /// </summary>
    public DeserializeResult Deserialize()
    {
        if (!Directory.Exists(_contentRoot))
        {
            var msg = $"contentRoot '{_contentRoot}' does not exist. " +
                      "Cannot deserialize — run serialization first to create it.";
            Log(msg);
            return new DeserializeResult
            {
                Errors = new List<string> { msg }
            };
        }

        // Phase 37-05 / TEMPLATE-01: pre-flight template manifest validation. Runs once
        // before any page writes so operators see missing-template errors up-front rather
        // than per-page during the run. Missing templates flow through the escalator —
        // orchestrator's strict-mode log wrapper elevates WARNING lines to the cumulative
        // exception when strict mode is active.
        ValidateTemplateManifest();

        // Collect this area's pages + GUID cache for the cross-area link-resolution pass
        // that runs after the per-entry write loop.
        var allAreaPages = new List<SerializedPage>();
        var globalPageGuidCache = new Dictionary<Guid, int>();

        // Phase 44 / D-04: a single ContentEntry drives a single area subtree write.
        // The orchestrator's per-entry switch dispatches one invocation per Content entry.
        // The entry's AreaName is the authoritative pointer to its YAML directory — it was
        // written together with the tree. Resolving via the live area instead breaks on a
        // blank target: GetArea() is null there and ReadTree(null) silently grabs the FIRST
        // area directory, so every entry deserializes the same tree (multi-area regression
        // found by the language-layer E2E). Live lookup stays as fallback for pre-AreaName
        // manifests only.
        var areaName = !string.IsNullOrEmpty(_entry.AreaName)
            ? _entry.AreaName
            : Services.Areas.GetArea(_entry.AreaId)?.Name;
        var area = _store.ReadTree(_contentRoot, areaName);

        // Multiple predicates of the same mode share one on-disk area directory; the read
        // tree is the MERGED union of all their files. Prune to THIS entry's manifest files
        // — without it every entry re-deserializes (and re-link-resolves) every sibling
        // entry's content: thousands of phantom merge-updates, and already-rewritten target
        // ids reinterpreted as source ids in the link pass.
        // File keys are compared WITHOUT the "_content/" prefix: full-pipeline manifests key
        // files mode-root-relative ("_content/<Area>/.../page.yml") while zip-import entries
        // key them zip-root-relative ("<Area>/.../page.yml") — comparing raw keys pruned
        // EVERY page on zip import and the upload silently wrote nothing.
        if (_entry.Files.Count > 0)
        {
            var entryFiles = new HashSet<string>(_entry.Files.Select(NormalizeFileKey), StringComparer.OrdinalIgnoreCase);
            area = area with { Pages = PruneToEntryFiles(area.Pages, entryFiles, _entry.StubUnlistedAncestors) };
        }

        // Snapshot pages that exist BEFORE this entry writes. Structural-stub ancestors
        // (deep-rooted predicates) that already exist were written and link-resolved by
        // the predicate that owns them — they must not be re-resolved by this entry.
        var preExistingPageGuids = new HashSet<Guid>(
            Services.Pages.GetPagesByAreaID(_entry.AreaId)
                .Where(p => p.UniqueId != Guid.Empty)
                .Select(p => p.UniqueId));

        if (_entry.IsPrepared)
            ValidatePreparedReferences(area, Services.Areas.GetArea(_entry.AreaId)?.UniqueId, preExistingPageGuids);

        var result = DeserializePredicate(_entry, area, globalPageGuidCache, allAreaPages);
        int totalCreated = result.Created;
        int totalUpdated = result.Updated;
        int totalSkipped = result.Skipped;
        int totalFailed = result.Failed;
        var allErrors = new List<string>(result.Errors);

        // Deferred permissions (groups-after-content ordering trap): a tile/page permission that
        // references a group not yet on target was applied with an interim Anonymous=None deny and
        // its full intended list recorded on the mapper. Persist those to the mode-root ledger so
        // the orchestrator's end-of-run pass re-applies them once the group-creating predicates
        // have executed. Mirrors the DeferredLinkLedger.Append modeRoot derivation below.
        if (!_isDryRun && _permissionMapper.PendingDeferrals.Count > 0)
        {
            var permModeRoot = Path.GetDirectoryName(_contentRoot.TrimEnd('/', '\\'));
            if (permModeRoot is not null)
            {
                DeferredPermissionLedger.Append(permModeRoot, _permissionMapper.PendingDeferrals);
                Log($"Deferred {_permissionMapper.PendingDeferrals.Count} permission set(s) to end-of-run re-apply (group(s) not yet on target at content-write time).");
            }
        }

        // Phase 2: Resolve internal links using a CROSS-AREA map
        // Read ALL area directories from the content root to build a complete source→target map
        // (ContentProvider calls us per-area, but links reference pages across areas)
        if (!_isDryRun && globalPageGuidCache.Count > 0)
        {
            // Collect pages from ALL area directories for a complete source ID map
            var allYamlPages = new List<SerializedPage>();
            var allGuidCache = new Dictionary<Guid, int>();

            // Scan all area subdirectories in the content root
            foreach (var areaDir in Directory.GetDirectories(_contentRoot))
            {
                var areaYml = Path.Combine(areaDir, "area.yml");
                if (!File.Exists(areaYml)) continue;

                try
                {
                    var areaData = _store.ReadTree(_contentRoot, Path.GetFileName(areaDir));
                    allYamlPages.AddRange(areaData.Pages);
                }
                catch { /* skip unreadable areas */ }
            }

            // Multi-mode runs ship sibling YAML (replace + merge under the same SerializeRoot).
            // Include sibling pages in the map so links to already-deserialized sibling pages
            // resolve, and remember which sibling pages are NOT on target yet — links to those
            // are deferred (rewritten during the sibling mode's own pass), not warnings.
            var siblingPages = ReadSiblingModePages();
            if (siblingPages.Count > 0)
                allYamlPages.AddRange(siblingPages);

            // Same-mode predicates that run AFTER this entry are sibling passes too: their
            // YAML pages are in allYamlPages but not yet on target. Defer links to them —
            // the end-of-merge-run ledger finalization rewrites the recorded occurrences.
            var sameModeLaterPages = allYamlPages;

            // Build GUID cache from ALL areas in the target DB
            foreach (var masterArea in Services.Areas.GetAreas())
            {
                foreach (var page in Services.Pages.GetPagesByAreaID(masterArea.ID))
                    if (page.UniqueId != Guid.Empty)
                        allGuidCache.TryAdd(page.UniqueId, page.ID);
            }

            var crossAreaMap = InternalLinkResolver.BuildSourceToTargetMap(allYamlPages, allGuidCache);
            Log($"Cross-area link resolution: {crossAreaMap.Count} page ID mappings from {Directory.GetDirectories(_contentRoot).Length} areas");

            // Sibling pages not yet on target = deferred link targets for this pass.
            var deferredIds = new HashSet<int>();
            CollectSourcePageIds(siblingPages, deferredIds);
            CollectSourcePageIds(sameModeLaterPages, deferredIds);
            deferredIds.ExceptWith(crossAreaMap.Keys);
            if (deferredIds.Count > 0)
                Log($"Sibling-mode link targets not yet on target (deferred to their own pass): {deferredIds.Count}");

            // Build paragraph map too
            var paragraphCache = new Dictionary<Guid, int>();
            foreach (var masterArea in Services.Areas.GetAreas())
                foreach (var page in Services.Pages.GetPagesByAreaID(masterArea.ID))
                    foreach (var para in Services.Paragraphs.GetParagraphsByPageId(page.ID))
                        if (para.UniqueId != Guid.Empty)
                            paragraphCache.TryAdd(para.UniqueId, para.ID);
            var paragraphMap = InternalLinkResolver.BuildSourceToTargetParagraphMap(allYamlPages, paragraphCache);

            var acknowledgedIds = _entry.AcknowledgedOrphanPageIds.Count > 0
                ? new HashSet<int>(_entry.AcknowledgedOrphanPageIds)
                : null;
            // Engine issue #13: the host pages this composition owns. A Merge over this run's
            // own earlier output reads link values back FROM THE DESTINATION, where they already
            // hold local ids; those are not source ids and must not be re-resolved (and must not
            // escalate under strict mode as "Unresolvable page ID"). NOT every page on the host:
            // an unresolvable source id that happens to equal an unrelated host page id must
            // still warn (PR #26 review).
            var localPageIds = OwnedLocalPageIds(allYamlPages, allGuidCache);
            var resolver = new InternalLinkResolver(crossAreaMap, _log,
                sourceToTargetParagraphIds: paragraphMap,
                deferredSourcePageIds: deferredIds.Count > 0 ? deferredIds : null,
                acknowledgedSourcePageIds: acknowledgedIds,
                localPageIds: localPageIds)
            {
                CurrentEntry = _entry.EntryId
            };
            // Resolve ONLY the pages this entry wrote (their fields still hold source ids).
            // Re-scanning the whole area re-interprets links a previous entry or mode already
            // rewrote: the target ids in those links collide with unrelated source ids — at
            // best spurious strict-mode warnings, at worst a silent double-rewrite to the
            // wrong page (surfaced by the multi-entry-per-area language-layer E2E).
            // Area-level item fields follow the same ownership rule as their write.
            var entryTargetPageIds = new HashSet<int>();
            CollectEntryTargetPageIds(allAreaPages, globalPageGuidCache, entryTargetPageIds, preExistingPageGuids);
            // Content ownership R1: a kept area's item fields were not written by this entry either.
            var entryOwnsAreaState = _entry.PageId == 0 && (_entry.Path == "/" || _entry.Path.Length == 0)
                                     && !_kept.AreaKept;
            ResolveLinksInArea(_entry.AreaId, resolver, entryTargetPageIds, entryOwnsAreaState, _kept);

            var (resolved, unresolved, paraResolved, paraUnresolved) = resolver.GetStats();
            if (resolved > 0 || unresolved > 0 || resolver.DeferredCount > 0 || resolver.AlreadyLocalCount > 0)
                Log($"Link resolution: {resolved} page links resolved, {unresolved} unresolvable, {resolver.DeferredCount} deferred to sibling mode, {resolver.AlreadyLocalCount} already local (destination-read); {paraResolved} paragraph anchors resolved, {paraUnresolved} unresolvable");

            // Persist deferred-link occurrences for end-of-merge-run finalization.
            if (resolver.DeferredRecords.Count > 0)
            {
                var modeRoot = Path.GetDirectoryName(_contentRoot.TrimEnd('/', '\\'));
                if (modeRoot is not null)
                    DeferredLinkLedger.Append(modeRoot, resolver.DeferredRecords);
            }

            // Multi-language: restore master links (Page.MasterPageId/MasterType,
            // Paragraph.MasterParagraphID/GlobalRecordPageID) from the GUID references the
            // mapper emitted. Runs against the full-DB caches so cross-area masters resolve;
            // masters not yet on target (language entry ordered before its master) warn.
            // Content ownership R1: a kept page or paragraph keeps its master link too.
            RestoreMasterLinks(allAreaPages, allGuidCache, paragraphCache, _kept);
        }

        var aggregated = new DeserializeResult
        {
            Created = totalCreated,
            Updated = totalUpdated,
            Skipped = totalSkipped,
            Failed = totalFailed,
            Errors = allErrors,
            Records = result.Records,
            ItemLists = ItemListTotals
        };

        Log(aggregated.Summary);
        // Content ownership R7: the list counts, in the dry run as in the real run.
        if (!aggregated.ItemLists.IsZero)
            Log(aggregated.ItemLists.Summary(_isDryRun));
        if (aggregated.HasErrors)
        {
            foreach (var error in aggregated.Errors)
                Log(error);
        }

        return aggregated;
    }

    /// <summary>
    /// Locates sibling mode roots (e.g. <c>SerializeRoot/merge</c> while deserializing
    /// <c>SerializeRoot/replace</c>) and reads their page trees. Only applies when the content
    /// root follows the <c>&lt;SerializeRoot&gt;/&lt;mode&gt;/_content</c> convention — zip
    /// imports and ad-hoc roots return empty. Best-effort: unreadable areas are skipped.
    /// </summary>
    private List<SerializedPage> ReadSiblingModePages()
    {
        var result = new List<SerializedPage>();
        if (_entry.IsPrepared)
            return result;
        try
        {
            if (!string.Equals(Path.GetFileName(_contentRoot.TrimEnd('/', '\\')), "_content", StringComparison.OrdinalIgnoreCase))
                return result;

            var modeRoot = Path.GetDirectoryName(_contentRoot.TrimEnd('/', '\\'));
            var serializeRoot = modeRoot is null ? null : Path.GetDirectoryName(modeRoot);
            if (serializeRoot is null || !Directory.Exists(serializeRoot))
                return result;

            foreach (var siblingModeRoot in Directory.GetDirectories(serializeRoot))
            {
                if (string.Equals(Path.GetFullPath(siblingModeRoot), Path.GetFullPath(modeRoot!), StringComparison.OrdinalIgnoreCase))
                    continue;

                var siblingContent = Path.Combine(siblingModeRoot, "_content");
                if (!Directory.Exists(siblingContent))
                    continue;

                foreach (var areaDir in Directory.GetDirectories(siblingContent))
                {
                    if (!File.Exists(Path.Combine(areaDir, "area.yml")))
                        continue;
                    try { result.AddRange(_store.ReadTree(siblingContent, Path.GetFileName(areaDir)).Pages); }
                    catch { /* best-effort */ }
                }
            }
        }
        catch { /* best-effort — sibling awareness must never break the run */ }
        return result;
    }

    /// <summary>
    /// End-of-merge-run finalization for a REPLACE Content entry's area ITEM fields.
    /// Area item fields are replace-owned but may reference pages that arrive in the merge
    /// pass (header/footer bindings, legal-page links): at replace time those links cannot
    /// resolve and are left as source ids. Once every mode's pages are on target, this
    /// re-writes the fields from the replace YAML (fresh SOURCE ids — a deterministic input,
    /// so no risk of reinterpreting already-rewritten target ids) and resolves them against
    /// the complete cross-mode map. Construct with the REPLACE entry + the REPLACE _content root.
    /// </summary>
    public void FinalizeAreaItemLinks()
    {
        try
        {
            var ownsAreaState = _entry.PageId == 0 && (_entry.Path == "/" || _entry.Path.Length == 0);
            if (!ownsAreaState)
                return;

            var targetArea = Services.Areas.GetArea(_entry.AreaId);
            if (targetArea is null || string.IsNullOrEmpty(targetArea.ItemType) || string.IsNullOrEmpty(targetArea.ItemId))
                return;

            var areaName = !string.IsNullOrEmpty(_entry.AreaName) ? _entry.AreaName : targetArea.Name;
            var area = _store.ReadTree(_contentRoot, areaName);
            if (string.IsNullOrEmpty(area.ItemType) || area.ItemFields.Count == 0)
                return;

            // Same exclusion semantics as the AREA-01 write this finalization repeats.
            var entryExclude = _entry.ExcludeFields.Count > 0
                ? new HashSet<string>(_entry.ExcludeFields, StringComparer.OrdinalIgnoreCase)
                : null;
            IReadOnlySet<string>? effectiveExclude = _excludeFieldsByItemType is { Count: > 0 }
                ? ExclusionMerger.MergeFieldExclusions(
                    entryExclude?.ToList() ?? new List<string>(), _excludeFieldsByItemType, area.ItemType)
                : entryExclude;
            SaveItemFields(area.ItemType, targetArea.ItemId, area.ItemFields, effectiveExclude);

            // Cross-mode map: every YAML page (this mode + siblings) resolved to target by guid.
            var allYamlPages = new List<SerializedPage>();
            foreach (var areaDir in Directory.GetDirectories(_contentRoot))
            {
                if (!File.Exists(Path.Combine(areaDir, "area.yml"))) continue;
                try { allYamlPages.AddRange(_store.ReadTree(_contentRoot, Path.GetFileName(areaDir)).Pages); }
                catch { /* best-effort */ }
            }
            allYamlPages.AddRange(ReadSiblingModePages());

            var allGuidCache = new Dictionary<Guid, int>();
            foreach (var dwArea in Services.Areas.GetAreas())
                foreach (var page in Services.Pages.GetPagesByAreaID(dwArea.ID))
                    if (page.UniqueId != Guid.Empty)
                        allGuidCache.TryAdd(page.UniqueId, page.ID);

            var map = InternalLinkResolver.BuildSourceToTargetMap(allYamlPages, allGuidCache);
            var acknowledged = _entry.AcknowledgedOrphanPageIds.Count > 0
                ? new HashSet<int>(_entry.AcknowledgedOrphanPageIds)
                : null;
            var resolver = new InternalLinkResolver(map, _log, acknowledgedSourcePageIds: acknowledged,
                localPageIds: OwnedLocalPageIds(allYamlPages, allGuidCache))
            {
                CurrentEntry = _entry.EntryId,
                CurrentDocument = $"area {_entry.AreaId} item fields"
            };
            ResolveLinksInItemFields(area.ItemType, targetArea.ItemId, resolver);

            var (resolved, unresolved, _, _) = resolver.GetStats();
            Log($"Area link finalization: area {_entry.AreaId} item fields re-resolved ({resolved} resolved, {unresolved} unresolvable).");
        }
        catch (Exception ex)
        {
            Log($"WARNING: Area link finalization failed for area {_entry.AreaId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Keeps only pages whose page.yml belongs to the given manifest-entry file set, plus
    /// any page with kept descendants (parent chain must survive so attachment works).
    /// Pages outside the entry are dropped entirely — they belong to sibling entries.
    /// </summary>
    /// <summary>Strip the full-pipeline "_content/" manifest-key prefix so file keys from
    /// mode-root manifests and zip-root entries compare equal.</summary>
    internal static string NormalizeFileKey(string key) =>
        key.StartsWith("_content/", StringComparison.OrdinalIgnoreCase) ? key["_content/".Length..] : key;

    /// <param name="stubUnlistedAncestors">Scope-narrowed entries (<see cref="ContentEntry.StubUnlistedAncestors"/>):
    /// an ancestor kept only because a descendant is listed becomes a structural stub (scalars
    /// only, no grid rows, no permissions), so a subtree deserialize does not rewrite the pages above it.</param>
    internal static List<SerializedPage> PruneToEntryFiles(List<SerializedPage> pages, HashSet<string> entryFiles,
        bool stubUnlistedAncestors = false)
    {
        var kept = new List<SerializedPage>();
        foreach (var page in pages)
        {
            var children = PruneToEntryFiles(page.Children, entryFiles, stubUnlistedAncestors);
            var selfIncluded = page.SourceFile is not null && entryFiles.Contains(NormalizeFileKey(page.SourceFile));
            if (selfIncluded)
                kept.Add(page with { Children = children });
            else if (children.Count > 0)
                kept.Add(stubUnlistedAncestors
                    ? page with
                    {
                        Children = children,
                        IsStructuralStub = true,
                        GridRows = new List<SerializedGridRow>(),
                        Permissions = new List<SerializedPermission>()
                    }
                    : page with { Children = children });
        }
        return kept;
    }

    /// <summary>
    /// Maps this entry's YAML pages (recursively) to their TARGET page ids via the GUID
    /// cache. The result is the exact set of pages the entry wrote — the only pages whose
    /// fields still carry source ids and may be link-resolved. Structural-stub ancestors
    /// that PRE-EXISTED this entry are skipped (their fields were written and resolved by
    /// the predicate that owns them — re-resolving would reinterpret target ids as source
    /// ids); stubs this entry CREATED (e.g. merge-only onto a blank database) do resolve.
    /// </summary>
    private static void CollectEntryTargetPageIds(
        List<SerializedPage> pages,
        Dictionary<Guid, int> pageGuidCache,
        HashSet<int> targetIds,
        HashSet<Guid>? preExistingPageGuids = null)
    {
        foreach (var page in pages)
        {
            var preExistingStub = page.IsStructuralStub
                && preExistingPageGuids is not null
                && preExistingPageGuids.Contains(page.PageUniqueId);
            if (!preExistingStub && pageGuidCache.TryGetValue(page.PageUniqueId, out var targetId))
                targetIds.Add(targetId);
            if (page.Children.Count > 0)
                CollectEntryTargetPageIds(page.Children, pageGuidCache, targetIds, preExistingPageGuids);
        }
    }

    private static void CollectSourcePageIds(List<SerializedPage> pages, HashSet<int> ids)
    {
        foreach (var page in pages)
        {
            if (page.SourcePageId.HasValue)
                ids.Add(page.SourcePageId.Value);
            CollectSourcePageIds(page.Children, ids);
        }
    }

    /// <summary>
    /// Phase 37-05 / TEMPLATE-01: read <c>templates.manifest.yml</c> from the output root
    /// and verify every referenced cshtml / grid-row / item-type file exists on the target
    /// filesystem. Runs before any page writes so operators see upfront whether templates
    /// are in place. No-op when <see cref="_filesRoot"/> is null (unit tests typically
    /// don't provide one) or no manifest is present (older baselines pre-Phase-37-05).
    /// </summary>
    private void ValidateTemplateManifest()
    {
        if (string.IsNullOrEmpty(_filesRoot)) return;

        List<TemplateReference>? refs;
        try
        {
            refs = _templateManifest.Read(_contentRoot);
        }
        catch (Exception ex)
        {
            Log($"WARNING: Could not read template manifest: {ex.Message}");
            return;
        }

        if (refs == null || refs.Count == 0) return;

        Log($"Validating {TemplateAssetManifest.ManifestFileName} ({refs.Count} reference(s))...");
        var missing = _templateManifest.Validate(_filesRoot, refs, _templateEscalator);
        Log($"Template validation: {refs.Count - missing} found, {missing} missing");
    }

    // -------------------------------------------------------------------------
    // Missing-area decision (AREA-04 dry-run parity)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Decides what to do about a Content entry whose target area is not on the target,
    /// for BOTH run kinds, in one place.
    ///
    /// <para>
    /// The dry run exists to report what the real run would do. When the two disagreed, the
    /// dry run logged <c>Warning: Area with ID {n} not found. Skipping entry</c> for content
    /// the real run deserialized cleanly, strict mode escalated that warning, and a gate
    /// using the dry run as its go/no-go signal failed on a correct composition.
    /// </para>
    ///
    /// <para>
    /// The parity invariant this encodes: the dry run simulates a create exactly when the
    /// real run performs one, and skips exactly when the real run also cannot create. The
    /// area's serialized property count is the only input that decides it, so the two
    /// answers cannot drift apart.
    /// </para>
    /// </summary>
    internal static MissingAreaAction ResolveMissingAreaAction(bool isDryRun, int areaPropertyCount)
    {
        if (areaPropertyCount <= 0) return MissingAreaAction.Skip;
        return isDryRun ? MissingAreaAction.SimulateCreate : MissingAreaAction.Create;
    }

    // -------------------------------------------------------------------------
    // Entry-level processing (Phase 44 / D-04: ContentEntry-typed)
    // -------------------------------------------------------------------------

    private DeserializeResult DeserializePredicate(ContentEntry entry, SerializedArea area,
        Dictionary<Guid, int>? globalPageGuidCache = null, List<SerializedPage>? allAreaPages = null)
    {
        // Phase 44 / D-04 (BLOCKER 2): read ExcludeFields from the constructor-injected
        // _entry — not from a transient predicate that no longer exists on this path.
        var excludeFieldsSet = _entry.ExcludeFields.Count > 0
            ? new HashSet<string>(_entry.ExcludeFields, StringComparer.OrdinalIgnoreCase)
            : null;

        // Set when the dry run stands in for an area the real run would have created, so the
        // walk below never queries the live tree for an area id that is not there yet.
        var simulatedArea = false;

        // Area-level state (properties + area ItemType fields) belongs to the whole-area
        // entry. A partial-path entry (e.g. merge '/Posts' after replace '/') re-writing it
        // would at best merge-skip and at worst clobber the owning entry's already
        // link-resolved values, and the later re-resolution of those fields would
        // re-interpret rewritten TARGET ids as source ids.
        var ownsAreaState = entry.PageId == 0 && (entry.Path == "/" || entry.Path.Length == 0);

        var targetArea = Services.Areas.GetArea(entry.AreaId);

        // Content ownership R1: an area that already exists and whose area.yml says
        // onExisting: keep is left exactly as the host has it (row, item and item links). A
        // missing area is still created from YAML. Pages below run with their own headers.
        if (ownsAreaState && targetArea != null && ShouldKeep(area.Ownership, $"area {entry.AreaId}"))
        {
            ownsAreaState = false;
            _kept.AreaKept = true;
            Log($"{(_isDryRun ? "[DRY-RUN] " : "")}KEPT area {entry.AreaId} ('{targetArea.Name}'): onExisting: keep, the existing area row and item are left as they are");
        }

        // Issue #42: an item type must exist before it is used on an area. Checked before
        // ANY area write (create or update), so a failing entry leaves no half-written area.
        // Applies whenever this entry writes the area row: the whole-area entry, or any entry
        // that creates the area from YAML. A failure is an entry error, not a warning, so it
        // fails the run whatever strict mode says. The dry run reports the same failure.
        var createsArea = targetArea == null
            && ResolveMissingAreaAction(_isDryRun, area.Properties.Count) != MissingAreaAction.Skip;
        if (ownsAreaState || createsArea)
        {
            var writtenColumnsExclude = createsArea
                ? AreaCreateExclusions(area, excludeFieldsSet)
                : AreaUpdateExclusions(area, excludeFieldsSet, entry.ExcludeAreaColumns);
            var itemTypeErrors = FindMissingAreaItemTypes(entry.AreaId, area, writtenColumnsExclude, _itemTypeExists);
            if (itemTypeErrors.Count > 0)
            {
                foreach (var error in itemTypeErrors)
                    Log($"ERROR: {error}");
                Log($"Skipping entry '{entry.EntryId}': nothing was written to area {entry.AreaId}.");
                return new DeserializeResult { Failed = 1, Errors = itemTypeErrors };
            }
        }

        if (targetArea == null)
        {
            // AREA-04 dry-run parity: the dry run has to REPORT what the real run would do,
            // and the real run creates this area. Skipping the entry here instead made the
            // dry run log "Warning: Area with ID {n} not found. Skipping entry" for content
            // a real run deserializes cleanly, and strict mode escalated that warning into
            // an HTTP 400 — so a gate whose dry run is its go/no-go signal failed on a
            // composition that was correct.
            //
            // Simulate instead: announce the create, then FALL THROUGH into the normal walk
            // with targetArea still null. That is safe and is the point — every write below
            // is already behind !_isDryRun, and each page resolves through pageGuidCache,
            // which GetPagesByAreaID returns empty for a missing area, so every page and
            // grid row reports as a [DRY-RUN] CREATE. Exactly the real run's outcome, with
            // zero DB writes.
            //
            // Both answers come from ResolveMissingAreaAction so the two runs cannot drift
            // apart again: an area with no serialized properties is one the real run cannot
            // create either, and there the dry run keeps the warning and the skip. Parity
            // means matching both answers, not only the happy one.
            var missingAreaAction = ResolveMissingAreaAction(_isDryRun, area.Properties.Count);

            if (missingAreaAction == MissingAreaAction.SimulateCreate)
            {
                Log($"[DRY-RUN] CREATE area {entry.AreaId} ('{area.Name}') — would create from YAML data; continuing as if it existed");
                simulatedArea = true;
            }
            // AREA-04: Create the area if it doesn't exist on target
            else if (missingAreaAction == MissingAreaAction.Create)
            {
                Log($"Area with ID {entry.AreaId} not found. Creating from YAML data.");
                try
                {
                    // Exclusion dicts are top-level on SerializerConfiguration. The Replace-side
                    // area-creation path is mode-agnostic w.r.t. the exclusion dict — Merge-mode
                    // fill does not run this code path (Merge reaches WriteSimpleScalarFieldsViaMerge
                    // / etc.) so a top-level read is correct for both modes. Sourced from the
                    // constructor-injected envelope dict.
                    var createAreaExclude = AreaCreateExclusions(area, excludeFieldsSet);
                    CreateAreaFromProperties(entry.AreaId, area, createAreaExclude);
                    Services.Areas.ClearCache(); // Critical: per project_dw_area_cache.md
                    targetArea = Services.Areas.GetArea(entry.AreaId);
                    if (targetArea == null)
                    {
                        Log($"ERROR: Area creation succeeded but GetArea still returns null after cache clear. Skipping entry '{entry.EntryId}'.");
                        return new DeserializeResult();
                    }
                    Log($"Area created: ID={entry.AreaId}, Name={area.Name}");
                }
                catch (Exception ex)
                {
                    Log($"ERROR: Failed to create area {entry.AreaId}: {ex.Message}. Skipping entry '{entry.EntryId}'.");
                    return new DeserializeResult();
                }
            }
            else
            {
                Log($"Warning: Area with ID {entry.AreaId} not found. Skipping entry '{entry.EntryId}'.");
                return new DeserializeResult();
            }
        }

        Log($"Deserializing entry '{entry.EntryId}' into area ID={entry.AreaId}");

        // Multi-language: when this area is a language layer, validate its master area and
        // ecom language exist on target before pages are written.
        ValidateLanguageLayerArea(entry.AreaId, area.Properties);

        // Pre-build page GUID cache for the entire area (avoids per-item full table scans).
        // A simulated area holds no pages by construction — asking the live tree for the
        // pages of an area id that does not exist would be a query about nothing, so the
        // cache starts empty and every page below reports as a [DRY-RUN] CREATE.
        IEnumerable<Page> allPages = simulatedArea
            ? Array.Empty<Page>()
            : Services.Pages.GetPagesByAreaID(entry.AreaId);
        var pageGuidCache = allPages
            .Where(p => p.UniqueId != Guid.Empty)
            .ToDictionary(p => p.UniqueId, p => p.ID);

        var ctx = new WriteContext
        {
            TargetAreaId = entry.AreaId,
            ParentPageId = 0,
            PageGuidCache = pageGuidCache,
            ExcludeFields = excludeFieldsSet,
            ExcludeFieldsByItemType = _excludeFieldsByItemType != null && _excludeFieldsByItemType.Count > 0
                ? _excludeFieldsByItemType
                : null
        };

        // Write full area properties (AREA-04), and the area name (issue #43): Replace is
        // source-wins for the area row, so an EXISTING area takes area.yml's top-level name
        // unless the predicate lists AreaName in excludeAreaColumns. A created area already
        // carries it from the INSERT, so writing it again changes nothing there.
        if (ownsAreaState && (area.Properties.Count > 0 || !string.IsNullOrEmpty(area.Name)) && !_isDryRun)
        {
            Log($"Writing {area.Properties.Count} area properties for area ID={entry.AreaId}");
            var areaPropsExclude = ctx.ExcludeFieldsByItemType != null && !string.IsNullOrEmpty(area.ItemType)
                ? ExclusionMerger.MergeFieldExclusions(
                    ctx.ExcludeFields?.ToList() ?? new List<string>(),
                    ctx.ExcludeFieldsByItemType,
                    area.ItemType)
                : ctx.ExcludeFields;
            var excludeAreaColumnsSet = entry.ExcludeAreaColumns.Count > 0
                ? new HashSet<string>(entry.ExcludeAreaColumns, StringComparer.OrdinalIgnoreCase)
                : null;
            // Issue #43: the name is source-wins under Replace only. Merge never overwrites a set
            // target value, so under Merge the name fills an area that has none and nothing else.
            var nameToWrite = StrategyFor(area.Ownership) != ConflictStrategy.DestinationWins
                              || string.IsNullOrWhiteSpace(targetArea?.Name)
                ? area.Name
                : null;
            if (nameToWrite == null && !string.IsNullOrWhiteSpace(area.Name))
                Log($"Merge keeps the target's area name for area ID={entry.AreaId}: '{targetArea?.Name}'.");
            WriteAreaProperties(entry.AreaId, area.Properties, areaPropsExclude, excludeAreaColumnsSet, nameToWrite);
            Services.Areas.ClearCache();

            // Issue #42: the object read at the top of this method predates the UPDATE above.
            // Re-read it so nothing below works from (or writes back) the pre-UPDATE values.
            targetArea = Services.Areas.GetArea(entry.AreaId) ?? targetArea;
        }

        // Save area-level ItemType fields (AREA-01)
        if (ownsAreaState && !string.IsNullOrEmpty(area.ItemType) && area.ItemFields.Count > 0 && !_isDryRun)
        {
            var targetAreaItemId = targetArea.ItemId;

            // If the area has no Item row yet, create one (same pattern as GridRow Item creation)
            if (string.IsNullOrEmpty(targetAreaItemId) || Services.Items.GetItem(area.ItemType, targetAreaItemId) == null)
            {
                try
                {
                    var item = new Dynamicweb.Content.Items.Item(area.ItemType);
                    using (var itemContext = new Dynamicweb.Content.Items.ItemContext())
                        item.Save(itemContext);
                    targetAreaItemId = item.Id;
                    // Issue #42: bind ONLY AreaItemType / AreaItemId, by SQL, as the area
                    // properties are written. A full SaveArea of targetArea wrote every
                    // column of an Area object read before WriteAreaProperties, reverting the
                    // properties the UPDATE had just set (AreaCulture, AreaItemTypePageProperty).
                    WriteAreaItemBinding(entry.AreaId, area.ItemType, targetAreaItemId);
                    Services.Areas.ClearCache();
                    Log($"Created area Item: type={area.ItemType}, id={targetAreaItemId}");
                }
                catch (Exception ex)
                {
                    Log($"WARNING: Could not create area Item: {ex.Message}");
                }
            }
            else if (targetArea.ItemType != area.ItemType)
            {
                // Repair binding for an Area whose Item exists but whose AreaItemType column
                // is blank or stale (e.g., written by a pre-fix deserialize). Without this
                // assignment, the downstream ResolveLinksInArea guard skips link remapping.
                // Issue #42: same narrow SQL binding as the create branch, never a SaveArea.
                WriteAreaItemBinding(entry.AreaId, area.ItemType, targetAreaItemId);
                Services.Areas.ClearCache();
                Log($"Repaired area binding: type={area.ItemType}, id={targetAreaItemId}");
            }

            if (!string.IsNullOrEmpty(targetAreaItemId))
            {
                Log($"Applying area ItemType fields: type={area.ItemType}, id={targetAreaItemId}, fields={area.ItemFields.Count}");
                var effectiveExclude = ctx.ExcludeFieldsByItemType != null
                    ? ExclusionMerger.MergeFieldExclusions(
                        ctx.ExcludeFields?.ToList() ?? new List<string>(),
                        ctx.ExcludeFieldsByItemType,
                        area.ItemType)
                    : ctx.ExcludeFields;
                SaveItemFields(area.ItemType, targetAreaItemId, area.ItemFields, effectiveExclude);
            }
        }

        foreach (var page in area.Pages)
        {
            DeserializePageSafe(page, ctx);
        }

        // Contribute this area's pages and GUID cache to the global collections for cross-area link resolution
        if (globalPageGuidCache != null)
        {
            foreach (var kvp in ctx.PageGuidCache)
                globalPageGuidCache.TryAdd(kvp.Key, kvp.Value);
        }
        allAreaPages?.AddRange(area.Pages);

        return ctx.Result() with { ItemLists = ItemListTotals };
    }

    // -------------------------------------------------------------------------
    // Area item-type guard (issue #42)
    // -------------------------------------------------------------------------

    /// <summary>The <c>[Area]</c> column naming the item type every page's property item uses.</summary>
    internal const string AreaPagePropertyItemTypeColumn = "AreaItemTypePageProperty";

    /// <summary>
    /// Issue #42: an item type must exist before it is used on an area. Returns one entry error
    /// per item type the serialized area references that is not registered on this host: the
    /// area item type (<c>AreaItemType</c>, the YAML's <c>itemType</c>) and the page-property
    /// item type (<c>AreaItemTypePageProperty</c> in <c>properties</c>). A page-property type
    /// whose column this entry does not write (excluded) is not checked, because the target
    /// keeps its own value. Empty list = every referenced type is registered.
    /// </summary>
    internal static List<string> FindMissingAreaItemTypes(
        int areaId,
        SerializedArea area,
        IReadOnlySet<string>? excludedColumns,
        Func<string, bool> itemTypeExists)
    {
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(area.ItemType) && !itemTypeExists(area.ItemType))
            errors.Add(MissingAreaItemTypeMessage(areaId, area.ItemType, "AreaItemType"));

        if (excludedColumns?.Contains(AreaPagePropertyItemTypeColumn) != true)
        {
            var pagePropertyType = area.Properties
                .FirstOrDefault(kvp => string.Equals(kvp.Key, AreaPagePropertyItemTypeColumn, StringComparison.OrdinalIgnoreCase))
                .Value?.ToString();
            if (!string.IsNullOrWhiteSpace(pagePropertyType) && !itemTypeExists(pagePropertyType))
                errors.Add(MissingAreaItemTypeMessage(areaId, pagePropertyType, AreaPagePropertyItemTypeColumn));
        }

        return errors;
    }

    internal static string MissingAreaItemTypeMessage(int areaId, string itemType, string column)
        => $"Area {areaId} references item type '{itemType}' ({column}) which is not registered on this host. " +
           $"Deliver the item type (System/Items/ItemType_{itemType}.xml) and recycle before deserializing content.";

    /// <summary>Exclusions the area INSERT honours (<see cref="CreateAreaFromProperties"/>).</summary>
    private IReadOnlySet<string>? AreaCreateExclusions(SerializedArea area, IReadOnlySet<string>? excludeFieldsSet)
        => _excludeFieldsByItemType != null && _excludeFieldsByItemType.Count > 0 && !string.IsNullOrEmpty(area.ItemType)
            ? ExclusionMerger.MergeFieldExclusions(
                excludeFieldsSet?.ToList() ?? new List<string>(),
                _excludeFieldsByItemType,
                area.ItemType)
            : excludeFieldsSet;

    /// <summary>
    /// Columns the area UPDATE (<see cref="WriteAreaProperties"/>) leaves alone: the field
    /// exclusions plus <c>excludeAreaColumns</c>.
    /// </summary>
    private IReadOnlySet<string>? AreaUpdateExclusions(SerializedArea area, IReadOnlySet<string>? excludeFieldsSet, IReadOnlyList<string> excludeAreaColumns)
    {
        var fields = AreaCreateExclusions(area, excludeFieldsSet);
        if (excludeAreaColumns.Count == 0) return fields;
        var union = new HashSet<string>(excludeAreaColumns, StringComparer.OrdinalIgnoreCase);
        if (fields != null) union.UnionWith(fields);
        return union;
    }

    /// <summary>
    /// Issue #42: binds the area to its item by writing ONLY <c>AreaItemType</c> and
    /// <c>AreaItemId</c>, through the same SQL seam as <see cref="WriteAreaProperties"/>.
    /// A full <c>SaveArea</c> of an Area object read earlier in the entry would write every
    /// other column back too, reverting the properties this entry has just written.
    /// </summary>
    private void WriteAreaItemBinding(int areaId, string itemType, string itemId)
    {
        var cb = new CommandBuilder();
        cb.Add("UPDATE [Area] SET [AreaItemType] = {0}, [AreaItemId] = {1} WHERE [AreaID] = {2}", itemType, itemId, areaId);
        _sqlExecutor.ExecuteNonQuery(cb);
    }

    /// <summary>Test-only forwarder to the private <c>WriteAreaItemBinding</c>.</summary>
    internal void InvokeWriteAreaItemBindingForTest(int areaId, string itemType, string itemId)
        => WriteAreaItemBinding(areaId, itemType, itemId);

    // -------------------------------------------------------------------------
    // Area SQL property write-back
    // -------------------------------------------------------------------------

    /// <summary>
    /// Write area properties back to the [Area] table via SQL UPDATE.
    /// Skips columns in excludeFields to preserve environment-specific values.
    /// Also skips columns not present on the target schema (logs a warning once per column).
    /// Type coercion and schema-drift handling delegate to the shared <see cref="TargetSchemaCache"/>
    /// (Phase 37-02).
    /// <para>
    /// Issue #43: <paramref name="areaName"/> (area.yml's top-level <c>name</c>, which is not in
    /// <c>properties</c>) is written to <c>[AreaName]</c> unless <c>AreaName</c> is excluded
    /// (<c>excludeAreaColumns</c>, or <c>excludeFields</c> like every other area column).
    /// </para>
    /// </summary>
    private void WriteAreaProperties(int areaId, Dictionary<string, object> properties, IReadOnlySet<string>? excludeFields, IReadOnlySet<string>? excludeAreaColumns = null, string? areaName = null)
    {
        var writeName = !string.IsNullOrWhiteSpace(areaName)
            && excludeFields?.Contains(AreaNameColumn) != true
            && excludeAreaColumns?.Contains(AreaNameColumn) != true;
        if (properties.Count == 0 && !writeName) return;

        var targetCols = _schemaCache.GetColumns("Area");

        var cb = new CommandBuilder();
        var first = true;
        if (writeName)
        {
            CommandBuilderValues.AddValue(cb, $"UPDATE [Area] SET [{AreaNameColumn}] = ", areaName);
            first = false;
        }
        else if (!string.IsNullOrWhiteSpace(areaName))
        {
            Log($"Keeping the target's area name for area ID={areaId}: {AreaNameColumn} is excluded.");
        }

        foreach (var kvp in properties)
        {
            // The name is written from area.yml's top-level name above, never twice.
            if (writeName && string.Equals(kvp.Key, AreaNameColumn, StringComparison.OrdinalIgnoreCase)) continue;

            // Skip excluded fields (per AREA-05) and excluded area columns (per AREA-08)
            if (excludeFields?.Contains(kvp.Key) == true) continue;
            if (excludeAreaColumns?.Contains(kvp.Key) == true) continue;

            // Skip columns that don't exist on the target schema (graceful cross-version handling)
            if (!targetCols.Contains(kvp.Key))
            {
                _schemaCache.LogMissingColumnOnce("Area", kvp.Key, _log);
                continue;
            }

            var coerced = _schemaCache.Coerce("Area", kvp.Key, kvp.Value);
            CommandBuilderValues.AddValue(cb,
                first ? $"UPDATE [Area] SET [{kvp.Key}] = " : $", [{kvp.Key}] = ", coerced);
            first = false;
        }
        // If all properties were excluded, nothing to update
        if (first) return;

        cb.Add(" WHERE [AreaID] = {0}", areaId);
        // Phase 38 A.2 (D-38-05): routed through ISqlExecutor seam for testability.
        _sqlExecutor.ExecuteNonQuery(cb);
    }

    /// <summary>
    /// Create a new area row via SQL INSERT using serialized properties.
    /// Called when the target area does not exist (AREA-04).
    /// </summary>
    private void CreateAreaFromProperties(int areaId, SerializedArea area, IReadOnlySet<string>? excludeFields)
    {
        var columns = new List<string> { "[AreaID]", "[AreaName]", "[AreaSort]", "[AreaUniqueId]" };
        var values = new List<object> { areaId, area.Name, area.SortOrder, area.AreaId };

        var targetCols = _schemaCache.GetColumns("Area");
        foreach (var kvp in area.Properties)
        {
            if (excludeFields?.Contains(kvp.Key) == true) continue;
            if (!targetCols.Contains(kvp.Key))
            {
                _schemaCache.LogMissingColumnOnce("Area", kvp.Key, _log);
                continue;
            }
            columns.Add($"[{kvp.Key}]");
            values.Add(_schemaCache.Coerce("Area", kvp.Key, kvp.Value) ?? DBNull.Value);
        }

        // 2026-04-20: wrap in SET IDENTITY_INSERT so explicit AreaID writes succeed against
        // a fresh target where Area.AreaId is an identity column. Keeping the areaId stable
        // across env is required for predicate.areaId references to work.
        //
        // Phase 38 WR-02: Wrap the INSERT in TRY/CATCH so SET IDENTITY_INSERT [Area] OFF is
        // always emitted even when the INSERT throws (FK violation, duplicate AreaUniqueId,
        // etc.). Without the CATCH, a failed INSERT would leave the connection's session
        // state with IDENTITY_INSERT still ON for [Area], and subsequent work on the same
        // pooled connection could fail unexpectedly. THROW re-raises the original exception
        // so the caller still sees the failure. The outer OFF is a belt-and-braces terminator
        // for the success path (TRY completes without entering CATCH).
        var cb = new CommandBuilder();
        cb.Add("SET IDENTITY_INSERT [Area] ON; ");
        cb.Add("BEGIN TRY ");
        cb.Add($"INSERT INTO [Area] ({string.Join(", ", columns)}) VALUES (");
        for (int i = 0; i < values.Count; i++)
            CommandBuilderValues.AddValue(cb, i > 0 ? ", " : "", values[i]);
        cb.Add("); ");
        cb.Add("END TRY BEGIN CATCH ");
        cb.Add("SET IDENTITY_INSERT [Area] OFF; ");
        cb.Add("THROW; ");
        cb.Add("END CATCH; ");
        cb.Add("SET IDENTITY_INSERT [Area] OFF;");
        // Phase 38 A.2 (D-38-05): routed through ISqlExecutor seam so the
        // SET IDENTITY_INSERT [Area] ON/OFF wrapping can be asserted by tests.
        _sqlExecutor.ExecuteNonQuery(cb);
    }

    // -------------------------------------------------------------------------
    // Phase 38 A.2 (D-38-05): internal test hooks for Area SQL write paths.
    // Access is gated by the <InternalsVisibleTo Include="Truvio.Commerce.Serializer.Tests" />
    // entry in Truvio.Commerce.Serializer.csproj. Production code never calls these.
    // The forwarder pattern avoids making the private methods public or using
    // reflection — reviewable and deterministic (checker warning W2 resolution).
    // -------------------------------------------------------------------------

    /// <summary>
    /// Test-only forwarder to the private <c>CreateAreaFromProperties</c>.
    /// Drives the Area INSERT path so the SET IDENTITY_INSERT [Area] ON/INSERT/OFF
    /// ordering can be asserted via the injected <see cref="ISqlExecutor"/>.
    /// </summary>
    internal void InvokeCreateAreaFromPropertiesForTest(int areaId, SerializedArea area, IReadOnlySet<string>? excludeFields)
        => CreateAreaFromProperties(areaId, area, excludeFields);

    /// <summary>
    /// Test-only forwarder to the private <c>WriteAreaProperties</c>. Drives the
    /// Area UPDATE path to confirm it does NOT emit IDENTITY_INSERT wrappers.
    /// </summary>
    internal void InvokeUpdateAreaFromPropertiesForTest(int areaId, Dictionary<string, object> properties, IReadOnlySet<string>? excludeFields, IReadOnlySet<string>? excludeAreaColumns = null, string? areaName = null)
        => WriteAreaProperties(areaId, properties, excludeFields, excludeAreaColumns, areaName);

    /// <summary>The <c>[Area]</c> column holding the website name (area.yml's top-level <c>name</c>).</summary>
    internal const string AreaNameColumn = "AreaName";

    // -------------------------------------------------------------------------
    // Page deserialization
    // -------------------------------------------------------------------------

    internal void DeserializePageSafe(SerializedPage dto, WriteContext ctx)
    {
        // Cascade skip: if any ancestor failed, skip this page and all its children
        if (ctx.FailedParentGuids.Contains(dto.PageUniqueId))
        {
            ctx.Record(dto, Change.Skipped, "Parent failed");
            Log($"SKIPPED page {dto.PageUniqueId} ('{dto.MenuText}') — parent failed");
            return;
        }

        // Check if any ancestor of this page is in the failed set by traversal context
        // (FailedParentGuids accumulates failed pages; children have their parent GUID tracked separately)
        // The cascade skip check above handles direct parent matching; the broader check is handled
        // by not recursing into children when a parent throws (implicit via exception handling below)

        try
        {
            int resolvedId = DeserializePage(dto, ctx);

            if (resolvedId < 0 && !_isDryRun)
                return;

            var gridRowCache = resolvedId < 0 ? new Dictionary<Guid, int>() : ctx.LoadGridRows(resolvedId);

            foreach (var row in dto.GridRows)
            {
                DeserializeGridRowSafe(row, resolvedId, gridRowCache, ctx);
            }

            // Foundry #1315: paragraphs placed directly on the page (GridRowId 0). Written
            // AFTER the grid rows so the paragraph cache below sees rows' paragraphs too.
            DeserializePageLevelParagraphs(dto, resolvedId, ctx);

            // Recurse children with this page as parent
            var savedParentPageId = ctx.ParentPageId;
            ctx.ParentPageId = resolvedId;
            foreach (var child in dto.Children)
            {
                DeserializePageSafe(child, ctx);
            }
            ctx.ParentPageId = savedParentPageId;
        }
        catch (Exception ex)
        {
            ctx.Record(dto, Change.Failed);
            var msg = $"ERROR deserializing page {dto.PageUniqueId} ('{dto.MenuText}'): {ex.Message}";
            ctx.Errors.Add(msg);
            Log(msg);

            // Mark this page as failed so all descendant pages are cascade-skipped
            ctx.FailedParentGuids.Add(dto.PageUniqueId);
            Log($"  SKIPPED children of {dto.PageUniqueId} due to parent failure");
        }
    }

    /// <summary>
    /// Writes a single page to DW (insert or update). Returns the resolved numeric page ID,
    /// or -1 in dry-run CREATE mode (no DW ID assigned).
    /// </summary>
    private int DeserializePage(SerializedPage dto, WriteContext ctx)
    {
        // Phase 37-05: inline template validation removed — the manifest pre-flight
        // (ValidateTemplateManifest) now covers all layout / item-type / grid-row refs.

        if (!ctx.PageGuidCache.TryGetValue(dto.PageUniqueId, out var existingId))
        {
            // INSERT path — GUID not found in target area
            if (_isDryRun)
            {
                Log($"[DRY-RUN] CREATE page {dto.PageUniqueId} ('{dto.MenuText}')");
                foreach (var f in dto.Fields)
                    Log($"  set {f.Key} = '{f.Value}'");
                LogDryRunItemListCreate(dto.ItemLists);
                if (dto.Permissions.Count > 0)
                    Log($"[DRY-RUN] Would apply {dto.Permissions.Count} permission(s) to page {dto.PageUniqueId}");
                ctx.Record(dto, Change.Created);
                return -1;
            }

            var page = new Page();
            page.UniqueId = dto.PageUniqueId;
            page.AreaId = ctx.TargetAreaId;
            page.ParentPageId = ctx.ParentPageId;
            page.MenuText = dto.MenuText;
            page.UrlName = dto.UrlName;
            page.Active = dto.IsActive;
            page.Sort = dto.SortOrder;
            page.ItemType = dto.ItemType ?? string.Empty;
            page.LayoutTemplate = dto.Layout ?? string.Empty;
            page.LayoutApplyToSubPages = dto.LayoutApplyToSubPages;
            page.IsFolder = dto.IsFolder;
            page.IsTemplate = dto.IsTemplate;
            page.TreeSection = dto.TreeSection ?? string.Empty;
            ApplyPageProperties(page, dto);
            // Do NOT set page.ID — leave 0 for insert path (Pitfall 4)

            var saved = _derivedColumns.SavePage(page);
            ctx.PageGuidCache[dto.PageUniqueId] = saved.ID;

            // Apply ItemType fields via ItemService (page.Item[key] = value does not persist)
            var refetched = Services.Pages.GetPage(saved.ID);
            if (refetched != null)
            {
                var pageExclude = ctx.ExcludeFieldsByItemType != null
                    ? ExclusionMerger.MergeFieldExclusions(
                        ctx.ExcludeFields?.ToList() ?? new List<string>(),
                        ctx.ExcludeFieldsByItemType,
                        dto.ItemType)
                    : ctx.ExcludeFields;
                SaveItemFields(refetched.ItemType, refetched.ItemId,
                    ItemListWriter.FieldsWithoutLists(dto.Fields, dto.ItemLists),
                    ItemListWriter.Protect(pageExclude, dto.ItemLists));
                // Content ownership R7: the page item's lists are created with the page.
                ApplyItemLists(refetched.ItemType, refetched.ItemId, ItemListIdentity.PageOwner(dto.PageUniqueId),
                    PageLabel(dto), dto.ItemLists, dto.ItemListOptions, ItemListLifecycle.Overwrite);

                // Re-apply LayoutTemplate if DW overwrote it during HandleItemStructure
                // (DW sets it to the ItemType's default template on new pages)
                if (!string.IsNullOrEmpty(dto.Layout) && refetched.LayoutTemplate != dto.Layout)
                {
                    Log($"  Re-applying LayoutTemplate: '{refetched.LayoutTemplate}' -> '{dto.Layout}'");
                    refetched.LayoutTemplate = dto.Layout;
                    _derivedColumns.SavePage(refetched);
                }

                // Apply PropertyItem fields (e.g. Icon, SubmenuType)
                SavePropertyItemFields(refetched, dto.PropertyFields, pageExclude);

                ResyncMenuTextAfterItemWrite(saved.ID, dto);
            }

            ctx.Record(dto, Change.Created);
            Log($"CREATED page {dto.PageUniqueId} -> ID={saved.ID}");
            _permissionMapper.ApplyPermissions(saved.ID, "Page", dto.Permissions);
            return saved.ID;
        }
        else
        {
            // Content ownership R1: create-only. An existing page whose header says
            // onExisting: keep is not written at all: no scalar, item field, parent, sort,
            // permission or link. Its rows, paragraphs and child pages still run with their own
            // headers (an anchor paragraph on a kept page converges).
            if (ShouldKeep(dto.Ownership, $"page {dto.PageUniqueId} ('{dto.MenuText}')"))
            {
                _kept.PageIds.Add(existingId);
                ctx.Record(dto, Change.Preserved, "onExisting: keep");
                Log($"{(_isDryRun ? "[DRY-RUN] " : "")}KEPT page {dto.PageUniqueId} (ID={existingId}): onExisting: keep, the existing page is left as it is");
                return existingId;
            }

            // UPDATE path — GUID matched an existing page
            // Load existing page from DW so it has an internally-set ID (DW Entity<int>.ID has no public setter)
            var existingPage = Services.Pages.GetPage(existingId);
            if (existingPage == null)
            {
                throw new InvalidOperationException(
                    $"Could not load existing page with ID {existingId} for update.");
            }

            // Merge mode — field-level fill.
            // Supersedes the row-level skip previously enforced here (Phase 37-01 D-06).
            // The page document's own header mode decides; the pass strategy is the fallback.
            if (StrategyFor(dto.Ownership) == ConflictStrategy.DestinationWins)
            {
                var mergeExclude = ctx.ExcludeFieldsByItemType != null
                    ? ExclusionMerger.MergeFieldExclusions(
                        ctx.ExcludeFields?.ToList() ?? new List<string>(),
                        ctx.ExcludeFieldsByItemType,
                        dto.ItemType)
                    : ctx.ExcludeFields;

                if (_isDryRun)
                {
                    var pageListFill = ApplyItemLists(existingPage.ItemType, existingPage.ItemId, ItemListIdentity.PageOwner(dto.PageUniqueId),
                        PageLabel(dto), dto.ItemLists, dto.ItemListOptions, ItemListLifecycle.Fill);
                    LogMergeFillDryRun(dto, existingPage, mergeExclude, ctx, pageListFill);
                    return existingId;
                }

                // Identity: GUID and area. Content ownership R2: the parent is NOT reset under
                // Merge. An editor who moved the page keeps it where they put it; only a page
                // the run creates takes its parent from the YAML tree.
                existingPage.UniqueId = dto.PageUniqueId;
                existingPage.AreaId = ctx.TargetAreaId;
                if (existingPage.ParentPageId != ctx.ParentPageId)
                    Log($"Merge keeps the target's parent for page {dto.PageUniqueId} (ID={existingId}): " +
                        $"parent ID={existingPage.ParentPageId}, YAML tree places it under ID={ctx.ParentPageId}.");

                int filled = 0;
                int left = 0;

                // R2: a shortcut or ecom product page the target already has holds a target id;
                // the link pass must not read it as a source id (MergeLinkScope).
                if (!MergePredicate.IsUnsetForMerge(existingPage.ShortCut))
                    _mergeLinkScope.KeepShortcut(existingId);
                if (existingPage.NavigationSettings != null
                    && !MergePredicate.IsUnsetForMerge(existingPage.NavigationSettings.ProductPage))
                    _mergeLinkScope.KeepProductPage(existingId);

                filled += FillPage(existingPage, dto, write: true, ref left).Count;

                _derivedColumns.SavePage(existingPage);

                // Issue #42: the property item is created only after the page saved, so a failing
                // save cannot leave an orphan item row behind (and a retry another one).
                if (EnsurePagePropertyItem(existingPage))
                {
                    filled++;
                    _derivedColumns.SavePage(existingPage);
                }

                // D-02 / D-03: field-level merge for ItemFields + PropertyItem fields.
                filled += MergeItemFields(existingPage.ItemType, existingPage.ItemId,
                    ItemListWriter.FieldsWithoutLists(dto.Fields, dto.ItemLists), mergeExclude, ref left);
                // Content ownership R7: the page item's lists are filled like its fields: existing
                // entries keep what they have, missing entries are added, nothing is removed.
                filled += ApplyItemLists(existingPage.ItemType, existingPage.ItemId, ItemListIdentity.PageOwner(dto.PageUniqueId),
                    PageLabel(dto), dto.ItemLists, dto.ItemListOptions, ItemListLifecycle.Fill).Changes;
                filled += MergePropertyItemFields(existingPage, dto.PropertyFields, mergeExclude, ref left);

                // Permissions NOT applied on Merge UPDATE.
                // (Intentionally absent: no _permissionMapper.ApplyPermissions call here.)

                // D-11: new log format + counter repurpose.
                if (filled == 0) ctx.Record(dto, Change.Preserved, "No changes");
                else ctx.Record(dto, Change.Updated);
                Log($"Merge-fill: page {dto.PageUniqueId} (ID={existingId}) - {filled} filled, {left} left");

                // D-07: child recursion (gridrows -> columns -> paragraphs) continues below and
                // inherits _conflictStrategy automatically.
                return existingId;
            }

            if (_isDryRun)
            {
                var pageLists = ApplyItemLists(existingPage.ItemType, existingPage.ItemId, ItemListIdentity.PageOwner(dto.PageUniqueId),
                    PageLabel(dto), dto.ItemLists, dto.ItemListOptions, ItemListLifecycle.Overwrite);
                LogDryRunPageUpdate(dto, existingPage, ctx, pageLists);
                return existingId;
            }

            // Apply scalar properties (source-wins)
            existingPage.UniqueId = dto.PageUniqueId;
            existingPage.AreaId = ctx.TargetAreaId;
            existingPage.ParentPageId = ctx.ParentPageId;
            existingPage.MenuText = dto.MenuText;
            existingPage.UrlName = dto.UrlName;
            existingPage.Active = dto.IsActive;
            existingPage.Sort = dto.SortOrder;
            existingPage.ItemType = dto.ItemType ?? string.Empty;
            existingPage.LayoutTemplate = dto.Layout ?? string.Empty;
            existingPage.LayoutApplyToSubPages = dto.LayoutApplyToSubPages;
            existingPage.IsFolder = dto.IsFolder;
            existingPage.IsTemplate = dto.IsTemplate;
            existingPage.TreeSection = dto.TreeSection ?? string.Empty;
            ApplyPageProperties(existingPage, dto);

            _derivedColumns.SavePage(existingPage);

            // Issue #42: after the save, so a failing save leaves no orphan property item.
            if (EnsurePagePropertyItem(existingPage))
                _derivedColumns.SavePage(existingPage);

            // Apply ItemType fields via ItemService (source-wins)
            var updatePageExclude = ctx.ExcludeFieldsByItemType != null
                ? ExclusionMerger.MergeFieldExclusions(
                    ctx.ExcludeFields?.ToList() ?? new List<string>(),
                    ctx.ExcludeFieldsByItemType,
                    dto.ItemType)
                : ctx.ExcludeFields;
            SaveItemFields(existingPage.ItemType, existingPage.ItemId,
                ItemListWriter.FieldsWithoutLists(dto.Fields, dto.ItemLists),
                ItemListWriter.Protect(updatePageExclude, dto.ItemLists));
            // Content ownership R7: Replace writes the page item's lists as the document has them;
            // an entry only the host has is left in place and reported, never deleted.
            ApplyItemLists(existingPage.ItemType, existingPage.ItemId, ItemListIdentity.PageOwner(dto.PageUniqueId),
                PageLabel(dto), dto.ItemLists, dto.ItemListOptions, ItemListLifecycle.Overwrite);

            // Apply PropertyItem fields (e.g. Icon, SubmenuType)
            SavePropertyItemFields(existingPage, dto.PropertyFields, updatePageExclude);

            ResyncMenuTextAfterItemWrite(existingId, dto);

            ctx.Record(dto, Change.Updated);
            Log($"UPDATED page {dto.PageUniqueId} (ID={existingId})");
            _permissionMapper.ApplyPermissions(existingId, "Page", dto.Permissions);
            return existingId;
        }
    }

    // -------------------------------------------------------------------------
    // Grid row deserialization
    // -------------------------------------------------------------------------

    private void DeserializeGridRowSafe(
        SerializedGridRow dto,
        int pageId,
        Dictionary<Guid, int> gridRowCache,
        WriteContext ctx)
    {
        try
        {
            int resolvedGridRowId = DeserializeGridRow(dto, pageId, gridRowCache, ctx);

            // A negative row id is only a placeholder during preview. Its
            // paragraphs must still go through their own identity and keep checks.
            if (resolvedGridRowId < 0 && !_isDryRun)
                return;

            var paragraphCache = pageId < 0 ? new() : ctx.LoadParagraphs(pageId);

            foreach (var column in dto.Columns)
            {
                // Swift may display only the first paragraph. A preserved paragraph may
                // have moved, so count its actual target placement, not its YAML slot.
                string? createReason = null;
                if (_entry.IsPrepared && dto.ItemType == "Swift-v2_Row" &&
                    ((resolvedGridRowId > 0 && paragraphCache.Values.Any(p =>
                        p.Row == resolvedGridRowId && p.Column == column.Id)) ||
                     column.Paragraphs.Count(p => !paragraphCache.ContainsKey(p.ParagraphUniqueId)) > 1))
                    createReason = "Swift may render only one paragraph in this column. Use an empty column or a new row, or review an explicit update to the visible paragraph.";

                foreach (var para in column.Paragraphs)
                {
                    DeserializeParagraphSafe(para, pageId, resolvedGridRowId, column.Id, paragraphCache, ctx, createReason);
                }
            }
        }
        catch (Exception ex)
        {
            ctx.Record(dto, Change.Failed);
            var msg = $"ERROR deserializing grid row {dto.Id} on page {pageId}: {ex.Message}";
            ctx.Errors.Add(msg);
            Log(msg);
        }
    }

    private int DeserializeGridRow(
        SerializedGridRow dto,
        int pageId,
        Dictionary<Guid, int> gridRowCache,
        WriteContext ctx)
    {
        // Phase 37-05: inline validation removed — manifest pre-flight covers these refs.

        if (!gridRowCache.TryGetValue(dto.Id, out var existingGridRowId))
        {
            // INSERT path
            if (_isDryRun)
            {
                Log($"[DRY-RUN] CREATE grid row {dto.Id} (sort={dto.SortOrder}) on page {pageId}");
                if (dto.Permissions.Count > 0)
                    Log($"[DRY-RUN] Would apply {dto.Permissions.Count} permission(s) to grid row {dto.Id}");
                ctx.Record(dto, Change.Created);
                return -1;
            }

            var row = new GridRow(pageId);
            row.UniqueId = dto.Id;
            row.Sort = dto.SortOrder;
            if (!string.IsNullOrEmpty(dto.DefinitionId))
                row.DefinitionId = dto.DefinitionId;
            if (!string.IsNullOrEmpty(dto.ItemType))
                row.ItemType = dto.ItemType;
            ApplyGridRowVisualProperties(row, dto);
            // Do NOT set row.ID (insert path)

            Services.Grids.SaveGridRow(row);

            // Re-query to get DW-assigned numeric ID (Pitfall 1: SaveGridRow returns bool, not GridRow)
            var saved = Services.Grids.GetGridRowsByPageId(pageId)
                .FirstOrDefault(gr => gr.UniqueId == dto.Id);

            if (saved == null)
                throw new InvalidOperationException($"Could not find inserted grid row with GUID {dto.Id}");

            // GridRow.SaveGridRow does NOT auto-create Items (unlike SaveParagraph).
            // Create Item manually and link it to the grid row.
            if (!string.IsNullOrEmpty(dto.ItemType) && string.IsNullOrEmpty(saved.ItemId))
            {
                try
                {
                    var item = new Dynamicweb.Content.Items.Item(dto.ItemType);
                    using (var itemContext = new Dynamicweb.Content.Items.ItemContext())
                        item.Save(itemContext);
                    Log($"  GridRow Item created: type={dto.ItemType}, id={item.Id}");
                    saved.ItemId = item.Id;
                    Services.Grids.SaveGridRow(saved);
                    var gridRowExclude = ctx.ExcludeFieldsByItemType != null
                        ? ExclusionMerger.MergeFieldExclusions(
                            ctx.ExcludeFields?.ToList() ?? new List<string>(),
                            ctx.ExcludeFieldsByItemType,
                            dto.ItemType)
                        : ctx.ExcludeFields;
                    SaveItemFields(dto.ItemType, item.Id, dto.Fields, gridRowExclude);
                }
                catch (Exception ex)
                {
                    Log($"  WARNING: GridRow Item creation failed: {ex.Message}");
                }
            }
            else if (!string.IsNullOrEmpty(saved.ItemId))
            {
                var gridRowExclude2 = ctx.ExcludeFieldsByItemType != null
                    ? ExclusionMerger.MergeFieldExclusions(
                        ctx.ExcludeFields?.ToList() ?? new List<string>(),
                        ctx.ExcludeFieldsByItemType,
                        dto.ItemType)
                    : ctx.ExcludeFields;
                SaveItemFields(dto.ItemType, saved.ItemId, dto.Fields, gridRowExclude2);
            }

            var newGridRowId = saved.ID;
            ctx.Record(dto, Change.Created);
            Log($"CREATED grid row {dto.Id} -> ID={newGridRowId} on page {pageId}");
            _permissionMapper.ApplyPermissions(newGridRowId, "GridRow", dto.Permissions);
            return newGridRowId;
        }
        else
        {
            // Content ownership R1: an existing grid row stamped onExisting: keep is not written
            // (sort, definition, item, visual properties, permissions). Its paragraphs still run
            // with their own headers.
            if (ShouldKeep(dto.Ownership, $"grid row {dto.Id} on page {pageId}"))
            {
                ctx.Record(dto, Change.Preserved, "onExisting: keep");
                Log($"{(_isDryRun ? "[DRY-RUN] " : "")}KEPT grid row {dto.Id} (ID={existingGridRowId}): onExisting: keep, the existing row is left as it is");
                return existingGridRowId;
            }

            // Content ownership R2: Merge is destination-wins for an existing grid row too.
            if (StrategyFor(dto.Ownership) == ConflictStrategy.DestinationWins)
                return MergeGridRow(dto, pageId, existingGridRowId, ctx);

            // UPDATE path
            if (_isDryRun)
            {
                // Fetch existing to compare sort order
                var existingRows = Services.Grids.GetGridRowsByPageId(pageId);
                var existingRow = existingRows.FirstOrDefault(gr => gr.ID == existingGridRowId);
                // The serialize side numbers a page's rows 1..N in (Sort, ID) order; a row already
                // in that position only gets its number tidied, which is no change of order.
                var position = DryRunDiff.GridRowPosition(existingRows.Select(gr => (gr.ID, gr.Sort)), existingGridRowId);
                if (existingRow != null && existingRow.Sort != dto.SortOrder && position != dto.SortOrder)
                {
                    Log($"[DRY-RUN] UPDATE grid row {dto.Id} (ID={existingGridRowId}): Sort: {existingRow.Sort} -> {dto.SortOrder}");
                    ctx.Record(dto, Change.Updated);
                }
                else if (existingRow != null && existingRow.Sort != dto.SortOrder)
                {
                    Log($"[DRY-RUN] SKIP grid row {dto.Id} (ID={existingGridRowId}) (unchanged position {position}; its Sort number {existingRow.Sort} is renumbered to {dto.SortOrder})");
                    ctx.Record(dto, Change.Preserved, "No changes");
                }
                else
                {
                    Log($"[DRY-RUN] SKIP grid row {dto.Id} (ID={existingGridRowId}) (unchanged)");
                    ctx.Record(dto, Change.Preserved, "No changes");
                }
                if (StrategyFor(dto.Ownership) != ConflictStrategy.DestinationWins && dto.Permissions.Count > 0)
                    Log($"[DRY-RUN] Would apply {dto.Permissions.Count} permission(s) to grid row {dto.Id}");
                return existingGridRowId;
            }

            // Load existing grid row from DW so it has internally-set ID (DW Entity<int>.ID has no public setter)
            var existingRow2 = Services.Grids.GetGridRowsByPageId(pageId)
                .FirstOrDefault(gr => gr.ID == existingGridRowId);
            if (existingRow2 == null)
            {
                throw new InvalidOperationException(
                    $"Could not load existing grid row with ID {existingGridRowId} for update.");
            }

            existingRow2.UniqueId = dto.Id;
            existingRow2.Sort = dto.SortOrder;
            if (!string.IsNullOrEmpty(dto.DefinitionId))
                existingRow2.DefinitionId = dto.DefinitionId;
            if (!string.IsNullOrEmpty(dto.ItemType))
                existingRow2.ItemType = dto.ItemType;
            ApplyGridRowVisualProperties(existingRow2, dto);

            Services.Grids.SaveGridRow(existingRow2);

            // Apply ItemType fields via ItemService
            if (!string.IsNullOrEmpty(existingRow2.ItemId))
            {
                var gridRowUpdateExclude = ctx.ExcludeFieldsByItemType != null
                    ? ExclusionMerger.MergeFieldExclusions(
                        ctx.ExcludeFields?.ToList() ?? new List<string>(),
                        ctx.ExcludeFieldsByItemType,
                        dto.ItemType)
                    : ctx.ExcludeFields;
                SaveItemFields(dto.ItemType, existingRow2.ItemId, dto.Fields, gridRowUpdateExclude);
            }

            ctx.Record(dto, Change.Updated);
            Log($"UPDATED grid row {dto.Id} (ID={existingGridRowId})");
            // Permissions NOT applied on Merge UPDATE.
            // (Intentionally absent on the DestinationWins path: no ApplyPermissions call there.)
            if (StrategyFor(dto.Ownership) != ConflictStrategy.DestinationWins)
                _permissionMapper.ApplyPermissions(existingGridRowId, "GridRow", dto.Permissions);
            return existingGridRowId;
        }
    }

    // -------------------------------------------------------------------------
    // Paragraph deserialization
    // -------------------------------------------------------------------------

    /// <summary>
    /// Foundry #1315: writes the page's gridless paragraphs back with <c>GridRowId = 0</c>,
    /// the shape stock Swift 2 service pages use (rendered through
    /// <c>Model.Placeholder("dwcontent")</c>). Always logs the count — a silent drop here is
    /// exactly what made those pages ship empty, so the number has to be in the log whether it
    /// is zero or not for the pages that carry them.
    /// </summary>
    private void DeserializePageLevelParagraphs(SerializedPage dto, int pageId, WriteContext ctx)
    {
        if (dto.Paragraphs.Count == 0)
            return;

        Log($"Page-level paragraphs (GridRowId 0) for page {dto.PageUniqueId} (ID={pageId}): {dto.Paragraphs.Count}");

        var paragraphCache = pageId < 0 ? new() : ctx.LoadParagraphs(pageId);

        foreach (var para in dto.Paragraphs)
        {
            DeserializeParagraphSafe(para, pageId, gridRowId: 0, columnId: para.ColumnId ?? 0, paragraphCache, ctx);
        }
    }

    private void DeserializeParagraphSafe(
        SerializedParagraph dto,
        int pageId,
        int gridRowId,
        int columnId,
        Dictionary<Guid, (int Id, int Row, int Column)> paragraphCache,
        WriteContext ctx,
        string? createReason = null)
    {
        try
        {
            DeserializeParagraph(dto, pageId, gridRowId, columnId, paragraphCache, ctx, createReason);
        }
        catch (Exception ex)
        {
            ctx.Record(dto, Change.Failed);
            var msg = $"ERROR deserializing paragraph {dto.ParagraphUniqueId} on page {pageId}: {ex.Message}";
            ctx.Errors.Add(msg);
            Log(msg);
        }
    }

    private void DeserializeParagraph(
        SerializedParagraph dto,
        int pageId,
        int gridRowId,
        int columnId,
        Dictionary<Guid, (int Id, int Row, int Column)> paragraphCache,
        WriteContext ctx,
        string? createReason)
    {
        // Phase 37-05: inline validation removed — manifest pre-flight covers item types.

        if (!paragraphCache.TryGetValue(dto.ParagraphUniqueId, out var placement))
        {
            // INSERT path
            if (_isDryRun)
            {
                Log($"[DRY-RUN] CREATE paragraph {dto.ParagraphUniqueId} (sort={dto.SortOrder}, type={dto.ItemType}) on page {pageId}");
                foreach (var f in dto.Fields)
                    Log($"  set {f.Key} = '{f.Value}'");
                LogDryRunItemListCreate(dto.ItemLists);
                if (dto.Permissions.Count > 0)
                    Log($"[DRY-RUN] Would apply {dto.Permissions.Count} permission(s) to paragraph {dto.ParagraphUniqueId}");
                ctx.Record(dto, Change.Created, createReason);
                return;
            }

            var para = new Paragraph();
            para.UniqueId = dto.ParagraphUniqueId;
            para.PageID = pageId;
            para.GridRowId = gridRowId;
            para.GridRowColumn = columnId;
            para.Sort = dto.SortOrder;
            para.Header = dto.Header;
            para.Template = dto.Template;
            para.ColorSchemeId = dto.ColorSchemeId;
            para.ItemType = dto.ItemType;
            // Foundry #1315: the placeholder a page-level paragraph renders into. Only written
            // when the document carries one — grid-placed paragraphs keep DW's own default.
            if (!string.IsNullOrEmpty(dto.Container))
                para.Container = dto.Container;
            para.ModuleSystemName = dto.ModuleSystemName ?? string.Empty;
            para.ModuleSettings = XmlFormatter.Compact(dto.ModuleSettings) ?? string.Empty;
            // Do NOT set para.ID (insert path)

            _derivedColumns.SaveParagraph(para);

            // Re-query to get assigned ID
            var saved = Services.Paragraphs.GetParagraphsByPageId(pageId)
                .FirstOrDefault(p => p.UniqueId == dto.ParagraphUniqueId);

            // Apply ItemType fields via ItemService using paragraph's ItemId (not paragraph ID)
            if (saved != null)
            {
                var paraExclude = ctx.ExcludeFieldsByItemType != null
                    ? ExclusionMerger.MergeFieldExclusions(
                        ctx.ExcludeFields?.ToList() ?? new List<string>(),
                        ctx.ExcludeFieldsByItemType,
                        dto.ItemType)
                    : ctx.ExcludeFields;
                SaveItemFields(dto.ItemType, saved.ItemId,
                    ItemListWriter.FieldsWithoutLists(dto.Fields, dto.ItemLists),
                    ItemListWriter.Protect(paraExclude, dto.ItemLists));
                // Content ownership R7: the paragraph item's lists are created with the paragraph.
                ApplyItemLists(dto.ItemType, saved.ItemId, ItemListIdentity.ParagraphOwner(dto.ParagraphUniqueId),
                    ParagraphLabel(dto), dto.ItemLists, dto.ItemListOptions, ItemListLifecycle.Overwrite);

                // Re-apply fields that DW may overwrite during HandleItemStructure:
                // - Header: DW sets it to Item's title (template default)
                // - ModuleSystemName/ModuleSettings: may not persist on new paragraphs
                bool needsResave = false;
                if (saved.Header != (dto.Header ?? string.Empty))
                {
                    saved.Header = dto.Header ?? string.Empty;
                    needsResave = true;
                }
                if (!string.IsNullOrEmpty(dto.ModuleSystemName) && saved.ModuleSystemName != dto.ModuleSystemName)
                {
                    saved.ModuleSystemName = dto.ModuleSystemName;
                    saved.ModuleSettings = XmlFormatter.Compact(dto.ModuleSettings) ?? string.Empty;
                    needsResave = true;
                }
                if (!string.IsNullOrEmpty(dto.Template) && saved.Template != dto.Template)
                {
                    saved.Template = dto.Template;
                    needsResave = true;
                }
                if (!string.IsNullOrEmpty(dto.ColorSchemeId) && saved.ColorSchemeId != dto.ColorSchemeId)
                {
                    saved.ColorSchemeId = dto.ColorSchemeId;
                    needsResave = true;
                }
                if (needsResave)
                    _derivedColumns.SaveParagraph(saved);

                _permissionMapper.ApplyPermissions(saved.ID, "Paragraph", dto.Permissions);
                _kept.WrittenParagraphIds.Add(saved.ID);
            }
            else if (dto.Permissions.Count > 0)
            {
                Log($"WARNING: could not re-query inserted paragraph {dto.ParagraphUniqueId} — permissions not applied");
            }

            ctx.Record(dto, Change.Created, createReason);
            Log($"CREATED paragraph {dto.ParagraphUniqueId} on page {pageId}");
        }
        else
        {
            var existingParagraphId = placement.Id;
            // Content ownership R1: an existing paragraph stamped onExisting: keep is not written
            // (row, column, sort, header, template, module settings, item fields, permissions)
            // and is left out of the link pass.
            if (ShouldKeep(dto.Ownership, $"paragraph {dto.ParagraphUniqueId} on page {pageId}"))
            {
                _kept.ParagraphIds.Add(existingParagraphId);
                ctx.Record(dto, Change.Preserved, "onExisting: keep");
                Log($"{(_isDryRun ? "[DRY-RUN] " : "")}KEPT paragraph {dto.ParagraphUniqueId} (ID={existingParagraphId}): onExisting: keep, the existing paragraph is left as it is");
                return;
            }

            // Content ownership R2: Merge is destination-wins for an existing paragraph too.
            if (StrategyFor(dto.Ownership) == ConflictStrategy.DestinationWins)
            {
                MergeParagraph(dto, pageId, existingParagraphId, ctx);
                if (!_isDryRun)
                    _kept.WrittenParagraphIds.Add(existingParagraphId);
                return;
            }

            // UPDATE path
            if (_isDryRun)
            {
                var existingParagraphs = Services.Paragraphs.GetParagraphsByPageId(pageId);
                var existing = existingParagraphs.FirstOrDefault(p => p.ID == existingParagraphId);
                if (existing == null)
                    throw new InvalidOperationException($"Could not load existing paragraph with ID {existingParagraphId} for preview.");
                var paragraphLists = ApplyItemLists(existing.ItemType, existing.ItemId, ItemListIdentity.ParagraphOwner(dto.ParagraphUniqueId),
                    ParagraphLabel(dto), dto.ItemLists, dto.ItemListOptions, ItemListLifecycle.Overwrite);
                LogDryRunParagraphUpdate(dto, existing, ctx, paragraphLists);
                return;
            }

            // Load existing paragraph for update
            var existingForUpdate = Services.Paragraphs.GetParagraphsByPageId(pageId)
                .FirstOrDefault(p => p.ID == existingParagraphId);

            if (existingForUpdate == null)
            {
                throw new InvalidOperationException(
                    $"Could not load existing paragraph with ID {existingParagraphId} for update.");
            }

            existingForUpdate.UniqueId = dto.ParagraphUniqueId;
            existingForUpdate.GridRowId = gridRowId;
            existingForUpdate.GridRowColumn = columnId;
            existingForUpdate.Sort = dto.SortOrder;
            existingForUpdate.Header = dto.Header;
            existingForUpdate.Template = dto.Template;
            existingForUpdate.ColorSchemeId = dto.ColorSchemeId;
            existingForUpdate.ItemType = dto.ItemType;
            // Foundry #1315: see the insert path — container is written only when shipped.
            if (!string.IsNullOrEmpty(dto.Container))
                existingForUpdate.Container = dto.Container;
            existingForUpdate.ModuleSystemName = dto.ModuleSystemName ?? string.Empty;
            existingForUpdate.ModuleSettings = XmlFormatter.CompactWithMerge(dto.ModuleSettings, existingForUpdate.ModuleSettings) ?? string.Empty;

            _derivedColumns.SaveParagraph(existingForUpdate);

            // Apply ItemType fields via ItemService (source-wins)
            var paraUpdateExclude = ctx.ExcludeFieldsByItemType != null
                ? ExclusionMerger.MergeFieldExclusions(
                    ctx.ExcludeFields?.ToList() ?? new List<string>(),
                    ctx.ExcludeFieldsByItemType,
                    dto.ItemType)
                : ctx.ExcludeFields;
            SaveItemFields(existingForUpdate.ItemType, existingForUpdate.ItemId,
                ItemListWriter.FieldsWithoutLists(dto.Fields, dto.ItemLists),
                ItemListWriter.Protect(paraUpdateExclude, dto.ItemLists));
            // Content ownership R7: Replace writes the paragraph item's lists as the document has
            // them: matched entries are overwritten, missing ones created, in document order. An
            // entry only the host has is left in place after them and reported, never deleted.
            ApplyItemLists(existingForUpdate.ItemType, existingForUpdate.ItemId, ItemListIdentity.ParagraphOwner(dto.ParagraphUniqueId),
                ParagraphLabel(dto), dto.ItemLists, dto.ItemListOptions, ItemListLifecycle.Overwrite);
            // Permissions NOT applied on Merge UPDATE.
            // (Intentionally absent on the DestinationWins path: no ApplyPermissions call there.)
            if (StrategyFor(dto.Ownership) != ConflictStrategy.DestinationWins)
                _permissionMapper.ApplyPermissions(existingParagraphId, "Paragraph", dto.Permissions);
            _kept.WrittenParagraphIds.Add(existingParagraphId);
            ctx.Record(dto, Change.Updated);
            Log($"UPDATED paragraph {dto.ParagraphUniqueId} (ID={existingParagraphId})");
        }
    }

    // -------------------------------------------------------------------------
    // Merge (destination-wins) for existing grid rows and paragraphs: R2
    // -------------------------------------------------------------------------

    /// <summary>
    /// Content ownership R2: Merge on an existing grid row is the same field-level fill a page
    /// gets. Sort is the target's (an editor's reordering stays); definition, item type and
    /// visual properties are written only where the target is empty; item fields go through
    /// <see cref="MergeItemFields"/>, so a set value is never overwritten and an item field
    /// absent from YAML is never nulled. Permissions are not touched. Through 1.0.8-beta Merge
    /// overwrote all of this source-wins.
    /// </summary>
    private int MergeGridRow(SerializedGridRow dto, int pageId, int existingGridRowId, WriteContext ctx)
    {
        var existingRow = Services.Grids.GetGridRowsByPageId(pageId)
            .FirstOrDefault(gr => gr.ID == existingGridRowId)
            ?? throw new InvalidOperationException(
                $"Could not load existing grid row with ID {existingGridRowId} for merge.");

        int left = 0;
        int filled = MergeGridRowScalars(existingRow, dto, ref left, !_isDryRun, out var itemType);
        var createsItem = !string.IsNullOrEmpty(dto.ItemType) && string.IsNullOrEmpty(existingRow.ItemId)
            && string.Equals(itemType, dto.ItemType, StringComparison.OrdinalIgnoreCase);

        if (_isDryRun)
        {
            var rowFieldFills = ItemFieldWouldFills(itemType, existingRow.ItemId, dto.Fields,
                ExclusionMerger.ForItemType(ctx.ExcludeFields, ctx.ExcludeFieldsByItemType, dto.ItemType));
            Log($"[DRY-RUN] Merge-fill: grid row {dto.Id} (ID={existingGridRowId}) - {filled} scalar(s) would be filled, " +
                $"{left} left; sort and position kept, item fields filled only where empty");
            foreach (var line in rowFieldFills) Log(line);
            if (createsItem) Log($"  would create grid row item {itemType}");
            if (filled == 0 && rowFieldFills.Count == 0 && !createsItem)
                ctx.Record(dto, Change.Preserved, "No changes");
            else
                ctx.Record(dto, Change.Updated);
            return existingGridRowId;
        }

        if (filled > 0)
            Services.Grids.SaveGridRow(existingRow);

        var rowExclude = ExclusionMerger.ForItemType(ctx.ExcludeFields, ctx.ExcludeFieldsByItemType, dto.ItemType);

        if (!string.IsNullOrEmpty(existingRow.ItemType) && !string.IsNullOrEmpty(existingRow.ItemId))
        {
            filled += MergeItemFields(existingRow.ItemType, existingRow.ItemId, dto.Fields, rowExclude, ref left);
        }
        else if (createsItem && !string.IsNullOrEmpty(dto.ItemType))
        {
            // A row with no item at all: every item field is empty, so the fill writes them all.
            try
            {
                var item = new Dynamicweb.Content.Items.Item(dto.ItemType);
                using (var itemContext = new Dynamicweb.Content.Items.ItemContext())
                    item.Save(itemContext);
                existingRow.ItemId = item.Id;
                Services.Grids.SaveGridRow(existingRow);
                SaveItemFields(dto.ItemType, item.Id, dto.Fields, rowExclude);
                filled++;
            }
            catch (Exception ex)
            {
                Log($"  WARNING: GridRow Item creation failed during merge: {ex.Message}");
            }
        }

        // Permissions NOT applied on Merge UPDATE (grid row, R2 merge path).
        if (filled == 0) ctx.Record(dto, Change.Preserved, "No changes");
        else ctx.Record(dto, Change.Updated);
        Log($"Merge-fill: grid row {dto.Id} (ID={existingGridRowId}) - {filled} filled, {left} left");
        return existingGridRowId;
    }

    /// <summary>
    /// R2: fills the grid row's definition, item type and visual properties from the DTO only
    /// where the target is empty (null, empty string, or an unset nullable number) and the DTO
    /// carries a value. Sort is never written. Returns the filled count.
    /// </summary>
    internal static int MergeGridRowScalars(GridRow row, SerializedGridRow dto, ref int left,
        bool write, out string? itemType)
    {
        var fields = new MergeableGridRowFields
        {
            DefinitionId = row.DefinitionId, ItemType = row.ItemType, Container = row.Container,
            ContainerWidth = row.ContainerWidth, BackgroundImage = row.BackgroundImage,
            ColorSchemeId = row.ColorSchemeId, TopSpacing = row.TopSpacing, BottomSpacing = row.BottomSpacing,
            GapX = row.GapX, GapY = row.GapY, MobileLayout = row.MobileLayout, FlexibleColumns = row.FlexibleColumns,
            VerticalAlignment = row.VerticalAlignment.ToString()
        };
        var filled = fields.Fill(dto, ref left);
        itemType = fields.ItemType;
        // The host can return cached objects. A preview must leave them untouched.
        if (!write || filled == 0) return filled;

        if (!string.IsNullOrEmpty(fields.DefinitionId)) row.DefinitionId = fields.DefinitionId;
        if (!string.IsNullOrEmpty(fields.ItemType)) row.ItemType = fields.ItemType;
        if (!string.IsNullOrEmpty(fields.Container)) row.Container = fields.Container;
        row.ContainerWidth = fields.ContainerWidth;
        row.BackgroundImage = fields.BackgroundImage ?? string.Empty;
        row.ColorSchemeId = fields.ColorSchemeId ?? string.Empty;
        row.TopSpacing = fields.TopSpacing;
        row.BottomSpacing = fields.BottomSpacing;
        row.GapX = fields.GapX;
        row.GapY = fields.GapY;
        row.MobileLayout = fields.MobileLayout ?? string.Empty;
        row.FlexibleColumns = fields.FlexibleColumns ?? string.Empty;
        // Same parse as the Replace write (ApplyGridRowVisualProperties); an unknown name is left alone.
        if (!string.IsNullOrEmpty(fields.VerticalAlignment) &&
            Enum.TryParse<Dynamicweb.Content.Styles.VerticalAlignment>(fields.VerticalAlignment, true, out var alignment))
            row.VerticalAlignment = alignment;
        return filled;
    }

    /// <summary>
    /// Content ownership R2: Merge on an existing paragraph is the same field-level fill a page
    /// gets. Grid row, column and sort are the target's (an editor's move or reorder stays);
    /// header, template, colour scheme, item type, container and module are written only where
    /// the target is empty; module settings are filled element by element
    /// (<see cref="XmlMergeHelper"/>) when the module is the same; item fields go through
    /// <see cref="MergeItemFields"/>. Permissions are not touched.
    /// </summary>
    private void MergeParagraph(SerializedParagraph dto, int pageId, int existingParagraphId, WriteContext ctx)
    {
        var existing = Services.Paragraphs.GetParagraphsByPageId(pageId)
            .FirstOrDefault(p => p.ID == existingParagraphId)
            ?? throw new InvalidOperationException(
                $"Could not load existing paragraph with ID {existingParagraphId} for merge.");

        int left = 0;
        // R2: existing module settings hold target ids and are not re-resolved. What the run puts
        // in is: settings it supplies whole (the target had none) are link-resolved in full, and
        // elements it fills into existing settings are link-resolved on their own, because they
        // come from YAML and carry source ids.
        var hadModuleSettings = !string.IsNullOrWhiteSpace(existing.ModuleSettings);
        int filled = MergeParagraphScalars(existing, dto, ref left, out var filledSettingPaths, !_isDryRun, out var itemType);
        if (hadModuleSettings)
            _mergeLinkScope.RecordModuleSettingsFill(existingParagraphId, filledSettingPaths);

        if (_isDryRun)
        {
            Log($"[DRY-RUN] Merge-fill: paragraph {dto.ParagraphUniqueId} (ID={existingParagraphId}) - {filled} scalar(s) would be filled, " +
                $"{left} left; row, column and sort kept, item fields filled only where empty");
            var listFill = ApplyItemLists(itemType, existing.ItemId, ItemListIdentity.ParagraphOwner(dto.ParagraphUniqueId),
                ParagraphLabel(dto), dto.ItemLists, dto.ItemListOptions, ItemListLifecycle.Fill);
            foreach (var line in listFill.DryRunLines)
                Log($"  would {line}");
            var fieldFills = ItemFieldWouldFills(itemType, existing.ItemId,
                ItemListWriter.FieldsWithoutLists(dto.Fields, dto.ItemLists),
                ExclusionMerger.ForItemType(ctx.ExcludeFields, ctx.ExcludeFieldsByItemType, dto.ItemType));
            foreach (var line in fieldFills) Log(line);
            if (filled == 0 && listFill.Changes == 0 && fieldFills.Count == 0)
                ctx.Record(dto, Change.Preserved, "No changes");
            else
                ctx.Record(dto, Change.Updated);
            return;
        }

        if (filled > 0)
            _derivedColumns.SaveParagraph(existing);

        var paraExclude = ExclusionMerger.ForItemType(ctx.ExcludeFields, ctx.ExcludeFieldsByItemType, dto.ItemType);
        if (!string.IsNullOrEmpty(existing.ItemType) && !string.IsNullOrEmpty(existing.ItemId))
            filled += MergeItemFields(existing.ItemType, existing.ItemId,
                ItemListWriter.FieldsWithoutLists(dto.Fields, dto.ItemLists), paraExclude, ref left);
        // Content ownership R7: the paragraph item's lists are filled like its fields: an existing
        // entry keeps its values and its place, a missing entry is added, nothing is removed.
        filled += ApplyItemLists(existing.ItemType, existing.ItemId, ItemListIdentity.ParagraphOwner(dto.ParagraphUniqueId),
            ParagraphLabel(dto), dto.ItemLists, dto.ItemListOptions, ItemListLifecycle.Fill).Changes;

        // Permissions NOT applied on Merge UPDATE (paragraph, R2 merge path).
        if (filled == 0) ctx.Record(dto, Change.Preserved, "No changes");
        else ctx.Record(dto, Change.Updated);
        Log($"Merge-fill: paragraph {dto.ParagraphUniqueId} (ID={existingParagraphId}) - {filled} filled, {left} left");
    }

    /// <summary>
    /// R2: fills the paragraph's header, template, colour scheme, item type, container and
    /// module from the DTO only where the target is empty and the DTO carries a value. Module
    /// settings are merged element by element when the target runs the same module (or none
    /// yet). Grid row, column and sort are never written. Returns the filled count;
    /// <paramref name="filledSettingPaths"/> names what was filled into existing module settings.
    /// </summary>
    internal static int MergeParagraphScalars(Paragraph paragraph, SerializedParagraph dto, ref int left,
        out IReadOnlyList<XmlFillPath> filledSettingPaths, bool write, out string? itemType)
    {
        var fields = new MergeableParagraphFields
        {
            Header = paragraph.Header, Template = paragraph.Template, ColorSchemeId = paragraph.ColorSchemeId,
            ItemType = paragraph.ItemType, Container = paragraph.Container,
            ModuleSystemName = paragraph.ModuleSystemName, ModuleSettings = paragraph.ModuleSettings
        };
        var filled = fields.Fill(dto, ref left);
        filledSettingPaths = fields.FilledSettingPaths;
        itemType = fields.ItemType;
        if (!write || filled == 0) return filled;

        paragraph.Header = fields.Header ?? string.Empty;
        paragraph.Template = fields.Template ?? string.Empty;
        paragraph.ColorSchemeId = fields.ColorSchemeId ?? string.Empty;
        paragraph.ItemType = fields.ItemType ?? string.Empty;
        if (!string.IsNullOrEmpty(fields.Container)) paragraph.Container = fields.Container;
        paragraph.ModuleSystemName = fields.ModuleSystemName ?? string.Empty;
        paragraph.ModuleSettings = fields.ModuleSettings ?? string.Empty;
        return filled;
    }

    // -------------------------------------------------------------------------
    // Page PropertyItem persistence (Icon, SubmenuType, etc.)
    // -------------------------------------------------------------------------

    /// <summary>
    /// DW's SavePage sets MenuText to the item's title, read from the item as it is at save time.
    /// Pages save before their item fields are written, so before the guard a Title change in the
    /// YAML left the page at the OLD title (found live: zip roundtrip editing the Posts title), and
    /// a menu text that is not the item title (CABP's Spanish pages over untranslated items) never
    /// stuck at all. Every page save now keeps the menu text the writer set
    /// (<see cref="DerivedColumnGuard"/>); this last check after the item-field write settles the
    /// row on the document's menu text and sort once more (Replace only: it is called from the
    /// overwrite insert and update paths).
    /// </summary>
    private void ResyncMenuTextAfterItemWrite(int pageId, SerializedPage dto)
    {
        if (_isDryRun)
            return;
        try
        {
            _derivedColumns.SettlePage(pageId, new PageColumns(dto.MenuText ?? string.Empty, dto.SortOrder));
        }
        catch (Exception ex)
        {
            Log($"WARNING: Could not re-sync MenuText for page {pageId}: {ex.Message}");
        }
    }

    /// <summary>
    /// Issue #42: an EXISTING page with no <c>PagePropertyItemId</c> on an area that names a
    /// page-property item type gets its property item here, before the page is saved. Dynamicweb
    /// creates the property item only when a page is first saved (<c>PageService.HandlePropertyItem</c>
    /// runs for new pages only), so a page created while the area had no page-property type
    /// (e.g. by a pass whose area properties were reverted, issue #42) never got one. This mirrors
    /// that create: a new item of the area's type saved in a page-property context, its id set on
    /// the page. Returns true when an item was created.
    /// </summary>
    private bool EnsurePagePropertyItem(Page page)
    {
        if (!string.IsNullOrEmpty(page.PropertyItemId))
            return false;

        var pagePropertyType = Services.Areas.GetArea(page.AreaId)?.ItemTypePageProperty;
        if (string.IsNullOrEmpty(pagePropertyType))
            return false;

        try
        {
            var item = new Dynamicweb.Content.Items.Item(pagePropertyType);
            using (var context = new Dynamicweb.Content.Items.ItemContext(page) { IsPageProperty = true, SynchronizePages = false })
                item.Save(context);
            page.PropertyItemId = item.Id;
            Log($"  Created page property Item: type={pagePropertyType}, id={item.Id} (page {page.UniqueId})");
            return true;
        }
        catch (Exception ex)
        {
            Log($"WARNING: Could not create page property Item of type '{pagePropertyType}' for page {page.UniqueId}: {ex.Message}");
            return false;
        }
    }

    private void SavePropertyItemFields(Page page, Dictionary<string, object> propertyFields, IReadOnlySet<string>? excludeFields = null)
    {
        if (propertyFields.Count == 0)
            return;

        if (string.IsNullOrEmpty(page.PropertyItemId))
        {
            Log($"  Page {page.UniqueId} has no PropertyItemId — cannot write property fields");
            return;
        }

        var propItem = page.PropertyItem;
        if (propItem == null)
        {
            Log($"  WARNING: Could not load PropertyItem for page {page.UniqueId}");
            return;
        }

        var contentFields = propertyFields
            .Where(kvp => !ItemSystemFields.Contains(kvp.Key))
            .ToDictionary(kvp => kvp.Key, kvp => (object?)kvp.Value);

        // Source-wins: null out property fields not present in serialized data
        foreach (var fieldName in propItem.Names)
        {
            if (!ItemSystemFields.Contains(fieldName) && !contentFields.ContainsKey(fieldName))
            {
                // Skip guard: do NOT null out fields that were intentionally excluded from serialization (FILT-03)
                if (excludeFields != null && excludeFields.Contains(fieldName))
                    continue;
                contentFields[fieldName] = null;
            }
        }

        if (contentFields.Count == 0)
            return;

        // Engine issue #6: ButtonData binds only as an object — same reshape as SaveItemFields.
        ButtonDataFieldLookup.Apply(propItem.SystemName, contentFields, _log);

        propItem.DeserializeFrom(contentFields);
        using (var propItemContext = new Dynamicweb.Content.Items.ItemContext())
            propItem.Save(propItemContext);
    }

    // -------------------------------------------------------------------------
    // GridRow visual property helpers
    // -------------------------------------------------------------------------

    private static void ApplyGridRowVisualProperties(GridRow row, SerializedGridRow dto)
    {
        if (!string.IsNullOrEmpty(dto.Container))
            row.Container = dto.Container;
        row.ContainerWidth = dto.ContainerWidth;
        row.BackgroundImage = dto.BackgroundImage ?? string.Empty;
        row.ColorSchemeId = dto.ColorSchemeId ?? string.Empty;
        row.TopSpacing = dto.TopSpacing;
        row.BottomSpacing = dto.BottomSpacing;
        row.GapX = dto.GapX;
        row.GapY = dto.GapY;
        row.MobileLayout = dto.MobileLayout ?? string.Empty;
        if (!string.IsNullOrEmpty(dto.VerticalAlignment) &&
            Enum.TryParse<Dynamicweb.Content.Styles.VerticalAlignment>(dto.VerticalAlignment, true, out var va))
            row.VerticalAlignment = va;
        row.FlexibleColumns = dto.FlexibleColumns ?? string.Empty;
    }

    // -------------------------------------------------------------------------
    // Item field persistence via ItemService
    // -------------------------------------------------------------------------

    private static readonly HashSet<string> ItemSystemFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id", "ItemInstanceType", "Sort", "GlobalRecordPageGuid", "MasterParagraphGuid"
    };

    /// <summary>
    /// Saves Item fields using ItemService.GetItem + DeserializeFrom + Save.
    /// The paragraph.Item[key] = value approach does not persist to the ItemType table.
    /// Implements source-wins: fields present in the item type definition but absent
    /// from the serialized YAML are explicitly set to null so stale target data is cleared.
    /// </summary>
    private void SaveItemFields(string? itemType, string itemId, Dictionary<string, object> fields, IReadOnlySet<string>? excludeFields = null)
    {
        if (string.IsNullOrEmpty(itemType))
            return;

        var itemEntry = Services.Items.GetItem(itemType, itemId);
        if (itemEntry == null)
        {
            Log($"WARNING: Could not load ItemEntry for type={itemType}, id={itemId}");
            return;
        }

        // Authored payload fields (present in the YAML), minus system fields. Captured before
        // the null-out pass so the derive-on-save repair (below) compares only against values
        // the payload actually asserted.
        var authoredFields = fields
            .Where(kvp => !ItemSystemFields.Contains(kvp.Key))
            .ToDictionary(kvp => kvp.Key, kvp => (object?)kvp.Value);

        var contentFields = new Dictionary<string, object?>(authoredFields);

        // Source-wins: null out item fields not present in the serialized data.
        // Without this, stale target values (e.g. invalid button data) survive sync.
        foreach (var fieldName in itemEntry.Names)
        {
            if (!ItemSystemFields.Contains(fieldName) && !contentFields.ContainsKey(fieldName))
            {
                // Skip guard: do NOT null out fields that were intentionally excluded from serialization (FILT-03)
                if (excludeFields != null && excludeFields.Contains(fieldName))
                    continue;
                contentFields[fieldName] = null;
            }
        }

        if (contentFields.Count == 0)
            return;

        // Engine issue #6: ButtonData binds only as an object. Reshape the round-tripped JSON
        // string (and the null a source-wins clear produces) BEFORE the write, or the save
        // silently no-ops and the stale target button survives.
        var buttonDataFields = ButtonDataFieldLookup.For(itemType, _log);
        ButtonDataFieldLookup.Apply(itemType, contentFields, _log);

        itemEntry.DeserializeFrom(contentFields);
        using (var itemSaveContext = new Dynamicweb.Content.Items.ItemContext())
            itemEntry.Save(itemSaveContext);

        // Derive-on-save repair (LRN-hosted-publish-05): the platform recomputes some fields on
        // save (e.g. Swift LogoWidth from the image's intrinsic size), overwriting the authored
        // value in the same save. Re-read and re-write any authored non-empty field whose
        // persisted value diverged. Skipped on dry-run (no save happened).
        //
        // ButtonData fields are excluded: the repair compares string projections, and a
        // structured value never projects back to its authored JSON string, so every run would
        // "repair" it — re-writing the string shape that issue #6 exists to avoid.
        if (!_isDryRun)
        {
            var repairCandidates = buttonDataFields.Count == 0
                ? authoredFields
                : authoredFields
                    .Where(kvp => !buttonDataFields.Contains(kvp.Key))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
            RepairDerivedItemFields(itemType, itemId, repairCandidates);
        }
    }


    /// <summary>
    /// Post-write verify/repair pass for item/paragraph content fields (LRN-hosted-publish-05).
    /// Re-reads the just-saved item and, for every authored non-empty field whose persisted
    /// value differs from the authored value, re-writes the authored value in a second save.
    /// The decision logic is in <see cref="DerivedFieldRepair.Compute"/>; this method supplies
    /// the DB read + second save. No-op when nothing diverged.
    /// </summary>
    private void RepairDerivedItemFields(string itemType, string itemId, IReadOnlyDictionary<string, object?> authoredFields)
    {
        if (authoredFields.Count == 0)
            return;

        var saved = Services.Items.GetItem(itemType, itemId);
        if (saved == null)
            return;

        var savedNames = new HashSet<string>(saved.Names);
        var persisted = new Dictionary<string, object?>();
        foreach (var key in authoredFields.Keys)
            persisted[key] = savedNames.Contains(key) ? saved[key] : null;

        var repairs = DerivedFieldRepair.Compute(authoredFields, persisted);
        if (repairs.Count == 0)
            return;

        saved.DeserializeFrom(repairs);
        using (var repairContext = new Dynamicweb.Content.Items.ItemContext())
            saved.Save(repairContext);

        foreach (var repair in repairs)
            Log($"Derive-on-save repair: {itemType} id={itemId} field '{repair.Key}' re-written to " +
                $"authored value '{repair.Value}' (platform had overwritten it on save).");
    }

    // -------------------------------------------------------------------------
    // Page property assignment helper (shared by INSERT and UPDATE paths)
    // -------------------------------------------------------------------------

    private static void ApplyPageProperties(Page page, SerializedPage dto)
    {
        // Flat scalars
        page.NavigationTag = dto.NavigationTag;
        page.ShortCut = dto.ShortCut;
        page.Hidden = dto.Hidden;
        page.Allowclick = dto.Allowclick;
        page.Allowsearch = dto.Allowsearch;
        page.ShowInSitemap = dto.ShowInSitemap;
        page.ShowInLegend = dto.ShowInLegend;
        page.SslMode = dto.SslMode;
        page.ColorSchemeId = dto.ColorSchemeId;
        page.ExactUrl = dto.ExactUrl;
        page.ContentType = dto.ContentType;
        page.TopImage = dto.TopImage;
        page.PermissionType = dto.PermissionType;

        // DisplayMode -- parse from string, skip if not parseable
        if (!string.IsNullOrEmpty(dto.DisplayMode) &&
            Enum.TryParse<Dynamicweb.Content.DisplayMode>(dto.DisplayMode, true, out var dm))
            page.DisplayMode = dm;

        // ActiveFrom/ActiveTo -- only set when DTO has non-null values
        // (DW defaults to DateTime.Now / DateHelper.MaxDate() -- do not overwrite)
        if (dto.ActiveFrom.HasValue)
            page.ActiveFrom = dto.ActiveFrom.Value;
        if (dto.ActiveTo.HasValue)
            page.ActiveTo = dto.ActiveTo.Value;

        // SEO sub-object
        if (dto.Seo != null)
        {
            page.MetaTitle = dto.Seo.MetaTitle;
            page.MetaCanonical = dto.Seo.MetaCanonical;
            page.Description = dto.Seo.Description;
            page.Keywords = dto.Seo.Keywords;
            page.Noindex = dto.Seo.Noindex;
            page.Nofollow = dto.Seo.Nofollow;
            page.Robots404 = dto.Seo.Robots404;
        }

        // URL settings sub-object
        if (dto.UrlSettings != null)
        {
            page.UrlDataProviderTypeName = dto.UrlSettings.UrlDataProviderTypeName;
            page.UrlDataProviderParameters = XmlFormatter.CompactWithMerge(dto.UrlSettings.UrlDataProviderParameters, page.UrlDataProviderParameters);
            page.UrlIgnoreForChildren = dto.UrlSettings.UrlIgnoreForChildren;
            page.UrlUseAsWritten = dto.UrlSettings.UrlUseAsWritten;
        }

        // Visibility sub-object
        if (dto.Visibility != null)
        {
            page.HideForPhones = dto.Visibility.HideForPhones;
            page.HideForTablets = dto.Visibility.HideForTablets;
            page.HideForDesktops = dto.Visibility.HideForDesktops;
        }

        // NavigationSettings -- ONLY create when UseEcomGroups is true (per research pitfall 3)
        if (dto.NavigationSettings != null && dto.NavigationSettings.UseEcomGroups)
        {
            page.NavigationSettings = new PageNavigationSettings
            {
                UseEcomGroups = true,
                Groups = dto.NavigationSettings.Groups,
                ShopID = dto.NavigationSettings.ShopID,
                MaxLevels = dto.NavigationSettings.MaxLevels,
                ProductPage = dto.NavigationSettings.ProductPage,
                NavigationProvider = dto.NavigationSettings.NavigationProvider,
                IncludeProducts = dto.NavigationSettings.IncludeProducts
            };
            if (Enum.TryParse<EcommerceNavigationParentType>(
                dto.NavigationSettings.ParentType, true, out var pt))
                page.NavigationSettings.ParentType = pt;
        }
    }

    // -------------------------------------------------------------------------
    // Merge-mode field-level fill helpers
    // -------------------------------------------------------------------------

    /// <summary>One value of a page a Merge may fill: whether the page holds none, what the YAML brings, how it is written.</summary>
    private readonly record struct PageFill(string Name, bool TargetEmpty, string? Source, Action Write);

    /// <summary>
    /// What a Merge may fill on a page the target already has: a text, a date or the ecommerce
    /// navigation the page does not hold and the YAML does. A flag or a number is never among
    /// them. On a page that exists, false and 0 are values somebody set (a page switched off,
    /// a page taken out of the sitemap), the rule grid rows and paragraphs already follow
    /// (<see cref="MergeableGridRowFields"/>). Through 1.1.0-beta a flag that was false and a
    /// number that was 0 counted as not set and were filled again on every run.
    /// </summary>
    private static IEnumerable<PageFill> PageFills(Page page, SerializedPage dto)
    {
        static PageFill Text(string name, string? target, string? source, Action<string> write) =>
            new(name, string.IsNullOrEmpty(target), source, () => write(source!));

        yield return Text("MenuText", page.MenuText, dto.MenuText, v => page.MenuText = v);
        yield return Text("UrlName", page.UrlName, dto.UrlName, v => page.UrlName = v);
        yield return Text("ItemType", page.ItemType, dto.ItemType, v => page.ItemType = v);
        yield return Text("LayoutTemplate", page.LayoutTemplate, dto.Layout, v => page.LayoutTemplate = v);
        yield return Text("TreeSection", page.TreeSection, dto.TreeSection, v => page.TreeSection = v);
        yield return Text("NavigationTag", page.NavigationTag, dto.NavigationTag, v => page.NavigationTag = v);
        yield return Text("ShortCut", page.ShortCut, dto.ShortCut, v => page.ShortCut = v);
        yield return Text("ColorSchemeId", page.ColorSchemeId, dto.ColorSchemeId, v => page.ColorSchemeId = v);
        yield return Text("ExactUrl", page.ExactUrl, dto.ExactUrl, v => page.ExactUrl = v);
        yield return Text("ContentType", page.ContentType, dto.ContentType, v => page.ContentType = v);
        yield return Text("TopImage", page.TopImage, dto.TopImage, v => page.TopImage = v);

        // A page without a date holds DateTime.MinValue: nobody can have set that.
        yield return new PageFill("ActiveFrom", page.ActiveFrom == DateTime.MinValue, dto.ActiveFrom?.ToString("s"),
            () => page.ActiveFrom = dto.ActiveFrom!.Value);
        yield return new PageFill("ActiveTo", page.ActiveTo == DateTime.MinValue, dto.ActiveTo?.ToString("s"),
            () => page.ActiveTo = dto.ActiveTo!.Value);

        if (dto.Seo != null)
        {
            yield return Text("MetaTitle", page.MetaTitle, dto.Seo.MetaTitle, v => page.MetaTitle = v);
            yield return Text("MetaCanonical", page.MetaCanonical, dto.Seo.MetaCanonical, v => page.MetaCanonical = v);
            yield return Text("Description", page.Description, dto.Seo.Description, v => page.Description = v);
            yield return Text("Keywords", page.Keywords, dto.Seo.Keywords, v => page.Keywords = v);
        }

        if (dto.UrlSettings != null)
        {
            yield return Text("UrlDataProviderTypeName", page.UrlDataProviderTypeName, dto.UrlSettings.UrlDataProviderTypeName,
                v => page.UrlDataProviderTypeName = v);
            yield return Text("UrlDataProviderParameters", page.UrlDataProviderParameters, dto.UrlSettings.UrlDataProviderParameters,
                v => page.UrlDataProviderParameters = XmlFormatter.CompactWithMerge(v, page.UrlDataProviderParameters));
        }

        if (dto.NavigationSettings is { UseEcomGroups: true } nav)
        {
            if (page.NavigationSettings == null)
            {
                // The page has no ecommerce navigation at all: it arrives whole.
                yield return new PageFill("NavigationSettings", true, "ecommerce navigation", () =>
                {
                    page.NavigationSettings = new PageNavigationSettings
                    {
                        UseEcomGroups = true,
                        Groups = nav.Groups,
                        ShopID = nav.ShopID,
                        MaxLevels = nav.MaxLevels,
                        ProductPage = nav.ProductPage,
                        NavigationProvider = nav.NavigationProvider,
                        IncludeProducts = nav.IncludeProducts
                    };
                    if (Enum.TryParse<EcommerceNavigationParentType>(nav.ParentType, true, out var parentType))
                        page.NavigationSettings.ParentType = parentType;
                });
            }
            else
            {
                var target = page.NavigationSettings;
                yield return Text("NavigationSettings.Groups", target.Groups, nav.Groups, v => target.Groups = v);
                yield return Text("NavigationSettings.ShopID", target.ShopID, nav.ShopID, v => target.ShopID = v);
                yield return Text("NavigationSettings.ProductPage", target.ProductPage, nav.ProductPage, v => target.ProductPage = v);
                yield return Text("NavigationSettings.NavigationProvider", target.NavigationProvider, nav.NavigationProvider,
                    v => target.NavigationProvider = v);
            }
        }
    }

    /// <summary>
    /// Fills <paramref name="page"/> from <see cref="PageFills"/>, in memory when <paramref name="write"/>
    /// is set (the caller saves) and not at all otherwise, and returns what was, or would be, filled.
    /// The live run and the dry run both call this, so the dry run names every fill the live run makes.
    /// A fill counts only when it puts a value in; a value the page holds is left and counted in
    /// <paramref name="left"/>.
    /// </summary>
    internal static List<(string Name, string Value)> FillPage(Page page, SerializedPage dto, bool write, ref int left)
    {
        var filled = new List<(string Name, string Value)>();
        foreach (var fill in PageFills(page, dto))
        {
            if (string.IsNullOrEmpty(fill.Source)) continue;
            if (!fill.TargetEmpty) { left++; continue; }
            if (write) fill.Write();
            filled.Add((fill.Name, fill.Source));
        }
        return filled;
    }

    /// <summary>
    /// D-02: field-level merge for ItemFields. Reads current target values via
    /// <c>ItemEntry.SerializeTo</c>, fills only entries where the target string is
    /// NULL or empty (D-02 string rule), overlays onto the current dict to prevent
    /// sibling clearing (Pitfall 7 defense), then <c>DeserializeFrom + Save</c>.
    /// Returns filled count; increments <paramref name="left"/> for each skip.
    /// </summary>
    private int MergeItemFields(
        string? itemType,
        string itemId,
        Dictionary<string, object> yamlFields,
        IReadOnlySet<string>? excludeFields,
        ref int left)
    {
        if (string.IsNullOrEmpty(itemType)) return 0;

        var itemEntry = Services.Items.GetItem(itemType, itemId);
        if (itemEntry == null)
        {
            Log($"WARNING: Could not load ItemEntry for type={itemType}, id={itemId}");
            return 0;
        }

        var currentDict = new Dictionary<string, object?>();
        itemEntry.SerializeTo(currentDict);

        int filled = 0;
        var filledFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in yamlFields)
        {
            if (ItemSystemFields.Contains(kvp.Key)) continue;
            if (excludeFields != null && excludeFields.Contains(kvp.Key)) continue;

            currentDict.TryGetValue(kvp.Key, out var currentVal);
            // A fill counts only when it puts a value in (owner decision D of 2026-11-13).
            if (ItemListFieldDiff.Canonical(kvp.Value).Length == 0) continue;
            if (MergePredicate.IsUnsetForMerge(currentVal?.ToString()))
            {
                currentDict[kvp.Key] = kvp.Value;   // overlay filled onto current (Pitfall 7)
                filledFields.Add(kvp.Key);
                filled++;
            }
            else
            {
                left++;
            }
        }

        // R2: the link pass resolves only what this fill wrote (MergeLinkScope); recorded even
        // when nothing is filled, so a fully kept item is left out of the pass.
        _mergeLinkScope.RecordItemFill(itemType, itemId, filledFields);

        if (filled == 0) return 0;

        // Engine issue #6: same object-shape requirement as SaveItemFields, scoped to the
        // entries this merge actually filled — untouched entries keep the value the target
        // already holds.
        ButtonDataFieldLookup.Apply(itemType, currentDict, _log, onlyFields: filledFields);

        itemEntry.DeserializeFrom(currentDict);
        using (var itemSaveContext = new Dynamicweb.Content.Items.ItemContext())
            itemEntry.Save(itemSaveContext);
        return filled;
    }

    /// <summary>
    /// D-03: field-level merge for PropertyItem fields (Icon, SubmenuType, etc.).
    /// Same shape as <see cref="MergeItemFields"/> — live-read current target values,
    /// overlay only unset entries, save once.
    /// </summary>
    private int MergePropertyItemFields(
        Page page,
        Dictionary<string, object> propertyFields,
        IReadOnlySet<string>? excludeFields,
        ref int left)
    {
        var propItem = string.IsNullOrEmpty(page.PropertyItemId) ? null : page.PropertyItem;

        // R2: the page was merged, so its property item is kept unless a field is filled below.
        // Record that before any early return. A YAML page with no property fields used to
        // leave here unrecorded, and the link pass then read the kept values (already target
        // ids) as source ids and mapped them again on every Merge run.
        if (propItem != null)
            _mergeLinkScope.RecordItemFill(propItem.SystemName, page.PropertyItemId, Array.Empty<string>());

        if (propertyFields.Count == 0) return 0;
        if (string.IsNullOrEmpty(page.PropertyItemId))
        {
            Log($"  Page {page.UniqueId} has no PropertyItemId — cannot merge property fields");
            return 0;
        }

        if (propItem == null)
        {
            Log($"  WARNING: Could not load PropertyItem for page {page.UniqueId}");
            return 0;
        }

        var currentDict = new Dictionary<string, object?>();
        propItem.SerializeTo(currentDict);

        int filled = 0;
        var filledFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in propertyFields)
        {
            if (ItemSystemFields.Contains(kvp.Key)) continue;
            if (excludeFields != null && excludeFields.Contains(kvp.Key)) continue;

            currentDict.TryGetValue(kvp.Key, out var currentVal);
            if (ItemListFieldDiff.Canonical(kvp.Value).Length == 0) continue;
            if (MergePredicate.IsUnsetForMerge(currentVal?.ToString()))
            {
                currentDict[kvp.Key] = kvp.Value;
                filledFields.Add(kvp.Key);
                filled++;
            }
            else
            {
                left++;
            }
        }

        _mergeLinkScope.RecordItemFill(propItem.SystemName, page.PropertyItemId, filledFields);

        if (filled == 0) return 0;

        // Engine issue #6: reshape only the entries this merge filled.
        ButtonDataFieldLookup.Apply(propItem.SystemName, currentDict, _log, onlyFields: filledFields);

        propItem.DeserializeFrom(currentDict);
        using (var propItemContext = new Dynamicweb.Content.Items.ItemContext())
            propItem.Save(propItemContext);
        return filled;
    }

    /// <summary>
    /// The item fields a Merge would fill on an item the target already has, as dry-run lines:
    /// a field the item holds nothing in and the document brings a value for. Read straight
    /// from the repository, not the item cache, which can hand back a stale entry and make a
    /// set field look empty (owner decision D of 2026-11-13). Pages, grid rows and paragraphs
    /// all report through this, so the dry run names what <see cref="MergeItemFields"/> fills.
    /// </summary>
    private static List<string> ItemFieldWouldFills(string? itemType, string? itemId,
        Dictionary<string, object> fields, IReadOnlySet<string>? excludeFields)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(itemType) || string.IsNullOrEmpty(itemId)) return lines;
        var itemEntry = Dynamicweb.Content.Items.ItemManager.Storage.Open(itemType).SelectById(itemId);
        if (itemEntry == null) return lines;

        var current = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in itemEntry.Names)
            current[name] = itemEntry[name];
        foreach (var kvp in fields)
        {
            if (ItemSystemFields.Contains(kvp.Key)) continue;
            if (excludeFields != null && excludeFields.Contains(kvp.Key)) continue;
            current.TryGetValue(kvp.Key, out var held);
            if (MergePredicate.IsUnsetForMerge(held?.ToString()) && ItemListFieldDiff.Canonical(kvp.Value).Length > 0)
                lines.Add($"  would fill [col={kvp.Key}]: target=<unset> -> fill='{kvp.Value}'");
        }
        return lines;
    }

    /// <summary>
    /// Per-field dry-run diff for the Merge-fill path. Emits
    /// <c>"  would fill [col=X]: target=&lt;unset&gt; -&gt; fill='...'"</c> lines
    /// only where the fill would actually fire on a live run. No DW-API writes.
    /// </summary>
    /// <remarks>
    /// Dry-run log output includes YAML field values. Do not enable dry-run in
    /// logs that flow to untrusted parties — Phase 39 threat model T-39-01-03.
    /// </remarks>
    private void LogMergeFillDryRun(SerializedPage dto, Page existing, IReadOnlySet<string>? excludeFields, WriteContext ctx,
        ItemListWriteResult? lists = null)
    {
        var diffs = new List<string>();

        // The page's own values: the list the live run fills from (FillPage), nothing written.
        int left = 0;
        foreach (var (name, value) in FillPage(existing, dto, write: false, ref left))
            diffs.Add($"  would fill [col={name}]: target=<unset> -> fill='{value}'");

        diffs.AddRange(ItemFieldWouldFills(existing.ItemType, existing.ItemId,
            ItemListWriter.FieldsWithoutLists(dto.Fields, dto.ItemLists), excludeFields));

        // The property item (icon, submenu type): the same fill the live run makes.
        var propItem = string.IsNullOrEmpty(existing.PropertyItemId) ? null : existing.PropertyItem;
        if (propItem != null)
        {
            var propDict = new Dictionary<string, object?>();
            propItem.SerializeTo(propDict);
            foreach (var kvp in dto.PropertyFields)
            {
                if (ItemSystemFields.Contains(kvp.Key)) continue;
                if (excludeFields != null && excludeFields.Contains(kvp.Key)) continue;
                propDict.TryGetValue(kvp.Key, out var curr);
                if (MergePredicate.IsUnsetForMerge(curr?.ToString()) && ItemListFieldDiff.Canonical(kvp.Value).Length > 0)
                    diffs.Add($"  would fill [col={kvp.Key}]: target=<unset> -> fill='{kvp.Value}'");
            }
        }

        // Content ownership R7: the page item's lists count like its fields.
        foreach (var line in lists?.DryRunLines ?? new List<string>())
            diffs.Add($"  would {line}");
        var listChanges = lists?.Changes ?? 0;

        Log($"[DRY-RUN] Merge-fill: page {dto.PageUniqueId} (ID={existing.ID}) - {diffs.Count} would-fills");
        foreach (var d in diffs) Log(d);

        if (diffs.Count == 0 && listChanges == 0) ctx.Record(dto, Change.Preserved, "No changes");
        else ctx.Record(dto, Change.Updated);
    }

    // -------------------------------------------------------------------------
    // Multi-language: master-link restore + language-layer validation
    // -------------------------------------------------------------------------

    /// <summary>
    /// Restores master links captured as GUID references during serialization:
    /// Page.MasterPageId + MasterType (language-layer pages), Paragraph.MasterParagraphID
    /// (language-layer paragraphs) and Paragraph.GlobalRecordPageID (global paragraphs).
    /// Runs in the post-write pass so both sides of each link exist on target. Unresolved
    /// masters warn — order master-area predicates before their language layers.
    /// </summary>
    private void RestoreMasterLinks(
        List<SerializedPage> pages,
        Dictionary<Guid, int> pageGuidCache,
        Dictionary<Guid, int> paragraphGuidCache,
        KeptDocuments? kept = null)
    {
        var (pageUpdates, pageUnresolved) = MasterLinkRestorer.ComputePageLinkUpdates(pages, pageGuidCache);
        int pagesLinked = 0;
        foreach (var update in pageUpdates)
        {
            // Content ownership R1: a kept page keeps the master link the host gave it.
            if (kept is not null && kept.PageIds.Contains(update.TargetPageId))
                continue;
            try
            {
                var page = Services.Pages.GetPage(update.TargetPageId);
                if (page == null) continue;

                var needsSave = false;
                if (page.MasterPageId != update.TargetMasterPageId)
                {
                    page.MasterPageId = update.TargetMasterPageId;
                    needsSave = true;
                }
                if (!string.IsNullOrEmpty(update.MasterType)
                    && Enum.TryParse<MasterType>(update.MasterType, ignoreCase: true, out var masterType)
                    && page.MasterType != masterType)
                {
                    page.MasterType = masterType;
                    needsSave = true;
                }
                if (needsSave)
                {
                    _derivedColumns.SavePage(page);
                    pagesLinked++;
                }
            }
            catch (Exception ex)
            {
                Log($"WARNING: Could not restore master link for page ID {update.TargetPageId}: {ex.Message}");
            }
        }

        var (paraUpdates, paraUnresolved) = MasterLinkRestorer.ComputeParagraphLinkUpdates(pages, paragraphGuidCache, pageGuidCache);
        int paragraphsLinked = 0;
        foreach (var update in paraUpdates)
        {
            if (kept is not null && kept.ParagraphIds.Contains(update.TargetParagraphId))
                continue;
            try
            {
                var para = Services.Paragraphs.GetParagraph(update.TargetParagraphId);
                if (para == null) continue;

                var needsSave = false;
                if (update.TargetMasterParagraphId.HasValue && para.MasterParagraphID != update.TargetMasterParagraphId.Value)
                {
                    para.MasterParagraphID = update.TargetMasterParagraphId.Value;
                    needsSave = true;
                }
                if (update.TargetGlobalRecordPageId.HasValue && para.GlobalRecordPageID != update.TargetGlobalRecordPageId.Value)
                {
                    para.GlobalRecordPageID = update.TargetGlobalRecordPageId.Value;
                    needsSave = true;
                }
                if (needsSave)
                {
                    _derivedColumns.SaveParagraph(para);
                    paragraphsLinked++;
                }
            }
            catch (Exception ex)
            {
                Log($"WARNING: Could not restore master link for paragraph ID {update.TargetParagraphId}: {ex.Message}");
            }
        }

        if (pagesLinked > 0 || paragraphsLinked > 0)
            Log($"Master links restored: {pagesLinked} page(s), {paragraphsLinked} paragraph(s)");

        foreach (var miss in pageUnresolved)
            Log($"WARNING: Master page {miss.MasterGuid} for language page {miss.OwnerGuid} not found on target — " +
                "order the master area's predicate before its language layers and re-run.");
        foreach (var miss in paraUnresolved)
            Log($"WARNING: Master reference {miss.MasterGuid} ({miss.Kind}) for paragraph {miss.OwnerGuid} not found on target.");
    }

    /// <summary>
    /// When the area being deserialized is a language layer (AreaMasterAreaID > 0 in its
    /// serialized properties), verify the master area and the referenced ecom language exist
    /// on target. Warnings only — the write proceeds either way (area IDs are stable across
    /// environments, so the link self-heals once the master is deserialized). A missing ecom
    /// language is recorded in <see cref="PendingEcomLanguageChecks"/> instead of warned here
    /// (engine issue #35); the orchestrator warns if it is still missing at end of run.
    /// </summary>
    private void ValidateLanguageLayerArea(int areaId, Dictionary<string, object> properties)
    {
        var masterAreaId = ReadIntProperty(properties, "AreaMasterAreaID");
        if (masterAreaId > 0)
        {
            try
            {
                if (Services.Areas.GetArea(masterAreaId) == null)
                    Log($"WARNING: Area {areaId} is a language layer of master area {masterAreaId}, " +
                        "which does not exist on target yet. Deserialize the master area first.");
                else
                    Log($"Area {areaId} is a language layer of master area {masterAreaId} (master present on target).");
            }
            catch { /* DW runtime unavailable — skip validation */ }
        }

        var ecomLanguageId = ReadStringProperty(properties, "AreaEcomLanguageID");
        if (!string.IsNullOrEmpty(ecomLanguageId))
        {
            try
            {
                var cb = new CommandBuilder();
                cb.Add("SELECT COUNT(*) FROM [EcomLanguages] WHERE [LanguageID] = {0}", ecomLanguageId);
                var count = Convert.ToInt32(Database.ExecuteScalar(cb) ?? 0);
                if (count == 0)
                {
                    // Engine issue #35: defer, do not warn yet. A SqlTable entry later in this
                    // run may deliver the language; the orchestrator re-checks at end of run.
                    _pendingEcomLanguageChecks.Add(new PendingEcomLanguageCheck(areaId, ecomLanguageId));
                    Log($"Area {areaId} references ecom language '{ecomLanguageId}', not on target yet; " +
                        "re-checked after every entry has run.");
                }
            }
            catch { /* Ecom not installed or DW runtime unavailable — skip validation */ }
        }
    }

    private static int ReadIntProperty(Dictionary<string, object> properties, string key)
    {
        var match = properties.FirstOrDefault(kvp => string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase));
        return match.Key != null && int.TryParse(match.Value?.ToString(), out var value) ? value : 0;
    }

    private static string? ReadStringProperty(Dictionary<string, object> properties, string key)
    {
        var match = properties.FirstOrDefault(kvp => string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase));
        return match.Key != null ? match.Value?.ToString() : null;
    }

    // -------------------------------------------------------------------------
    // Phase 2: Internal link resolution
    // -------------------------------------------------------------------------

    private void ResolveLinksInArea(int areaId, InternalLinkResolver resolver, HashSet<int>? onlyTargetPageIds = null, bool resolveAreaItemFields = true,
        KeptDocuments? kept = null)
    {
        // Resolve internal links in area-level ItemType fields (AREA-02) — only for the
        // entry that owns (and just wrote) the area state; see DeserializePredicate.
        var targetArea = Services.Areas.GetArea(areaId);
        if (resolveAreaItemFields && targetArea != null && !string.IsNullOrEmpty(targetArea.ItemType) && !string.IsNullOrEmpty(targetArea.ItemId))
        {
            // Engine issue #13: name the document a warning came from.
            resolver.CurrentDocument = $"area {areaId} item fields";
            ResolveLinksInItemFields(targetArea.ItemType, targetArea.ItemId, resolver);
            resolver.CurrentDocument = null;
        }

        // Re-read the area's pages and scan their item fields for internal links.
        // onlyTargetPageIds restricts the pass to pages the current entry wrote — pages
        // written by earlier entries/modes already hold rewritten TARGET ids and must not
        // be re-interpreted as source ids.
        var allPages = Services.Pages.GetPagesByAreaID(areaId)
            .Where(p => onlyTargetPageIds is null || onlyTargetPageIds.Contains(p.ID));
        foreach (var page in allPages)
        {
            // Engine issue #13: every warning raised below names this page.
            resolver.CurrentDocument = $"page '{page.MenuText}' (ID={page.ID})";

            // Content ownership R1: a kept page's own fields are the host's; leave them alone.
            if (kept is null || kept.ResolvePageFields(page.ID))
            {
                // Resolve item fields (link fields, button fields, rich text HTML)
                ResolveLinksInItemFields(page.ItemType, page.ItemId, resolver);
                ResolveLinksInItemListEntries(page.ItemType, page.ItemId, resolver);

                // Resolve PropertyItem fields (Icon, SubmenuType, etc.)
                ResolveLinksInPropertyItem(page, resolver);

                // Resolve ShortCut link (PAGE-02) -- e.g., "Default.aspx?ID=42" -> "Default.aspx?ID=99"
                bool pageNeedsResave = false;
                if (!string.IsNullOrEmpty(page.ShortCut) && _mergeLinkScope.ResolveShortcut(page.ID))
                {
                    resolver.CurrentLocator = $"shortcut|{page.ID}";
                    var resolved = resolver.ResolveLinks(page.ShortCut);
                    resolver.CurrentLocator = null;
                    if (resolved != page.ShortCut)
                    {
                        page.ShortCut = resolved;
                        pageNeedsResave = true;
                    }
                }

                // Resolve NavigationSettings.ProductPage link (ECOM-02)
                if (page.NavigationSettings?.ProductPage != null && _mergeLinkScope.ResolveProductPage(page.ID))
                {
                    resolver.CurrentLocator = $"navsettings|{page.ID}";
                    var resolved = resolver.ResolveLinks(page.NavigationSettings.ProductPage);
                    resolver.CurrentLocator = null;
                    if (resolved != page.NavigationSettings.ProductPage)
                    {
                        page.NavigationSettings.ProductPage = resolved;
                        pageNeedsResave = true;
                    }
                }

                if (pageNeedsResave)
                    _derivedColumns.SavePage(page);
            }

            // Resolve paragraph item fields
            var paragraphs = Services.Paragraphs.GetParagraphsByPageId(page.ID);
            foreach (var para in paragraphs)
            {
                // Content ownership R1: a kept paragraph, and on a kept page every paragraph
                // this entry did not write, belongs to the host.
                if (kept is not null && !kept.ResolveParagraph(page.ID, para.ID))
                    continue;

                ResolveLinksInItemFields(para.ItemType, para.ItemId, resolver);
                ResolveLinksInItemListEntries(para.ItemType, para.ItemId, resolver);

                // Resolve internal links embedded in ModuleSettings XML (e.g.,
                // UserAuthentication's <RedirectToSpecificPage>Default.aspx?Id=NNN</...>).
                // R2: settings a Merge filled are resolved only in the filled elements (MergeLinkScope).
                if (!string.IsNullOrEmpty(para.ModuleSettings))
                {
                    resolver.CurrentLocator = $"modulesettings|{para.ID}";
                    var resolvedSettings = _mergeLinkScope.ResolveModuleSettings(para.ID, para.ModuleSettings, resolver);
                    resolver.CurrentLocator = null;
                    if (resolvedSettings != para.ModuleSettings)
                    {
                        para.ModuleSettings = resolvedSettings ?? string.Empty;
                        _derivedColumns.SaveParagraph(para);
                    }
                }
            }

            resolver.CurrentDocument = null;
        }
    }

    /// <summary>
    /// Rewrites cross-environment internal links inside a serialized item's fields, returning
    /// ONLY the fields whose value changed. An item's system fields (<see cref="ItemSystemFields"/>
    /// — <c>Id</c>, <c>ItemInstanceType</c>, <c>Sort</c>, ...) are NEVER resolved: the resolver
    /// remaps bare numeric page ids source→target, and an item's own numeric <c>Id</c> (its
    /// primary key) would be rewritten as though it were a page link. Persisting a remapped
    /// <c>Id</c> makes the subsequent <c>item.Save()</c> write the row under a DIFFERENT id,
    /// which silently overwrites a neighbouring item's fields (the Title "smear") and orphans
    /// the original row. This mirrors <see cref="SaveItemFields"/>, which has always excluded
    /// <see cref="ItemSystemFields"/>.
    /// </summary>
    /// <param name="referenceFields">
    /// Engine issue #15: the fields this item type declares as page/paragraph/item references
    /// (<see cref="ReferenceFieldLookup"/>). Only those may have a BARE NUMBER remapped
    /// source→target; every other field keeps its literal. <c>null</c> means "type metadata
    /// unreadable" and keeps the pre-#15 permissive behaviour.
    /// </param>
    /// <param name="optionReferenceFields">
    /// Engine issue #32: option-list fields whose source yields a page or paragraph id
    /// (<see cref="ReferenceFieldClassifier.ClassifyOptionSource"/>), whatever their editor.
    /// Their ids resolve through the page or paragraph map and warn when unresolvable, like
    /// any other link. Checked before <paramref name="referenceFields"/>.
    /// </param>
    internal static Dictionary<string, object?> ResolveLinkFields(
        IEnumerable<KeyValuePair<string, object?>> fields,
        InternalLinkResolver resolver,
        Func<string, string> locatorForField,
        IReadOnlySet<string>? referenceFields = null,
        IReadOnlyDictionary<string, ReferenceKind>? optionReferenceFields = null)
    {
        var changed = new Dictionary<string, object?>();
        foreach (var kvp in fields)
        {
            if (ItemSystemFields.Contains(kvp.Key))
                continue;
            if (kvp.Value is string strValue && strValue.Length > 0)
            {
                resolver.CurrentLocator = locatorForField(kvp.Key);
                string? resolved;
                if (optionReferenceFields is not null &&
                    optionReferenceFields.TryGetValue(kvp.Key, out var optionKind) &&
                    optionKind != ReferenceKind.None)
                {
                    resolved = resolver.ResolveOptionReference(strValue, optionKind);
                }
                else
                {
                    var allowRawNumeric = referenceFields is null || referenceFields.Contains(kvp.Key);
                    resolved = resolver.ResolveLinks(strValue, allowRawNumeric);
                }
                resolver.CurrentLocator = null;
                if (resolved != strValue)
                    changed[kvp.Key] = resolved;
            }
        }
        return changed;
    }

    private void ResolveLinksInItemFields(string? itemType, string? itemId, InternalLinkResolver resolver)
    {
        if (string.IsNullOrEmpty(itemType) || string.IsNullOrEmpty(itemId))
            return;

        // Read a FRESH (uncached) copy from the database rather than Services.Items.GetItem.
        // GetItem serves Dynamicweb's 15-minute item cache, which — during a bulk deserialize
        // that adds a language-paired page — can hand back a STALE/aliased Item whose fields
        // belong to a neighbouring id. The old code round-tripped that cached snapshot back to
        // disk (SerializeTo -> DeserializeFrom -> Save), overwriting the correct row with the
        // stale one: the silent Title "smear" and the orphaned items. Reading straight from the
        // repository (SelectById bypasses the cache) guarantees we rewrite links on the row's
        // real content, and the Save afterwards evicts the poisoned cache entry for this id.
        var repository = Dynamicweb.Content.Items.ItemManager.Storage.Open(itemType);
        var item = repository.SelectById(itemId);
        if (item == null)
            return;

        var fields = new Dictionary<string, object?>();
        item.SerializeTo(fields);

        // Only the fields whose links actually changed are written back — never re-persist the
        // full snapshot (keeps the write minimal and side-effect free). System fields (Id, Sort,
        // ...) are excluded so item identity is never rewritten (see ResolveLinkFields).
        // R2: an item a Merge filled is resolved only in the fields it filled (MergeLinkScope).
        var scope = _mergeLinkScope.ItemFieldScope(itemType, itemId);
        if (scope is { Count: 0 })
            return;
        var referenceFields = ReferenceFieldLookup.For(itemType, _log);
        var changedFields = ResolveLinkFields(MergeLinkScope.Restrict(fields, scope), resolver, key => $"item|{itemType}|{itemId}|{key}",
            referenceFields?.EditorFields, referenceFields?.OptionFields);

        if (changedFields.Count > 0)
        {
            if (_isDryRun)
            {
                Log($"[DRY-RUN] Would resolve links in {itemType}/{itemId}");
                return;
            }
            // Engine issue #6: the resolver rewrites "SelectedValue": "N" INSIDE ButtonData JSON,
            // so a resolved button comes back here as a string. Writing that string back binds
            // to nothing and the remap is silently lost — reshape it first.
            ButtonDataFieldLookup.Apply(itemType, changedFields, _log);

            item.DeserializeFrom(changedFields);
            using (var itemSaveContext = new Dynamicweb.Content.Items.ItemContext())
                item.Save(itemSaveContext);
        }
    }

    /// <summary>
    /// Content ownership R7: the link pass over the list entries this run wrote under a
    /// paragraph's or page's item (entries of nested lists included). An entry is an item like
    /// any other, so it goes through <see cref="ResolveLinksInItemFields"/>: an entry the run
    /// created or overwrote is resolved in full, one a Merge filled only in the fields it
    /// filled (<see cref="MergeLinkScope"/>). An entry the run did not write holds the host's
    /// values and is not visited; neither are the lists of a document without <c>itemLists</c>,
    /// whose entries travel as SqlTable rows with their own link resolution.
    /// </summary>
    private void ResolveLinksInItemListEntries(string? ownerItemType, string? ownerItemId, InternalLinkResolver resolver)
    {
        foreach (var member in _itemLists.WrittenMembers(ownerItemType, ownerItemId))
            ResolveLinksInItemFields(member.ItemType, member.ItemId, resolver);
    }

    private void ResolveLinksInPropertyItem(Page page, InternalLinkResolver resolver)
    {
        if (string.IsNullOrEmpty(page.PropertyItemId))
            return;

        var propItem = page.PropertyItem;
        if (propItem == null)
            return;

        var fields = new Dictionary<string, object?>();
        propItem.SerializeTo(fields);

        // Same identity-safe resolution as ResolveLinksInItemFields: system fields (Id, ...) are
        // never resolved, so the property item's key can't be remapped and corrupt a neighbour.
        var scope = _mergeLinkScope.ItemFieldScope(propItem.SystemName, page.PropertyItemId);
        if (scope is { Count: 0 })
            return;
        var referenceFields = ReferenceFieldLookup.For(propItem.SystemName, _log);
        var changedFields = ResolveLinkFields(MergeLinkScope.Restrict(fields, scope), resolver, key => $"propitem|{page.ID}|{key}",
            referenceFields?.EditorFields, referenceFields?.OptionFields);

        if (changedFields.Count > 0)
        {
            if (_isDryRun)
            {
                Log($"[DRY-RUN] Would resolve links in PropertyItem of page {page.UniqueId}");
                return;
            }
            // Engine issue #6: same object-shape requirement as ResolveLinksInItemFields.
            ButtonDataFieldLookup.Apply(propItem.SystemName, changedFields, _log);

            propItem.DeserializeFrom(changedFields);
            using (var propItemContext = new Dynamicweb.Content.Items.ItemContext())
            propItem.Save(propItemContext);
        }
    }

    // -------------------------------------------------------------------------
    // Dry-run diff logging
    // -------------------------------------------------------------------------

    /// <summary>A permission reader that logs nothing: the dry run only compares.</summary>
    private readonly PermissionMapper _dryRunPermissions = new(log: null);

    /// <summary>What the dry run needs from the target, read once per entry.</summary>
    private sealed record DryRunTargetIndex(
        Dictionary<Guid, int> Pages,
        Dictionary<Guid, int> Paragraphs,
        InternalLinkResolver Resolver);

    private DryRunTargetIndex? _dryRunTarget;

    /// <summary>
    /// The target's page and paragraph ids by GUID, and a link resolver built like the real
    /// run's link pass (source ids of every YAML page and paragraph under the content root and
    /// the sibling modes, mapped through the target's GUIDs). It logs nothing: an unresolvable
    /// link is simply left as it is and shows as a diff.
    /// </summary>
    private DryRunTargetIndex DryRunTarget()
    {
        if (_dryRunTarget is not null)
            return _dryRunTarget;

        var pages = new Dictionary<Guid, int>();
        using (var reader = Database.CreateDataReader(CommandBuilder.Create("SELECT [PageUniqueId], [PageID] FROM [Page]")))
            while (reader.Read())
                if (!reader.IsDBNull(0) && reader.GetValue(0) is Guid g && g != Guid.Empty)
                    pages.TryAdd(g, Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture));
        var paragraphs = new Dictionary<Guid, int>();
        using (var reader = Database.CreateDataReader(CommandBuilder.Create("SELECT [ParagraphUniqueId], [ParagraphID] FROM [Paragraph]")))
            while (reader.Read())
                if (!reader.IsDBNull(0) && reader.GetValue(0) is Guid g && g != Guid.Empty)
                    paragraphs.TryAdd(g, Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture));

        var yamlPages = new List<SerializedPage>();
        if (Directory.Exists(_contentRoot))
        {
            foreach (var areaDir in Directory.GetDirectories(_contentRoot))
            {
                if (!File.Exists(Path.Combine(areaDir, "area.yml"))) continue;
                try { yamlPages.AddRange(_store.ReadTree(_contentRoot, Path.GetFileName(areaDir)).Pages); }
                catch { /* an unreadable area resolves nothing */ }
            }
        }
        yamlPages.AddRange(ReadSiblingModePages());

        var resolver = new InternalLinkResolver(
            InternalLinkResolver.BuildSourceToTargetMap(yamlPages, pages),
            log: null,
            sourceToTargetParagraphIds: InternalLinkResolver.BuildSourceToTargetParagraphMap(yamlPages, paragraphs),
            localPageIds: OwnedLocalPageIds(yamlPages, pages));
        return _dryRunTarget = new DryRunTargetIndex(pages, paragraphs, resolver);
    }

    /// <summary>
    /// Owner decision D: the item-field diff of a Replace on an existing page or paragraph, as
    /// <see cref="SaveItemFields"/> would write it: the document's fields without its list fields,
    /// links resolved as the link pass resolves them, against the item read straight from the
    /// repository (not the item cache).
    /// </summary>
    private IReadOnlyList<string> DryRunItemFieldDiffs(
        string? itemType,
        string? itemId,
        Dictionary<string, object> documentFields,
        Dictionary<string, SerializedItemList>? lists,
        IReadOnlySet<string>? excluded)
    {
        if (string.IsNullOrEmpty(itemType) || string.IsNullOrEmpty(itemId))
            return Array.Empty<string>();
        var item = Dynamicweb.Content.Items.ItemManager.Storage.Open(itemType).SelectById(itemId);
        if (item is null)
            return Array.Empty<string>();
        var hostFields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in item.Names)
            hostFields[name] = item[name];

        var fields = ItemListWriter.FieldsWithoutLists(documentFields, lists)
            .Where(kv => !ItemSystemFields.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        var referenceFields = ReferenceFieldLookup.For(itemType, null);
        var resolved = ResolveLinkFields(fields.Select(kv => new KeyValuePair<string, object?>(kv.Key, kv.Value)),
            DryRunTarget().Resolver, _ => string.Empty, referenceFields?.EditorFields, referenceFields?.OptionFields);
        foreach (var (name, value) in resolved)
            if (value is not null)
                fields[name] = value;

        var protectedFields = ItemListWriter.Protect(excluded, lists);
        return DryRunDiff.ItemFields(fields, hostFields,
            name => ItemSystemFields.Contains(name) || protectedFields?.Contains(name) == true);
    }

    private void LogDryRunPageUpdate(SerializedPage dto, Page? existing, WriteContext ctx, ItemListWriteResult? lists = null)
    {
        if (existing == null)
        {
            Log($"[DRY-RUN] UPDATE page {dto.PageUniqueId} (could not load existing for diff)");
            ctx.Record(dto, Change.Updated);
            return;
        }

        var diffs = new List<string>();

        diffs.AddRange(DryRunDiff.PageColumnDiffs(dto.MenuText, dto.SortOrder, existing.MenuText, existing.Sort));
        if (!DryRunDiff.SameText(dto.UrlName, existing.UrlName))
            diffs.Add($"UrlName: '{existing.UrlName}' -> '{dto.UrlName}'");
        if (dto.IsActive != existing.Active)
            diffs.Add($"Active: {existing.Active} -> {dto.IsActive}");

        // Item fields: what SaveItemFields would change (owner decision D of 2026-11-13).
        var pageExclude = ExclusionMerger.ForItemType(ctx.ExcludeFields, ctx.ExcludeFieldsByItemType, dto.ItemType);
        diffs.AddRange(DryRunItemFieldDiffs(existing.ItemType, existing.ItemId, dto.Fields, dto.ItemLists, pageExclude));

        // PropertyFields diffs (e.g. Icon, SubmenuType)
        if (existing.PropertyItem != null && dto.PropertyFields.Count > 0)
        {
            var existingPropFields = new Dictionary<string, object?>();
            existing.PropertyItem.SerializeTo(existingPropFields);

            foreach (var kvp in dto.PropertyFields)
            {
                if (ItemSystemFields.Contains(kvp.Key)) continue;
                existingPropFields.TryGetValue(kvp.Key, out var currentVal);
                var currentStr = ItemListFieldDiff.Canonical(currentVal);
                var newStr = ItemListFieldDiff.Canonical(kvp.Value);
                if (currentStr != newStr)
                    diffs.Add($"PropertyFields[{kvp.Key}]: '{currentStr}' -> '{newStr}'");
            }
        }
        else if (existing.PropertyItem == null && dto.PropertyFields.Count > 0)
        {
            // No existing PropertyItem but YAML has property fields — log all as new
            foreach (var kvp in dto.PropertyFields)
            {
                if (ItemSystemFields.Contains(kvp.Key)) continue;
                diffs.Add($"PropertyFields[{kvp.Key}]: '' -> '{kvp.Value}'");
            }
        }

        if (dto.Permissions.Count > 0 && !DryRunDiff.SamePermissions(dto.Permissions, _dryRunPermissions.MapPermissions(existing.ID, "Page")))
            diffs.Add($"Would apply {dto.Permissions.Count} permission(s)");

        // Content ownership R7: a page whose only change is in its item lists is an update.
        AddListDiffs(diffs, lists);

        if (diffs.Count == 0)
        {
            Log($"[DRY-RUN] SKIP {dto.PageUniqueId} (unchanged)");
            ctx.Record(dto, Change.Preserved, "No changes");
        }
        else
        {
            Log($"[DRY-RUN] UPDATE {dto.PageUniqueId}:\n  " + string.Join("\n  ", diffs));
            ctx.Record(dto, Change.Updated);
        }
    }

    /// <summary>
    /// Content ownership R7: adds a document's list diff to its dry-run diff lines. Every change
    /// the list writer found is a line, and so is every host-only entry (left in place; the real
    /// run reports it), so the document counts as updated and the drift stop sees it.
    /// </summary>
    private static void AddListDiffs(List<string> diffs, ItemListWriteResult? lists)
    {
        if (lists is null) return;
        foreach (var line in lists.DryRunLines)
            diffs.Add($"ItemLists: {line}");
    }

    private void LogDryRunParagraphUpdate(SerializedParagraph dto, Paragraph existing, WriteContext ctx, ItemListWriteResult? lists = null)
    {
        var diffs = new List<string>();

        diffs.AddRange(DryRunDiff.ParagraphColumnDiffs(dto.Header, dto.SortOrder, existing.Header, existing.Sort));
        if (!DryRunDiff.SameText(dto.ItemType, existing.ItemType))
            diffs.Add($"ItemType: '{existing.ItemType}' -> '{dto.ItemType}'");

        // Owner decision D of 2026-11-13: compare what the write would change. The two GUID links
        // are paragraph columns, compared as links; Text and every other field are the item's,
        // compared against the item as SaveItemFields writes it.
        dto.Fields.TryGetValue("GlobalRecordPageGuid", out var globalRecordGuid);
        var globalRecord = DryRunDiff.GuidLink("GlobalRecordPageGuid", globalRecordGuid, existing.GlobalRecordPageID,
            guid => DryRunTarget().Pages.TryGetValue(guid, out var id) ? id : null);
        if (globalRecord is not null) diffs.Add(globalRecord);
        dto.Fields.TryGetValue(MasterLinkRestorer.MasterParagraphGuidField, out var masterGuid);
        var master = DryRunDiff.GuidLink(MasterLinkRestorer.MasterParagraphGuidField, masterGuid, existing.MasterParagraphID,
            guid => DryRunTarget().Paragraphs.TryGetValue(guid, out var id) ? id : null);
        if (master is not null) diffs.Add(master);

        var paraExclude = ExclusionMerger.ForItemType(ctx.ExcludeFields, ctx.ExcludeFieldsByItemType, dto.ItemType);
        diffs.AddRange(DryRunItemFieldDiffs(existing.ItemType, existing.ItemId, dto.Fields, dto.ItemLists, paraExclude));

        if (StrategyFor(dto.Ownership) != ConflictStrategy.DestinationWins && dto.Permissions.Count > 0
            && !DryRunDiff.SamePermissions(dto.Permissions, _dryRunPermissions.MapPermissions(existing.ID, "Paragraph")))
            diffs.Add($"Would apply {dto.Permissions.Count} permission(s)");

        // Content ownership R7: a paragraph whose only change is in its item lists is an update,
        // not "unchanged"; the list diff is part of its dry-run output.
        AddListDiffs(diffs, lists);

        if (diffs.Count == 0)
        {
            Log($"[DRY-RUN] SKIP {dto.ParagraphUniqueId} (unchanged)");
            ctx.Record(dto, Change.Preserved, "No changes");
        }
        else
        {
            Log($"[DRY-RUN] UPDATE {dto.ParagraphUniqueId}:\n  " + string.Join("\n  ", diffs));
            ctx.Record(dto, Change.Updated);
        }
    }
}

/// <summary>
/// What a Content entry does when its target area is not on the target (AREA-04).
/// One enum for both run kinds so the dry run and the real run answer the same question
/// with the same code — see <see cref="ContentDeserializer.ResolveMissingAreaAction"/>.
/// </summary>
internal enum MissingAreaAction
{
    /// <summary>Real run: create the area from the serialized YAML, then write into it.</summary>
    Create,

    /// <summary>
    /// Dry run: report the create the real run would perform and continue the walk as if the
    /// area existed. Zero DB writes; every page below reports as a [DRY-RUN] CREATE.
    /// </summary>
    SimulateCreate,

    /// <summary>
    /// Neither run can create the area (no serialized properties to create it from). Warn
    /// and skip the entry — the same answer in both runs.
    /// </summary>
    Skip
}

