# Case study 001 — Optimizely CMS 12 content-tree listing

**Question.** Optimizely CMS 12 emits a fixed set of SQL statements. When one of them is
slow, can a deployment-time artifact — an index, a database setting, a Query Store hint —
fix it without changing application code, and without forcing a plan?

**Short answer.** For this statement family, no. The root cause is a table-valued
parameter's cardinality. Parameterization options do not change it, because they govern how
*parameter values* are estimated and a TVP has no statistics to estimate from. Every knob
that does change the plan is a hammer — `RECOMPILE`, `HASH JOIN`, `FORCE ORDER` — and each
trades CPU and wall time for fewer reads. The durable fix is a rewrite. Indexes remain a
small, safe win that does not touch the estimate.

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

That changes the delivery mechanism, not the target: the rewrite ships as a **replacement
procedure** (`netContentListPaged_optiperf_v1`) carrying the rewritten body, and the shim
redirects the call (`RewriteKind.ProcedureRedirect`). The prototype numbers below remain the
performance target for that body.

## Prototype: the rewrite

The sections above measure hints. This is the residual class: a rewrite that removes the
table-valued parameter from the outer statement.

Mechanism: create `#items` from the TVP with a primary key, precompute the delayed scopes
into `#delayed`, and run the same SELECT against the temp tables. The optimizer plans against
statistics that reflect the actual batch instead of a TVP it cannot see.

| Variant (2,000-row batch) | Reads / batch | Compile elapsed / execution | Wall / batch |
|---|---:|---:|---:|
| App, reused plan (outer 28,383 + TVF 6,191) | **~34,600** | 0 | — |
| Original text, fresh compile in isolation | 6,644 | 0 | 858 ms |
| Original + `RECOMPILE` | 6,644 | 345 ms | 1,099 ms |
| **Rewrite (temp table + statistics)** | **6,627** | **0** | **942 ms** |

The rewrite matches the best available plan and pays no per-call compilation. It is the only
variant that is both correct and cheap, and the only one that does not depend on the
optimizer seeing a TVP it cannot estimate.

**What is not explained yet.** The app's outer statement produces 28,383 reads while the same
statement executed in isolation produces the good plan (6,644 for the whole batch). The app's
plan estimates the TVP at one row; the isolated plan estimates it at 2,000. The difference is
not statistics (a full refresh moved the total only 5.6 %), not `@Threshold` (255 in every
plan), and not the SET options tested. Candidates are how Optimizely binds the TVP and plan
reuse across batches. The rewrite sidesteps the question rather than answering it — acceptable
for a fix, but it should be stated plainly rather than presented as a solved root cause.

Statistics maintenance is worth keeping on its own: a full `UPDATE STATISTICS` after a bulk
load cut the property-scope insert 24 % and the listing total 5.6 %.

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
2. **No non-hammer deployment artifact fixes this class.** The knobs that work are plan
   hammers with a worse trade. The measured fix is the rewrite: 6,627 reads per batch against
   a 28,383-read baseline, with no compile on every call. It removes the TVP from the outer
   statement and lets the optimizer plan against statistics that reflect the real batch. The
   `RECOMPILE` plan — 6,644-6,928 reads per execution — is what the rewrite reproduces without
   the compile tax.
3. **Indexes remain the safest first artifact.** They delivered a real 24 % cut on one
   statement with no estimate risk.
4. **The license's risk disclosure should be paired with a required before/after.** These
   numbers exist only because the workload was measured on the customer's schema. Selling
   "we will improve your queries" without that measurement is selling a guess.

## Reproduce

See the [bench repository](https://github.com/spe-investigator/Optimizely.Performance.SQL.Bench):

```
tools/seed-bulk.sql              set-based 20k-page seed
tools/matrix.ps1                 artifact states with cold-cache, clean-plan-cache protocol
tools/matrix-analyze.ps1         statement x state pivot
tools/hint-validity.sql          proves each hint is accepted by the engine
docs/harness.md                  protocol and traps
docs/parameterization-results.md full parameterization matrix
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
