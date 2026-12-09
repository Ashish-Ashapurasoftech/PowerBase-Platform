# Background runs for heavy Summary reports (design)

Status: proposed, nothing built. Revised on 2026-12-01 after reading the runtime field cache (section 0). Owner decisions are in section 11. This is decision D4 of
`report-performance-decisions.md`, now with measured numbers.

## 0. Update: what the latest code already does (checked 2026-12-01)

The branch now also carries the team's **runtime field cache** (`RuntimeCache` folder, `PLAN_Runtime_Field_Cache.md`, tenant
migrations 105 and 106, `RuntimeCacheWorker`). It overlaps with this design, so the plan below changes:

- A never-stored computed field that a report filters or groups on (here: User - Name and the Lookup the filter uses) is
  cached per record in `rt.RuntimeFieldValue` by a background builder. A Summary run then groups and filters on it **in SQL**,
  which takes seconds instead of minutes, with no job at all. This is the better fix for this report whenever it works.
- The run endpoint already answers **`202 {"status":"preparing","progressPercent":n}`** while that cache is being built,
  and the Angular viewer already shows "Preparing this report, please wait... (n%)" and asks again. So the 202 response, the
  progress panel and the re-ask loop that this design needs already exist.
- `RuntimeCache__Enabled` is `true` on the UAT API.

What I saw on UAT (2026-12-01, 09:53 to 09:55 UTC, deploy of merge `6ac96bea`): the full report returned `202 preparing 0%` for
two minutes, with no build ever reported as started; then the request fell through to the in-memory path (by design:
`RuntimeReportReadiness` stops waiting after 2 minutes when nothing is building), which takes about 5.7 minutes and so
hits Azure's 230 s limit. For users that is worse than before: two minutes of "preparing", then the same timeout.
I could not see why the builder did not start (no log or database access from here); see the first step below.

Revised order of work:

1. **Make the runtime cache build for this report** (owner: the team that wrote it). Check that tenant migrations 105 and 106
   ran on `Powerbase_17`, that `RuntimeCacheWorker` picks the queued job, and what `rt.RuntimeFieldCacheState` says for the two
   fields. If both become Ready the report is a SQL query and nothing else here is needed for it.
2. **Keep the in-memory path fast** for what the cache cannot hold (UserPerRecord fields that are too big, Volatile fields,
   a cold cache, a report on a table where nothing is cached): this is the work already shipped (field pruning, the search
   index fix, automatic workers).
3. **Build the background run in this document as the fallback** for step 2, and make it **reuse the existing 202 contract**
   (`status`, `progressPercent`) and the existing progress panel, adding only `jobId`, `asOf` and the previous answer.
   The job also fixes the "two minutes of waiting, then a timeout" case: when the cache is not coming, start a job
   instead of falling through to a request that cannot finish.
4. Cheap report changes (group by the User field, no seconds in the Hour label) still shrink both the cache and the job.

## 1. Why

A Summary or Chart report that groups or aggregates a computed field is summarized in memory
(`InMemorySummarizer`): every matching record is read, projected and grouped on every run. On UAT
("Activity By Rep Per Hour (CC)", 5.86 million records):

| Run | Speed | Whole table |
|---|---|---|
| Before this work | about 50 to 120 s per 5,000 records | about 13 to 38 hours |
| One worker (`ParallelWorkers` = 1) | about 2,100 records/s | about 46 minutes |
| Automatic workers (`ParallelWorkers` = 0) | about 11,000 to 17,000 records/s | about 5.7 minutes |

Azure App Service ends one web request after about 230 s. So even at 5.7 minutes the report page
cannot get its answer in the request that asked for it, and a user sees a timeout. Making the run
faster helps, but a bigger table or a busier database brings the problem back. The run must not depend
on one web request.

## 2. Goals and non-goals

Goals
- A heavy report always gives the user something: the last finished answer immediately (marked with
  the time it is "as of"), or progress while the first answer is computed.
- The answer survives the request, a page reload and an API restart (a restart repeats the job).
- Paging and re-sorting a finished answer is instant and does not read the table again.
- Nothing changes for light reports, exports, API clients or dashboards that do not ask for it.
- The database and the API stay protected: the existing heavy-read governor and the automatic worker
  count apply to a job exactly as they do to a request.

Non-goals
- A consistent point-in-time snapshot of the data. A run reads batches over minutes, as today; "as of"
  is the time the run started.
- Replacing the other fixes: storing lookups as columns (D1), grouping by the User field (D5) and
  shortening the Hour label (it includes seconds, so groups are nearly one per record) all remain good
  and cheap, and make a job smaller.

## 3. Options considered

| Option | Verdict |
|---|---|
| Raise the timeout | Not possible: 230 s is an Azure limit. |
| Keep the request open with heartbeats, or push the answer over SignalR | Fragile (proxies, reloads, restarts) and loses the answer when the page closes. |
| Faster run only | Necessary, not sufficient (section 1). |
| **Job + stored answer + polling** | Chosen. The code already does this for record-delete jobs (`meta.RecordDeleteJob`, `RecordDeleteJobWorker`, `delete-jobs/{id}` polled by the Angular viewer); this reuses that pattern. |

