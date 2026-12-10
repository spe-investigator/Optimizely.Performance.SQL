# Measurements — OPT-0001 v2 and OPT-0002 (tiered)

Recorded 2026-12-09. Metric of record: **logical reads** (the bottleneck on production hosts;
CPU is plentiful). CPU and duration are noted for completeness only.

Bench: Optimizely CMS 12.35, 31,893 content items, a 20,000-child folder ("Bulk").
Hosts: local SQL Server 2022 (compat 160) and Azure SQL S2 (compat 160, temporary, deleted after the run).

## Whole listing through the CMS (20,000 children, Query Store)

| Host | Shipped reads | With rewrites | Reduction | Listing order |
|---|---:|---:|---:|---|
| Local | 807,483 / 807,539 | 103,699 / 103,717 | **−87% (7.8×)** | identical, 4/4 runs |
| Azure S2 | 837,348 / 837,361 | 86,567 / 86,581 | **−90% (9.7×)** | identical, 4/4 runs |

Earlier (v1 + two-tier OPT-0002): 799,592 → 247,641 (−69%).
CPU (Azure S2): 1,026–1,281 ms → 1,727–1,805 ms.

## OPT-0001 netContentListPaged (2,000-id batch)

| Procedure | Large compiled first | Small compiled first |
|---|---:|---:|
| Shipped | 15,467 | **58,476** |
| v1 (temp table) | 23,531 | 23,537 |
| **v2** | **19,673** | **19,676** |

v2: ids staged into `#ids`, so no statement reads the table variable; `tblContent` read
once (`#items`); `tblContentProperty` read once (`#props`); `GetListPropertiesOverThreshold`
called only when `#props` holds a candidate row (guarded by the function's body hash,
`dependencyHashes`). Equivalence: 7/7 cases, local and Azure.

Rejected along the way (reads per batch):
- `SELECT … INTO #props`: copy alone 28.7k reads vs 8.5k with `CREATE TABLE` + `INSERT`.
- Direct property read + `EXISTS` probe on `tblContentProperty` (v2b): 26.0k.

## OPT-0002 netContentChildrenReferences, per call

| Case | Shipped | OPT-0002 |
|---|---:|---:|
| 20,000 children, plan from a small folder | **120,215** | ~1,800 |
| 20,000 children, plan from itself | 1,561 | ~1,800 |
| 12 children, plan from a large folder | **1,950** | 84 |
| 12 children, plan from itself | 80 | 82 |
| 500 children | 1,422 | 1,428 |

Tiers: ≤250 children `OPTIMIZE FOR (@ParentID = 0)`; ≤10,000 verbatim; >10,000 deferred
compile via an empty temp table. Equivalence 500/500 (12 folders × 9 rules × 5 languages, minus
inapplicable), also 320/320 on Azure. Planted defects caught in every tier.

Rejected: `OPTIMIZE FOR UNKNOWN` on the small tier (1,951 reads, density skewed by large
folders); verbatim large tier (compiled with the batch → 120k again); `#children` temp table for
the large tier (2,060–3,500 reads).

## Enriched-corpus equivalence (OPT-0001 v2, OPT-0002)

Database `optimizely-sqlbench-rich` = the bench database plus `tools/enrich-corpus.sql` (bench
repo): 666 Swedish versions, 222 items with Swedish as master, 2,099 list-property rows (nested
scopes, long strings either side of each threshold), 1,599 `BranchSpecificScope` rows, 750
categories, 1,003 access entries.

- `GetListPropertiesOverThreshold` returns 533 rows at thresholds 0, 50, 255 and 178 at 1000, so
  the helper path runs.
- OPT-0001 v2 vs shipped: thresholds {0, 50, 255, 1000} × language branches {1, 8, 99}:
  **12/12 identical**.
- Mutants caught: helper keeps only its first row (fails at 255 and 1000); helper skipped
  (result-set count differs).
- OPT-0002 on the same database: 320/320 identical.
