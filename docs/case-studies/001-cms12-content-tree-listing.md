# Case study 001 — Optimizely CMS 12 content-tree listing

**Question.** Optimizely CMS 12 emits a fixed set of SQL statements. When one of them is
slow, can a deployment-time artifact — an index, a database setting, a Query Store hint —
fix it without changing application code, and without forcing a plan?

**Short answer.** Not with a hint or a setting, and the reason is subtler than it first looks.
The expensive statements all run inside the stored procedure `dbo.netContentListPaged`, against
a table variable. SQL Server estimates a table variable from its row count at **first compile**
and caches that plan, so whichever call happens to compile it decides the cost of every 2,000-id
batch after it. Parameterization options do not touch that estimate. Every knob that does change
the plan is a hammer — `RECOMPILE`, `HASH JOIN`, `FORCE ORDER` — and each trades CPU and wall
time for fewer reads.

What does fix it is a **replacement procedure**, deployed alongside the shipped one and
selected at runtime by a redirect. It cuts the listing's logical reads 43 % through the live CMS,
with result sets verified identical. On an unconstrained host it also costs 18 % more SQL CPU, so
whether it is a net win depends on the customer's bottleneck. Indexes remain a small, safe win
that does not touch the estimate.

This case exists because the alternative is opinion. Every number below was measured with
Query Store against a real CMS 12 database.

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
0.6 s per page. Schema requirements and the seeding script are in the
[bench repository](https://github.com/spe-investigator/Optimizely.Performance.SQL.Bench)
(`tools/seed-bulk.sql`, `tools/fix-tree.sql`).

## Workload

A single request lists all 20,000 children under one parent
(`IContentLoader.GetChildren<PageData>`). CMS 12 batches the multi-content load in groups of
2,000; each batch is a set of statements that receive the batch as a table-valued parameter
(`@ContentItems dbo.ContentLanguageTable`). Ten batches per listing.

The CMS object cache serves a repeated listing with no SQL at all, so every measurement
restarts the application first and clears the plan cache.

## Baseline decomposition

Ten executions of each statement per listing, cold application cache, clean plan cache:

| Statement | Logical reads / exec | CPU (10 execs) | Duration (10 execs) |
|---|---:|---:|---:|
| Property load (`WITH DelayedScopes`) | **30,396** | 456 ms | 6,991 ms |
| Content-language load | 10,140 | 304 ms | 1,456 ms |
| `UPDATE @ContentItems SET LanguageID` | 10,007 | 164 ms | 2,188 ms |
| Property-scope insert (`INSERT INTO @DelayedScopes`) | 8,203 | 82 ms | 1,275 ms |
| Work-status load | 6,007 | 60 ms | 978 ms |
| Base-content load | 4,007 | 48 ms | 943 ms |
| Access load | 30 | 15 ms | 38 ms |
| Seed TVP insert | 2,329 | 51 ms | 646 ms |
| **Total** | **711,191** | **1,179 ms** | **14,515 ms** |

Wall time for the whole request: **16.9 s**.

The property-load plan estimates the table-valued parameter at **1 row** against 2,000
actual, and chooses nested loops around two table scans. That estimate is the root cause of
the read volume.

> **Correction from an earlier run.** An access-load figure of 4,007 reads appeared in early
> measurements. It was a stale cached plan: removing a Query Store hint does not evict the
> plan it produced. The harness reset now clears the procedure cache, and the clean baseline
> is 30 reads for that statement. Every figure in this document uses the clean baseline.

## Can parameterization options replace `RECOMPILE`?

`RECOMPILE` is a hammer, and the instinct to look for a gentler knob is right. The answer,
measured:

| Knob (Query Store hint) | Property-load reads / exec | Total reads | Verdict |
|---|---:|---:|---|
| `OPTIMIZE FOR UNKNOWN` | 30,396 | 711,191 | **null** |
| `USE HINT('DISABLE_PARAMETER_SNIFFING')` | 30,396 | 711,191 | **null** |
| `USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES')` | 30,396 | 711,191 | **null** |
| `USE HINT('ALLOW_BATCH_MODE')` | 30,396 | 711,191 | **null** |
| `USE HINT('DISABLE_OPTIMIZER_ROWGOAL')` | 30,396 | 711,191 | **null** |
| `PARAMETERIZATION SIMPLE` | — | — | **rejected by the engine** through Query Store hints |

Not one of them moves a single read on the dominant statement. That is not an accident of
this setting: parameter sniffing is about which *values* a cached plan was compiled for, and
none of these statements change shape with the values supplied (`@Threshold = 255` every
time). The problem is how many *rows* the TVP holds, and no parameterization option supplies
that information.

**Parameterization options are the wrong tool for this class.** Using them would have added
risk and changed nothing.

## Artifacts that do change the plan

| Artifact (Query Store hint) | Property-load reads | Total reads | CPU | Wall time | Verdict |
|---|---:|---:|---:|---:|---|
| `FORCE ORDER` | 30,396 | 690,459 (−3 %) | 1,451 ms (+23 %) | 20.0 s | partial, costs CPU |
| `HASH JOIN` | 9,883 (−67 %) | 316,489 (−55 %) | 2,003 ms (+70 %) | 27.0 s | works, costs more |
| `RECOMPILE` | 6,928 (−77 %) | 210,482 (−70 %) | 1,393 ms (+18 %) | 27.5 s | works, costs more |

The mechanism is visible in the plans:

| | Baseline plan | `RECOMPILE` plan |
|---|---|---|
| Statement estimate | 11 rows | **7,438 rows** |
| TVP scan estimate | 3 rows | **2,000 rows** |
| Join style | nested loops | hash joins |

Under recompilation the optimizer sees the populated parameter and plans for it. `HASH JOIN`
reaches a similar shape by forcing the join strategy — and pays for it everywhere, because
it applies to every join in the statement, not only the ones that need it.

**Measurement caveat.** Reads per execution are plan-determined and reproducible to the
row across every run. CPU and wall time on this shared Basic tier are not: among the six
null states, with *identical plans*, CPU ranged from 932 ms to 1,524 ms and wall time from
13.0 s to 20.7 s. Single-run CPU differences below roughly 30 % are therefore not
interpretable. The recompile and hash-join wall-time regressions are consistent across
repeated runs and are real; their exact CPU percentages are directional only.

## The one artifact with a positive trade

A narrow non-clustered index on `tblContentProperty (fkContentID, fkLanguageBranchID)` with
the selected columns included:

| Statement | Before | After |
|---|---:|---:|
| Property-scope insert | 8,203 | **6,202 (−24 %)** |
| Property load | 30,396 | **28,405 (−6.5 %)** |
| Total reads (clean-equivalent) | 711,191 | **671,268 (−5.6 %)** |

The estimate does not change, so the plan shape does not change — the win is a narrower
scan. It is small, it cannot regress the estimate, and it is upgrade-proof. A covering index
on the language table did nothing: the primary key already serves that path.

## Where the statement actually runs

The property-load statement is not emitted by the client. It is inside
`dbo.netContentListPaged`, together with the language, work-status and base-content loads.
The client sends `CommandType.StoredProcedure` with the procedure name; the SQL inside runs
server-side and is invisible to any client-side text rewrite.

That changes the delivery mechanism: the fix ships as a **replacement procedure**
(`netContentListPaged_optiperf_v1`), and the shim redirects the call
(`RewriteKind.ProcedureRedirect`). The shipped procedure is never altered.

## Root cause: the plan is compiled for the first call

Inside the procedure, the batch is copied into a table variable, `@ContentItems`, and seven
statements read it. From compatibility level 150, SQL Server uses *table variable deferred
compilation*: the table variable is estimated from its row count at first compile, and that
plan is cached. A table variable has no statistics and never triggers a recompile on its own,
so the cached plan keeps whatever row count it was compiled for.

Measured directly by calling the procedure the way the CMS does (one 2,000-id batch, five runs,
after clearing the plan cache and priming it with one call):

| Plan compiled on | Logical reads per 2,000-id batch |
|---|---:|
| a 2,000-id call | 11,189 |
| a 1-id call | **58,476** |

The 1-id compile reproduces, statement for statement, the plan measured through the CMS on
Azure SQL at the top of this study: property load 28.6k (30.4k on Azure), language UPDATE
10,007, language load 10,139, work status 6,007, base content 4,007, access 4,007. That was
also the "app versus isolated statement" gap an earlier draft of this study left open: the
isolated statement was compiled for 2,000 rows, the app's plan for a handful.

On a live site the first call after a compile, a failover, a statistics update or a plan eviction
is usually small — a page with three children — so the expensive plan is the likely steady state.
The bench site reached it naturally: its warm-up calls compiled the procedure for a few ids.

This also explains the hint results above. `RECOMPILE` worked because it re-estimates the table
variable on every execution; parameterization options do nothing because this is not a parameter
value.

## The fix: a replacement procedure

`netContentListPaged_optiperf_v1` keeps the signature, result sets, column names and types,
`ORDER BY` clauses and early returns of the shipped procedure. The only structural change is
that every statement reading the batch reads a heap temp table, `#items`, instead of the table
variable. Temp tables carry statistics and recompile automatically when their row count changes
materially, so the optimizer re-plans for a large batch without a hint and without a forced plan.

> **Environment change.** The Azure SQL lab used above was retired on 2026-11-30. The procedure
> was measured on a rebuilt bench: the same CMS 12.35 site, the same 20,000-page shape, on local
> SQL Server 2022 Developer at compatibility level 160 with Query Store and read-committed
> snapshot on. Logical reads carry across engines; CPU and wall time do not.

**Per batch**, priming the plan cache with each kind of first call:

| Procedure | Compiled on a 2,000-id call | Compiled on a 1-id call |
|---|---:|---:|
| Shipped `netContentListPaged` | 11,189 reads | 58,476 reads |
| `netContentListPaged_optiperf_v1` | 19,254 reads | 19,256 reads |

The replacement removes the dependence on compile order. Its best case is worse than the shipped
procedure's lucky best case: with accurate estimates the optimizer chooses 2,000 seeks for the
work-status load (6,409 reads against 78), and a copy that feeds
`GetListPropertiesOverThreshold`, which only accepts the table-variable type, costs 2,330. A
clustered index on `#items` was tried and rejected: it made the replacement sensitive to compile
order again (19,265 / 23,286).

**Equivalence.** Every result set was compared with the shipped procedure's — count, column names
and types, every row as a multiset, and the `ORDER BY` order — on seven inputs: the 2,000-id batch,
one id, the system pages, a missing id, live and missing ids together, duplicate ids and an empty
batch. All seven were identical.

**End to end through the CMS.** Each state: plan cache cleared, application restarted, a small
listing first (the start page's children), then the 20,000-child listing measured with Query
Store. Only the redirect's `enabled` flag differs between states. Baseline and redirect were
alternated twice.

| Whole listing, all statements | Baseline | Redirect | Change |
|---|---:|---:|---:|
| Logical reads | 799,395 / 799,402 | 457,406 / 457,403 | **−43 %** |
| SQL CPU | 453 / 460 ms | 536 / 558 ms | **+18 %** |
| SQL duration | 1,392 / 1,388 ms | 1,555 / 1,578 ms | +12 % |
| Request wall time | 3.53 / 3.06 s | 3.12 / 3.32 s | within noise |
| Calls redirected | 0 | 11 (warm-up + 10 batches) | |

The redirect worked: all eleven calls went to the replacement, Query Store shows the replacement's
statements and none of the shipped procedure's, and the listing returned all 20,000 children.

**The extra CPU is plan shape, not recompilation.** The replacement's statements compile about
twice per listing (once for the small warm-up, once when the batch grows to 2,000), not once per
batch. With accurate estimates the optimizer chose hash joins and sorts that read far fewer pages
but use more CPU: the language load went from 101,402 reads and 34 ms of CPU to 1,620 reads and
72 ms. The optimizer prices a page read as if it might be physical. On this host everything is in
memory, so reads are nearly free and CPU decides. On a DTU-bound Azure tier the opposite holds:
there the same property load spent 7.2 s.

Statistics maintenance is worth keeping on its own: a full `UPDATE STATISTICS` after a bulk load
cut the property-scope insert 24 % and the listing total 5.6 %.

## The second statement: the child list

A quarter of the redirected listing's reads came from a statement OPT-0001 never touched: the child
list, a SQL batch embedded in `EPiServer.dll` that returns the parent's child ids in display order.
It has the same disease through ordinary parameter sniffing. Its plans are compiled for whichever
parent is listed first, so after a small folder a 20,000-child listing reads 120,219 pages against
1,565 when compiled for itself.

OPT-0002 rewrites it as a hybrid. Folders above the shipped SQL's own "large folder" boundary of
10,000 children read a temp table of their children; smaller folders run the shipped SQL verbatim.
The 20,000-child call drops to **3,382 reads and 26.6 ms (from 41.8 ms)**. All 275 equivalence
cases were identical (7 parents × 9 child-order rules × 5 language inputs, exact row order), the
harness caught both defects planted to test it, and the CMS returned the same 20,000-id order with
and without the rewrite.

An always-on version was measured and rejected: creating a temp table on every call made small
folders 7× more expensive in reads, and for 100–3,000 children it read more than the shipped plan.

Both rewrites together, through the CMS:

| Whole listing | Baseline | OPT-0001 + OPT-0002 | Change |
|---|---:|---:|---:|
| Logical reads | 799,592 / 799,717 | 247,641 / 247,644 | **−69 %** |
| SQL CPU | 722 / 557 ms | 841 / 970 ms | +35 % |
| Request wall time | 3.85 / 3.46 s | 4.08 / 4.01 s | slightly worse |

## Final versions: v2 and the tiered child list

Two further rounds followed the finding above, steered by the production risk profile: servers
usually have CPU to spare and run out only when logical reads explode, and what explodes them is
*which ids arrive first*. Reads are the metric of record from here on.

**OPT-0001 v2** stages the ids in a temp table, reads `tblContent` and `tblContentProperty` once
each, and calls `GetListPropertiesOverThreshold` only when a row exists that it could select.
Per 2,000-id batch: 19.7k reads whichever call compiled first (shipped 15.5k or 58.5k). The
helper's body hash is now part of the redirect's guard.

**OPT-0002** is now three copies of Optimizely's SQL chosen by child count: up to 250 children with
`OPTIMIZE FOR (@ParentID = 0)` (the product owner approved this estimate hint), 251–10,000
verbatim, above 10,000 compiled on first use via an empty temp table. A 12-child folder after a large
folder fell from 1,950 reads to 84; a 20,000-child folder after a small one from 120,215 to about
1,800.

| Whole listing, 20,000 children | Shipped | Rewrites | Change |
|---|---:|---:|---:|
| Local SQL Server 2022 | 807k reads | 104k | **−87 % (7.8×)** |
| Azure SQL S2 | 837k reads | 87k | **−90 % (9.7×)** |

The CMS returned the identical id order in all four runs on each host. SQL CPU on S2 rose from about
1.0–1.3 s to 1.7–1.8 s. Equivalence also held on an enriched copy of the database (second language,
list properties above every threshold, scope variety, categories, access): 12 of 12 threshold ×
language combinations for OPT-0001 and 320 of 320 for OPT-0002, with planted defects caught. Full
numbers: [`docs/measurements.md`](../measurements.md).

## Reads are not time on an in-memory host

Every large read reduction above was bought with CPU. With accurate row counts the optimizer prefers
hash joins, scans and parallelism, which touch far fewer pages and cost more CPU than thousands of
seeks into pages that are already in memory. The child-list sweep makes it concrete: below roughly
5,000–10,000 children the "bad" seek plan is *faster* than the low-read scan plan on this host
(500 children: 1.1 ms against 5.5 ms), even though it reads more than twice as many pages.

The Azure Basic measurements at the top of this study point the other way: the same listing took
13–18 s there, with the property load alone spending 7.2 s. Where memory or I/O is constrained, page
reads become physical reads and throttled I/O, and a 3–4× read reduction should become real time.
That has not been measured yet. Until it is, the read reductions in this study are proven and the
speed-ups are not.

## The objective-function trap

Reads are the most stable metric across runs, which is why they lead every table. They are
not the goal. `RECOMPILE` cuts reads 70 % and makes the listing 63 % slower; `HASH JOIN`
cuts them 55 % and makes it 60 % slower. A pack that selected artifacts by read count would
have shipped the worst changes in the matrix.

Artifact selection must declare its objective per statement — wall time for interactive
paths, reads only when I/O is the proven bottleneck — and repeat CPU and wall-time runs
before concluding anything at the 10–20 % level.

## What this means for the product

1. **Parameterization options are not the answer to a TVP cardinality problem.** Tested and
   null. This is worth stating publicly, because it is the intuitive first suggestion and it
   wastes a customer's change window.
2. **No non-hammer setting or hint fixes this class; a replacement procedure does.** It is
   delivered without touching application code or the shipped procedure, selected by a redirect
   that withdraws itself if a CMS upgrade changes the shipped body, and rolled back by flipping
   one flag. It takes the cost of a 2,000-id batch from a compile-order lottery (11k–58k reads)
   to a constant 19k.
3. **Fewer reads is not automatically faster.** Through the CMS the replacement cut reads 43 %
   and added 18 % SQL CPU on an unconstrained host. On I/O- or DTU-bound tiers that should be a
   clear win; on CPU-bound hosts it may be a small loss. That is the decision the
   customer-database before/after exists to make.
4. **Indexes remain the safest first artifact.** They delivered a real 24 % cut on one
   statement with no estimate risk.
5. **The license's risk disclosure should be paired with a required before/after.** These
   numbers exist only because the workload was measured on the customer's schema. Selling
   "we will improve your queries" without that measurement is selling a guess.

## Reproduce

See the [bench repository](https://github.com/spe-investigator/Optimizely.Performance.SQL.Bench):

```
tools/seed-bulk.sql              set-based 20k-page seed
tools/matrix.ps1                 artifact states with cold-cache, clean-plan-cache protocol
tools/matrix-analyze.ps1         statement x state pivot
tools/hint-validity.sql          proves each hint is accepted by the engine
tools/proc-bench.ps1             procedure equivalence, compile-order and per-statement breakdown
tools/e2e-redirect.ps1           baseline vs redirect through the live CMS
docs/harness.md                  protocol and traps
docs/parameterization-results.md full parameterization matrix
docs/procedure-redirect.md       the replacement procedure, measured
```

The replacement procedure and its approval record are in the product repository:
`procedures/netContentListPaged_optiperf_v1.sql` and `approvals/OPT-0001-netContentListPaged.md`.

## Limitations

- One workload (child listing) and one CMS version. Other statement families may respond
  differently.
- Synthetic content: realistic shape, not a real customer's tree. The plain corpus has one language
  and no list properties; an enriched copy covers both, but a customer database is still the final
  check.
- Two environments: the hint matrix on Azure SQL Basic, the replacement procedure on local SQL
  Server 2022 after the Azure lab was retired. Logical reads compare across them; CPU and wall
  time do not, and the replacement's CPU trade has not been measured on an Azure tier.
- Front-end routing is license-gated, so the workload is driven through the CMS data-access
  APIs rather than HTTP. The statements are the platform's own.
- 20,000 pages is a small-to-medium tree; DXP sites can be an order of magnitude larger,
  where read volume matters more than it does here.
