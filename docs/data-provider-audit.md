# Azure SQL or Azure AI Search: where each functionality reads from

Audit of 2026-12-02 and the setting that now controls each place. Every row is one `DataProviders:{Feature}` key in appsettings.json
(`Sql`, `AzureAiSearch` or `Auto`; see `docs/search-operations.md`).

## Index reads, and what controls them

| Feature | What it does | Code | Before | Now |
|---|---|---|---|---|
| `ReportGrid` | Report page paging, sorting, filters on plain fields (exports and dashboards run through it) | `RunReportQueryHandler` fast path | `UseAzureAiForGridSearch` | own key |
| `ReportFilter` | Index returns record ids for a filter, SQL reads the rows | `RunReportQueryHandler` pre-filter | `UseAzureAiForGridSearch` | own key |
| `QuickSearch` | Quick-search box of a report (also stops the fast path from sending the text to the index) | `RunReportQueryHandler` | `UseAzureAiForGridSearch` | own key |
| `ComputedFields` | Stored Lookup / Summary / Formula values read, filtered, sorted in the index | `RunReportQueryHandler` (`inSearch`) | none, then `UseAzureAiForRelationships` | own key |
| `Lookup` | Parent values behind a Lookup | `RelationalProjector.TryLoadParentViaAiSearchAsync` | none, then `UseAzureAiForRelationships` | own key |
| `Summary` | Child aggregates and filtered children | `RelationalProjector` (2 paths) | none, then `UseAzureAiForRelationships` | own key |
| `GlobalSearch` | Search across every table | `SearchGlobalRecordsQueryHandler` | **no switch, always the index, no SQL path** | own key; `Sql` = bounded "contains" search table by table |
| `PipelineSearchRecords` | Pipeline Search Records step | `PipelineEngine.AiSearch` | `UseAzureAiForGridSearch` | own key |
| `PipelineCopyRecords` | Pipeline Copy Records step | `CopyRecordsExecutor` | `UseAzureAiForGridSearch` | own key |

Not retrieval (unaffected): the indexer, outbox relay, backfill, admin endpoints, and the field / table / app delete handlers.

## SQL still called around the index (by design)

- **Report fast path:** SQL checks the outbox, recently changed records and running field jobs first; SQL then reads any column the index does not hold, and runs totals when the report has totals.
- **Lookup / Summary:** a SQL outbox check runs before the index query, and SQL reads missing columns after it. A parent lookup by primary key is one indexed SQL read, so for `Lookup` the index path costs more round trips than it saves. Consider `DataProviders:Lookup = Sql`.
- **Pipeline search and copy-records:** every page of candidate ids is verified in SQL; when the index finds nothing, SQL reads the table anyway; the "table big enough / index complete" gate runs a SQL `COUNT` (cached).
- **Global search:** every candidate is re-read and checked in SQL (visibility, role filter, display text).

## Unnecessary index calls found

- The report fast path, the quick search and the filter pre-search each asked the index, so an index that was down was asked up to three times in one run (the client retries each call). Fixed: once an index call of the run fails, the later steps go straight to SQL.
- `IsHealthyAsync` is cached for 30 seconds, so its repeated calls cost nothing.

## Known limits of the `Sql` provider for `GlobalSearch`

No ranking (records come table by table), at most `GlobalSearchSqlMaxTables` tables and `GlobalSearchSqlPerTable` records per table, and nothing is found in encrypted fields (SQL holds ciphertext; the index holds plaintext).
