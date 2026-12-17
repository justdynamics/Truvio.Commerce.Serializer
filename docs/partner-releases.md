# Release a selected paragraph from Git

Use the partner's own development site, Git repository and CI runner. The example uses Azure Pipelines stages, PowerShell 7.4+ and the Dynamicweb Management API. Other runners can use the same commands. Commerce Cloud, Distribution, layers and editions are optional.

## Start in Dynamicweb

1. Install the experimental Serializer app on the sites. Pin the [PreparePackage CLI](../tools/PreparePackage/README.md) from the same revision on the build agent. The CLI ships separately. Older receivers cannot consume these packages.
2. Go to **Settings → Developer → Serialize**. In **Serialize Settings**, read **Partner releases → One feature at a time**. On a new site, complete **Get started** before using the sync actions. Review export predicates and field exclusions with the site owner. A full import reads the chosen mode's manifest. Export filters alone cannot restrict what a package deploys.
3. For a manual check, unpack the prepared ZIP in merge mode on staging, then choose **Preview deserialize (Merge)**. Coordinate access with the pipeline because both use the site's merge folder. Keep approval and writes in the pipeline.

The app package also includes the optional [serializer-release-review skill](../src/Truvio.Commerce.Serializer/Skills/serializer-release-review.md) under `Files/Dynamo/Skills/Truvio.Serializer/`. On compatible sites, check **Settings → AI → Dynamo → Skills** and follow [Dynamicweb's skill documentation](https://doc.dynamicweb.dev/AI/mcp/skills.html) to enable it. Give local copies a separate name so app updates can replace the supplied copy.

Give Dynamo a sanitized Git diff, expected operation and target preview. Try asking *“Which paragraph will change on staging? What stays untouched? Flag missing dependencies and editor conflicts before I approve.”* The skill guides review only. Supply no credentials. The partner controls Git access, approvals and execution.

## Review a feature in the admin UI

Open **Settings → Developer → Serialize → Release review** as an administrator. The screen has three tabs.

1. In **Changes**, choose a source. Use the search and filter controls to find the feature. Open a paragraph to compare its heading, item title and text. Switch to **Markup** to inspect style or link changes. Tick just the paragraphs that belong to the release.
2. In **Dependencies**, open **Required by** to see which changes need a row, page, area or template inventory. Each shared file appears once in this list. A group of selected creates is packaged together. Each update or deletion requires a separate reviewed artifact.
3. In **Deployment comparison**, inspect staging and production independently. Expand **Compare fields** to see the target and proposed values. **Keep** means the target is expected to retain its copy. Confirm that matches the intended feature, including any prior receipt. Unknown targets and conflicts block download. Resolve them before preparing the selection. Confirm any intended deletion explicitly.

**Download selection** writes a versioned JSON plan with operation, paragraph GUID, relative YML path, area number and SHA-256 digests of both source trees. The browser keeps the selection only while this screen is open. Changing the source clears the selection. The screen performs no Git, Azure or site writes.

### Configure a private source

An operator provisions one to four subdirectories under `SerializerReviews` **next to** the application's `wwwroot`. Keep all exports outside HTTP-accessible folders. Restrict the directory to the operator and the site account. Supply matching scopes for baseline, candidate and targets. A partial scope can make a paragraph appear deleted. Use a consistent page tree and review the scope before selecting any removal.

```text
Application/
  wwwroot/
  SerializerReviews/
    01-quick-order/
      review.json
      baseline/_content/
      candidate/_content/
      staging/_content/
      production/_content/
```

Each `_content` is a complete scoped export with the area folder and `templates.manifest.yml`. A page download can be unpacked into `_content`. Keep `export.log` outside it. Publish immutable snapshots and pin the exact Git revisions externally. The file names shown in the screen are relative to these roots. Refresh target exports after editorial changes. The following profile uses saved exports.

```json
{
  "name": "Quick Order",
  "description": "Reviewed Git change with staging and production snapshots from 17 December.",
  "areaId": 1
}
```

- Add `"livePageId": 79` to review an actual dev page, adjusting the ID for your site. The screen generates a private, temporary PageOnly export on opening. This mode also checks page read and package download permissions. Supply the corresponding page export to the runner as the candidate. There is no need for a stored candidate directory on the site in this mode.
- Add `"example": true` to identify a rehearsal. Never point a rehearsal at a publishing pipeline. Treat selections as untrusted requests for review.
- Use a small scope. Reviews support up to 100 changed paragraphs per profile, 20,000 files and 256 MiB per snapshot, 16 MiB per file and 4 MiB of combined review JSON. A missing target snapshot gives an unknown result. Only administrators can read these review profiles.
- The comparison is an estimate based on exported content. It cannot establish installed files, current target state, approval settings, all references or a previous write receipt. Use the live preview, check actual stored values and verify the storefront.

### Prepare a downloaded selection

Publish the [CLI](../tools/PreparePackage/README.md) to a trusted local directory and run the wrapper from the Serializer checkout in PowerShell 7.4 or later. Keep the Git checkout bytes identical to the snapshots, including line endings. The digest covers every file in `_content`, including unchanged dependencies. A mismatch requires a fresh review.

```powershell
dotnet publish ./tools/PreparePackage -c Release -o ./out/review-cli
$plan = ./examples/partner/New-ReviewPackages.ps1 `
    -Cli ./out/review-cli/PreparePackage.dll `
    -Selection ./release-selection.json `
    -Baseline ../review/baseline `
    -Candidate ../review/candidate `
    -Out ../review/prepared | ConvertFrom-Json
$plan.packages | Select-Object operation, archive, sha256
```

Use a fresh output directory each time. The wrapper verifies the source trees before and after preparation, compares the selected IDs with the YML and verifies the package outputs. The pipeline must independently check its source revisions, target, allowed changes and final hashes. A plan carries no approval or credentials. Test the wrapper with `./examples/partner/Test-ReviewPackages.ps1`.

## Build one feature

Export the development page with `PackageDownload` and `PageOnly` into private scratch storage. A source ZIP can contain replace instructions, sensitive area settings and unrelated edits. Keep only `areaId`, `name` and `sortOrder` in the area document. Review `git diff` and `git status --short --untracked-files=all` before staging individual records. Leave unrelated changes, such as an experimental homepage, out of the commit and selection.

| Intent | Reviewed candidate in Git | PreparePackage flags | Approved PowerShell parameter |
| --- | --- | --- | --- |
| Add | Select new paragraphs. Include the row if needed. Existing records are kept. | Default, repeat `--select` for each paragraph | `-ExpectedCreates` with every new paragraph and row GUID |
| Update | Edit only the paragraph heading (`header`), item `Title` or `Text` at the same path | `--operation update --baseline <reviewed root>` | `-ExpectedUpdate` with one paragraph GUID |
| Delete | Remove only the chosen paragraph file. Keep its references and select its old path. | `--operation delete --baseline <reviewed root>` | `-ExpectedDelete` with one paragraph GUID |

Updates and deletions accept one `Swift-v2_Text` paragraph. Use two clean checkouts pinned to the previously reviewed commit and the proposed commit. Both content roots contain `_content/`. Include the `Title` and `Text` fields and leave any `Subtitle` unchanged. A missing file alone never authorizes deletion. The deletion package carries the original paragraph and an explicit instruction to remove it.

For example, build an update from the two checkouts with the published CLI and a new output directory.

```powershell
$paragraph = '_content/Swift 2/Navigation/Secondary Navigation/Quick Order/grid-row-4/paragraph-c1-5.yml'
dotnet ./tool/PreparePackage.dll --area-id 1 --select $paragraph `
    --baseline ./reviewed/content --root ./candidate/content `
    --operation update --out ./build/review
if ($LASTEXITCODE -ne 0) { throw 'Package preparation failed.' }
```

Review the CLI output, `build/review/merge/` and `merge-manifest.json`. The manifest lists the exact file inventory and digests. For updates and deletions, `paragraphChange` binds the operation, path, page, optional row and paragraph identities to a `beforeSha256` fingerprint of the reviewed paragraph. Keep the whole ZIP's SHA-256, both Git revisions, operation and expected GUIDs in protected review records outside the artifact. Publish `build/review/merge.zip` once and promote the same bytes.

## Check dependencies and limits

- Preparation includes the selected paragraph, required row and columns, ancestor pages, area identity and filtered template inventory. Selecting a row alone fails. Sibling paragraphs stay out unless selected. Use a single area and separate packages for nested pages.
- Check the column in the target preview. Swift can display only the first paragraph in a column even when the database stores both. For a prepared create, a shared Swift row column produces a visibility warning in the record reason. The example script stops on that warning. Choose an empty column or a separate row, or review an explicit update to the visible paragraph.
- Match the numeric area mapping, area GUID and page GUIDs on both targets. For an update or deletion, preserve the row, column, item type, template and placement. The receiver checks required dependencies, the text item type and the selected template file under `Files/Templates/Designs/Swift-v2/Paragraph/Swift-v2_Text/`. Supply templates, code, item definitions and assets separately.
- The CLI rejects unsupported modules, permissions, nested fields, item lists and explicit `/Files/` or `Default.aspx?` references in field values. For deletes it also looks for the paragraph GUID in the candidate's remaining `_content` YML. Review custom links, external consumers and references outside that export independently.
- A guarded change cannot modify a page, move a paragraph, change a grid row or delete in bulk. The receiver refuses global or language-linked paragraphs, shared items and pages with an approval workflow. Verify these constraints on the target before scheduling a release.

## Preview and apply in Azure Pipelines

Use one build stage, then a staging deployment and a production deployment. Each deployment needs a target-specific preview, approval, write and independent verification. Run the [PowerShell example](../examples/partner/Invoke-ReviewedMerge.ps1) under an exclusive deployment lock for that target. Use one stable HTTPS origin, a secret bearer token supplied as a `SecureString`, a protected mount of the target's `Files/System/Serializer/Upload` and a durable journal shared by every runner. The script's own lock covers only callers sharing that journal.

```powershell
$release = @{
    Site = $targetOrigin
    Token = $secureToken
    AreaId = 1
    Archive = $reviewedZip
    UploadDirectory = $targetUploadMount
    Sha256 = $approvedDigest
    ExpectedUpdate = $approvedParagraphGuid
    JournalDirectory = $durableJournal
}
& ./examples/partner/Invoke-ReviewedMerge.ps1 @release
# In the approved job, reconstruct the same inputs for this target.
& ./examples/partner/Invoke-ReviewedMerge.ps1 @release -Apply
```

Use exactly one expectation from the table. For example, replace the `ExpectedUpdate` line with `ExpectedDelete = $approvedParagraphGuid` for a deletion. For a new row and paragraph, use `ExpectedCreates = @($newRowGuid, $newParagraphGuid)`.

The first command verifies the digest, uploads and unpacks the ZIP, then requests a strict merge dry run. It changes the merge files without writing site content. Inspect `preview.entries[].records` for kind, GUID, action and reason. The first update or deletion must plan exactly one `Updated` or `Deleted` paragraph. A create may only add the approved identities and preserve existing records. Stop on unexplained differences. The approved job previews again, checks the write result against the plan and records a receipt. Verify stored values and the rendered storefront on staging before previewing production. Keep a recoverable backup for each target.

## Conflicts and reruns

- **An editor changes the heading or item title.** A create preserves the existing record. For a guarded update or deletion, the receiver checks the current heading, title, text, subtitle, GUID, column, type and template against the reviewed fingerprint. It reads again under lock at write time. A difference from both the reviewed and intended state stops the change. Compare with the editor, reconcile in Git, obtain a fresh review and rebuild. Never silently refresh the baseline from the target.
- **The requested state already exists.** The receiver reports `Preserved` for an already applied update or a matching paragraph in the recycle bin after a deletion. A missing or purged target fails. The script accepts a preserved update or deletion only with a completed receipt for that origin, ZIP digest, operation and paragraph. A rerun still previews but skips the content write. Unexpected drift blocks the rerun.
- **The write response is lost.** The script records `pending` before the write. An unresolved receipt blocks subsequent runs for that origin, including other releases. Compare the exact approved plan with command history, site logs, stored records and the storefront. Have an operator document and reconcile the outcome before resuming. Never discard a pending receipt to trigger another write. The journal and the site database cannot commit atomically.

Run [Test-ReviewedMerge.ps1](../examples/partner/Test-ReviewedMerge.ps1) offline to exercise the pipeline checks without site credentials. [Manifest validation](manifest-validation.md) also affects ordinary imports. Retest those workflows before adopting this experimental build.
