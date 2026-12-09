# OPT-0001 — `netContentListPaged`: batch in a temp table, not a table variable

| | |
|---|---|
| Kind | `ProcedureRedirect` |
| Original | `dbo.netContentListPaged` (Optimizely CMS 12; verified on EPiServer.CMS 12.35 / EPiServer.Data 12.24.3) |
| Replacement | `dbo.netContentListPaged_optiperf_v1` — [`procedures/netContentListPaged_optiperf_v1.sql`](../procedures/netContentListPaged_optiperf_v1.sql) |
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

## The change

`@ContentItems` is replaced by a heap temp table, `#items`, for every statement that reads the
batch. Temp tables carry statistics and recompile automatically when their row count changes
materially, so the optimizer re-plans for a large batch without a `RECOMPILE` hint and without a
forced plan.

`@ContentItems` is still populated, after the early returns, because
`dbo.GetListPropertiesOverThreshold` takes a `ContentLanguageTable` and cannot take a temp table.
Its result is materialised into `#delayed`; the original evaluates it once inside a CTE, so the
evaluation count is unchanged.

## Equivalence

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

Not covered by the bench data: list properties above the long-string threshold (the
`#delayed` join has no rows to match) and multiple enabled languages. Both must be exercised on a
customer database before production approval.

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
- `dbo.GetListPropertiesOverThreshold` is called unchanged and is **not** hash-guarded. Its contract
  (a `ContentLanguageTable` in, `(ContentID, ScopeName)` out) is all the replacement relies on.

## Rollback

Set `"enabled": false` on OPT-0001 in `config/approved-sql.json`, or `RewriteOptions.Enabled = false`.
The shipped procedure is never altered, so no database change is needed. Dropping
`netContentListPaged_optiperf_v1` also withdraws the redirect (`ReplacementProcedureMissing`).
