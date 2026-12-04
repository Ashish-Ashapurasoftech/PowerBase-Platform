# Per-app time zone for PowerBase — plan

Status (4 Dec 2026, later): PR 0 done (results in Phase 0 below); PR 1 Foundation committed locally, not pushed, not deployed (what it covers and what it does not: see "PR 1 as built" under Phase 1). The user confirmed the feature must take effect across the whole project and that every app defaults to UTC (D2). Nothing else is implemented yet. Written 3 Dec 2026 after a read-only audit of the backend, the formula engine, the integrations and the Angular frontend, and a read-only check of how Quickbase behaves in `CFTSS Session Notes (Dev Copy)`. Revised 4 Dec 2026 after live experiments in a Quickbase test app (table "ZZ TZ Test" in app `bij5jnger`: typed input, zone changes Eastern → Sydney → Hawaii → Eastern, DST edges, `Today()`), and after re-checking the load-bearing code facts (marked "re-verified 4 Dec").

Paths: backend files are under `Backend/src`, frontend files under `Frontend/src/app`. "Verified" means I read the code myself; everything else is from the audits and carries their uncertainty (marked "unsure").

**Read this first (summary)**
- The feature = one time zone per app. Date/Time = true UTC instant shown, typed and filtered in the app zone. Date, Time of Day and DateRange never convert. Formulas, relative dates, group-by, export and search resolve in the app zone.
- Changing a zone moves display and zone-based formulas only; stored instants never change. Unlike Quickbase, PowerBase must also rebuild every stored zone-dependent formula column (D9).
- Existing data: Date, Time, DateRange, `CreatedOn`/`ModifiedOn`, imports/API/pipeline writes need no change. Only Date/Time values typed in the PowerBase UI (browser wall clock sent with a fake `Z`) are wrong under the new rule. UAT is the only environment with real data (confirmed 4 Dec), so the rewrite is skipped and cutover is a single switch (D1/D4, Phase 8 dropped).
- Build order: 1 Foundation → 2 Server-side resolution → 3 Wire contract (backend and frontend together) → 4 Integrations → 5 Data fix (only if needed). Rough size: 3–4 weeks for one developer including tests (a guess, section 5b).

---

## 1. Target model (copy of Quickbase)

| Thing | Rule |
|---|---|
| Zone | One IANA zone per app (`America/New_York`). Never per user, never the browser's. |
| Date, Time of day, DateRange | Zone-less. Stored and shown as written, never converted. |
| Date/Time (DateTime) | An absolute instant stored as UTC in `DATETIME2(3)`. Shown, typed and filtered in the app zone. |
| API wire format | DateTime = ISO-8601 UTC with `Z`. A zone-less ISO string on input is read as app-zone wall clock. |
| Formulas | `Now()` = UTC instant. `Today()`, `ToDate(ts)`, `ToTimeOfDay(ts)`, `Hour/Day/Month…(ts)`, `ToTimestamp(date, time)` all resolve in the app zone. |
| Relative filters, "on <day>", group-by buckets, exports, search | All resolve in the app zone. |
| Zone change | Stored instants, Date, Time of Day never change. Display and every zone-dependent formula shift. All stored zone-dependent formula columns are rebuilt (D9). |
| Record footer | Optional. Quickbase showed the app zone with an abbreviation for a record created today ("(HAST)") and the browser zone for an older record ("GMT+5:30"); not resolved which is general (D7). |

**Quickbase behaviour that was measured (4 Dec, raw JSON via `JBI_Query_V1`, app zone Eastern unless stated):**

| Test | Result |
|---|---|
| Type `11-15-2026 07:30 AM` in a Date/Time field from an IST browser | Stored `2026-11-15T12:30:00Z`. The typed value is read in the app zone; the browser zone is ignored. |
| Same in July (`07-15-2026 07:30 AM`) | Stored `11:30:00Z` (EDT, UTC-4). |
| Date and Time of Day typed | Stored exactly as typed (`2026-11-15`, `07:30:00`); never shifted, whatever the zone. |
| Spring forward, `03-14-2027 02:30 AM` (does not exist) | Stored `06:30Z` = 01:30 EST. The skipped time snaps BACK an hour. |
| Fall back, `11-07-2027 01:30 AM` (happens twice) | Stored `05:30Z` = 01:30 EDT. The FIRST occurrence is taken. |
| Zone change Eastern → Sydney → Hawaii → Eastern | `DT In` stays `12:30Z`; only the shown wall clock changes (Sydney 11:30 PM, Hawaii 02:30 AM). |
| `Today()` | Follows the app zone live: 2026-12-04 in Eastern and Sydney, 2026-12-03 in Hawaii (at 06:40Z). |
| `ToDate([ts])`, `Hour(ToTimeOfDay([ts]))` after a zone change | Re-evaluated live on every read. |
| `ToTimestamp([D],[T])` and `ToTimestamp(WeekdayAdd([D],1),ToTimeOfDay("11:59 pm"))` after a zone change | NOT recomputed: kept the old Eastern instant (`04:59Z`, shown 03:59 PM in Sydney, 06:59 PM in Hawaii) until the record was saved. A no-change save recomputed it and did not bump Date Modified. This is the gap PowerBase must not copy. |

Not covered by those tests: only one browser zone (IST); no API or import writes; no automations; one zone pair for DST (Eastern). In the Dev Copy app the same deadline formula looked live after a zone change while in the test app it was stale, so Quickbase itself is inconsistent here. Details in the `quickbase-timezone-handling` memory.

**The deadline use case (Australian user, US viewer):** `ToTimestamp(date, 11:59 PM)` resolves in the app zone, so the deadline is one fixed instant for every viewer. A US user sees it on their own wall clock and it does not expire early. It only goes wrong if the app zone is changed and the stored value is not rebuilt, which D9 covers.

