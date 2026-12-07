# Redis on the server and the cached hot paths (branch feature/PB-redis-hot-paths)

## 1. Server settings checklist (Azure App Service → Configuration → Application settings)

App Service uses `__` for `:`. Set these on **every** API instance and on the ComputeWorker container app.

| Setting | Value | Why |
|---|---|---|
| `MetadataCache__Enabled` | `true` | Kill switch (false = every read from SQL). |
| `MetadataCache__SharedVersions` | `true` | Needed for more than one instance. Without it, security groups (Access, UserPermissions, Sessions, Users, Tenants, UserTokens, ConnectedTables) have no versions to confirm and are read from SQL every time. |
| `MetadataCache__Redis__Host` | `<name>.<region>.redis.azure.net:10000` | **Production way**: Entra ID with the app's managed identity, TLS on. The identity needs the Redis data access policy (Data Owner/Contributor). |
| `MetadataCache__Redis__ManagedIdentityClientId` | client id, or leave empty | Only for a user-assigned identity. |
| — or — `MetadataCache__Redis__ConnectionString` | `host:10000,password=…,ssl=True,abortConnect=False` (from Key Vault) | Key-based alternative. Do not set both. |
| `MetadataCache__Redis__InstanceName` | leave empty | Default `powerbase:{environment}:`, so UAT and prod can share one Redis. |
| `MetadataCache__UseInMemoryCache` | see §2 | |
| `MetadataCache__L2TimeoutMs` | `100` (default) | One slow read past this turns L2 off for 30 s on that instance (the log says "Metadata L2 cache (Redis) unavailable", with what the call waited for: see "Redis at start-up and the timeout log"). Raise to 200–300 only if that log shows slow calls that are not at start-up. |
| `MetadataCache__L2ConnectBudgetMs` | `10000` (default) | Longest the start-up warm-up waits for the Redis connection before the instance takes traffic anyway. |
| `MetadataCache__WarmAppPermissions` | `true` (default) | Opening an app loads that user's permission entries for it in the background (see "Permission warm-up when an app is opened"). `…__WarmAppPermissionsBudgetSeconds` (30) and `…__WarmAppPermissionsParallelism` (4) tune it. |
| `ResultCache__Enabled` | `true` | Report result cache (Summary, Chart, and Table reports in encrypted and unencrypted apps; kept `TtlSeconds` (60 s by default), or `StableTtlSeconds` for Table-scope answers that do not depend on the clock). Only works with Redis configured. |
| `ResultCache__Scope` | `Table` | Summary and Chart always use tenant scope. For Table reports: `Tenant` = any data write in the tenant database; `Table` = a write to a table the report reads (its own and the tables behind its references, lookups, summaries, formulas). Use `Table` for a busy tenant. Falls back to `Tenant` when the database will not tell per-table write times. See "Result cache per table". |
| `ResultCache__WriteQuarantineMs` | `1500` (default) | Table scope: an answer is stored/served only when none of its tables was written in the last this many ms. |
| `ResultCache__DependencyTtlMinutes` | `10` (default) | Table scope: how long the learned table list of a report question is remembered. |
| `ResultCache__TtlSeconds` | `60` (default; at least 1, no ceiling in code) | The **short** lifetime of a stored answer, in seconds: used for answers that move with the clock (`Now()`, `Today()`, relative-date filters) and for everything under `Tenant` scope. |
| `ResultCache__StableTtlSeconds` | `60` (default = no change; at least 1, no ceiling in code) | Table scope only: the lifetime of every answer that did **not** read the clock (see "Result cache per table", lifetime class), in seconds: `1800` = 30 min, `3600` = 1 hour. Also cut at the next UTC midnight. |
| `ResultCache__Prefetch__Enabled` | `false` (default) | Next-page prefetch of Table and paged Summary reports: after page N is shown, the next pages are read in the background (same user, same page size as that request) into the result cache, so "next page" is a cache hit. Needs `ResultCache__Enabled`. Answering a prefetched page prefetches further ahead. See "Next-page prefetch of Table and paged Summary reports". |
| `ResultCache__Prefetch__PagesAhead` | `1` (default) | Pages kept ready after the one shown (0 = off, at most 10). |
| `ReadReplica__Enabled` | unchanged | Independent of Redis. Cache versions are always read from the primary. |
| `ServerTiming__Enabled` | `true` (default) | Needed for the measurements in §4. |