## 4. Flow

1. The Angular viewer runs a Summary report as today but adds the header `Prefer: respond-async`.
2. The server decides whether the run is heavy: in-memory path (`InMemorySummarizer.IsRequired`) and
   the table holds at least `Reports:BackgroundRuns:MinRecords` (200,000) records, and the answer may be
   stored (`MayCacheResult`: not an encrypted app, not a masked builder preview).
3. Not heavy, or no `Prefer` header: runs in the request, exactly as today.
4. Heavy:
   - A finished answer for the same question exists and is younger than `FreshSeconds` (900): answer
     `200` with it and its `asOf`.
   - A finished answer exists but is older: answer `200` with it (marked stale) and start a refresh job.
   - A job for the same question is running: answer `202` with that job (a second viewer attaches to it,
     it does not start another).
   - Nothing yet: create a job, answer `202`.
5. The worker claims the job, runs the same summary code as the request would (including automatic
   workers), stores the answer, marks the job Completed.
6. The viewer polls the job every 2 s (then 5 s), shows progress and Cancel, and shows the answer when
   it is Completed. Paging and sorting then read the stored answer.

## 5. API contract

Existing `POST /reports/{id}/run` keeps its body and its `ApiResponse<ReportRunResponse>` shape.
New, only for a caller that sent `Prefer: respond-async` and a heavy report. It extends the `202 {status:"preparing", progressPercent}` answer the runtime cache already returns, so existing clients that only read those two fields keep working:

```
202 Accepted   Location: /reports/{id}/run-jobs/{jobId}
{ "data": { "status": "preparing", "progressPercent": 37, "jobId": "...", "progress": {...}, "previous": { "asOf": "...", "result": {...} } | null } }
```

- `GET  /reports/{id}/run-jobs/{jobId}`: status and progress (`Pending`, `InProgress`, `Completed`,
  `Failed`, `Cancelled`, `Expired`), `startedOn`, `asOf` (when Completed), `error`.
  `progress`: `rowsRead`, `rowsExpected` (table record count), `percent`, `workers`, `groupsSoFar`,
  `elapsedSeconds`, `etaSeconds` (from the rate so far).
- `GET  /reports/{id}/run-jobs/{jobId}/result?page=&pageSize=&summarySortKey=&summarySortDesc=`: one page of
  the finished answer, same body as a normal run, plus `asOf`.
- `POST /reports/{id}/run-jobs/{jobId}/cancel`.
- Same attributes as the existing run (`RequireAppMember`), and the job and its result are readable only
  by the user who started it (section 8).

A caller without the header (dashboards, API clients, exports) is unchanged. If one of them asks a heavy
report, it gets today's behaviour, including the timeout; it can opt in the same way.

## 6. Data model

Control database, next migration after `database/migrations/control/020_*`: `meta.ReportRunJob`, modelled on
`meta.RecordDeleteJob`.

| Column | Meaning |
|---|---|
| `Id`, `PublicId` | identity, external id |
| `TenantId`, `ReportPublicId`, `TablePublicId` | what ran |
| `RequestedByUserId`, `IsSuperAdmin`, `TenantRole` | identity the worker restores (as `RecordDeleteJobWorker.ApplyIdentityAsync`) |
| `QueryJson` | the frozen run question without paging (filters, quick search, ask answers, sort) |
| `QueryKey` | hash of the question + the user + the versions the result cache already keys on (permission, metadata) |
| `Status`, `CancelRequested`, `LastError`, `Attempts` | state; at most 3 attempts |
| `LockedBy`, `ClaimToken`, `LockedUntil` | lease, same SQL as `RecordDeleteJobRepository.ClaimAsync` (UPDLOCK, READPAST) |
| `RowsRead`, `RowsExpected`, `GroupsSoFar`, `PeakWorkers` | progress, written every few seconds with the lease renewal |
| `CreatedOn`, `StartedOn`, `CompletedOn` | times; the answer is "as of" `StartedOn` |
| `ResultBlob`, `ResultGroups`, `ResultBytes` | where the finished answer is, how big |
| `ExpiresOn` | removal time (completed + `RetentionHours`, 24) |

Indexes: `(TenantId, ReportPublicId, QueryKey, Status)` for "is there one already", `(Status, CreatedOn)` for claiming.

## 7. Worker and the stored answer

- `ReportRunJobWorker : BackgroundService` in the API project, like `RecordDeleteJobWorker`: poll with a
  wake notifier, claim with a lease, run, renew the lease with progress, complete. At most
  `GlobalLimit` (2) jobs per API instance and 1 per tenant; the heavy-read governor and the automatic
  worker count (`ParallelWorkers` = 0) apply unchanged inside the job.
