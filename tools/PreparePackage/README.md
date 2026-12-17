# Prepare a paragraph merge from Git

Use this offline .NET 8 tool when the partner owns the repository and deployment pipeline. It reads a checkout of an exported Dynamicweb page. It needs no site credentials, database, CI provider, Distribution layers or portal. The Serializer on the target must support `preparedFiles`. Older releases reject this manifest.

## Select and review

1. Export the page using `PackageDownload` with `PageOnly` to a separate private workspace. Under `_content/`, keep the area folder, page tree and `templates.manifest.yml`. An export may contain site settings. Keep only `areaId`, `name` and `sortOrder` in the area document before staging. Exclude logs, private values and unrelated content from Git.
2. Compare with the reviewed baseline. Use `git status --short --untracked-files=all` as well as `git diff`. Stage individual records and necessary references. Review the paragraph fields, row settings, identities, files and related code. The default create operation preserves existing records.
3. Build from a clean checkout of the approved commit. Derive the paths from reviewed Git additions or give an explicit list. Validate the whole diff in CI, including deletions and code changes. This tool does not infer authorization or a deployment scope from arbitrary changed files.

## Build

Run in the Serializer checkout with a .NET 8 runtime and compatible SDK. This example uses the shell's current directory for the tool. The solution checkout is a sibling directory.

```sh
dotnet run --project tools/PreparePackage -c Release -- \
  --root ../storefront/content --area-id 1 \
  --select '_content/Shop/Help/grid-row-2/paragraph-c1-2.yml' \
  --out ../build/review
```

- `--root` contains `_content/`. Supply reviewed relative paths. Repeat `--select` for other paragraphs. A grid row is implied by its paragraph. You may select the row explicitly alongside that paragraph. Selecting a row alone fails.
- `--area-id` is the numeric ID on the targets. The area GUID and referenced pages must already match. Use the same numeric mapping on each target for an unchanged artifact.
- `--out` must be a new directory. On success it contains `merge/` for inspection and `merge.zip` for delivery. The ZIP has `merge-manifest.json` and `_content/` at its root.
- Set `SOURCE_DATE_EPOCH` to the reviewed commit's Unix timestamp to reproduce an archive on the same toolchain. Without it the manifest records current UTC time.

To run the compiled executable in CI, publish the tool once and retain that version with your pipeline. It prints one JSON record with `archive`, `sha256`, `selected` and `dependencies`. A failed build returns a nonzero exit status.

```sh
dotnet publish tools/PreparePackage -c Release -o ../build/tool
dotnet ../build/tool/PreparePackage.dll --help
```

## Explicit updates and deletions

Keep two clean checkouts. The baseline contains the previously reviewed paragraph and its references from Git. The candidate contains the proposed revision. Pin both commits in the pipeline. Never refresh the baseline from the live target just to make a conflict disappear.

```sh
dotnet run --project tools/PreparePackage -c Release -- \
  --baseline ../reviewed/content --root ../candidate/content --area-id 1 \
  --select '_content/Shop/Help/grid-row-2/paragraph-c1-2.yml' \
  --operation update --out ../build/update
```

| Operation | Candidate | Package |
| --- | --- | --- |
| Default create | Selected paragraphs and their references | Creates missing records and preserves existing ones |
| `--operation update` | Edit one existing Swift-v2_Text paragraph at the same path | Carries its new values and a fingerprint of the reviewed original |
| `--operation delete` | Remove just that paragraph file and keep the dependencies | Carries the original paragraph, fingerprint and explicit delete intent |

For an update or a deletion, supply exactly one paragraph path. Keep the area and page identities, row document, template and column unchanged. Include `Title` and `Text` in the original and updated field sets. The editable values are `header`, `Title` and `Text`. Keep `Subtitle` unchanged. Missing records never infer a delete. To delete explicitly, change the command to `--operation delete`, select the removed path and use a fresh output directory. The tool rejects a candidate that still contains the selected paragraph or a matching GUID reference in its content YML. A GUID search cannot detect links in every possible external source. Review external dependencies separately.

The JSON output and manifest both include `paragraphChange` with the operation, path, stable identifiers and `beforeSha256`. Bind that plan to the two reviewed commits and whole ZIP digest. Preview with the matching receiver and require the expected action and GUID. Stop when the target has changed since review. Compare the edited fields with the proposed change, reconcile with the editor and obtain a fresh review. The [PowerShell example](../../examples/partner/Invoke-ReviewedMerge.ps1) requires the paragraph GUID through `-ExpectedUpdate` or `-ExpectedDelete` for these operations.

## Review and deliver

The tool resolves each selected grid or page-level paragraph, its column and row where applicable, its page, ancestor pages and area identity. It rebuilds the grid definition and item type references using the Serializer's template scanner and checks them against the export. A row with several paragraphs contributes only the selected ones. The package strips source-only record IDs, audit data and page or area settings. It uses `mode: merge` and `onExisting: keep` on every document. The change manifest explicitly identifies the only paragraph eligible for a guarded update or delete.

Pin the artifact digest outside the ZIP. Review the complete prepared files and the target-specific preview. Upload the identical verified ZIP to each target using `PackageUnzip` in merge mode. Call `Deserialize` with merge mode, strict validation and `IsDryRun` before a write. The partner's pipeline handles approvals, receipts, reconciliation and retries. A success response alone does not establish the desired storefront outcome. Verify the stored values and rendered result.

### Scope

This version supports paragraph additions to existing pages within one area and guarded text paragraph changes as described above. Select nested pages in separate packages. It rejects missing structural references, missing or ambiguous template inventory entries, unsupported module or permission data, item lists, embedded row paragraphs, nested field data, background images, and explicit `Default.aspx?` or `/Files/` references in field values. It does not inspect every possible custom field format. Review scalar fields for external references and sensitive data. Templates, item definitions, assets and custom code must be supplied separately and checked on the targets. SQL data, changes to pages or grid rows, broad overwrites and bulk deletions need their own review and workflow.
