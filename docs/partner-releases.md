# Release a selected paragraph from Git

This experiment is for a partner who owns a Dynamicweb installation, a repository and a CI runner. Use any CI provider. The example uses a PowerShell runner, an existing secure upload mount and the site's Management API. There is no dependency on a portal, staging service, Distribution layer or demo edition.

## Start in the admin

In **Settings → Developer → Serialize**, open **Partner releases**. The read-only guide explains what to export and what to check. Review configured predicates and exclusions with the site owner. A full mode import reads its manifest. Export predicates alone cannot limit the files a reviewer sends.

The experimental app package includes **serializer-release-review** under `Files/Dynamo/Skills/Truvio.Serializer/`. A compatible Dynamo installation lists custom skills in **Settings → Developer → Dynamo → Skills**. [Dynamicweb's skill documentation](https://doc.dynamicweb.dev/AI/mcp/skills.html) describes enabling skills and customizing them. Keep local customizations under a separate name. The app owns its supplied copy.

Try asking Dynamo *“Review this staging preview. Which records are new, which editor fields are protected, and what is missing before promotion?”* Provide a sanitized change list and the preview. The guide asks for missing evidence. It has no Git credentials, deployment tools or approval authority.

## From a development edit to a reviewed ZIP

1. Export a page with `PackageDownload` using `PageOnly` into private scratch storage. A source export may contain sensitive area settings, other edits and replace instructions. Keep only reviewed reference fields and content in Git. Never commit credentials, unrelated experiments or an unreviewed export.
2. Compare against the last reviewed Git version. Check new files with `git status --short --untracked-files=all`. Review code changes separately. Commit the selected paragraph and row with the required references. Check out that commit in a clean workspace.
3. Run [PreparePackage](../tools/PreparePackage/README.md) from a pinned tool build. One selection includes the paragraph, its required row and columns, page ancestors, area identity and a filtered template manifest. Staging a row alone does not opt in all its paragraphs. Missing context, unsupported dependencies and ambiguous paths fail preparation.
4. Review the change list, ZIP contents and SHA-256 in the protected pipeline. Bind the digest and expected new record GUIDs to the target approval. A hash embedded inside the package cannot authenticate the package. Retain the ZIP as a build artifact and promote those exact bytes.
5. Preview and verify each target independently. An existing target page or row may have different values from development. The **keep** policy preserves existing content. An unrelated target has to fail before the first provider writes.

## Example deployment

Use the [PowerShell example](../examples/partner/Invoke-ReviewedMerge.ps1) with PowerShell 7.4 or newer. The partner supplies the site, a secure token, a protected mount of the target's `Files/System/Serializer/Upload` and a durable journal directory. Grant the runner only the permissions it needs. Take an exclusive deployment lock for that target across upload, preview, write and independent verification. Use one stable site origin per target. The script's file lock covers callers sharing that journal directory only.

```powershell
$release = @{
    Site = $targetOrigin
    Token = $secureToken
    AreaId = $areaId
    Archive = $reviewedZip
    UploadDirectory = $targetUploadMount
    Sha256 = $approvedDigest
    ExpectedCreates = @($newRowGuid, $newParagraphGuid)
    JournalDirectory = $durableJournal
}
& ./examples/partner/Invoke-ReviewedMerge.ps1 @release
# In the approved job with the same reviewed inputs
& ./examples/partner/Invoke-ReviewedMerge.ps1 @release -Apply
```

The first command installs the reviewed merge files and requests a dry run. It makes no content write. The second repeats the preview before writing. Inspect each entry's `records` for kind, GUID, action and reason. Existing pages should be preserved. The default example refuses updates, deletions, unexpected creates or a missing planned identity. Adapt the expected GUIDs for paragraphs added to existing rows. No field values or secrets are required in a receipt.

A completed merge results in a durable receipt indexed by target origin and ZIP hash. A rerun verifies the preserved identities and skips the write. A lost reply leaves a pending receipt. Stop, compare the target's command history, logs and stored records with the exact plan, and resolve the outcome under operator review. Never delete a pending record to force a retry. The example cannot make an unknown database outcome atomic. Maintain independent target backups and verify stored values and the storefront after a successful call. Run [the offline contract test](../examples/partner/Test-ReviewedMerge.ps1) without site credentials.

## Boundaries of this experiment

- The prepared path supports creation of selected paragraphs on matching existing pages and can include their grid rows. Matching area IDs, GUIDs and compatible item types, templates and code must already be in place. Review all scalar fields. Nested lists, modules, explicit assets, permissions and arbitrary linked data are outside this first workflow.
- The preview is a record-level plan for the target at request time. It does not guarantee that every future service operation succeeds. Data changes between review and apply require a fresh check. The current flow has no universal field-level conflict resolver.
- [Manifest validation](manifest-validation.md) also affects ordinary imports. Retest existing exports and pipelines before choosing a release. Earlier Serializer builds cannot consume a prepared package.
- The CLI is published separately from the app for use by the partner's agent. The admin guide and optional read-only Dynamo skill are packaged with the app. A future UI could show the selected records, required references and preserved values before download, calling the same preparation engine.
