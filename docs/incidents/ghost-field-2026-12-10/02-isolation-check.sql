-- [DRAFT, NOT RUN] Handover 0.3 / A4: isolation setting of each tenant database (decides risk R4 for Phase 2,
-- where the meta.AppField insert and the ALTER share one transaction). Read-only. Run once per tenant DB,
-- or once in master for all of them with the second query.
SELECT DB_NAME() AS db, is_read_committed_snapshot_on, snapshot_isolation_state_desc
FROM sys.databases WHERE name = DB_NAME();

-- From master: every Powerbase_* database at once
SELECT name AS db, is_read_committed_snapshot_on, snapshot_isolation_state_desc
FROM sys.databases WHERE name LIKE 'Powerbase[_]%' ORDER BY name;
