using Dynamicweb.CoreUI.Data;
using Dynamicweb.CoreUI.Data.Validation;

namespace Truvio.Commerce.Serializer.AdminUI.Models;

/// <summary>
/// Settings screen model. Every top-level configuration value is represented here — editable
/// where a screen edit makes sense, as a read-only summary where the value is managed on its
/// own sub-node (predicates, exclusion dicts). Nothing in Serializer.config.json is invisible
/// from the admin UI.
/// </summary>
public sealed class SerializerSettingsModel : DataViewModelBase
{
    [ConfigurableProperty("Output Directory", explanation: "Top-level folder relative to Files/System. Subfolders are managed automatically: SerializeRoot (YAML files), Upload (zip imports), Download (zip exports), Log (run logs).")]
    [Required(ErrorMessage = "Output Directory is required")]
    public string OutputDirectory { get; set; } = string.Empty;

    [ConfigurableProperty("Replace subfolder", explanation: "Subfolder under SerializeRoot for Replace-mode YAML. Letters, digits, '-' and '_' only.")]
    public string ReplaceOutputSubfolder { get; set; } = "replace";

    [ConfigurableProperty("Merge subfolder", explanation: "Subfolder under SerializeRoot for Merge-mode YAML. Letters, digits, '-' and '_' only.")]
    public string MergeOutputSubfolder { get; set; } = "merge";

    [ConfigurableProperty("Show merge indicators", explanation: "Show merge cues in the admin UI: the flower icon on content-tree pages covered by a merge predicate, and the merge message on content editing screens. Off by default — with broad merge coverage these appear nearly everywhere and drown out the replace warnings, which carry the actionable signal.")]
    public bool ShowMergeIndicators { get; set; }

    [ConfigurableProperty("Show replace indicators", explanation: "Show replace cues in the admin UI: the sync icon on content-tree pages covered by a replace predicate, the replace warning on content editing screens, and the replace warning on commerce settings screens (payment methods, currencies, …) managed by a replace predicate. On by default — they warn editors that changes are overwritten by the next replace run. Switch off on environments where the warnings are noise, e.g. the source environment itself.")]
    public bool ShowReplaceIndicators { get; set; } = true;

    [ConfigurableProperty("Config File", explanation: "Location of the configuration file (relative to wwwroot). It lives inside the serializer folder so the folder travels as one unit — upload an example configuration (e.g. a Swift starter) into that folder via the file manager to start from it. You can also edit the file manually.")]
    public string ConfigFilePath { get; set; } = string.Empty;

    [ConfigurableProperty("Item type field excludes", explanation: "Per-item-type fields excluded from sync — they stay local to each environment. Manage via the Item Type Excludes sub-node. Pages carrying these item types show as partially managed in the content tree.")]
    public string ItemTypeExcludesSummary { get; set; } = string.Empty;

    [ConfigurableProperty("Embedded XML excludes", explanation: "Per-type XML elements (module settings, provider parameters) excluded from sync — they stay local to each environment. Manage via the Embedded XML Excludes sub-node. Content pages carrying these types show as partially managed in the content tree.")]
    public string XmlExcludesSummary { get; set; } = string.Empty;

    [ConfigurableProperty("About Predicates", explanation: "Predicates control exports and limit explicit scopes. A full import uses the selected mode and its manifest. Check the package and preview the merge before applying it.")]
    public string PredicatesSummary { get; set; } = string.Empty;

    [ConfigurableProperty("One feature at a time", explanation: "Experimental. Use matching versions of PreparePackage and Serializer on each target. The optional Dynamo skill is called serializer-release-review.")]
    public string PartnerReleaseGuide { get; set; } =
        "1. Export a development page and review the YML in Git. Include new files in the comparison.\n" +
        "2. Select the paragraph. Run PreparePackage in your pipeline to include its row and page references.\n" +
        "3. Unzip the prepared package on staging. Choose Preview deserialize (Merge) and check the affected records.\n" +
        "4. Verify staging. Preview the same ZIP on production and follow your approval process.";

    [ConfigurableProperty("Sync history", explanation: "Most recent replace and merge received by this environment, read from the run logs. Dry-run previews are not counted.")]
    public string LastRunsSummary { get; set; } = string.Empty;

    [ConfigurableProperty("Coverage", explanation: "How much of this environment the current predicates manage. Pages are counted per content area; tables per SqlTable predicate.")]
    public string CoverageSummary { get; set; } = string.Empty;

    /// <summary>True when no config exists or no predicates are configured — the screen
    /// swaps its actions for the Get-started group.</summary>
    public bool NeedsSetup { get; set; }
}
