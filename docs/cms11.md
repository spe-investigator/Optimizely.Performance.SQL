# CMS 11: why it is not supported, and what the options are

Status: **not supported.** Checked 2026-12-09 against a local CMS 11 site and database
(`counter-harness-v11`, .NET Framework 4.8, EPiServer.Data / EPiServer 11).

## What was checked

1. **The diagnostic listener the CMS 12 adapter relies on does not exist on .NET Framework.**
   A net48 console app subscribed to `DiagnosticListener.AllListeners`, opened a
   `System.Data.SqlClient.SqlConnection` and ran a text command and a stored procedure.
   The only listener announced was `System.Net.Http.Desktop`; no `SqlClientDiagnosticListener`
   appeared and no events fired. (The `SqlClientDiagnosticListener` exists in
   `Microsoft.Data.SqlClient` and in the .NET Core `System.Data.SqlClient`, not in the
   Framework's `System.Data.dll`.)
2. **A wrapping `DbProviderFactory` does work mechanically, but CMS 11 will not use it.**
   A factory built from the shim's own ADO decorators, registered under a custom invariant name
   in `<system.data><DbProviderFactories>`, rewrote `SELECT 41` to `SELECT 42` on net48 with the
   original text restored afterwards, and ignored an entry whose `appliesTo` excluded V11.
   Overriding the built-in `System.Data.SqlClient` invariant name did not take effect.
   More importantly, the metadata of `EPiServer.Data.dll` and `EPiServer.dll` shows calls to
   `SqlClientFactory.Instance` and `SqlCommand::.ctor`/`set_Connection` directly. The CMS
   creates concrete `SqlCommand`s, so there is no factory seam to substitute, and a wrapper
   connection is not a `SqlConnection` (the probe also showed `SqlDataAdapter` rejecting a
   wrapped command with `InvalidCastException`).
3. **The database side differs too.** The CMS 11 `netContentListPaged` hashes to
   `dbfb945a…`, not the `3855450f…` OPT-0001 was written against, and the CMS 11 database has no
   `GetListPropertiesOverThreshold`. The hash guard would withdraw the redirect on CMS 11, which is
   the intended safe behaviour, but it also means CMS 11 needs its own derived replacements,
   measured on a CMS 11 corpus. None exist.

## Options that remain

| Route | What it needs | Cost / risk |
|---|---|---|
| Replace the shipped procedure body in place (an installer that `ALTER`s `netContentListPaged` on CMS 11) | CMS 11 replacements, equivalence testing, a restore path | Works for stored procedures only; every CMS upgrade silently reverts it; the original is destroyed rather than redirected |
| Server-side Query Store hints (`sys.sp_query_store_set_hints`, SQL Server 2022 / Azure SQL) | A hint per query id; no client change at all | Hints only, not rewrites; needs SQL Server 2022 or Azure SQL; query ids are per database |
| Runtime method patching of `SqlCommand` (MonoMod/Harmony style) | A patching dependency in a hosted web app | Fragile across Framework servicing; a real support burden |
| A shim built into the CMS data-access layer | Optimizely cooperation | Out of our hands |

None of these is cheap, and none is justified until profiling shows which CMS 11 statements
actually cost reads on real sites. Recommendation: leave CMS 11 out of scope for 0.x, and revisit
if a CMS 11 customer database shows a plan-lottery hot spot comparable to the two on CMS 12.

## Repeating the checks

The probes are in the bench repository under `tools/cms11/`: `diag-probe` (item 1) and
`mdump` (the metadata scan in item 2).
