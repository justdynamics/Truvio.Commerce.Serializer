# Prepare a paragraph merge from Git

Use this offline .NET 8 tool when the partner owns the repository and deployment pipeline. It reads a checkout of an exported Dynamicweb page. It needs no site credentials, database, CI provider, Distribution layers or portal. The Serializer on the target must support `preparedFiles`. Older releases reject this manifest.

## Select and review

1. Export the page using `PackageDownload` with `PageOnly` to a separate private workspace. Under `_content/`, keep the area folder, page tree and `templates.manifest.yml`. An export may contain site settings. Keep only `areaId`, `name` and `sortOrder` in the area document before staging. Exclude logs, private values and unrelated content from Git.
2. Compare with the reviewed baseline. Use `git status --short --untracked-files=all` as well as `git diff`. Stage individual records and necessary references. Review the paragraph fields, row settings, identities, files and related code. Changes to existing content are preserved on the destination under this create-only policy.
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

## Review and deliver

The tool resolves each selected grid or page-level paragraph, its column and row where applicable, its page, ancestor pages and area identity. It rebuilds the grid definition and item type references using the Serializer's template scanner and checks them against the export. A row with several paragraphs contributes only the selected ones. The package strips source-only record IDs, audit data and page or area settings. It uses `mode: merge` and `onExisting: keep` on every document. An absent record may be created. An existing heading and its item title remain intact.

Pin the artifact digest outside the ZIP. Review the complete prepared files and the target-specific preview. Upload the identical verified ZIP to each target using `PackageUnzip` in merge mode. Call `Deserialize` with merge mode, strict validation and `IsDryRun` before a write. The partner's pipeline handles approvals, receipts, reconciliation and retries. A success response alone does not establish the desired storefront outcome. Verify the stored values and rendered result.

### Scope

This version supports paragraph additions to existing pages within one area. Select nested pages in separate packages. It rejects missing structural references, missing or ambiguous template inventory entries, unsupported module or permission data, item lists, embedded row paragraphs, nested field data, background images, and explicit `Default.aspx?` or `/Files/` references in field values. It does not inspect every possible custom field format. Review scalar fields for external references and sensitive data. Templates, item definitions, assets and custom code must be supplied separately and checked on the targets. SQL data, new pages, overwrites and deletions need their own review and workflow.
