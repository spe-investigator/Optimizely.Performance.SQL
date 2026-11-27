# Case study 001 — Optimizely CMS 12 content-tree listing

**Question.** Optimizely CMS 12 emits a fixed set of SQL statements. When one of them is
slow, can a deployment-time artifact — an index, a database setting, a Query Store hint —
fix it without changing application code, and without forcing a plan?

**Short answer.** Sometimes, and the only way to know is to measure on the customer's own
database. This case shows a statement family where a hint produces a 72 % reduction in
logical reads and still makes the listing *slower*, because the cheaper plan is CPU-dearer
and is compiled on every execution.

---

## Environment

| | |
|---|---|
| CMS | Optimizely CMS 12.35 on .NET 8 |
| Database | Azure SQL, Basic tier |
| Compatibility level | 170 |
| Collation | `SQL_Latin1_General_CP1_CI_AS` |
| Read-committed snapshot | on |
| Query Store | `READ_WRITE`, `AUTO` capture |
| Database-scoped configuration | `LEGACY_CARDINALITY_ESTIMATION = OFF`, scalar UDF inlining on, interleaved TVF on, batch mode on rowstore on |

`SELECT @@VERSION` reports `Microsoft SQL Azure (RTM) - 12.0.2000.8` for every Azure SQL
database. It carries no information about optimizer behaviour. Gate on
`compatibility_level`.

## Dataset

| Table | Rows |
|---|---|
| `tblContent` | 20,000 (one parent with 20,000 children) |
| `tblContentLanguage` | 20,000 |
| `tblContentProperty` | 60,000 (three properties per page) |
| `tblTree` (closure) | 80,000 (four ancestor rows per page) |
| `tblWorkContent` | 20,000 |

