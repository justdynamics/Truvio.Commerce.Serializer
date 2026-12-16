# Checking a release against its manifest

A partner pipeline can deploy a prepared merge through the regular Serializer API. Keep the SHA-256 of the **entire ZIP** with the reviewed Git revision. Check that digest before every upload. Promote the same ZIP from staging to production.

## What the engine checks

`PackageUnzip` validates the extracted tree in a staging directory before replacing the selected mode folder. A failed check leaves the previous folder in place. `Deserialize` repeats validation before dispatch to the first provider, both for previews and writes. This also covers folders copied directly to disk. Setting `StrictMode` to false does not disable file checks.

The engine checks the union of every entry's `files` list against the physical mode tree. It checks the entire inventory before narrowing an ordinary inline scope. A missing file, unexpected paragraph on a selected page, unlisted SQL row, duplicate entry ID or ambiguous file name stops the run. The error names the offending path where possible. A successful check establishes membership. Target identity, template availability and data validity are separate checks.

- Use mode-relative paths with forward slashes and the same spelling and case as the files on disk. Use Unicode NFC. Avoid path traversal, drive names, empty segments, symbolic links and junctions.
- List every content document below `_content/`, including `templates.manifest.yml` when present. Content predicates can share the same area and page references and the template manifest.
- List each table once, including its shipped `_meta.yml` and all row documents under `_sql/<table>/`. One entry owns each row.
- The mode manifest itself stays outside the file lists. Ordinary exports can also carry the export log and bundled assets under `_content/`. Ordinary mode folders can retain the engine's deferred link and permission ledgers.

## Prepared merges

The package builder records a `preparedFiles` object in the schema 3 merge manifest. Each member maps a payload path to the lowercase SHA-256 hex digest of the file's exact bytes. The keys must match the union of the entry file lists. Extra logs, assets and old ledgers are rejected. A reader from before this feature rejects the unfamiliar manifest property.

Submit the complete prepared merge without a provider filter or inline scope. Its page and area references must already exist on the target. The merge resolves its links independently of sibling exports. A stale replace folder cannot provide an area rewrite or replay its deferred links during this merge.

The hashes detect changes to payload bytes, including line-ending conversions. The partner's pipeline protects the manifest and the ZIP digest, records approvals and serializes operations against each target. Give the deployment exclusive use of the mode folder from upload through verification. A preflight check cannot prevent concurrent file replacement.

## Upgrading an existing pipeline

For ordinary mode trees, inspect the ZIP in the pipeline and reject `deferred-links.json` and `deferred-permissions.json`. These are target-local execution state. The ordinary reader still accepts them for cross-mode compatibility and cannot establish their origin. Limit access to mode folders and upload commands to trusted deployers. Review or reconcile previous exports and unfinished work before ordinary cross-mode delivery.

Schema 2 and 3 exports remain readable. A previously tolerated inventory mismatch now stops deployment. If a legacy manifest omitted files or lists a document twice, regenerate the affected mode into a clean directory using the original predicates. For a composed tree, rebuild from reviewed inputs and regenerate its manifest. Never resolve an unexpected-file error by adding every file in a developer workspace.

Check the rebuilt package with a dry run on staging, review the target changes, then apply and verify. If an earlier write had an uncertain outcome, reconcile the target journal first. Correcting a manifest alone cannot establish whether that earlier write succeeded.