---

## 2. What the audit found (current state)

1. **The zone already exists but is hidden and fragile.** `App.Formatting` JSON → `Date.TimeZone`, default `"UTC"` (`Domain/ValueObjects/AppFormattingSettings.cs:33-45,73`). Only the Quickbase-compatible API and the QBL import touch it (`API/QuickbaseApi/Common/QbTimeZone.cs:19`, `Application/Import/Qbl/QblAppTableMapper.cs:47-69`).
2. **Existing bug (re-verified 4 Dec).** The frontend model has no `timeZone` (`core/api/models/apps.ts`, no match for `timeZone`), `UpdateAppCommandHandler.cs:56` serialises whatever `Formatting` arrives, and `AppRepository.UpdateSql` (`:177-190`) does `Formatting = @formatting` (whole-column overwrite). `DateFormatSettings.TimeZone` defaults to `"UTC"` (`AppFormattingSettings.cs:73`), so saving App Properties in the UI resets an imported Eastern zone to UTC.
3. **The formula engine has the plumbing and nobody plugs it in.** `EvaluationOptions.TimeZone` (`Formula/Evaluation/EvaluationOptions.cs:28`) is read only by `Today` (`:48`). No host sets it (about 12 construction sites, listed in 4.3). `Now`, `ToDate`, `ToTimestamp(d,t)`, `Hour…` are all implicitly UTC (re-verified 4 Dec: `DateFunctions.cs` registers them with `(a, _)` so the options are ignored; only `Now` reads `opt.UtcNow`).
4. **Wire format is inconsistent, and existing DateTime data is probably mixed.** Verified: the frontend sends a DateTime as browser wall clock with a fake `Z` (`core/utils/grid-cell-value.ts:109-114`, same trick in `add-record.component.ts:656`, `record-form-dialog.component.ts:206`, `table-report-view.component.ts:605`). The backend stores the string as written (no Dapper handlers, nothing converts; `RecordRepository.cs:2218-2234`) and returns it without `Z`. Imports, pipelines, the Quickbase API and the system columns (`SYSUTCDATETIME()`) write real UTC. So one column can hold both floating wall clock (UI entries) and true UTC (everything else).
5. **Relative dates and day windows are UTC.** Verified: `RunReportQueryHandler.cs:1991-2008` anchors "today/yesterday/…" to `DateTime.UtcNow.Date` (the comment admits there is no app zone), and `RecordRepository.cs:3884-3901` turns a `yyyy-MM-dd` on a DateTime column into a raw-column day window. 12 callers share the helper.
6. **Group-by buckets, export text, display text, search day windows, daily refresh, form rules are all UTC or server-local.**
7. **Frontend uses the browser zone everywhere** except pipelines, imports, connected tables and chart labels (UTC). No date library; native `Date`, PrimeNG datepicker, Angular `formatDate`/`DatePipe`. There is no client formula evaluator (formulas run on the server).
8. **Six separate zone resolvers** (`QbTimeZone.Resolve`, `QblAppTableMapper.TimeZoneId`, `TimeZoneMapper`, `ScheduleNextRunCalculator`, `ConnectedSchedule`, `ImportDateFormats.ZoneOf`) plus direct `FindSystemTimeZoneById` calls in `RelativeFilterDate`. `QbTimeZone` sits in the API project, so Application code cannot call it.

---

## 3. Decisions needed before coding

| # | Decision | Recommendation |
|---|---|---|
| D1 | Existing DateTime data: treat as true UTC, or rewrite UI-entered rows from wall clock to UTC? | **DECIDED 4 Dec: UAT is the only environment with real data, so skip the rewrite.** (Original reasoning kept below.) Treat everything as UTC; UI-typed Date/Time rows in UAT will display shifted by the zone offset once an app's zone is set (retype them or fix the few test apps by hand). The Quickbase-migrated data (2.54M records in UAT) is already real UTC. If any production data exists: run the census (Phase 0) and rewrite only rows whose last write came from the UI (the audit log records source type, not the browser zone, so the job must be told one zone per app). Needs the user's confirmation that UAT is the only environment. |
| D2 | Default zone for a new app and for an imported app with no zone | **Decided by the user, 4 Dec 2026: every app starts on `UTC`** (column default, create-app dialog, API, copy); an app admin changes it later in App Properties. The earlier idea of preselecting the creator's browser zone is dropped. A QBL/PBL import that names a source zone still carries it (the file says which zone its Date/Time values were in); say so if that should also start on UTC. |
| D3 | Wire format for DateTime | UTC with `Z` on output; zone-less input = app zone. Breaking for any consumer that reads today's zone-less strings. |
| D4 | Cutover: one switch for everyone, or per app | **DECIDED 4 Dec: single cutover** (UAT only). If production data ever appears before this ships, revisit: per-app opt-in, where setting the zone is the opt-in event. |
| D5 | `ToText(timestamp)` and lookup/display text | Format in the app zone (Quickbase shows the app zone). |
| D6 | Pipeline `now`/`today` defaults and email text | Schedules default to the app zone; keep `now`/`today` literals as Quickbase Pipelines does unless you want them changed. |
| D7 | "Show time zone" field option and record footer | Later, optional. Today `docs/POWERBASE_MISSING_FEATURES.md:64` says "drop". |
| D8 | Week start | Reconcile bucket (Sunday start) vs "during week" filter (Monday start) at the same time, add an app "first day of week". Small, separable. |
| D9 | What a zone change does to stored zone-dependent formula columns | Rebuild all of them (Phase 4). Quickbase does not (measured: `ToTimestamp(date,time)` results stay stale until the record is saved), so copying it would leave records wrong after a change. Decided in this plan; confirm. |
| D10 | Who may change the zone, and when | App admin only, behind a confirmation ("stored instants stay the same; display and formulas shift; stored formulas will be rebuilt"), audited with before/after, shown as running until the rebuild finishes. Optionally block a second change while a rebuild runs. |
| D11 | DST edge rules for a typed or `ToTimestamp` wall time | Match Quickbase's measured behaviour: a skipped time (02:30 on spring-forward) snaps back an hour (01:30); an ambiguous time (01:30 on fall-back) takes the first (daylight) occurrence. Today's `QbTimeZone.FromWall` moves a skipped time FORWARD an hour (`QbTimeZone.cs:85-86`, re-verified 4 Dec) and .NET `ConvertTimeToUtc` takes the standard-time (second) occurrence for ambiguous times, so both differ from Quickbase. Measured in one zone (Eastern) on one date pair; repeat for one southern-hemisphere zone before locking. Low business impact; matters for migrated-data parity. |

