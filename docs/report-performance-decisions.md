# Heavy Summary reports: what shipped, what is decided, what is open

Subject: a Summary report that groups or aggregates a computed field (Formula, Lookup, Summary) runs through `InMemorySummarizer`
(Application/Reports). It reads the table in batches of 500 rows and projects every batch. On UAT the report "Activity By Rep Per Hour (CC)"
(tenant database Powerbase_17) never finished loading: the loop projected every computed field of the table although the report needed
a few, and every batch paid a long list of small SQL and Redis lookups.

This file separates what the code now does from what is a decision for the team.

## 1. What the code does now

| Change | Where | Effect |
|---|---|---|
| Fields pruned from the report definition | `ReportFieldPruning`, `InMemorySummarizer` | A batch reads, projects and evaluates only the fields the report names (group-by, series, aggregations, filter) plus what its formulas read. Nothing is tied to a table or field name; when a formula's reads cannot be listed, every field is used, as before. |
| `IFormulaProjector.ProjectAsync` | `FormulaProjector`, `FormulaUserDirectory` | The app's public id, its variables (when a formula names one) and the directory entries of the users the formulas read are loaded first, awaited, then the synchronous evaluation runs on what is in memory. The app public id is also kept for the projector's lifetime, so a run asks once, not once per batch. Variables are never kept (a pipeline can change them mid-scope). |
| Version bump without waiting | `SqlCacheVersionStore.Bump`, `ITenantConnectionResolver.TryResolveCached` | A bump takes the connection string from the resolver's memory (every request has just read the shared versions through it). Only a bump with nothing resolved yet waits for the control database. |
| Read the next batch while processing this one | `InMemorySummarizer.ProcessRangeAsync` | The loop pays for the slower of "read" and "project + group", not their sum. At most two batches are in memory. A failure or cancel stops the read in flight. |
| Automatic number of workers (off) | `Reports:Summary:ParallelWorkers` = 0, `SummaryResourceMonitor`, `HeavyReadGovernor.LastLoad` | The run starts with up to `MaxAutoWorkers` (8) workers over id ranges and, before each range, asks how many may work now. The monitor starts at two, adds one every `AutoStepSeconds` (2) while the tenant database's load (highest of CPU, data IO, log write) is below `AutoGrowBelowLoadPercent` (60) and this process uses less than `AutoMaxCpuPercent` - 15 (60) of its cores, and takes one away at `AutoBackOffAtLoadPercent` (80) database load or `AutoMaxCpuPercent` (75) CPU. A bigger database or API plan keeps both low, so the same setting uses more workers; the ceiling is the per-database heavy-read limit (`SqlWorkload:HeavyReadsPerTenantDb`, 4) and `MaxAutoWorkers`. A worker that is held back starts no scope and waits; worker 0 never waits. The slow-run log and the run metric carry the most workers that worked at once. Without a monitor, two. |
| Workers over id ranges (off) | `Reports:Summary:ParallelWorkers`, `ReportWorkerFactory`, `IRecordRepository.GetIdBoundsAsync`, `ListBatchAfterIdAsync(upToId)` | With the setting above 1, workers take id ranges of `RangeIds` ids, each in its own DI scope carrying the request's identity, and their groups are merged. Sum, Avg, Min, Max, DistinctCount and Median merge exactly; StdDev merges by the pairwise formula (same value up to floating-point rounding). Default 1 = off; 2 to 8 = that many, whatever the load. |
| Report metrics and slow-run log | `ReportMetrics` (meter `PowerBase.Reports`), `FinishRun` | `pb.report.stage_duration` (read_wait, relational, formulas, accumulate), `pb.report.run_duration`, `pb.report.rows`, `pb.report.batches`, `pb.report.slow_runs`; a warning "Slow summary run ..." with the stage breakdown after `Reports:Summary:SlowRunSeconds` (30). |
| Process gauges | `ProcessMetrics` (meter `PowerBase.Process`) | Working set, managed heap, committed memory, gen 2 collections, GC pause, CPU time, thread-pool threads and queue (grows when blocking calls hold threads). |

### Still blocking, on purpose
- `CrossTableQueryContext` (GetRecords, GetRecord, SumValues, ...): which table it reads depends on each row's values, so it cannot be loaded before the loop. A summary over a formula that calls these still waits per row.
- `UserRoles()` and the per-user role lookup in `FormulaProjector` (only when a formula calls them).
- `FormulaUserDirectory.Load` for a user id nothing prefetched (a user chosen per record by a formula).
- Outside the report path: `PipelineAuditFormatter`, `PipelineEngine`, import jobs, `DatabasePipelineExecutionQueue` (not touched).

