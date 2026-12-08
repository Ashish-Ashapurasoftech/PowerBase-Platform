-- Runtime field cache (PLAN_Runtime_Field_Cache.md, phase P5): the values of calculated fields that can never be stored (MaterializeMode
-- = Not allowed) and that a report filters or groups on, worked out in the background so the report filters them in SQL instead of
-- reading every record into memory. CacheKey 0 = shared by every user (value depends on data only); otherwise the AppUser / User id the
-- value was worked out for (value depends on the viewer). Read only when RuntimeCache:Enabled is on. Additive and safe to re-run.

IF SCHEMA_ID('rt') IS NULL
    EXEC('CREATE SCHEMA rt');

IF OBJECT_ID('rt.RuntimeFieldValue') IS NULL
BEGIN
    CREATE TABLE rt.RuntimeFieldValue (
        CacheKey   BIGINT          NOT NULL,
        TableId    BIGINT          NOT NULL,
        Fid        INT             NOT NULL,
        RecordId   BIGINT          NOT NULL,
        ValueText  NVARCHAR(450)   NULL,
        ValueNum   DECIMAL(38,10)  NULL,
        ValueDate  DATETIME2(3)    NULL,
        CONSTRAINT PK_RuntimeFieldValue PRIMARY KEY CLUSTERED (CacheKey, TableId, Fid, RecordId)
    );
END

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RuntimeFieldValue_Text' AND object_id = OBJECT_ID('rt.RuntimeFieldValue'))
    CREATE INDEX IX_RuntimeFieldValue_Text ON rt.RuntimeFieldValue (CacheKey, TableId, Fid, ValueText) INCLUDE (RecordId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RuntimeFieldValue_Num' AND object_id = OBJECT_ID('rt.RuntimeFieldValue'))
    CREATE INDEX IX_RuntimeFieldValue_Num ON rt.RuntimeFieldValue (CacheKey, TableId, Fid, ValueNum) INCLUDE (RecordId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_RuntimeFieldValue_Date' AND object_id = OBJECT_ID('rt.RuntimeFieldValue'))
    CREATE INDEX IX_RuntimeFieldValue_Date ON rt.RuntimeFieldValue (CacheKey, TableId, Fid, ValueDate) INCLUDE (RecordId);

-- One row per cached field and CacheKey. Status: 0 Queued, 1 Building, 2 Ready, 3 Failed. A Building row older than a few minutes
-- with no progress is taken over by the next builder (an API instance that stopped mid-build).
IF OBJECT_ID('rt.RuntimeFieldCacheState') IS NULL
BEGIN
    CREATE TABLE rt.RuntimeFieldCacheState (
        CacheKey    BIGINT         NOT NULL,
        TableId     BIGINT         NOT NULL,
        Fid         INT            NOT NULL,
        FieldId     BIGINT         NOT NULL,
        Status      TINYINT        NOT NULL,
        Done        INT            NOT NULL CONSTRAINT DF_RuntimeFieldCacheState_Done DEFAULT 0,
        BuiltOn     DATETIME2(3)   NULL,
        Error       NVARCHAR(400)  NULL,
        ModifiedOn  DATETIME2(3)   NOT NULL CONSTRAINT DF_RuntimeFieldCacheState_ModifiedOn DEFAULT SYSUTCDATETIME(),
        CONSTRAINT PK_RuntimeFieldCacheState PRIMARY KEY CLUSTERED (CacheKey, TableId, Fid)
    );
END
