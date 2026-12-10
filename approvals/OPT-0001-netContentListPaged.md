# OPT-0001 — `netContentListPaged`: temp tables, one pass per base table, helper skipped when it cannot match

| | |
|---|---|
| Kind | `ProcedureRedirect` |
| Original | `dbo.netContentListPaged` (Optimizely CMS 12; verified on EPiServer.CMS 12.35 / EPiServer.Data 12.24.3) |
| Replacement | `dbo.netContentListPaged_optiperf_v2` — [`procedures/netContentListPaged_optiperf_v2.sql`](../procedures/netContentListPaged_optiperf_v2.sql). v1 ([`…_v1.sql`](../procedures/netContentListPaged_optiperf_v1.sql)) is kept as the simpler fallback. |
| Dependency hash | `GetListPropertiesOverThreshold` = `c90d5fbff326548d399b893c2a59f3b46c5a1917211f14d5bcfc891bbc06c292` (`dependencyHashes`) |
| Original body hash | `3855450fa017d20c43c6a3db378d7d8bee1f1a4d26d7322e60535986220173bf` (`ModuleHash`) |
| Applies to | CMS 12 |
| Status | Approved for bench and shadow-mode use; production pending a customer-database before/after |

## The problem

`netContentListPaged` is the CMS 12 multi-content load: every `GetChildren` / multi-item load of
more than a handful of pages goes through it in batches of up to 2,000 ids. It copies the batch
into a table variable, `@ContentItems`, and runs seven statements against it.

From compatibility level 150, SQL Server uses table variable deferred compilation: a table
variable is estimated from its row count at **first compile**, and that plan is cached. When the
first call after a compile, a failover, a statistics update or a plan eviction carries a few ids,
which is the usual case on a live site, every later 2,000-id batch reuses a plan built for a few
rows.

## Evidence

Logical reads for one 2,000-id batch, measured on a 20,000-page bench database
(SQL Server 2022, compat 160):

| Procedure | Plan compiled on a 2,000-id call | Plan compiled on a 1-id call |
|---|---:|---:|
| `netContentListPaged` (shipped) | 11,189 | **58,476** |
| `netContentListPaged_optiperf_v1` | 19,254 | **19,256** |

The 1-id compile reproduces, statement for statement, the plan measured through the CMS on Azure
SQL in [case study 001](../docs/case-studies/001-cms12-content-tree-listing.md) (property load
28.6k / 30.4k, language UPDATE 10,007, language load 10,139, status 6,007, base 4,007, access
4,007).

## The change (v2)

v2 builds on v1 and removes repeated work. Measured per 2,000-id batch it reads 19.7k pages
whichever call compiled first (shipped: 15.5k or 58.5k; v1: 23.5k).

- **Ids staged in `#ids`.** A statement that reads `@Ids` directly inherits the table-variable
  lottery; v1 still did that once.
- **`tblContent` is read once**, into `#items`, which carries every column the page-data result
  set returns. The shipped procedure seeks it for the language update, the language list, the
  page data and the properties.
- **`tblContentProperty` is read once**, into `#props`, filtered to the union of the two
  language predicates that consume it. Long strings at or above `@Threshold` are dropped at copy
  time, as the shipped output does.
- **`GetListPropertiesOverThreshold` is called only when `#props` holds a row its INSERT could
  select** (`ListIndex` set, `LongStringLength` over the threshold, language match or
  `BranchSpecificScope = 0`). With no such row the function returns nothing, so skipping it cannot
  change any result. The test is a superset of the function's predicate; a doubtful row calls the
  function exactly as before. Because this reasons about the function's body, the redirect is
  guarded by that body's hash (`dependencyHashes`; outcome `DependencyDrifted`).
- `#items` and `#props` are created with `CREATE TABLE` + `INSERT`, not `SELECT … INTO`
  (the latter cost 28.7k reads for the property copy against 8.5k).

Rejected: probing `tblContentProperty` directly with `EXISTS` (26.0k reads, one extra seek pass).

### v1 (for reference)

`@ContentItems` is replaced by a heap temp table, `#items`, for every statement that reads the
batch. Temp tables carry statistics and recompile automatically when their row count changes
materially, so the optimizer re-plans for a large batch without a `RECOMPILE` hint and without a
forced plan.

`@ContentItems` is still populated, after the early returns, because
`dbo.GetListPropertiesOverThreshold` takes a `ContentLanguageTable` and cannot take a temp table.
Its result is materialised into `#delayed`; the original evaluates it once inside a CTE, so the
evaluation count is unchanged.

## Equivalence (v2)

Bench corpus: the 7 cases below, identical, locally and on an Azure SQL S2 copy.

Enriched corpus (`optimizely-sqlbench-rich`, built by `tools/enrich-corpus.sql`): a second language
on every third item, 222 items with that language as master, `BranchSpecificScope` 0/1 rows, 2,099
list-property rows with nested scopes and long strings either side of each threshold, categories
and access entries. The helper returns 533 rows at thresholds 0, 50 and 255 and 178 at 1000.
**Thresholds {0, 50, 255, 1000} × language branches {1, 8, 99}: 12 of 12 identical.** A mutant that
kept only the helper's first row was caught at thresholds 255 and 1000; one that skipped the helper
failed on result-set count.

## Equivalence (v1 bench cases)

Every result set compared as a multiset, plus schema (names and types), result-set count and the
`ORDER BY` contract, against the shipped procedure (`tools/proc-bench.ps1 -Mode equivalence` in the
bench repository):

| Case | Result sets | Rows | Result |
|---|---:|---:|---|
| 2,000-id batch | 6 | 12,000 | identical |
| single id | 6 | 6 | identical |
| system pages (ids 1–10) | 6 | 47 | identical |
| missing id only (early return) | 2 | 0 | identical |
| live + missing ids | 6 | 17 | identical |
| duplicate ids | 6 | 18 | identical |
| empty input (early return) | 2 | 0 | identical |

The plain bench corpus has no list properties and one language; the enriched corpus above covers
both. A customer database should still be run before production approval.

## Residual cost and risk

- The replacement's best case is worse than the shipped procedure's best case (19.3k vs 11.2k
  reads). With accurate estimates the optimizer chooses 2,000 seeks for the work-status load
  (6,409 reads vs 78), and the copy that feeds the function costs 2,330. CPU per batch was within
  measurement noise across all four states (≈ 30–40 ms on the bench host).
- The benefit is in logical reads. On DTU-bound Azure SQL tiers reads drive duration (the case
  study's 7.2 s property load); on a host with ample CPU and memory the wall-time difference per
  batch is negligible.
- A CMS upgrade that changes the shipped body changes its hash, and the redirect withdraws itself:
  the shipped procedure runs. The replacement must then be re-derived and re-approved.
- v2 relies on `GetListPropertiesOverThreshold`'s predicate, so it is hash-guarded. If Optimizely
  changes that function, the redirect withdraws (`DependencyDrifted`) until v2 is re-derived.
- Reads are the metric of record: on Azure S2 the listing's SQL CPU rose from about 1.0–1.3 s to
  1.7–1.8 s while reads fell 9.7×.

## Rollback

Set `"enabled": false` on OPT-0001 in `config/approved-sql.json`, or `RewriteOptions.Enabled = false`.
The shipped procedure is never altered, so no database change is needed. Dropping
`netContentListPaged_optiperf_v2` also withdraws the redirect (`ReplacementProcedureMissing`).