### Not possible with the current packages
SQL statement text on dependency telemetry. `Azure.Monitor.OpenTelemetry.AspNetCore` 1.3.0 carries its own copy of the SqlClient instrumentation and keeps its options internal; adding `OpenTelemetry.Instrumentation.SqlClient` beside it would report every call twice. Until the distro is upgraded, use Query Performance Insight (Azure SQL) and, for a test run, `PB_PROFILE=1` (`SqlProfiler`).

## 2. Data model: decisions

**D1. Store lookups and summaries as columns.** Already built (stored computed columns, `MaterializeRules`, the ComputeWorker). A Ready stored Lookup / Summary / Formula is grouped, aggregated and filtered in SQL like a stored field (`SummarySqlFields.For(ready, ...)`), so the in-memory path is not used at all for it. Decision: for a heavy report, make its group-by fields Ready. Open check (not done here): whether compute is on for the tenant and which of this report's fields are Ready (`IMaterializedFieldState.ReadyFieldIdsAsync`).

**D2. Group by the reference id in SQL, then resolve labels.** Not built. It would group on the Reference column, resolve the distinct parent ids to labels with one small query, and merge groups whose labels are equal (case-insensitively, as SQL does). Decision: not now. D1 covers the same need without a second grouping path; revisit only for a field that cannot be stored.

**D3. The Hour field.** Two routes: translate the formula to SQL, or store it. SQL translation exists for some Number formulas (`SqlFormulaFields`, "formulas SQL computes exactly"); storing is refused for formulas that can never be stored (Now, User, UserRoles, the GetRecords family, UserToName...); Today() is stored and refreshed daily. Open check: whether this report's hour formula is covered by `SqlFormulaFields`. If not, extend the translator for the date-part function it uses, or store it (D1).

**D4. Big reports in the background with an "as of" time.** Not built. It is a feature of its own: a run job and worker (like the record-delete and import jobs), where the result is stored, a status the UI polls, and an agreed meaning of "as of". Decision needed on storage and UI before work starts. Recommended only after the numbers in section 4 show the foreground run still cannot finish in an acceptable time.

**D5. UserToName cannot be stored.** `MaterializeRules.NeverStoredFormulaFunctions` lists UserToName, UserToEmail and UserID: the user directory changes a name without any record changing, so a stored value would be stale. Decision: (a) keep it dynamic, which is now one batched directory query per batch (shipped), and (b) for reports, group by the User field itself and let the report resolve names after grouping (`RunReportQueryHandler` already does this for User-typed group levels), instead of grouping on a formula that calls UserToName. Not verified here: whether this report uses UserToName.

## 3. Infrastructure

Order: code first, measure, then size. Observed on UAT during the investigation: one API instance, Azure SQL on 4 vCores with Data IO near 100%, Redis B0, AI Search Basic with one replica.

- SQL is the first limit. A run that is IO-bound gets slower, not faster, with more workers. Prefer `ParallelWorkers` = 0 (automatic): it backs off by itself when the database passes 80%. A fixed number (2, then 4) is for a controlled test: read Data IO in Query Performance Insight and stop when it passes about 80% or the rows per second stop rising.
- More than one API instance needs `MetadataCache:SharedVersions` on, Redis L2, and the in-memory L1 (`UseInMemoryCache`): without L1 every cached key is one Redis round trip (see `redis-hot-paths.md` section 2). Turning L1 on is a team decision (2026-11-27); this change does not touch it.
- Redis B0 and AI Search Basic with one replica are fine for UAT. For production size them from the measured numbers, not from this list.

## 4. Test and roll-out order

1. Push the branch (redeploys the API). Behaviour change: pruning, read-ahead, non-blocking prefetch. `ParallelWorkers` stays 1.
2. For the test window only, set `ApplicationInsights__SamplingRatio` to `1` on the API (the default 0.25 drops whole traces), then back.
3. Rerun the slice harness (start, then 5,000-row windows at 0.8M, 2M, 4M, 5.8M rows). Compare the groups with the previous run. Read `pb.report.stage_duration` by stage, `pb.report.run_duration`, `pb.process.*`, and the "Slow summary run" warning.
4. Pass criteria: lookups and SQL connections per batch well under 10 (they were about 87 and 30), deep windows close to the start, identical groups.
5. Only then consider `ParallelWorkers` = 0 (automatic; or 2, then 4) and, separately, `UseInMemoryCache`.
