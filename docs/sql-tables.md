# SQL tables

`SqlTable` predicates capture arbitrary SQL tables as YAML, one file per row.
Use them for reference data, ecommerce configuration, URL redirects,
user groups, or any table whose rows map naturally to replace or merge
content. This page covers when to reach for them, the full field surface,
and the validation guarantees.

## Table of contents

- [When to use SqlTable vs Content](#when-to-use-sqltable-vs-content)
- [Minimal predicate](#minimal-predicate)
- [Row identity: nameColumn vs composite key](#row-identity-namecolumn-vs-composite-key)
- [Tables without a primary key](#tables-without-a-primary-key)
- [WHERE clauses](#where-clauses)
- [includeFields / excludeFields](#includefields--excludefields)
- [xmlColumns and excludeXmlElements](#xmlcolumns-and-excludexmlelements)
- [serviceCaches](#servicecaches)
- [compareColumns for change detection](#comparecolumns-for-change-detection)
- [resolveLinksInColumns](#resolvelinksincolumns)
- [Raise-only counters (`raiseOnlyColumns`)](#raise-only-counters-raiseonlycolumns)
- [Schema sync](#schema-sync)
- [The directory-read contract](#the-directory-read-contract)

## When to use SqlTable vs Content

Use **Content** predicates when:

- You're syncing pages, grids, paragraphs, areas, or item-type-tagged
  content the end user edits through DW admin's content tree.
- Permission mapping, GUID identity, and ItemType field rewriting
  matter. Content predicates route through the full DW content API; a
  SqlTable predicate pointed at `[Page]` and `[Paragraph]` would bypass
  every DW side-effect that makes content actually work.

Use **SqlTable** predicates when:

- The data is structured table data — reference lists (countries,
  currencies), ecommerce config (payment methods, shipping methods,
  VAT rules, order flows), redirects (`UrlPath`), users / groups.
- There is no content-tree hierarchy; rows are a flat set with a
  natural key.
- You need `WHERE`-clause filtering to include a subset of rows from a
  mixed-purpose table.

**Never** use SqlTable to sync `[Page]`, `[Paragraph]`, `[GridRow]`, or
`[Area]` — these are Content territory. Bypassing DW's content APIs
skips caching, permission inheritance, navigation refresh, and property
normalization. Use the Content predicate.

**Do not** use SqlTable for `[ItemList]`, `[ItemListRelation]` or the entry
tables of item lists (`[ItemType_<entry type>]`): a list travels inside the
paragraph or page document that owns it
([Item lists inside a document](configuration.md#item-lists-inside-a-document)).
Rows carry the source's list ids, which collide across hosts. While a
predicate on `ItemList` or `ItemListRelation` is still configured, serialize
keeps the 1.0.9-beta form (lists as rows) so an existing composition keeps
working until its predicates are removed.
## Minimal predicate

```json
{
  "name": "EcomOrderFlow",
  "providerType": "SqlTable",
  "table": "EcomOrderFlow",
  "nameColumn": "OrderFlowName"
}
```

This captures every row in `EcomOrderFlow`, writes one YAML file per row
named by the `OrderFlowName` value, and will deserialize back into the
target matching rows by the table's primary key (source-wins overwrite in
Replace mode).

## Row identity: nameColumn vs composite key

`nameColumn` is optional but usually preferred.

**With `nameColumn`:** One file per row, named after the `nameColumn`
value. `Default.yml` / `Quote.yml` / `Subscription.yml` is scannable in Git
and reads well in diffs. A repeated name gets a suffix (`New.yml`,
`New [03c2e7-1].yml`). `nameColumn` names the file and nothing else.

**Row identity is always the key.** On deserialize, rows are matched to the
target, compared for skip-on-unchanged, merge-filled under Merge, and merged
when two documents carry the same row (see
[the directory-read contract](#the-directory-read-contract)) by the table's
match key: the primary key, or for a table without one the key resolved under
[Tables without a primary key](#tables-without-a-primary-key). Existing rows
get updated, new rows get inserted. Two rows with the same name and different
keys are two rows. Before engine issue #38 the `nameColumn` value was the
identity, so on a blank target the documents `New.yml`, `New [03c2e7-1].yml`
and `New [03c2e7-2].yml` (order states OS1, OS8, OS11) were merged into one
row and two order states never landed while the entry reported success.

**Without `nameColumn`:** The writer falls back to the table's composite
primary key. File names derive from the key values — for
`EcomShopGroupRelation` (a junction table with composite PK
`ShopGroupShopId, ShopGroupGroupId`), files look like
`SHOP1$$GROUP253.yml`. Less readable but works for tables without a
natural single-column key.

A file name is only a label: rows are matched on the key columns inside the
document. Characters a file name cannot hold become `_`, a name over 200
characters is cut and gets a short hash, and a second row with the same name
gets a hash suffix.

**How two keys are compared.** Key values are compared one by one, ignoring
case and trailing spaces, as SQL Server does with its usual collations. When
a key column has a case-sensitive or binary collation (`_CS` or `_BIN` in its
name), case counts: "ABC" and "abc" are two rows. Two things SQL Server
treats as equal under a usual collation are different keys here: `Straße` and
`Strasse`, and an `é` written as one character and as `e` plus an accent. The
write itself is a `MERGE` on the key, so the database still updates the row
it sees as the same one; only the count in the log (a row reported as created
that was updated) can differ.

**Binary and `datetimeoffset` columns** are written as one text value, base64
and ISO 8601.

`nameColumn` must exist on the table and be validated against
`INFORMATION_SCHEMA.COLUMNS` at config-load. A misspelled column fails
loud:

```
Column identifier not in INFORMATION_SCHEMA: '[EcomVatGroups].[VatName]'.
Check exclude/include/where fields in your predicate config.
```

A typo like `VatName` instead of `VatGroupName` is exactly this bug;
`SqlIdentifierValidator` catches it at config-load.

## Tables without a primary key

Some platform tables are heaps: they carry an identity column and no
primary-key index. On DW 10.28 that list is `DynamicStructures`,
`Languages`, `ScreenLayout`, `ScreenLayoutEditor`, `ScreenLayoutGroup` and
`ScreenLayoutTab`. A customer table can be a heap too.

Such a table used to be written with a truncate and re-insert, in Replace and
in Merge alike, so a Merge of one row deleted every target row the payload did
not carry and the run still reported `N created, 0 failed`
(justdynamics/Truvio.Commerce.Foundry#1305). That is gone. The engine now
resolves a match key and upserts, and Merge never deletes.

### Resolution order

The first step that resolves wins:

1. **The declared PRIMARY KEY.** Unchanged behaviour, and silent.
2. **The entry's `keyColumns`.** Explicit beats inference.
3. **A UNIQUE index or UNIQUE constraint.** Read from `sys.indexes` /
   `sys.index_columns`. A filtered index, a disabled index, an index with a
   nullable column and an index over nothing but identity columns are all
   rejected: none of them can match a row reliably. The narrowest remaining
   candidate is used.
4. **The full column tuple.** Every column the payload carries, identity
   columns excluded. An exact-row match: an identical row is skipped, a
   different row is inserted.

A NULL in a nullable key column (from `keyColumns` or the all-columns
fallback) matches a NULL target value with `IS NULL`, and a new row inserts
NULL there rather than an empty string. Without that, a row carrying a NULL
never matched its own target row and every changed write inserted a duplicate.

An identity column is never a match key on its own. Auto-ids are
environment-local, so matching on one binds the write to an unrelated target
row. For the same reason a heap written by an inferred key is inserted without
`SET IDENTITY_INSERT`: the target assigns its own id.

### `keyColumns`

Optional, SqlTable only. The columns to match target rows on when the table
declares no primary key. Ignored on a table that has one.

```json
{
  "name": "Dynamic workspaces",
  "providerType": "SqlTable",
  "table": "DynamicStructures",
  "keyColumns": ["DynamicStructureUniqueId"]
}
```

A column named here that does not exist on the target table fails config load
(the same identifier gate `nameColumn` passes) and, for a hand-edited manifest,
fails the entry with a message naming the column. Setting `keyColumns` or
`replaceStrategy` on a Content predicate is a load error. Prefer `keyColumns` over the all-columns
fallback wherever the table has a real natural key: an all-columns match
treats any edited row as a new row.

### `replaceStrategy`

Optional, SqlTable only, default absent. The one setting that still deletes.

```json
"replaceStrategy": "truncate"
```

Under Replace, `truncate` deletes every row of the target table before the
payload is written, and the deleted rows are counted in the run report. Absent,
Replace upserts on the resolved key and leaves target rows the payload does not
carry alone.

Under Merge the field is ignored and the run logs
`WARNING: [T] declares replaceStrategy: truncate, which is ignored under Merge`.
Merge never deletes, whatever the entry says; config load also warns. Any
value other than `truncate` is rejected at config load, and fails the entry
when it arrives through a hand-edited manifest.

Reach for `truncate` only when the layer owns the whole table and a stale
target row is a defect, for instance a fully-generated lookup table. On a table
a host also writes to, it destroys the host's rows.

### The WARNING and the Deleted count

Every inferred key logs one line per entry:

```
WARNING: [DynamicStructures] has no primary key; rows matched by keyColumns; target rows not in the payload are preserved.
```

The resolution reads `keyColumns`, `unique index (<name>)` or `all columns`.
The `WARNING` prefix rides the strict-mode escalator, so a strict run records
it without any extra plumbing, and the same text lands in the entry's
`warnings` list in the deserialize report.

The report also carries a per-entry `deleted` count, and a run-level
`totalDeleted`, next to `created` / `updated` / `skipped` / `failed`. It is
non-zero only for an entry that opted into `replaceStrategy: truncate`, which
makes `deleted == 0` a machine-checkable assertion for a delivery gate running
Merge.

## WHERE clauses

The optional `where` field filters rows at serialize time. Use it to
include only a subset of rows from a mixed-purpose table:

```json
{
  "name": "AccessUser-Roles",
  "providerType": "SqlTable",
  "table": "AccessUser",
  "where": "AccessUserType = 2 AND AccessUserUserName IN ('Admin','Editors','CMS Editors')",
  "excludeFields": ["AccessUserPassword", "AccessUserPasswordSalt"]
}
```

This emits only the admin and editor group rows, leaving customer users
(AccessUserType = 1) out of the baseline.

### Validation rules

Every WHERE clause is validated at config-load and at admin-UI save:

- **Banned tokens** (literal substring scan, case-insensitive): `;`, `--`,
  `/*`, `*/`, `xp_`, `sp_executesql`.
- **Banned keywords** (whole-word, case-insensitive): `SELECT`, `UPDATE`,
  `DELETE`, `INSERT`, `MERGE`, `EXEC`, `EXECUTE`, `DROP`, `TRUNCATE`,
  `ALTER`, `CREATE`, `GRANT`, `REVOKE`, `UNION`, `INTO`, `WAITFOR`,
  `SHUTDOWN`.
- **Identifier check.** After stripping string literals, every word that is
  not a known operator keyword, and every name in `[brackets]` or double
  quotes, must match a column on the target table per
  `INFORMATION_SCHEMA.COLUMNS`.
- **Nothing else.** Parentheses must be balanced. Only a space, a tab and a
  line break separate words; any other character outside a string literal that
  is not part of a word, a number or an operator (a no-break space, for
  example) is rejected.
- **Safe operators.** `AND`, `OR`, `NOT`, `IN`, `IS`, `NULL`, `LIKE`,
  `BETWEEN`, `TRUE`, `FALSE` pass through.

String literals are elided before tokenization so content like
`'Admin Select Group'` passes. Rejection messages name the offending
token and show the full clause:

```
WHERE clause references unknown identifier 'AccessUserUsrName'.
Not a column on the target table. Check INFORMATION_SCHEMA.
Clause: AccessUserUsrName = 'admin'
```

### Limits

- Single-table only. No joins, subqueries, or `EXISTS` blocks.
- Literal values only. String values in single quotes, numeric literals
  inline. Parameterization is not supported — the serializer runs under
  admin trust and reads only, so value injection is a non-issue; the
  surface is identifier splicing, which the validator closes.
- No function calls. `LOWER(AccessUserUserName) = 'admin'` is rejected
  (`LOWER` is not an allowed identifier).

Source: `src/Truvio.Commerce.Serializer/Configuration/SqlWhereClauseValidator.cs`.

## includeFields / excludeFields

**excludeFields** strips columns from serialization output. Common uses:

- Masking credentials (`AccessUserPassword`, `PaymentMerchantNum`,
  `PaymentGatewayMD5Key`, `CarrierAccount`).
- Masking environment-specific columns that the auto-exclude list
  doesn't cover yet.
- Dropping identity / audit columns like `CreatedBy` or timestamps
  where they add noise to diffs.

```json
"excludeFields": [
  "AccessUserPassword",
  "AccessUserPasswordSalt",
  "AccessUserLastLoginDate"
]
```

An `excludeFields` entry that names a column the host's table does not have is
not an error: there is nothing to harvest, so the entry is satisfied. Config
load logs one info line naming the column and carries on. This lets a layer
config say "never harvest this column again" for a column some hosts still have
and a blank DW10 database does not (a DW9-era column such as
`EcomProducts.MyDouble`). Before engine issue #37 such an entry made the whole
config invalid on the host without the column, and every admin Serializer
screen answered HTTP 500. Every other column list (`nameColumn`,
`includeFields`, `xmlColumns`, `resolveLinksInColumns`, `keyColumns`, `where`)
keeps the strict check: those name columns the engine reads. The flip side: a
misspelled `excludeFields` name no longer fails the load, so the column it
meant to exclude is serialized. Every serialize of the entry repeats the line
in its run log (`excludeFields names column(s) [Table] does not have on this
host: ...`), so check that log after you add an exclusion for a credential
column.

**includeFields** opts a column back IN that would otherwise be removed
by `RuntimeExcludes` (the auto-exclude list for runtime-only columns).
See [`runtime-exclusions.md`](runtime-exclusions.md) for the auto-exclude
set.

```json
{
  "name": "Shops (with index)",
  "providerType": "SqlTable",
  "table": "EcomShops",
  "includeFields": ["ShopIndexRepository", "ShopIndexName"]
}
```

Both lists are validated against `INFORMATION_SCHEMA.COLUMNS` at
config-load. Misspelled columns fail loud.

Effective serialized column set, per row:

```
all columns of table
  minus RuntimeExcludes[table]
  plus predicate.includeFields
  minus predicate.excludeFields
```

`includeFields` wins over `RuntimeExcludes`. `excludeFields` wins over
everything else.

## xmlColumns and excludeXmlElements

DW stores rich configuration in XML-shaped string columns:
`PaymentGatewayParameters`, `PaymentCheckoutParameters`,
`ShippingServiceParameters`, `OrderFlowXml`. Raw SQL serialization would
write them as single-line encoded strings — unreadable in YAML, useless
in diffs.

`xmlColumns` marks these columns for pretty-printing. At serialize, the
column value is XML-parsed and written as a nested YAML structure. At
deserialize, it's reassembled back to XML before the MERGE:

```json
{
  "name": "EcomPayments",
  "providerType": "SqlTable",
  "table": "EcomPayments",
  "nameColumn": "PaymentName",
  "xmlColumns": [
    "PaymentGatewayParameters",
    "PaymentCheckoutParameters"
  ]
}
```

`excludeXmlElements` strips specific XML elements from every XML column
on every row. The typical use case is masking env-specific page-ID
references embedded in the XML payload so the baseline stays portable:

```json
"excludeXmlElements": [
  "EmptyCartRedirectPage",
  "ShoppingCartLink"
]
```

Both lists are case-sensitive at the element name level. Validation is
structural (well-formed XML on write) rather than schema-driven; DW's
own consumer of the XML column is the final arbiter of correctness.

## serviceCaches

DW caches many domain objects in process memory:
`CountryService`, `VatGroupService`, `PaymentService`. When
deserialize writes to the underlying SQL tables, those caches go stale
until the next TTL expiry. Pages rendering immediately after a deserialize
can serve cached values that no longer match the DB.

`serviceCaches` lists service types to clear after the predicate's
deserialize completes:

```json
"serviceCaches": [
  "Dynamicweb.Ecommerce.International.CountryService",
  "Dynamicweb.Ecommerce.International.CountryRelationService"
]
```

Accepted forms:

- **Short name:** `CountryService`
- **Full type name:** `Dynamicweb.Ecommerce.International.CountryService`

Both resolve case-insensitively through `DwCacheServiceRegistry`.
Unknown names fail at config-load with the full supported-names list
(twenty-two names today). Adding a new service is a PR against
`DwCacheServiceRegistry.cs` — see
[`strict-mode.md`](strict-mode.md#adding-a-new-cache-service).

An entry read from a composed `{mode}-manifest.json` never passes through
config-load, so the same check runs again at manifest read, before the first
row of the run is written. An unknown name fails the call naming the entry and
the name, with nothing written — it used to reach `InvalidateCaches` only
after that entry's rows were on the target, where strict mode turned the
invalidation warning into an entry failure.

### Tables with no registry cache

The registry covers areas, countries, country relations, currencies,
languages, VAT groups, VAT-group country relations, payments, shippings, shops
and groups. `ShopService` and `GroupService` are also cleared automatically
after a write to `EcomShops`, `EcomShopGroupRelation`, `EcomGroups` or
`EcomGroupRelations` (see [`caches.md`](caches.md)). It covers **no product,
variant-group or variant-option service**, so there is no valid
`serviceCaches` name for the rest of the `EcomProducts` family:
`EcomProducts`, `EcomVariantGroups`, `EcomVariantsOptions`,
`EcomProductCategory*`, `EcomPrices` and the relation tables between them.

Naming one anyway (the `ProductService` / `VariantGroupService` /
`VariantOptionService` forms are the ones layer authors reach for) is rejected
now, at manifest read. Leave `serviceCaches` off those entries.

The invalidation route for them is an **application-pool recycle** after the
run:

```powershell
& $env:SystemRoot\System32\inetsrv\appcmd.exe recycle apppool "<host>"
```

A product index build does not clear these caches either: it reads the
database, it does not invalidate the in-process object caches. Recycle, then
rebuild the index.

## compareColumns for change detection

`compareColumns` drives the "skip unchanged" path. If set, deserialize
reads the target row's values for the listed columns and compares them
to the YAML's values. Matching rows go to `skipped`; mismatching rows
go to `updated`.

```json
{
  "name": "EcomOrderFlow",
  "providerType": "SqlTable",
  "table": "EcomOrderFlow",
  "nameColumn": "OrderFlowName",
  "compareColumns": "OrderFlowName,OrderFlowDescription,OrderFlowActive"
}
```

Empty or absent: all non-identity columns are compared. That default is
usually correct; set `compareColumns` explicitly only when specific
columns should drive skip-detection (e.g. ignoring audit timestamps).

Either way, only columns the document carries are compared. A write sets
the columns of the document and no others, so a column the table has and
the document lacks (one serialize leaves out, or one a later platform
version added to the table) keeps the value the target has and is never
a difference. A row is `skipped` exactly when a write would change nothing.

Column names must exist on the table; validated at config-load.

## resolveLinksInColumns

Columns holding cross-environment page references (`Default.aspx?ID=N`
strings) opt into link rewriting at deserialize time:

```json
{
  "name": "UrlPath",
  "providerType": "SqlTable",
  "table": "UrlPath",
  "resolveLinksInColumns": ["UrlPathRedirect"]
}
```

At deserialize:

1. Content predicates run first, building the source → target page ID
   map via `InternalLinkResolver.BuildSourceToTargetMap`.
2. `SqlTableWriter` reads the row's column value.
3. `InternalLinkResolver.ResolveInStringColumn(value)` rewrites
   `Default.aspx?ID=N` (and `"SelectedValue": "N"` in ButtonEditor JSON)
   using the map.
4. The rewritten string is parameter-bound into MERGE — the raw rewrite
   never reaches SQL composition.

Column names validated at config-load, same gate as `excludeFields`.
Unresolved references log `WARNING: Unresolvable page ID N in link` and
— in strict mode — escalate at end of run. See
[`link-resolution.md`](link-resolution.md) for the three-pass pipeline.

### Integer page-id columns

A listed column whose value is an integer (int, bigint, smallint, tinyint)
is a page id, not a string to scan. `EmailMarketingEmail.EmailPageId` is the
example:

```json
{
  "name": "EmailMarketingEmail",
  "providerType": "SqlTable",
  "table": "EmailMarketingEmail",
  "nameColumn": "EmailName",
  "resolveLinksInColumns": ["EmailPageId", "EmailUnsubscribePageId"]
}
```

One list serves both kinds: the value's type after coercion to the target
column type decides the route, so there is no separate setting.

**Serialize.** Each integer page id (> 0) in a listed column is looked up in
`[Page]` and its `PageUniqueId` is written to a reserved `pageRefs` mapping in
the row document, next to the id:

```yaml
"EmailPageId": "5120"
"EmailUnsubscribePageId": "5121"
"pageRefs":
  "EmailPageId": "3f1c2a4e-..."
  "EmailUnsubscribePageId": "9ab2c3d4-..."
```

An id with no `[Page]` row on the source gets no entry, and a log line says so.

**Deserialize.** `pageRefs` is removed from the row before any column
handling. For each integer page-id column:

1. Null, 0 and negative values are left alone (0 means "no page").
2. When `pageRefs` names the column and `[Page]` on the target has that
   `PageUniqueId`, the column takes that local page id. This binds pages that
   carry `sourcePageId: 0` and are therefore absent from the id map.
3. Otherwise the source-to-target page id map decides, with the same ladder as
   a `Default.aspx?ID=N` link: mapped, deferred, acknowledged, already local.
4. Anything left logs `WARNING: Unresolvable page ID N in int column
   [entry '...', field '[Table].[Column]']` and keeps the value. The warning
   escalates under strict mode and belongs to the `unresolvable-link`
   quarantine class, the same as the string path. With no page id map in the
   run (no Content entry ran first), an integer column that the GUID does not
   resolve warns as well.

The resolved value keeps the column's CLR type (`int` stays `int`, `bigint`
stays `long`).

**Compatibility.** A row document without `pageRefs`, which includes every
document written before 1.0.4-beta, still reads and resolves through the id
map. A document with `pageRefs` needs engine 1.0.4-beta or newer: an older
engine reads the key as a column missing on the target and logs a `WARNING`.

## Raise-only counters (`raiseOnlyColumns`)

Some tables hold counters that Dynamicweb itself advances, such as
`EcomNumbers.NumberCounter`: Dynamicweb mints the next order state, payment or
shipping id from it. A counter that lags its table makes Dynamicweb mint an id
that already exists and overwrite that row. On a blank database every counter
starts at 0 while a layer ships rows up to `OS14`, `PAY3` or `SHIP13`; on a
live host the counter is usually ahead of what the layer ships. Neither mode
fits: Replace would lower a live counter, Merge never fills a counter that is
already set.

`raiseOnlyColumns` names the numeric columns whose shipped value only ever
raises the target value.

**Engine floor: 1.0.7-beta.** An older engine does not know the field and
ignores it: under Replace it writes the shipped counter as is, which lowers a
live counter. A layer must raise its engine floor to 1.0.7-beta before it ships
the field. Use `mode: Merge` for `EcomNumbers`: the counter is still raised,
and the other columns of a live host are not overwritten.

```json
{
  "name": "EcomNumbers",
  "mode": "Merge",
  "providerType": "SqlTable",
  "table": "EcomNumbers",
  "raiseOnlyColumns": ["NumberCounter"]
}
```

For every listed column, in Replace and in Merge:

| Payload row vs target row | Column written as |
|---------------------------|-------------------|
| Key matches, shipped higher than target | the shipped value |
| Key matches, shipped lower than or equal to target | the target value (kept) |
| Key matches, target is NULL | the shipped value |
| Key matches, shipped is NULL | the target value (a NULL never clears or lowers it) |
| No target row | the shipped value (the row inserts as shipped) |

The other columns of the row follow the entry's mode as usual. The larger
value is decided twice: once in the engine against the target rows read at
the start of the entry (this drives the change check and the counts), and
again by SQL at write time. The MERGE and the merge-fill UPDATE write each
listed column as
`CASE WHEN shipped IS NULL OR (target IS NOT NULL AND target >= shipped) THEN target ELSE shipped END`,
so a counter the host raised during the deserialize (a checkout minting an id)
is not lowered either.

`replaceStrategy: truncate` deletes every row and re-inserts the payload. It
applies the rule against the rows it read before the delete, but it cannot
guard in SQL, so it is not safe on a host that is taking orders. Do not
combine it with a counter table; use Merge.

The rule is applied to the incoming row before the change check, so a row whose only
difference is a lower shipped counter counts as `skipped`, not `updated`. A
dry run reports the effective values. Each entry logs one info line (not a
WARNING), for example:

```
[EcomNumbers] raiseOnlyColumns NumberCounter: 3 raised, 12 kept (target higher or equal)
```

A row with no target row is counted separately. On a blank database, where
the wizard created only some of the counters, the line reads for example:

```
[EcomNumbers] raiseOnlyColumns NumberCounter: 4 raised, 0 kept (target higher or equal), 2 inserted as shipped (no target row)
```

Config-load validation (a violation is a config error naming the column):

- every listed column must exist on the table, the same strict check `nameColumn` gets;
- every listed column must have a numeric SQL type: `int`, `bigint`,
  `smallint`, `tinyint`, `decimal`, `numeric`, `float`, `real`, `money` or
  `smallmoney`;
- a key column cannot be listed: a primary key column, a `keyColumns` entry or
  the `nameColumn`. The key decides which target row a payload row matches;
- a table without a primary key must declare `keyColumns`. Without them rows
  can be matched by every column, the counter included, which would switch
  the rule off. A manifest that reaches the engine this way anyway logs a
  WARNING naming the column.

An empty list is the same as leaving the field out, and a table without the
field deserializes exactly as before. The field is predicate configuration: it
rides the manifest entry like `schemaSync` and is not written to `_meta.yml`.

## Schema sync

One predicate-level directive bridges table-shape differences between
source and target DBs:

```json
"schemaSync": "EcomGroupFields"
```

Currently `EcomGroupFields` is the only recognized value. It runs
`EcomGroupFieldSchemaSync` before the predicate's row writes, ensuring
the `EcomProductGroupField` definitions exist on target and the
corresponding custom columns are added to `[EcomGroups]` before any
row data flows in. Without this, a fresh target without matching field
definitions rejects the row writes with column-not-found errors.

The normal operational answer to schema differences is to align DW
NuGet versions between source and target. `schemaSync: EcomGroupFields`
is a targeted mitigation for the one DW-native case where the schema
depends on row data in a separate table.

For the broader "DW NuGet versions don't match" problem, see
[`troubleshooting.md`](troubleshooting.md#source-column-tc-not-present-on-target-schema--skipping).

## The directory-read contract

A deserialize reads every `*.yml` in `_sql/<Table>/` except `_meta.yml`. Three
rules govern what that means, and all three are contracts, not accidents.

**Order is ordinal by file name.** `StringComparer.Ordinal`, so uppercase
sorts before lowercase and the order is identical on every host. The read used
the culture-sensitive default comparer before, which made the order — and with
it which of two same-identity documents was applied last — a property of the
host's culture.

**The manifest entry's `files[]` is consulted.** A document sitting in the
directory that no manifest entry names is applied anyway (dropping it would
silently change what a composed layer writes) and reported:

```
WARNING: [EcomGroups] 2 document(s) in _sql/EcomGroups/ are not named by the manifest entry's files[] and are applied anyway: zz-brand-1.yml, zz-brand-2.yml.
```

The `WARNING` prefix rides the strict-mode escalator, so a strict run fails on
the drift rather than absorbing it. Re-serialize or re-compose so the manifest
names every document it ships.

**Same identity in one pass is merged later-layer-wins.** Two documents can
carry the same row identity (the same key values; `nameColumn` plays no part,
engine issue #38). The layered-composition case is a brand layer's
partial override row (`ownership: replace`, only some columns) next to a demo
layer's full row. They are merged into one row before anything is written:
every column of the later document overrides the earlier one, columns only the
earlier document carries are kept, and the later document's ownership header
applies. One row is written, not two, and the log names it:

```
  [EcomGroups] identity 'GROUP1' is carried by more than one document — merged later-layer-wins (3 column(s) from the later document).
```

Before this, both documents took the "not in the target snapshot" path and the
file that sorted last won outright, so on a blank target a partial document
could insert a row carrying only its own columns.

## See also

- [Configuration](configuration.md#sqltable-predicate-fields) — every field in one place
- [Runtime exclusions](runtime-exclusions.md) — the auto-excluded column list and credential handling
- [Link resolution](link-resolution.md) — how `resolveLinksInColumns` works end to end
- [Strict mode](strict-mode.md) — escalation of SQL-related warnings