`MetadataCache:Provider` / `RedisConnectionString` / `AzureCacheConnectionString` still work, but `Redis:Host` or `Redis:ConnectionString` is the supported path.

**Migrations.** `meta.CacheVersion` must exist in the control DB (`database/migrations/control/019_create_cache_version.sql`) and in every tenant DB (`tenant/104_create_cache_version.sql`). If it is missing, every security group fails closed (SQL every request, a warning per request "Cache versions of tenant … could not be read"). Check:

```sql
SELECT OBJECT_ID('meta.CacheVersion');  -- run in the control DB and in each tenant DB: must not be NULL
```

No new migration in this branch. The new groups are created as rows on their first bump.

## 2. UseInMemoryCache: decision

The default stays `false` (decision 2026-11-27), but **switching it on is safe and is the bigger latency win**:

- With it off, every cached key is one Redis round trip (~1–3 ms each, in sequence). `/apps/{id}/permissions` reads ~10 keys, a record list ~15.
- With it on, each request still reads the shared versions from SQL once per tenant (CacheVersionScopeMiddleware, also now for parallel uses, see §3), and a moved version drops the group at once. So an in-memory copy is never used after a committed write on another instance. Hits then cost ~0 ms.
- `VersionCheckIntervalMs` only applies outside a request (background loops). Leave it at 1000.

Keep the versions in SQL (`SqlCacheVersionStore`), not Redis. They are the fail-closed proof for permissions and must survive a Redis outage. They cost 1 query per tenant per request (plus 1 on the control DB for the global groups), visible as `cache-sync` in Server-Timing.

## 3. What changed

### Diagnostics
- `Server-Timing` now carries (only what happened):
  - `cache-sync;dur;desc="n"` — the shared-version reads.
  - `cache-l1;desc="hits"`.
  - `cache-l2;dur;desc="Xhit/Ymiss"` — Redis.
  - `cache-sql;dur;desc="n"` — cache misses answered by SQL, `(k bypass)` when not cacheable.
  - `db-conn;desc="Ntenant/Mcontrol"` — every SQL connection the request opened, cached or not. This is the number to compare before/after.
- Files: `CacheRequestStats` (Application/Common/Caching), `MetadataCache`, `ServerTiming`, `ServerTimingMiddleware`, `TenantConnectionFactory`, `ControlConnectionFactory`.

### Correctness fixes found on the way
- `CapabilityRepository` rewrote `meta.AppRolePermission` without dropping the cached `appperms:` entries. A removed capability kept working until the 24 h TTL. It now drops Access first.
- Parallel cache uses in one request (Task.WhenAll) could answer before the request's shared-version read finished. `CacheVersionScope.SyncOnceAsync` now makes them all wait for that one read.
- `AppRepository.SetQuickbaseIdsAsync` changed cached apps/tables without invalidating them. `AppRoleRepository.UpdateNameAsync` and `SetHomePageAsync` did not drop Access. `AppUserRepository.CreateAsync` in a transaction used the short quarantine.
- Copy App drops Apps before `usp_FinishAppCopy` (Draft → Active) and Apps/Ids on discard.

### New cache entries (group → key → dropped by)
| Group | Key | Read by | Dropped by |
|---|---|---|---|
| Access | `rolename:{app}:{user}`, `rolenames:{app}:{user}` | /permissions, /my-roles | AppUser/AppRole/Group writes (role rename now too) |
| Access | `tableperms:{role}`, `fieldperms:{role}`, `recordfilters:{role}` | /permissions | AppRolePermission writes, field writes, **table writes** (TablesChanging now drops Access) |
| Access | `navpages:{app}:u{user}` | page nav | every page write, role assignments, role home page |
| Access | `rolecodes:{role}`, `roleexcl:{role}` | table-scoped builder checks (`HasTablePermissionAsync`), /permissions (table-scope denials), Roles screens | role permission writes (AppRole, Capability), table-selection writes, table writes |
| Access | `apptables:{app}` | role save (Table selection checks) | table writes |
| Access | `fieldpermrows:{role}:{table}` | Roles > Field permissions screen | field-permission writes, field and table writes |
| Access | `uisettings:{role}` | /permissions (User interface settings, every app entry) | role UI settings save (**`SetUiSettingsJsonAsync` now drops Access — it did not before**), role delete |
| Access | `role:{publicId}`, `roledetails:{app}`, `manageable:{role}` | permission check of every role endpoint, role / user-management handlers, home page resolution, `UserRoles()` | every AppRole write, role permission and hierarchy writes, page writes (home page) |
| Access | `rolepublicid:{app}:{user}` | form and default-report resolution, user-management handlers | role assignments, group and role writes |
| Ids | `reporttable:{report}`, `formtable:{formId}` | table-scoped permission check (report and form rules) | report delete, every form write |
| Access | `warmed:{app}:u{user}` | marker of the app-open warm-up (below): "this user's entries for this app were loaded" | every Access write (so the next app entry loads again) |
| Access | `visiblereport2:{report}:u{user}`, `firstvisiblereport:{table}:u{user}` | report open / run, default report of a table (every table open) — role-scoped report visibility, per user; "not visible" / "no report" is cached too | report writes (create, update, default, delete, form overrides, report roles), role assignments, group and table writes |

