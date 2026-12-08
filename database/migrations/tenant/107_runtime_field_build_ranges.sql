-- Runtime field cache, shared build: the id ranges of a field's build are kept here, so every API instance (and any worker that knows the
-- table) can claim the next range, work it out and mark it done. A build then finishes sooner the more instances there are, and an
-- instance that is killed or scaled in only loses the ranges it holds: their lease runs out and another instance takes them over.
-- Records with Id > RangeStart and Id <= RangeEnd. Status: 0 Pending, 1 Claimed, 2 Done, 3 Failed (out of attempts).
-- Additive and safe to re-run. Without this table the cache builder works as before, in one process.

IF SCHEMA_ID('rt') IS NULL
    EXEC('CREATE SCHEMA rt');

IF OBJECT_ID('rt.RuntimeFieldBuildRange') IS NULL
BEGIN
    CREATE TABLE rt.RuntimeFieldBuildRange (
        CacheKey    BIGINT         NOT NULL,
        TableId     BIGINT         NOT NULL,
        Fid         INT            NOT NULL,
        RangeStart  BIGINT         NOT NULL,
        RangeEnd    BIGINT         NOT NULL,
        UserId      BIGINT         NOT NULL,
        Status      TINYINT        NOT NULL,
        ClaimedBy   NVARCHAR(100)  NULL,
        LeaseUntil  DATETIME2(3)   NULL,
        Attempts    INT            NOT NULL CONSTRAINT DF_RuntimeFieldBuildRange_Attempts DEFAULT 0,
        Records     INT            NOT NULL CONSTRAINT DF_RuntimeFieldBuildRange_Records DEFAULT 0,
        Error       NVARCHAR(400)  NULL,
        ModifiedOn  DATETIME2(3)   NOT NULL CONSTRAINT DF_RuntimeFieldBuildRange_ModifiedOn DEFAULT SYSUTCDATETIME(),
        CONSTRAINT PK_RuntimeFieldBuildRange PRIMARY KEY CLUSTERED (CacheKey, TableId, Fid, RangeStart)
    );
END

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RuntimeFieldBuildRange_Open' AND object_id = OBJECT_ID('rt.RuntimeFieldBuildRange'))
    CREATE INDEX IX_RuntimeFieldBuildRange_Open ON rt.RuntimeFieldBuildRange (Status, LeaseUntil) INCLUDE (CacheKey, TableId, Fid, RangeStart);