- The job calls the same code path as the request (`RunReportQueryHandler` with an "all groups" mode)
  under the restored identity, so permissions, role view filters, hidden fields and masking behave as in
  the UI. It reports progress through a small callback in `InMemorySummarizer` (ranges done / total).
- Stored answer: one compressed JSON file per job in the existing Azure Blob storage
  (`IFileStorageService`), `report-runs/{tenantId}/{jobPublicId}.json.gz`: columns, totals, then the groups in
  the default sort order. The job row holds the pointer.
- Paging and sorting: the default order is read in order (chunked, so page 1 is one small read). Another
  sort loads the file once into a short-lived in-memory entry (the API's L1 cache, 5 minutes, bounded
  size) and sorts there. This is why there is a limit on groups (section 9).
- A restart or a lost lease puts the job back to Pending (its partial groups are in memory and are lost);
  after 3 attempts it is Failed with a message.
- `ReportRunJobCleanupService` (hosted, hourly): marks and removes expired jobs and their files.

## 8. Security and correctness

- The job runs as the requesting user with the role and filters that user had when asking; `QueryKey`
  includes the user and the permission versions, so another user, or the same user after a permission
  change, never receives this answer (same rule as `IReportResultCache`).
- Never stored: encrypted apps and masked builder previews (`MayCacheResult` = false): those keep the
  synchronous run.
- A user who lost access gets 404 on the job and the result; a deactivated user's job fails at the first
  identity check (as the delete worker does).
- "As of" is shown in the UI and returned in every response; nothing pretends the answer is live.

## 9. Limits and failure handling

| Setting (`Reports:BackgroundRuns`) | Default | Why |
|---|---|---|
| `Enabled` | false | off until switched on per environment |
| `MinRecords` | 200,000 | smaller tables stay synchronous |
| `FreshSeconds` | 900 | an answer this young is returned without a new job |
| `RetentionHours` | 24 | cleanup |
| `MaxGroups` | 200,000 | the stored answer and its in-memory sort stay small; above it the job fails with "more than N groups: add a filter or group by a coarser field" (the Hour label with seconds hits this) |
| `GlobalLimit` / `TenantLimit` | 2 / 1 | protect the API and the database |
| `MaxAttempts` | 3 | stop a job that keeps failing |
| `MaxRunMinutes` | 60 | a job running longer is ended and marked Failed |

A job that is cancelled, failed or expired leaves the previous finished answer in place. Two users
asking the same question at the same time share one job.

## 10. Frontend (Angular, `table-report-view.component.ts`)

- Add `Prefer: respond-async` to the Summary run call (`reports.service.ts`).
- On `202`: show the previous answer if the response carries one (with "As of 09:41, refreshing"),
  otherwise a progress panel (percent, records read, ETA, Cancel); poll like `pollDeleteJob` already does.
- On Completed: swap to the new answer; paging and sorting call `.../run-jobs/{id}/result`.
- Failure: show the message, keep the previous answer, offer "Run again".
- The same banner and polling can later be reused by the chart and dashboard widgets.

## 11. Decisions needed

| # | Decision | Recommendation |
|---|---|---|
| 1 | Where the answer is stored: Blob file with a group cap, or a SQL table per job | Blob file with `MaxGroups` 200,000. A SQL table would sort and page any size but needs dynamic DDL (only through `SchemaEngineService`) and more write IO. |
| 2 | Who runs the job: the API process, or the ComputeWorker app | The API process first (reuses all the report services and the delete-job pattern); move it to the ComputeWorker only if jobs hurt interactive traffic. |
| 3 | Who is affected: opt-in header, or every caller | Opt-in header, so API clients and exports are untouched. |
| 4 | Freshness: how old may a shown answer be | `FreshSeconds` 900, stale answer shown while it refreshes. Needs a business answer per report type. |
| 5 | Heavy threshold and group cap | 200,000 records, 200,000 groups, adjustable per environment. |
| 6 | Scheduled refresh (for example nightly) | Not in the first version; the job table supports it later. |

## 12. Build order and effort

1. Migration, repository, job entity and status endpoints, worker, result file, cleanup, metrics
   (`pb.report.job.*`: queued, running, duration, records, groups, failures), tests. About 5 to 7 days.
2. Angular: header, 202 handling, progress and "as of", polling, paging from the result. About 2 to 3 days.
3. Stale-while-revalidate and dedupe polish, load test on UAT with the real report, tune limits. About 2 days.
4. Optional: scheduled refresh, ComputeWorker hosting, using the answer for dashboards.

Roll out behind `Reports:BackgroundRuns:Enabled`; first on UAT with "Activity By Rep Per Hour (CC)".

## 13. Risks

- Memory: a job holds all its groups until it ends (bounded by `MaxGroups` and by one job per tenant).
- Database load: unchanged per record, but now concurrent with interactive traffic for minutes; the
  governor and the automatic worker count already back off on load.
- Staleness surprises: mitigated by showing "as of" everywhere and by the Refresh action.
- A job that never finishes: lease, 3 attempts, and a maximum run time (`MaxRunMinutes`, 60) ends it.
