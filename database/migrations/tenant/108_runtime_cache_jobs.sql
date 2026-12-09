-- Runtime field cache, jobs handed from the API to the ComputeWorker: when RuntimeCache:Where = Compute the API no longer builds anything.
-- A report (or the app opening) that finds its fields missing writes a job here; a ComputeWorker replica claims it (a lease, renewed while
-- the job runs, so a replica that dies only delays it), builds the fields (their ranges are shared by every replica, migration 107) and
-- deletes the job. ReportId 0 = the whole app. Status: 0 Queued, 1 Running. Additive and safe to re-run.

IF SCHEMA_ID('rt') IS NULL
    EXEC('CREATE SCHEMA rt');

IF OBJECT_ID('rt.RuntimeCacheJob') IS NULL
BEGIN
    CREATE TABLE rt.RuntimeCacheJob (
        UserId       BIGINT         NOT NULL,
        AppId        BIGINT         NOT NULL,
        ReportId     BIGINT         NOT NULL,
        Status       TINYINT        NOT NULL,
        RequestedOn  DATETIME2(3)   NOT NULL CONSTRAINT DF_RuntimeCacheJob_RequestedOn DEFAULT SYSUTCDATETIME(),
        ClaimedBy    NVARCHAR(100)  NULL,
        LeaseUntil   DATETIME2(3)   NULL,
        CONSTRAINT PK_RuntimeCacheJob PRIMARY KEY CLUSTERED (UserId, AppId, ReportId)
    );
END