### Permission reads that answer "none" (key change)
The cache stores **nothing for a `null` answer** (neither L1 nor Redis). Most roles have no Custom Rules, so `GetRecordFilterAsync` / `GetModifyRecordFilterAsync` answered `null` and went to SQL on every record read (two queries per role); the same held for `GetTablePermissionAsync` (no row) and `GetByAppAndUserAsync` (a user who is in the app only through a group has no AppUser row). These answers are now wrapped (`CachedValue<T>`), so "none" is cached too. Keys changed with the shape so an entry written by the previous build is never read as the new one (an empty wrapper would mean "no rules" = wider access):

| Was | Now |
|---|---|
| `recordfilter:{View\|Modify}:{role}:{table}` | `recordfilter2:{View\|Modify}:{role}:{table}` |
| `tableperm:{role}:{table}` | `tableperm2:{role}:{table}` |
| `appuser:{app}:{user}` | `appuser2:{app}:{user}` |
| `report:{report}:u{user}` (a report the user may not see was never cached) | `visiblereport2:{report}:u{user}` |

The old entries are not deleted; they expire with the 24 h TTL (or the next Access write drops the group).

### Permission reads deliberately left uncached
- `CountRolesWithNoneAccessForFieldAsync`, `NameExistsInAppAsync`: write-time invariants and uniqueness checks; a stale answer there would corrupt data, and they are not hot.
- `GetUserEffectivePermissionsAsync` (Groups screen): joins app and group names, which other writes change without dropping Access.
- App user listings, pickers and counts (`ListByApp*`, `CountByApp`): paged and filtered, high key cardinality, not permission checks.
- `AppUser.GetByPublicIdAsync` / `GetByAppUserAndRoleAsync`: assignment lookups made by write handlers right before they write.
- `RequirePipelineEditAsync` / `RequirePermissionByPipelinePublicIdAsync` read the pipeline itself, whose `IsActive` flips with every switch.
- `AuditLogAccess` (Audit Logs screen, admin only, one request per screen load): its table list is `AppTableRepository.ListByAppAsync` (tables joined with their fields, shared with the imports); the per-table field lists and access checks inside the loop are cached. `AuditRepository.FindRecordLogScopeAsync` reads `audit.ActivityLog` by record id (high cardinality, audit data).
- `FormRuleRepository.GetByPublicIdAsync` (form-rule builder endpoints only) and the default-report lookups that are not about who may see what (`GetDefaultByTableAsync`, `BelongsToTableAsync`, report `GetByPublicIdAsync`).

### Permission warm-up when an app is opened
Permission entries are keyed by app / role / table / user and shared by everyone with the same role, so after the first read they are answered from Redis. To make that first read happen before the user needs it, **opening an app loads, for that user and that app only, everything their permission checks there will read**:

