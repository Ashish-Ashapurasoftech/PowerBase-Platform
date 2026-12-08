-- Runtime field cache, phase P6 (PLAN_Runtime_Field_Cache.md, decision D1 "data update -> cache update"): every record change is recorded
-- here in the same transaction as the data write, the background refresher recomputes only the cached values it affects, and a report never
-- reads a cached field while a change on a table it reads is still waiting (it takes the dynamic path for that run). Additive, re-runnable.

IF OBJECT_ID('rt.RuntimeCacheOutbox') IS NULL
BEGIN
    CREATE TABLE rt.RuntimeCacheOutbox (
        Id              BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_RuntimeCacheOutbox PRIMARY KEY CLUSTERED,
        TableId         BIGINT           NOT NULL,
        RecordId        BIGINT           NULL,     -- NULL with RecordPublicId NULL = the whole table changed (import, copy, bulk rewrite)
        RecordPublicId  UNIQUEIDENTIFIER NULL,
        OldRefs         NVARCHAR(400)    NULL,     -- JSON {refFid: oldParentId} when a record moved to another parent
        CreatedOn       DATETIME2(3)     NOT NULL CONSTRAINT DF_RuntimeCacheOutbox_CreatedOn DEFAULT SYSUTCDATETIME()
    );
END

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RuntimeCacheOutbox_TableId' AND object_id = OBJECT_ID('rt.RuntimeCacheOutbox'))
    CREATE INDEX IX_RuntimeCacheOutbox_TableId ON rt.RuntimeCacheOutbox (TableId);

-- The tables each cached field's value reads. ReadTableId 0 = it reads tables that cannot be listed (GetRecords…): any change counts.
IF OBJECT_ID('rt.RuntimeFieldCacheRead') IS NULL
BEGIN
    CREATE TABLE rt.RuntimeFieldCacheRead (
        CacheKey     BIGINT NOT NULL,
        TableId      BIGINT NOT NULL,
        Fid          INT    NOT NULL,
        ReadTableId  BIGINT NOT NULL,
        CONSTRAINT PK_RuntimeFieldCacheRead PRIMARY KEY CLUSTERED (CacheKey, TableId, Fid, ReadTableId)
    );
END

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RuntimeFieldCacheRead_ReadTableId' AND object_id = OBJECT_ID('rt.RuntimeFieldCacheRead'))
    CREATE INDEX IX_RuntimeFieldCacheRead_ReadTableId ON rt.RuntimeFieldCacheRead (ReadTableId);