---

## 4. Workstreams — what changes

### Phase 0 — Census and checks (no code in the product) — DONE 4 Dec, results
- **Census (UAT, read-only, 13 tenant databases):** every non-system Date/Time field with data. The big ones are Quickbase-migrated or imported and already real UTC: tenant 17 app 5 ("CFTSS Session Notes (Dev Copy)", about 1.1M values in `DSS Signature Timestamp`, `Date Signed`, `Date Created`...; its `QBAppID` is NULL but the values carry Quickbase's seconds and 2023-2026 spread, so they are imports, not typing) and app 9 (the migration, 134 + 72 + 6 + 2 values). Tenant 5 app 1 holds 200 identical timestamps (an import). **Values that could have been typed in the PowerBase UI: a few dozen at most**: app 8 "YSL Dev Docs" (11 values in 7 tables), tenant 2 app 19 `C_timestamp` (9), tenant 6 encrypted apps `C_signatureTime` (5, written by a signature button, so server time), plus the few UI record writes the audit log shows on Date/Time tables (tenant 17: tables 244 and 243, 4 updates on 3-4 Dec). The audit log has only 50 UI record events in tenant 17 (it starts 6 Nov) and none of the imports. So skipping Phase 8 costs a handful of test values.
- **SQL offset test (Azure SQL, `12.0.2000.8`):** a string with an offset or `Z` bound into `DATETIME2(3)` keeps the WALL CLOCK and DROPS the offset: `'2026-11-15T07:30:00+05:30'` -> `07:30:00.000`, `'...-05:00'` -> `07:30:00.000`, `'...Z'` -> `07:30:00.000`; only a cast to `DATETIMEOFFSET` and `AT TIME ZONE 'UTC'` converts (`+05:30` -> `02:00`). So Phase 2's rule stands: parse offsets in C# and bind a typed `DateTime` (Kind=Utc); never let a string with an offset reach the column.
- **`Date` over the API:** no custom JSON converter is registered (`AddControllers()` plain, `Program.cs:193`), `DATE` is read by Dapper as an Unspecified `DateTime`, so it serialises as `2026-11-15T00:00:00` (read from code, not called against UAT). That is why the four `new Date("yyyy-MM-dd")` sites need fixing in Phase 2.
- **Does an App update move the report cache version? Yes.** `AppRepository.UpdateAsync` calls `AppsChanging()` -> `IMetadataCache.Invalidate(tenant, Apps)`, which bumps the shared version of the `Apps` group; `VersionStampAsync` joins every group's version and `ReportResultCache` keys on that stamp (`ReportResultCache.cs:136`). The zone write goes through the same method, so a zone change re-keys cached report answers.
- **Found while checking:** no app in UAT has a zone other than UTC in its Formatting JSON (143 apps in 13 databases, no camelCase `date` key either), including app 9, the Quickbase migration whose source app is Eastern. Either the import did not carry the zone or a Save App Properties reset it (the bug this phase fixes); not determined. The migration's backfill therefore changes nothing on UAT; set app 9 to Eastern after PR 1 is deployed.
Original checklist, for reference:
- Query every DateTime field per tenant/app: row counts, min/max, and the share of rows whose last write source was UI vs import/API/pipeline (audit log). Output: a per-app table that settles D1. If UAT is the only environment this is only a count query (minutes), run to know what skipping Phase 8 costs.
- SQL test: what SQL Server does with `…+05:30` and `…Z` strings bound as nvarchar into `DATETIME2` (audit was unsure whether offsets are dropped).
- Confirm what the API returns for `Date` (audit says `…T00:00:00`) because four frontend sites do `new Date("yyyy-MM-dd")` (UTC midnight, shows the previous day in the Americas).
- Check whether an App update moves the metadata/data versions that key `ReportResultCache` (unsure).

### Phase 1 — Foundation (shippable alone)
Backend
- New `AppTimeZone` helper in Domain/Application: `Resolve`/`Validate`, `ToUtc(wall)`, `ToLocal(utc)`, `LocalToday`, `StartOfDayUtc(date)`, DST rules per D11 (skipped time snaps back an hour, ambiguous time takes the first occurrence; NOT the current `QbTimeZone.FromWall` forward-shift). Replace the six resolvers with it; keep `QbTimeZone` as a thin wrapper. Unit-test it with the measured Quickbase vectors (section 6).
- Storage: new tenant migration `109_app_timezone.sql` (the newest tenant migration is `108_runtime_cache_jobs.sql`; numbers 105, 106 and 107 each already exist twice, so re-check the next free number when the branch is cut): `meta.App.TimeZoneId NVARCHAR(64) NOT NULL DEFAULT 'UTC'`, backfilled from `Formatting` JSON. Update `usp_copy_app_schema` (`090_create_usp_copy_app_schema.sql:73`) and Master/Copy paths to carry it. (Alternative: keep it inside `Formatting` JSON. A column is better because the daily refresh and cache keys need it without parsing JSON.)
- API: zone in `GET /apps/{id}` and a dedicated validated update (merge, never overwrite `Formatting`), rejecting unknown ids. Move the zone list from inline code in `PipelinesController.cs:229-334` to a neutral `GET /api/v1/timezones` (keep the pipelines route as an alias) with Quickbase-style labels.
- Request context: expose the app zone next to the app already loaded in record, report and QB paths.
- Zone change = an audited event with before/after, app-admin only, bumps the cache versions, and queues the recompute in Phase 4.

Frontend
- Add `timeZone` to the app/formatting models and a Time Zone dropdown in App Properties (`pages/apps/app-settings/properties/app-properties.component.html:197-212`), with a "values stay the same instants; display and formulas shift" confirmation.
- Extract one `pb-timezone-select` from the three copies (`pipelines-list`, `schedule-trigger`, `pipeline-builder`).
- Load app formatting centrally and reactively (today `AppFormattingService` is filled only by the report grid, App Properties and the pipeline builder, so add-record, the record dialog and dashboards fall back to defaults). Wire it to `CurrentAppService`.

This phase alone fixes the "Save App Properties resets the zone" bug.

**PR 1 as built (4 Dec, local, uncommitted, not deployed):**
- `Domain/ValueObjects/AppTimeZone.cs`: `Resolve` (IANA, Windows id, Quickbase label, IANA->Windows fallback), `Normalize`/`TryNormalize` (IANA id to store; an IANA id stays as chosen), `ToUtc` (D11: skipped time reads one jump earlier, ambiguous time takes the first occurrence), `ToLocal`, `LocalToday`, `StartOfDayUtc`. 87 related unit tests pass, including the measured Eastern vectors. The Sydney vectors apply D11 and are NOT measured in Quickbase yet.
- `meta.App.TimeZoneId NVARCHAR(100) NOT NULL DEFAULT 'UTC'` (migration `109_app_timezone.sql`, 100 not 64 so an older Quickbase label fits), backfilled from `Formatting` JSON, `usp_CopyAppSchema` patched in place the way migration 096 does. Run twice on SQL Server 2022 with the real procedure text: idempotent, patched, copy keeps the zone. The column is the single source of truth; `Formatting.Date.TimeZone` is a mirror written by every path that goes through the app handlers.
- The reset bug: `UpdateAppCommandHandler` now ignores the zone a screen sends and writes the app's own into the JSON; an import can name one (`UpdateAppCommand.TimeZoneId`, used by the PBL applier). Unit-tested for `UTC` and `Asia/Tokyo` sent against a Sydney app.
- `PUT /apps/{id}/timezone` (`ChangeAppTimeZoneCommandHandler`): app administrators only, known zones only (Windows id/label stored as IANA), no write and no audit when unchanged, audit row `Updated App` with `{timeZone}` before and after. `GET /apps/{id}` returns `timeZoneId`. `GET /api/v1/timezones` (new, `TimeZoneCatalog`), the pipelines route is kept as an alias.
- `QbTimeZone` is a thin wrapper over `AppTimeZone` (`ForApp(App)` reads the column; the four Quickbase-API call sites use it); `QblAppTableMapper.TimeZoneId` and `TimeZoneMapper` delegate to it. The QB XML API's skipped-time rule changes from "forward" to D11's "back" with this (no existing test depended on it).
- Frontend: `timeZoneId` on the app model, `AppsService.changeTimeZone` / `listTimeZones`, shared `pb-timezone-select`, a Time Zone picker with a confirmation dialog in App Properties (disabled for non-administrators). The dialog text says only the Quickbase-compatible API reads the zone today, because nothing else does until Phases 2-3.
- NOT in PR 1 (still open): the "replace the six resolvers" item beyond `QbTimeZone`/`TimeZoneMapper`/`QblAppTableMapper` (`ConnectedSchedule`, `ImportDateFormats`, `RelativeFilterDate`, `ScheduleNextRunCalculator` keep their own lookups; Phase 6 unifies the policy); Quickbase-style labels in the zone list (labels unchanged, `(UTC-05:00) America/New_York (Eastern Standard Time)`); replacing the three pipeline zone dropdowns with `pb-timezone-select`; the central, reactive app-formatting load (add-record, record dialog and dashboards still fall back to defaults); exposing the zone on the request context; the cache-version bump is the repository's existing one, there is no recompute queue yet (Phase 4).

### Phase 2 — Write and read contract (backend and frontend ship together)
Backend write: one parse step in front of every writer: offset → convert to UTC; zone-less → app-zone wall clock; bind a typed `DateTime` (Kind=Utc), not a string. Writers to cover: `RecordsController.ParseFieldValues` (`:319-338`), `RecordRepository` create/update, `RecordCreatePreparer.cs:240-248` ("default is today" becomes the app-zone date; "now" stays UTC), `CreateRecordCommandHandler.cs:96,132`, imports, pipelines (`PipelineEngine.cs:6034-6042`), button actions, `FieldValueConverter.cs:79-80,230-231` (Date↔DateTime conversion goes through the zone), `RecordWriteService.cs:108` (culture-dependent compare).
Backend read: tag DateTime, `CreatedOn`, `ModifiedOn` as Kind=Utc so they serialise with `Z` (`RecordResult.cs:141-142`, `RecordResponse.cs:6-7`). Date and Time stay zone-less.
Frontend: one zone-aware pair replaces the four `toLocalIsoString` copies: `fromAppZoneLocal(Date) → UTC ISO` and `toAppZoneLocal(ISO) → Date`. PrimeNG pickers stay local, so shift "app-zone wall clock" ↔ the local `Date` it displays. Date, Time and DateRange keep the wall-clock path. Fix the four `new Date("yyyy-MM-dd")` sites (`form-renderer.component.ts:1102`, `pb-range-input.component.ts:50`, `table-report-view.component.ts:3852`, `dashboard-filter-bar.component.ts:129-130`).

### Phase 3 — Formula engine
- One `EvaluationOptionsFactory.ForApp(app, user…)` so no host can forget the zone. Replace the construction sites: `FormulaProjector.cs:496`, `EvaluateFormulaQueryHandler.cs:206`, `Compute/StoredFormulas.cs:76`, `PipelineEngine.cs:5182`, `ActionButtonValueResolver.cs:119`, `CustomDataRuleValidator.cs:49`, `FormRuleServerValidator.cs:825,863`, `CalculatedReferenceResolver.cs:76,260`, `SummaryFormulaEvaluator.cs:77`, `ImportPlanBuilder.cs:76,564,570`, `ImportDataRuleGate.cs:35`, `ImportDefinitionChecker.cs:62,65`.
- Make these zone-aware in `Formula/Builtins/DateFunctions.cs`: `ToDate(ts)`, `ToTimeOfDay(ts)`, `Year/Month/Day/Quarter/WeekDay/DayOfWeek/DayOfYear(ts)`, `Hour/Minute/Second(ts)`, `NameOfDay/Month(ts)`, `First/LastDayOf*(ts)`, `WeekdayAdd/Sub(ts)`, `ToTimestamp(date)` and `ToTimestamp(date, time)` (local → UTC), `ToTimestamp(text)` (no zone = app zone, `Z`/offset exact; removes the hidden server-local dependency of `DateTime.TryParse`), `ToText(ts)` (D5). `Now()` stays the UTC instant, `Today()` already uses the zone, `DateAdd`/`DateDiff` stay pure calendar math.
- Output serialisation of DateTime formula results: standardise on UTC (`FormulaRawValue.cs:18` writes zone-less, `ValueConvert.cs:15,47` another format, stored columns are `DATETIME2(0)` in `StoredFormulas.cs:51` but `(3)` in `MaterializeRules.cs:215`).
- Date vs timestamp comparison stays a type error (`TypeChecker.cs:217,228`).
- Update `formula-function-catalog.ts:86-128` (docs text only; there is no client evaluator).
- Parity check: Quickbase gave `WeekdayAdd(Sunday 11-15-2026, 1)` = Tuesday 11-17. Compare with PowerBase's `WeekdayAdd` (`DateFunctions.cs:104-149`) and `FormulaQuickbaseParityTests.cs`.

### Phase 4 — Stored computed columns and daily refresh
- Classify "zone-dependent" plans next to the existing `Daily` flag in `Compute/MaterializeRules.cs` (any plan using a timestamp→date/time-part function, `ToTimestamp(d,t)`, `WeekdayAdd(ts)`, `NameOf*`, system Fids 1/2, plus lookups, summaries, unique formulas and date-relative summary criteria that read them, via `DependencyGraph`).
- `Infrastructure/Compute/MaterializeBuilder.cs:523-550` uses `DateTime.UtcNow.Date` against `MaterializedOn`; `ComputeWorker/DailyRefreshRunner.cs` runs every 5 minutes. Change the rollover to per-app local midnight (join the app zone). Also `RuntimeFieldUsageScanner` doc comments saying "midnight UTC".
- Zone change handler (D9): mark every zone-dependent field stale (`MaterializeVersion`/`MaterializeState` on `meta.AppField`) and enqueue rebuild jobs; invalidate the runtime field cache (migrations 105-108) and `ReportResultCache`. This is the step Quickbase skips: its `ToTimestamp(date, time)` results stayed on the old instant until each record was saved. Acceptance: after a change Eastern → Sydney, `ToTimestamp(date, 11:59 PM)` is 11:59 PM Sydney on every row without any record being saved, and a change back restores the Eastern instants.
- Show progress in App Properties while the rebuild runs (rows done / total), because a large table can take a while (risk below).

### Phase 5 — Reports, filters, summaries, charts, export, search
- `ResolveDateValueModeConditions` (`RunReportQueryHandler.cs:2005-2008`): add a `TimeZoneInfo` parameter. Callers: `RunReportQueryHandler.cs:434,453`, `QbWhereParser.cs:131`, `ImportPlanBuilder.cs:758`, `EncryptedRowFilter.cs:48`, `GetParentOptionsQueryHandler.cs:358`, `ReferenceFilterResolver.cs:355`, `RelationalProjector.cs:1449`, `RolePermissionEnforcer.cs:320`. Also `QbQuerySerializer.cs:61-62`, `FormRuleServerValidator.cs:611,616,666`.
- DateTime day windows (`RecordRepository.cs:3884-3901`): compute `[localMidnight→UTC, next localMidnight→UTC)` in C# (handles 23/25-hour days) and bind two UTC parameters. Stays sargable. The `date_eq/gt…` operators (`:3983-3988`) currently assume a client-local midnight instant, so the client must send the day string only. DATE columns: "today" = app-zone date, no conversion.
- Group-by (`RecordRepository.cs:3278-3304`, `InMemorySummarizer.cs:430-472`): bucket DateTime in the app zone. In SQL use `AT TIME ZONE 'UTC' AT TIME ZONE <windows id>` (SQL Server wants Windows zone names, so the resolver needs an IANA→Windows map) and use `TimeZoneInfo` in the in-memory path. Not sargable, but group-by already scans; measure at 10M rows (see `run-report-10m-scale`). Add an Hour mode only if wanted (none exists today).
- Charts: frontend labels use `timeZone:'UTC'` (`core/utils/chart-config.util.ts:231-257`); switch to server-supplied bucket labels or the app zone.
- Export (`ExportReportQueryHandler.cs:437-450,456-490,502-537`): CSV/XLSX write server-culture `ToString()` of the raw UTC value; format DateTime in the app zone with the app date format, Date and Time as-is.
- Search: Azure AI Search stores `DateTimeOffset` (`AzureSearchService.cs:243`, `SearchSlotResolver.cs:304-324`) and needs no index change; only filters change: `ODataFilterBuilder.cs:219-222` day windows use the app zone. Date (zone-less) stays the UTC date midnight. SQL quick-text search casts to nvarchar (`RecordRepository.cs:3856`): decide whether to match the displayed (app-zone) text.
- Result cache: key includes a zone version.
- Server display text: `DisplayValueFormatter.cs:81-84,329-352` (and its use in `FieldValueConverter.cs:107`, `RelationalProjector.cs:1082`, `GetParentOptionsQueryHandler.cs:472`) formats in the app zone; replace `DateTime.Today` (server-local) with the app-zone date; `PipelineAuditFormatter.cs:1594` replaces `.ToLocalTime()`.

### Phase 6 — Integrations and defaults
- Quickbase-compatible API: REST write of a zone-less ISO string reads it in the app zone (`QbInputValues.cs:31-47`, `QbRecordService.cs:262-272`); keywords `today`/`N days ago` use the app-zone date (`QbInputValues.cs:17`, `QbRecordService.cs:40,433`); where-clause relative keywords come through the Phase 5 helper; epoch ms in `where` re-check (`QbWhereParser.cs:43-48`); `QbFieldShape.cs:118,121` hard-codes `displayTimezone=false`.
- Imports: fallback chain becomes mapping zone → app zone (today: mapping → browser `X-Time-Zone` → "as written, as UTC", `ImportDateFormats.cs:66-80`, `ImportPlanBuilder.cs:499`). Scheduled/API/XML imports then match the UI path (today they store wall clock as UTC, `ImportRunSince.cs:24`, `QbXmlImportActions.cs:186`). Decide whether the browser zone may still override for manual runs. Pipeline CSV step `CsvImportStep.cs:362-369`.
- QBL/app import: the mapper must use the shared resolver and `QbTimeZone`'s larger known-names map (the mapper only hard-codes Eastern, `QblAppTableMapper.cs:55-69`); add an applier test that an imported app keeps its zone. `QblJinjaFormula.Timezone` (`:415-450`) falls back to the app zone for names it does not know.
- Pipelines and schedules: new schedules default to the app zone instead of the hard-coded `"UTC"` (`PipelineSchedule.cs:18`, `PipelineSchedulerWorker.cs:199`, `ImportSchedule.cs:37`, `ConnectedTableHandlers.cs:130`, `ConnectExistingTableHandler.cs:150`, `PipelinesController.cs:473`, `UpdatePipelineScheduleRequest.cs:15`) and the UI defaults (`pipelines-list` 'America/Los_Angeles', imports/connected tables browser zone). Existing rows keep their stored zone, so no data migration. `RelativeFilterDate` throws on unknown ids while `TimeZoneMapper` silently falls back to UTC: unify the policy (validate on save, fall back to the app zone).
- Pipeline email/Scriban `now` and `format_datetime` (`PipelineEngine.cs:5475-5481`): D6.
- Attachments `uploadedOn`, audit CSV, Service Bus messages: UTC instants, no change.

### Phase 7 — Frontend (beyond Phase 1 and 2)
- `core/services/app-formatting.service.ts:326-371`: `formatDate` must take the zone. Angular's `formatDate` accepts only fixed offsets like `+0530`, not IANA names, so use `Intl.DateTimeFormat` with `timeZone`. `hideYearIfCurrent` compares against "now in the app zone". The time part is hard-coded `' h:mm a'` (`:364`): honour the field's `use24Hour`.
- New `AppZoneDatePipe` replacing the Angular `date` pipe on record-related timestamps: `add-record.component.html:335`, `app-audit.component.html:68,97`, `pb-file-input.component.html:173,236`, `table-report-view.component.html:1317,1467,2355,2380,2439`, `field-detail.component.html:130,719,944`, `pipeline-builder.html:298,387-388`, `page-detail.component.html:76`, `app-variables.component.html:59`, plus pipeline activity/list views and the apps list/dashboard. `field-detail.component.ts:162` (`asUtc`) goes away once the API always sends `Z`.
- Move browser-local "today" logic to an app-zone helper: form rules (`form-renderer.component.ts:1908,1923,2044-2102,2215-2223`), defaults (`:2315-2321`), `pb-datepicker` shortcuts (`:333-343`), filter value previews (`pb-filter-value-control.component.ts:195-214,254-319`), embedded child records (`embedded-child-records.component.ts:463,506-513`), client group-by (`table-report-view.component.ts:3020-3038`), audit default range (`app-audit.component.ts:114-115`).
- `core/api/services/formula.service.ts:126-141` (`toFormulaValues`): send true instants for DateTime; `action-button.component.ts:209` `clientNow` becomes a UTC instant.
- Pipelines (`pipeline-relative-date.component.ts:34`, `pipeline-filter-helpers.ts:210`, `pipeline-relative-period.component.ts:25`), imports (`import-builder.component.ts:566-570`, `import-mapping-grid.component.ts:118`, `imports.service.ts:28,70,91` `X-Time-Zone`), connected tables (`connected-tables.models.ts:266`, `connected-table-wizard.component.ts:127`, free-text zone in `connected-table-settings.component.html:147`, `date:'medium':'UTC'` displays): default to the app zone.
- Unify the two filter conventions (record writes send wall clock + fake `Z`; DateTime filters send a true instant via `toISOString()`: `pb-filter-value-control.component.ts:179`, `pipeline-filter-helpers.ts:253`, `value-source-input.component.ts:132`). After Phase 2, all DateTime values on the wire are UTC instants and day filters send the day string.
- Optional new UI: record footer in the browser zone ("Created on … GMT+5:30"), `ShowTimeZone` field setting (D7).

### Phase 8 — Existing data (DROPPED 4 Dec: UAT is the only environment, per D1)
The user confirmed UAT is the only environment with real data, so this phase is not built and Phase 0's census is only a count query. The text below is kept in case production data appears before launch. Background job per app (invariant #10): per DateTime column, rewrite rows identified as wall-clock to UTC, idempotent via a per-field marker, with a dry-run report and an export first. System columns (`CreatedOn`, `ModifiedOn`) are already true UTC and untouched. Date, Time, DateRange untouched.

---

## 5. Suggested PR slicing

1. **Foundation** (Phase 1 backend + frontend): resolver, migration 109, validated update, zone dropdown, central formatting load. No behaviour change except fixing the zone reset.
2. **Server-side resolution** (Phases 3, 4, 5 server part): formula options factory and zone-aware functions, relative dates, day windows, group-by, daily refresh, cache keys, export, display text. Behaviour changes only for apps whose zone is not UTC.
3. **Wire contract** (Phase 2 + Phase 7): typed UTC writes, `Z` on reads, frontend pickers/pipes/relative dates. Backend and frontend must deploy together.
4. **Integrations and defaults** (Phase 6): Quickbase API, imports, QBL, pipelines, schedules.
5. **Data migration** (Phase 8) with the census output.

Dependency order: 1 → 2 → (3 and 4 in parallel; 3 before the data migration) → 5.

### 5b. Rough effort (a guess, one developer, including tests; no velocity data behind it)

| PR | Content | Rough size |
|---|---|---|
| 0 | Census count + SQL offset test + `Date` return format + cache-version check | 0.5 day |
| 1 | Foundation: `AppTimeZone`, migration 109, validated update (fixes the zone-reset bug), dropdown, central formatting load | 3–4 days |
| 2 | Server-side resolution: options factory, zone-aware functions, daily refresh, zone-change rebuild, relative dates, day windows, group-by, export, display text | 6–8 days |
| 3 | Wire contract: typed UTC writes, `Z` on reads, frontend pickers/pipes/relative dates (backend + frontend together) | 5–6 days |
| 4 | Integrations: Quickbase API, imports, QBL, pipelines, schedules | 4–5 days |
| 5 | Data rewrite job | Dropped (UAT only, D1), 0 days |

Total about 3–4 weeks (a little less now that the rewrite is dropped). PR 2 and PR 3 carry the risk; PR 1 can ship alone and is safe.

### 5c. Acceptance scenarios (the feature is done when these pass end to end)

1. **Deadline:** an app in Australia/Sydney, `Can Sign Until = ToTimestamp(WeekdayAdd([Start Date],1), ToTimeOfDay("11:59 pm"))`. One stored instant; a US viewer sees the same instant on the same app-zone wall clock; nothing shows as expired early.
2. **Typing from another country:** a user whose browser is in India types a Date/Time into an Eastern app: the stored value is the Eastern interpretation in UTC (`07:30 AM` → `12:30Z`), not the browser's.
3. **Zone change:** Eastern → Sydney → Hawaii → Eastern. Instants and Date/Time-of-Day never change; `Today()` follows the zone; `ToDate`/`Hour` follow it; `ToTimestamp(date, time)` columns are rebuilt without saving records; after returning to Eastern every value equals its original.
4. **Same input, every path:** UI, REST, XML, import, pipeline and button action store the same UTC value for the same input.
5. **Zone-reset bug:** saving App Properties never changes the zone unless the user changed it.

---

## 6. Test plan

- DST: spring forward (2026-03-08 02:30 Eastern does not exist), fall back (2026-11-01 01:30 Eastern is ambiguous), 23- and 25-hour days in day windows and group-by. Expected results follow D11 and the measured Quickbase vectors for Eastern: `2027-03-14 02:30` → `06:30Z` (01:30 EST), `2027-11-07 01:30` → `05:30Z` (01:30 EDT). Repeat for one southern-hemisphere zone (Sydney) and a half-hour-DST zone (Lord Howe) before locking D11.
- Measured Quickbase vectors (Eastern, from the 4 Dec live test): `2026-11-15 07:30` → `12:30Z`; `2026-07-15 07:30` → `11:30Z`; `Today()` at `2026-12-04T06:40Z` = 2026-12-04 in Eastern and Sydney, 2026-12-03 in Hawaii; with `DT In = 12:30Z`: `Hour(ToTimeOfDay)` = 7 Eastern / 23 Sydney / 2 Hawaii; `ToDate` of `2027-03-14T06:30Z` = 2027-03-14 Eastern, 2027-03-13 Hawaii.
- Zones: Eastern, Pacific, Arizona (no DST), Asia/Kolkata (+5:30), UTC, and one half-hour-DST zone (Lord Howe).
- Boundary rows: 23:30 UTC and 00:30 UTC on both sides of an app-zone midnight for `ToDate`, "today", "on <day>", group-by Day/Week/Month, daily refresh.
- Zone change: stored instants unchanged, stored formula columns rebuilt, report cache invalidated, unique formulas re-checked, audit event written.
- API vs UI vs worker equivalence (invariant #3): the same input through the UI path, REST, XML, import, pipeline, and button action gives the same UTC value.
- Quickbase parity vectors from the live measurements in `QbTimeZoneTests.cs`, plus `ToTimestamp([Start Date],[Start Time])` and `ToDate([Date Created])`.
- Tests that pin today's behaviour and must be updated: `Formula.Tests/EvaluatorTests.cs` (`:41-45,59-71,114-115,150-174,252-262,277-281`), `FormulaQuickbaseParityTests.cs:15-19`, `QbFieldValueRulesTests.cs:47-65`, `QbWhereParserBlankAndDateTests.cs:32`, `QbReviewFixTests.cs:14`, `ImportDateFormatTests.cs:166-183,353-398`, the Compute tests (`Phase3RulesAndGraphTests.cs`, `Phase5FormulaChainTests.cs`, `RuntimeFieldUsageScannerTests.cs`, `StoredFormulaAndChainTests.cs`), pipeline/import schedule tests, and the frontend specs (`grid-cell-value.spec.ts`, `formula.service.spec.ts`, `import-mapping-rows.spec.ts`, the pipelines specs listed in the audit).
- Coverage gaps to fill: `app-formatting.service` (`formatDate`, `parseStrict`), `pb-datepicker`, `chart-config.util`, the date logic in `table-report-view`, `BuildGroupByExpr`.

---

## 7. Risks

- **Mixed existing DateTime data (highest if any production data exists).** Decision D1 and the census decide how much is wrong today; a wrong guess shifts UI-entered values by the zone offset. Not an issue if UAT is the only environment and Phase 8 is skipped (the cost is a few UI-typed test values that display shifted).
- **Stale zone-dependent stored values after a zone change** if the rebuild (D9) is missed or partial: this is exactly Quickbase's observed flaw, so the rebuild needs its own test and progress/failure reporting.
- **Frontend and backend must ship together** for the wire contract; an old client against a new server would send fake-`Z` wall clock that the server then treats as UTC.
- **SQL group-by performance** with `AT TIME ZONE` at 10M rows; keep filters sargable with C#-computed UTC bounds.
- **SQL Server wants Windows zone names**; the resolver needs a tested IANA→Windows mapping on Linux hosts (ICU).
- **Zone change cost**: recomputing every zone-dependent stored column on large tables; needs the existing background job path and progress reporting.
- **CLAUDE.md is stale** (still says formulas, imports and reports are out of scope); update it with the time-zone rules when this lands.

---

## 8. As built (4 Dec 2026)

Everything below is committed locally and nothing is pushed. Phase 8 (data rewrite) was dropped: UAT is the only environment, so the cutover is single and no stored value is rewritten.

**Deploy order.** Run migration 109 (`meta.App.TimeZoneId`, `dotnet run -- migrate tenants`) before the API. Then deploy the backend commits and the frontend together as one cutover: an old client against the new server sends a wall clock that the server now reads in the app zone. Migration 110 then puts every app back on UTC (decision 4 Dec: all apps stay on UTC for now, so the zone 109 copies from an app's Formatting JSON is overwritten). Choose a zone per app later in App Properties, for example Eastern for UAT app 9; changing it rebuilds the app's zone-dependent stored columns in the background.

**Backend commits (in order):** `993b4eab` foundation (`AppTimeZone`, migration 109, App Properties field) · `1b4fa7c6` central write/read, formula engine, hosts · `ea6ee312` stored columns follow the zone, `DateFilterZone` · `b2aac860` group-by, export, display text, type conversion, Quickbase `where`, encrypted-row filter · `14702ac1` server-side form rules · `e2a3c1d5` pipelines (value parsing, audit, Date defaults) · `043c038e` Quickbase REST input values and query text · `f7b3632b` imports · `c01a9fa4` schedule defaults (pipeline schedule, connected tables) · `fc91183e` summary formulas, mass update, calculated references · `0206d0ad` audit day range.

**Frontend:** `core/utils/app-time-zone.ts` is the one place that converts. A picker `Date` holds the app zone's wall clock in its local fields. Filters and records send zone-less wall-clock text (`toWallClockIso`); pipelines, which expect instants, send `appZoneWallToInstantIso`. Day-range screens (audit, import history) ask in app-zone days through `appZoneDayStartIso` and `appZoneNextDayStartIso`. Grid rules, relative-date pickers, import and connected-table schedule defaults and the report view's date-only filters all read the app zone.

**Deviations from the plan**
- D6: a pipeline Date field's "today" default is the app zone's today, not UTC's.
- A saved pipeline filter instant picked earlier in some other browser zone now displays as the app zone's wall clock (no data rewrite, by decision).
- Imports: a zone-less Date & Time in a file now means the app zone (it was the browser zone, or UTC). A zone chosen on the mapping line still wins; the browser zone is no longer sent or read (`X-Time-Zone` removed). QBL and PBL imports that name a source zone keep it.
- Audit log day filters are app-zone days.
- Left alone on purpose: QBL Jinja `|timezone()` (fixed zones named in the template) and Quickbase's per-field `displayTimezone` flag.

**Not measured:** Sydney daylight-saving rules are derived from the same code as Eastern, not checked against Quickbase (no more Quickbase access by decision). The 10M-row group-by with `AT TIME ZONE` has not been timed.

**Known test failures that are not from this work:** three unit tests (`AppImportJobTests.Policy_OnlyFilesOverThreeMegabytesRunInBackground`, `ImportAppFromPblCommandHandlerTests.HandleAsync_CleanFormula_CreatesFormulaFieldAfterScalarFields`, `AesGcmParityTests.Decrypt_speed_and_allocations_old_path_against_new`) and 32 Imports.Tests that need SQL Server.

**Shared files with another session's uncommitted work:** `RunReportQueryHandler.cs`, `Program.cs`, the formula files (`DateFunctions`, `EvaluationOptions`), `ConnectedTableHandlers.cs`, `ImportRunHandlers.cs`. My hunks were staged one by one; check the tree before committing there.

**Still open:** a progress display for the zone rebuild in App Properties (the rebuild runs in the background, with no progress shown); a first-day-of-week setting (D8).