- Trigger: `GET /apps/{id}/permissions` (made on every app entry). After the answer is built, `IAppPermissionWarmer.QueueWarmUp(appPublicId)` starts the load on a background thread, in a scope of its own that carries the request's tenant and user identity (`BackgroundAppPermissionWarmer`). The request never waits for it and never sees its failure. Nothing is loaded at sign-in or `select-tenant`: no app is chosen yet, and the request there has no tenant.
- What it loads (`AppPermissionWarmUp`): **app level** — the whole `/permissions` answer (role, permission codes, every role's table / field / record-rule lists, table-scope denials, interface settings), the user's role names and role id, the page navigation (`navpages`) and the table navigation (`nav`); **table level, for every table of the app** — the table, its fields, the user's access to it (view / modify scope, Custom Rules, field access per role: `tableperm2`, `recordfilter2`, `fieldperm…` entries) and the report they land on (`firstvisiblereport`). A Super Admin gets the app level only.
- Marker: the load is itself one entry, `warmed:{app}:u{user}` (Access group). While it stands the next app entry loads nothing; any permission write drops the Access group and with it the marker, so the next app entry loads again. A failed, cancelled or timed-out load leaves no marker (and what was loaded stays loaded).
- Limits: one start per user and app per 10 s (page reloads, several tabs); at most `WarmAppPermissionsParallelism` tables at a time (default 4); stops after `WarmAppPermissionsBudgetSeconds` (default 30) — what is not loaded by then is loaded by its first read, as before. Not started for user tokens, PowerFlow runs, a request without tenant or user, or when nothing is stored (`MetadataCache__Enabled=false`, or neither Redis nor `UseInMemoryCache`).
- Settings: `MetadataCache__WarmAppPermissions` (default `true`, the switch), `MetadataCache__WarmAppPermissionsBudgetSeconds`, `MetadataCache__WarmAppPermissionsParallelism`.
- Cost: for a role nobody has loaded since the last permission write, a few queries per table (its fields, the role's access and rule rows, report visibility) plus the app-level reads, in the background; for every later user of that role it is Redis reads only. Records themselves are not cached: only permission, role and navigation data.
- Not covered by it: the sign-in entries every request needs (session, sign-in identity, tenant role) — they are cached by the first request after sign-in, as before.
| UserPermissions (global) | `tenantrole:{user}:{tenant}` | JwtMiddleware (API tokens) | TenantUser/TenantRole writes (unchanged) |
| Users (global, security) | `signin:{user}` (no password hash) | JwtMiddleware, current user public id | UserRepository writes, Admin activate/system role |
| Tenants (global, security) | `id:{tenant}` | /permissions (Code Pages) | Admin status / Code Pages, provisioning |
| UserTokens (global, security) | `hash:{sha}`, `apps:{tokenId}` | JwtMiddleware (pb_ut_) | create, status, revoke, rotate, details (not last-used) |
| Ids | `tableid:`, `form:`, `formrule:`, `page:` | GetByPublicId / membership checks | deletes (+ form/rule/page writes) |
| Apps | via Ids + `id:` | AppRepository.GetByPublicIdAsync | AppsChanging |
| Tables | `nav:{app}`, `aliases:{app}`, by public id | nav, formulas | TablesChanging. Table detail reads the live RecordCount (`GetRecordCountAsync`). |
| Fields | `app:{app}`, `pub:{field}` | ListByApp / GetByPublicId | FieldsChanging + conversion/encryption services |
| FieldTypes | `all` per tenant | field type lookups | migrations only (TTL backstop) |
| Variables | `app:{app}` | formulas, pipelines | create/update/delete |
| Forms | `form:`, `table:`, `pages:`, `layout:`, `rules:form:`, `rules:table:`, `gridedit:runtime:`, `gridedit:applied:` | form render, rule runs, grid edit | every Form/FormRule write, grid-edit config, field and table writes |
| ConnectedTables (security) | `tables` | connected-table write filter | create / soft-delete (replaces the 30 s per-instance static cache) |

`GetAppPermissionsQueryHandler` now runs its independent reads and the per-role lists in parallel.

### Next-page prefetch of Table reports
Paging a Table report is one database read per click. With **`ResultCache__Prefetch__Enabled=true`** (and the result cache on), the API reads the next pages ahead of the click:

- Trigger: `GET/POST /reports/{id}/run` for a **Table** or **paged Summary** report. After a page was read from the database (miss) or answered from the cache (hit), `IReportPagePrefetcher` queues the next **`ResultCache__Prefetch__PagesAhead`** pages (default 1, at most 10) on a background thread in a scope of its own that carries the request's tenant and user (`ReportPagePrefetcher`, same pattern as the permission warm-up). The request never waits for it and never sees its failure.
- Page size: the one the user asked for on that request (the page size is part of the question, so a prefetched page is only ever a hit for a request that asks the same).
- Key: exactly the key of the browser's request for that page. The web app asks for a later page of the same list "paging only" (`skipCount` + `skipTotals` = true), so the prefetch asks the same question with the page changed and those two flags set (`served with { Page, SkipCount = true, SkipTotals = true }`). Filters, sort, quick search and everything else are copied from the page just shown.
- Rolling: answering a prefetched page (a hit) queues the pages after it again; a page already in the cache is skipped. The last page is known from the total (first page) or from a page with fewer rows than the page size; a full last page costs one extra empty read.
- Freshness is the result cache's: entries live ≤ 60 s. With `ResultCache__Scope=Tenant` the key holds the tenant database's rowversion counter, so **any** data write in the tenant drops every prefetched page; with `Table` only a write to a table the report reads does (see "Result cache per table"). The next click then reads fresh data. Per user (the key holds the user); never shared. A page is not stored while a write is open, masked, "preparing", or larger than `ResultCache:MaxBodyBytes` (and a too-big page ends the job).
- Joining: a click on a page that is being read ahead right now waits for that read (same key = same data version) instead of reading the page again (`pb.result_cache.lookups{outcome=prefetch-joined}`).
- Limits (best effort, extra jobs are dropped, `prefetch-skip-busy`): `…__MaxConcurrent` jobs per API instance (4), `…__MaxConcurrentPerTenant` (2), `…__BudgetSeconds` per job (30); pages of a job are read one after the other. Not started for user tokens, PowerFlow runs, or without Redis / with read replicas (the cache is off then).
- Cost: each page read ahead is a full Table report page read, whether or not the user clicks next. Keep `PagesAhead` small; watch `prefetch-stored` against hits on the pages after it.
- Metrics: `pb.result_cache.lookups` outcomes `prefetch-stored`, `prefetch-joined`, `prefetch-skip-busy`.

### Result cache per table (`ResultCache__Scope=Table`)
With `Tenant` scope a stored report answer is dropped by **any** data write in the tenant database (the key holds `@@DBTS`). On a tenant with hundreds of people online that moves every few milliseconds, so a page is almost never still valid when the next request or prefetched page asks for it. With `Table` scope the answer depends only on the tables it was built from:

- **Which tables** (the dependency list): learned, not declared. A run of a report question is made inside a `ReportReadScope`; `SqlReadTracker` listens to SqlClient's command events and adds every `data.*` table the command text names (the report's table, parent tables behind references and lookups, child tables behind summaries, tables read by cross-table formula functions). The `rt.*` runtime-field-cache tables are **not** tracked (see the runtime cache point below). So nothing has to be kept in step with the formula or relationship code. The list is kept per tenant, user, report, metadata version and question *shape* (the question without page and "paging only" flags, so every page of one list shares it): in the process for `DependencyTtlMinutes` and in Redis (`rrd:` keys) for the other instances. The **first** run of a shape is not stored (it only learns the list); from the second on it is keyed and stored. A field, relationship or permission change moves the metadata version and the list is learned again.
- **The version**: per table, the newest user write in `sys.dm_db_index_usage_stats` (`last_user_update`) — every writer moves it (API, imports, delete jobs, pipelines, the compute worker), with no bump in any write path — plus the database process start time (a restart or failover empties that view, and an old stamp must not come back). One query on the tenant database replaces the `@@DBTS` query. Key: `rr:t{tenant}:u{user}:s{hash of the stamps}:r{report}:{hash}`.
- **Open writes**: the stamp moves when a statement runs, not when it commits, so (the `MIN_ACTIVE_ROWVERSION` check of the tenant scope has no per-table equivalent) an answer is stored or served only when none of its tables was written in the last `WriteQuarantineMs` (1.5 s). A table written more often than that is not cached at all (it would be stale before it was read). A transaction that stays open longer than the quarantine between its statements can still leave an old answer for up to the 60 s TTL.
- **Safety nets**: the run's reads must stay inside the learned list, else the list is widened and that answer is not kept; a run with no tables observed (for example answered from the search index without SQL on a data table), an unreadable command (`ReportReadSet.Incomplete`) or no read scope is never learned from or stored; if the database refuses the view (`VIEW DATABASE STATE` missing, unsupported) the cache uses the tenant-wide key for the next 5 minutes (`skip-table-versions`, one warning in the log). Reads outside `data` (metadata, users, the `rt` runtime cache) are covered by the metadata versions and the 60 s TTL as before. Quick search and grid paging answered by Azure AI Search follow the same rule as before: they are as current as the index.
- Needs `ResultCache__Enabled=true`, the API restarted after changing the scope (the listener starts at start-up), and the API's database user able to read the two views: `GRANT VIEW DATABASE STATE TO [user]` (`VIEW DATABASE PERFORMANCE STATE` on newer engines) in each tenant database. Without it every lookup falls back to the tenant-wide key, as above. Off by default.
- **Runtime field cache** (`RuntimeCache__Enabled=true`): every report run reads `rt.RuntimeFieldCacheState/Read/Outbox` to see which runtime fields are ready, and **every record write anywhere in the tenant inserts a row into `rt.RuntimeCacheOutbox`** (the worker deletes it again). As dependencies those tables would tie each report to every write of the tenant (this was found on UAT on 3 Dec: a same-value edit of a record in an unrelated table dropped all cached pages). So they are not tracked; instead `RuntimeFieldCacheStore.ReadyFieldsAsync` records the tables the *ready* cached fields were worked out from (`rt.RuntimeFieldCacheRead.ReadTableId` → `data.t_<id>`), which is what the cached values depend on. A ready field that reads "any table" (`ReadTableId = 0`) marks the run incomplete, so such an answer is not cached per table (`skip-read-set`). While a change on a table a field reads is waiting in the outbox the field is not ready, the run reads the tables directly and they are tracked as usual.
- **Lifetime class** (`ResultCache__TtlSeconds` / `ResultCache__StableTtlSeconds`). A write to any table of the answer already makes it unreachable (the key changes: insert, update, delete and soft-delete all count), so the lifetime only bounds what no version can see. Two classes, decided per stored answer from what the run did:
  - **Short** (`TtlSeconds`, 60 s by default): the run read the clock — a formula `Now()` / `Today()` evaluated while the report ran, or a relative-date filter (`today`, `yesterday`, `tomorrow`, past/future N days, during / not during a period) resolved against today's date. These answers change with time although no table was written. Also everything stored under `Tenant` scope (Summary and Chart reports, the fallback), whose key holds no table list.
  - **Stable** (`StableTtlSeconds`, from the app setting, e.g. 1800 or 3600): every other Table-scope answer. It is never kept past the next **UTC midnight** (the stored `Today()` columns and the "Daily" runtime-cache fields are rebuilt after midnight without a data write, so a day-old answer must not live on).
  - How the run is marked: `EvaluationOptions.ClockObserver` is called by `Today` / `Now` and by `RunReportQueryHandler` for a relative-date filter; `ReportReadScope.MarkShortLived()` sets `ReportReadSet.ShortLived` on the open scope (nothing outside a scope). `ReportResultCache.Store` reads it through `TtlFor`.
  - Accepted staleness: a change that is neither a `data` write nor visible in the metadata version (for example a user renamed, shown by a People/User field) can show the old value for up to the stable time. Redis keeps the stable entries correspondingly longer (memory: one entry per page, per user, per question, up to 1 MB each) — watch Redis memory after raising it. Neither time has a ceiling in code; the only fixed rules are the 1 s floor and the UTC-midnight cut of stable answers.
  - Not instrumented: a SQL text function (`GETDATE()` in a hand-written clause) and the index-lag path of Azure AI Search; the midnight cut is UTC, so revisit it if `Today()` ever follows an app time zone.
- Metrics (`pb.result_cache.lookups` outcomes): `table-learn` (list not known yet), `table-learned` / `table-grown` (a run set or widened it), `skip-recent-write`, `skip-read-set` (run not tied to tables), `skip-table-versions` (fallback to tenant scope); `hit` / `miss` as before.

### Process-local caches
- `ConnectedTableCache`: moved onto the shared cache (see above). No more 30 s window on other instances.
- `AppCopyProgressStore`: mirrors each step to Redis (in order) when Redis is configured, so a poll on another instance sees the progress. Data copies already used SQL.
- `ComputeSettings`: **not changed**. ComputeEnabled is set by ops directly in SQL, so a version-invalidated cache would stay stale up to the 24 h TTL. The current short `SettingsCacheSeconds` TTL is the right tool.
- `MaterializedFieldStateRepository`: **not changed**. Its state is written constantly by the ComputeWorker. A 5 s per-instance TTL is cheaper than a version bump per state change.

### Frontend
- `RequestCache` (core/utils): in-flight dedup + 15 s reuse. It is used by `TablesService.listNav` (16 call sites on navigation) and cleared by the service's own table writes.
- Not done, and why:
  - `pagesService.listNav` has one caller.
  - `AppPermissionService` already dedups `/permissions` + `/my-roles` per app.
  - `reportsService.listByTable` / `formsService.getLayout` / `relationshipsService.listByTable` are mutated from many components outside their service, so a client cache there needs per-mutation hooks. They are now cached on the server.

## 4. Before/after measurement (to do on UAT C)

I have not measured anything yet; the numbers come from the Network tab once this is deployed. For `/apps/{id}/permissions`, `/apps/{id}/my-roles`, `/apps/{id}/tables/nav`, `/apps/{id}/pages/nav`:
1. Open DevTools → Network → the request → Timing. The Server-Timing section shows `total`, `auth`, `cache-sync`, `cache-l2`, `cache-sql` and `db-conn`.
2. Note the first request after a deploy (cold), then the second (warm).
3. Expected from the code (for one role, to be confirmed):
   - `/permissions` went from ~9 sequential SQL round trips to 1 `cache-sync` + Redis hits.
   - `db-conn` should show `0tenant/0–1control` when warm.
4. If `cache-l2` shows misses on every warm request, L2 is off. Check the log for "Metadata L2 cache (Redis) unavailable" and the "Cache metrics since start" line (every 5 min).

## 5. Redis at start-up and the timeout log

**Why.** UAT logged 9 Redis read timeouts in 3 hours (3 Dec 2026); three came within seconds of an API deploy finishing. The Redis client opens its connection (TLS, managed-identity token) inside its first command and waits for it without looking at that command's cancellation token, so on a new instance the first request waits for the connect and the requests that arrive meanwhile run out of the 100 ms read budget. Each one turned Redis off for 30 s on that instance, so every read in those 30 s went to SQL.

**What happens now.**
- `StartupWarmup` calls `IMetadataCache.ConnectL2Async` first and alongside its other work; `/health/ready` answers Healthy only after that, so the instance gets traffic with Redis connected. It is bounded by `MetadataCache__L2ConnectBudgetMs` (10 s) and never throws: past the budget the instance takes traffic anyway and the connect carries on in the background. No Redis configured = nothing to do.
- It reads one key that is never written (`pb:connect-probe`): one round trip, nothing stored. A failed probe does not switch Redis off for requests.
- Log lines: `Metadata L2 cache (Redis) connected in N ms before the first request`, or a warning (`did not connect within N ms` / `could not connect after N ms`). The warm-up line now ends with `(Redis ready)` or `(Redis not connected)`.

**Reading a timeout.** The warning still starts with "Metadata L2 cache (Redis) unavailable; using SQL for 30 s." and goes on:

`Read of group fields ran out of its budget after 112 ms (budget 100 ms); start-up connect: ok in 640 ms; cache created 412 s ago; thread pool 24 threads, 0 queued; gen2 GCs 3`

- `Read`/`Write` and the group say which call; `ran out of its budget` (cancelled) versus `failed (SomeException)` says how it ended; `after N ms` against the budget says how long it really waited.
- `start-up connect` is how the connect before the first request ended (`not run` = no warm-up ran yet).
- `cache created N s ago` small = right after a start. `thread pool … queued` high or `gen2 GCs` jumping between two warnings = the stall was in this process, not in Redis. A normal queue and `after` close to the budget with Redis latency high in the Azure metrics = Redis.
- Warnings that carry an exception are stored in Application Insights `exceptions`, not `traces`; the template values should be in `customDimensions` (Operation, Group, ElapsedMs, BudgetMs, StartupConnect, UptimeSec, PoolThreads, PoolQueued, Gen2Collections); not yet checked on a deployed instance.

Not changed: `MetadataCache__L2TimeoutMs` (100 ms) and the 30 s circuit. Look at the logged waits first; only a pattern of slow calls away from start-up justifies a larger budget.