The tree was seeded set-based in SQL, not through the CMS API, because the API costs about
0.6 s per page. The schema requirements and the seeding script are in the
[bench repository](https://github.com/spe-investigator/Optimizely.Performance.SQL.Bench)
(`tools/seed-bulk.sql`, `tools/fix-tree.sql`).

## Workload

A single request lists all 20,000 children under one parent
(`IContentLoader.GetChildren<PageData>`). CMS 12 batches the multi-content load in groups of
2,000; each batch is a set of statements that receive the batch as a table-valued parameter
(`@ContentItems dbo.ContentLanguageTable`). Ten batches per listing.

The CMS object cache serves a repeated listing with no SQL at all, so every measurement
restarts the application first.

## Baseline decomposition

Ten executions of each statement per listing:

| Statement | Logical reads / exec | CPU (10 execs) | Duration (10 execs) |
|---|---:|---:|---:|
| Property load (`WITH DelayedScopes`) | **30,396** | 490 ms | 7,182 ms |
| Content-language load | 10,140 | 81 ms | 1,042 ms |
| `UPDATE @ContentItems SET LanguageID` | 10,007 | 172 ms | 2,833 ms |
| Property-scope insert (`INSERT INTO @DelayedScopes`) | 8,203 | 94 ms | 1,332 ms |
| Work-status load | 6,007 | 70 ms | 1,179 ms |
| Base-content load | 4,007 | 62 ms | 933 ms |
| Access load | 4,007 | 30 ms | 489 ms |
| Seed TVP insert | 2,329 | 46 ms | 645 ms |
| **Total** | **750,961** | **1,044 ms** | **15,635 ms** |

Wall time for the whole request: **18.0 s**, cold application cache.

The property-load plan estimates the table-valued parameter at **1 row** against 2,000
actual, and chooses nested loops around two table scans. That estimate is the root cause of
the read volume.

## Artifact matrix

Each state: reset to baseline (drop harness indexes, clear hints), apply one artifact,
restart the application, snapshot Query Store, run one listing, snapshot again. Every
statement executed exactly 10 times, so the per-execution numbers are like-for-like.

### Logical reads per execution

| Statement | Baseline | + covering index (properties) | + covering index (language) | + `RECOMPILE` hint | + `ALLOW_BATCH_MODE` | + `DISABLE_OPTIMIZER_ROWGOAL` |
|---|---:|---:|---:|---:|---:|---:|
| Property load | 30,396 | 28,405 | 30,396 | **6,928** | 30,396 | 30,396 |
| Property-scope insert | 8,203 | **6,202** | 8,203 | 8,873 | 8,203 | 8,203 |
| Content-language load | 10,140 | 10,140 | 10,128 | **162** | 10,140 | 10,140 |
| `UPDATE @ContentItems` | 10,007 | 10,007 | 10,007 | **2,163** | 10,007 | 10,007 |
| Work-status load | 6,007 | 6,007 | 6,007 | **378** | 6,007 | 6,007 |
| Base-content load | 4,007 | 4,007 | 4,007 | **207** | 4,007 | 4,007 |
| Access load | 4,007 | 4,007 | 4,007 | **9** | **30** | **30** |
| Seed TVP insert | 2,329 | 2,329 | 2,329 | 2,329 | 2,329 | 2,329 |
| **Total** | **750,961** | **711,038** | **750,839** | **210,484** | **711,191** | **711,191** |

### CPU, milliseconds (10 executions)

| Statement | Baseline | + index (properties) | + `RECOMPILE` | + `ALLOW_BATCH_MODE` | + `DISABLE_OPTIMIZER_ROWGOAL` |
|---|---:|---:|---:|---:|---:|
| Property load | 490 | 542 | 598 | 442 | 437 |
| Property-scope insert | 94 | 54 | 108 | 83 | 90 |
| Content-language load | 81 | 104 | 211 | 75 | 71 |
| `UPDATE @ContentItems` | 172 | 149 | 212 | 150 | 152 |
| Work-status load | 70 | 62 | 125 | 57 | 61 |
| Base-content load | 62 | 53 | 109 | 45 | 52 |
| Access load | 30 | 31 | 102 | 12 | 12 |
| Seed TVP insert | 46 | 43 | 51 | 42 | 43 |
| **Total** | **1,044** | **1,039** | **1,517** | **905** | **916** |

### Wall time for one listing (cold application cache)

| State | Seconds |
|---|---:|
| Baseline | 18.0 |
| Covering index (properties) | 16.3 |
| Covering index (language) | 17.2 |
| `RECOMPILE` | **29.1** |
| `ALLOW_BATCH_MODE` | 12.9 |
| `DISABLE_OPTIMIZER_ROWGOAL` | 12.9 |

### Reverse-order validation

Wall time is the noisiest number here: the states ran in sequence, so later states met a
warmer buffer pool. Re-running the two states that matter in the opposite order:

| Order | State | Wall time |
|---|---|---:|
| 1 (cold) | `RECOMPILE` | **29.5 s** |
| 2 (warm) | Baseline | **15.4 s** |

The artifact effect (~11-14 s) is much larger than the cache effect (~2.6 s), and
per-statement CPU is cache-independent. One flaw the validation exposed: removing a Query
Store hint does not evict the plan it produced, so the warm baseline inherited a better
access-load plan (30 reads per execution instead of 4,007). That makes the baseline look
*better* than a clean baseline, which strengthens the conclusion rather than weakening it.
The harness's reset now also runs `ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE`.

## What each artifact did

**Covering index on the property table.** A narrow non-clustered index on
`(fkContentID, fkLanguageBranchID)` with the selected property columns included. The
property-scope insert fell 24 % and the dominant property load 6.5 %; total reads fell 5 %.
The estimate did not change, so the plan shape did not change — the win is a narrower scan.
Real, reproducible, and small.

**Covering index on the language table.** No meaningful effect. The primary key already
serves the access path, and the estimate is the binding constraint, not the row width.

**`RECOMPILE` (Query Store hint).** This is the only artifact that changed the *estimate*.
Under recompilation the optimizer sees the populated parameter and plans for it:

| | Baseline plan | `RECOMPILE` plan |
|---|---|---|
| Statement estimate | 11 rows | **7,438 rows** |
| TVP scan estimate | 3 rows | **2,000 rows** |
| Join style | nested loops | hash joins |
| Reads / exec (property load) | 30,396 | **6,928** |
| CPU / exec (property load) | 49 ms | **60 ms** |

Total reads fall 72 %. Total CPU rises 45 %. Wall time rises from 18.0 s to 29.1 s: the
cheaper I/O plan is CPU-dearer, and every execution pays compilation.

**`ALLOW_BATCH_MODE` and `DISABLE_OPTIMIZER_ROWGOAL`.** Both changed exactly one statement,
the access load, from 4,007 reads per execution to 30 (a scan replaced by a seek), and cut
total CPU 13 %. They did not touch the TVP estimate on the dominant statement. That two
different hints produced the same plan is itself a finding: the statement was one nudge away
from a much better plan.

## The objective-function trap

Reads are the most stable metric across runs, which is why they are reported first. They are
not the goal. `RECOMPILE` is the clearest example in this case: a 72 % read reduction that
costs 45 % more CPU and 61 % more wall time. A pack that selected artifacts by read count
would have shipped the worst change in the matrix.

The deployment model must therefore declare its objective per statement — wall time and CPU
for interactive paths, reads only when I/O is the proven bottleneck — and measure all three.

## What this means for the product

1. **Deployment artifacts can express the fix for a table-valued-parameter statement.**
   `RECOMPILE` is a Query Store hint; no code changes, reversible with
   `sp_query_store_clear_hints`. This was the central open question and the answer is yes.
2. **But the fix has a price, and on this workload the price is too high.** The durable
   version is a rewrite that copies the parameter set into a temp table with statistics and
   inlines the table-valued function. That reaches the same hash-join plan without
   recompiling on every execution. It is exactly the residual class the runtime rewrite
   product should own.
3. **Indexes remain the safest first artifact.** They cannot regress the estimate, they are
   upgrade-proof, and in this case they delivered a real 24 % cut on one statement.
4. **The license's risk disclosure should be paired with a required before/after.** These
   numbers exist only because the workload was measured on the customer's schema. Selling
   "we will improve your queries" without that measurement is selling a guess.

## Reproduce

See the [bench repository](https://github.com/spe-investigator/Optimizely.Performance.SQL.Bench):

```
tools/seed-bulk.sql          set-based 20k-page seed
tools/matrix.ps1             artifact states with cold-cache protocol
tools/matrix-analyze.ps1     statement x state pivot
docs/harness.md              protocol and traps
```

## Limitations

- One workload (child listing) and one CMS version. Other statement families may respond
  differently.
- Synthetic content: realistic shape, not a real customer's tree.
- Azure SQL Basic tier; higher tiers change the I/O/CPU balance.
- Front-end routing is license-gated, so the workload is driven through the CMS data-access
  APIs rather than HTTP. The statements are the platform's own.
- 20,000 pages is a small-to-medium tree; DXP sites can be an order of magnitude larger,
  where read volume matters more than it does here.
