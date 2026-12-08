-- ensure_reference_indexes.sql  --  PB-06 / D-06, plan task T-08.
--
-- Run per TENANT database, off-peak. NOT a numbered migration: the migration runner gives each batch 120 s in one transaction, and
-- an index on a table of millions of rows takes far longer (migration 071 therefore skipped every table above 200,000 rows).
--
-- Index contract: every Reference field (meta.AppField of core.FieldType 'Reference') has an index whose LEADING KEY is its physical
-- column data.t_{AppTableId}.f_{Fid}. Without it every lookup, summary, child list, parent-delete guard and embedded report scans
-- the whole child table. This script finds the Reference columns that have none and builds, one at a time, the index
-- SchemaEngineService.EnsureReferenceIndexAsync and migration 071 build:
--
--     CREATE NONCLUSTERED INDEX IX_t_{tableId}_f_{fid} ON data.t_{tableId}(f_{fid}) WHERE IsDeleted = 0
--         WITH (ONLINE = ON, RESUMABLE = ON, MAXDOP = 2)
--
-- (same name, same filter; only the WITH options differ: online and resumable so a long build neither blocks writers nor has to start
-- over, MAXDOP 2 so it leaves the database room for the tenants' requests).
--
-- Safe to re-run:
--   * a column that already has an index with that leading key (any name) is left alone;
--   * a build that was paused or interrupted (sys.index_resumable_operations) is RESUMED, not started again;
--   * a column the engine cannot use as an index key (a legacy NVARCHAR(MAX) / TEXT column) is reported, never attempted;
--   * an index with the expected NAME on another column is reported as a conflict and left alone;
--   * one index failing does not stop the others: it is printed and counted, and the final listing shows what is still missing.
--
-- Part 1 lists what is missing (read-only), Part 2 builds it (skipped when @Execute = 0), Part 3 lists what is still missing.
-- Smallest tables first. Needs Azure SQL or Enterprise edition (ONLINE / RESUMABLE). Resumable builds cannot run inside a transaction.
--
-- To only LIST the missing indexes, set @Execute = 0 (or run just Part 1).
-- To stop a running build, cancel the batch: the build is paused and the next run resumes it. To abandon one:
--     ALTER INDEX IX_t_{tableId}_f_{fid} ON data.t_{tableId} ABORT;

SET NOCOUNT ON;
-- Filtered indexes require these session options (sqlcmd defaults QUOTED_IDENTIFIER to OFF).
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;

DECLARE @Execute     BIT    = 1;      -- 0 = only list what is missing, build nothing
DECLARE @OnlyTableId BIGINT = NULL;   -- NULL = every table; or one meta.AppTable.Id
DECLARE @MaxDop      INT    = 2;

IF @@TRANCOUNT > 0
BEGIN
    RAISERROR('Run this script outside a transaction: a resumable index build cannot run inside one.', 16, 1);
    RETURN;
END

-- ── Every Reference column that exists physically ────────────────────────────────────────────────────────────────────────────
IF OBJECT_ID('tempdb..#ref_cols') IS NOT NULL DROP TABLE #ref_cols;
CREATE TABLE #ref_cols
(
    TableId    BIGINT        NOT NULL,
    Fid        INT           NOT NULL,
    TableName  NVARCHAR(128) NOT NULL,   -- data.t_{TableId}
    ColumnName NVARCHAR(128) NOT NULL,   -- f_{Fid}
    IndexName  NVARCHAR(128) NOT NULL,   -- IX_t_{TableId}_f_{Fid}
    ColumnType NVARCHAR(200) NOT NULL,
    Indexable  BIT           NOT NULL,
    PRIMARY KEY (TableId, Fid)
);

INSERT INTO #ref_cols (TableId, Fid, TableName, ColumnName, IndexName, ColumnType, Indexable)
SELECT
    t.Id,
    f.Fid,
    'data.t_' + CAST(t.Id AS NVARCHAR(20)),
    'f_' + CAST(f.Fid AS NVARCHAR(20)),
    'IX_t_' + CAST(t.Id AS NVARCHAR(20)) + '_f_' + CAST(f.Fid AS NVARCHAR(20)),
    TYPE_NAME(c.user_type_id) + CASE WHEN c.max_length = -1 THEN '(max)' ELSE '(' + CAST(c.max_length AS NVARCHAR(10)) + ' bytes)' END,
    -- Only a column SQL Server can use as an index key (the same rule as migration 071): a Reference column is a BIGINT, but one an
    -- older tenant created with another type (NVARCHAR(MAX), TEXT ...) would make CREATE INDEX fail.
    CASE WHEN TYPE_NAME(c.user_type_id) IN ('bigint', 'int', 'smallint', 'tinyint', 'decimal', 'numeric', 'uniqueidentifier', 'nvarchar', 'varchar', 'nchar', 'char')
              AND c.max_length BETWEEN 1 AND 1700 THEN 1 ELSE 0 END
FROM meta.AppField f
JOIN core.FieldType ft ON ft.Id = f.FieldTypeId AND ft.Code = 'Reference'
JOIN meta.AppTable t ON t.Id = f.AppTableId AND t.IsDeleted = 0
JOIN sys.columns c ON c.object_id = OBJECT_ID('data.t_' + CAST(t.Id AS NVARCHAR(20))) AND c.name = 'f_' + CAST(f.Fid AS NVARCHAR(20))
WHERE f.IsDeleted = 0
  AND f.Fid IS NOT NULL
  AND (@OnlyTableId IS NULL OR t.Id = @OnlyTableId);

-- ── PART 1: verification (read-only). Every Reference column WITHOUT an index that leads with it. ──────────────────────────
-- Status: MISSING (build it) | PAUSED (a resumable build exists, Part 2 resumes it) | NAME CONFLICT (an index of that name leads
-- with another column) | NOT INDEXABLE (the column type cannot be an index key).
SELECT
    r.TableId,
    r.Fid,
    r.TableName,
    r.ColumnName,
    r.IndexName                   AS ExpectedIndex,
    r.ColumnType,
    ApproxRows = (SELECT ISNULL(SUM(p.rows), 0) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(r.TableName) AND p.index_id IN (0, 1)),
    Status = CASE
        WHEN r.Indexable = 0 THEN 'NOT INDEXABLE'
        WHEN EXISTS (SELECT 1 FROM sys.index_resumable_operations o WHERE o.object_id = OBJECT_ID(r.TableName) AND o.name = r.IndexName) THEN 'PAUSED'
        WHEN EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = OBJECT_ID(r.TableName) AND i.name = r.IndexName) THEN 'NAME CONFLICT'
        ELSE 'MISSING' END
FROM #ref_cols r
WHERE NOT EXISTS (
        SELECT 1
        FROM sys.index_columns ic
        JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE ic.object_id = OBJECT_ID(r.TableName)
          AND ic.key_ordinal = 1
          AND ic.is_included_column = 0
          AND c.name = r.ColumnName
          AND i.is_disabled = 0
          AND i.is_hypothetical = 0
          AND i.type IN (1, 2))
ORDER BY ApproxRows, r.TableId, r.Fid;

-- ── PART 2: build, one index at a time ───────────────────────────────────────────────────────────────────────────────────────
IF OBJECT_ID('tempdb..#ref_todo') IS NOT NULL DROP TABLE #ref_todo;
CREATE TABLE #ref_todo
(
    Seq        INT IDENTITY(1, 1) PRIMARY KEY,
    TableId    BIGINT        NOT NULL,
    Fid        INT           NOT NULL,
    TableName  NVARCHAR(128) NOT NULL,
    ColumnName NVARCHAR(128) NOT NULL,
    IndexName  NVARCHAR(128) NOT NULL,
    Paused     BIT           NOT NULL,
    ApproxRows BIGINT        NOT NULL,
    Done       BIT           NOT NULL DEFAULT 0
);

INSERT INTO #ref_todo (TableId, Fid, TableName, ColumnName, IndexName, Paused, ApproxRows)
SELECT
    r.TableId, r.Fid, r.TableName, r.ColumnName, r.IndexName,
    CASE WHEN EXISTS (SELECT 1 FROM sys.index_resumable_operations o WHERE o.object_id = OBJECT_ID(r.TableName) AND o.name = r.IndexName) THEN 1 ELSE 0 END,
    (SELECT ISNULL(SUM(p.rows), 0) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(r.TableName) AND p.index_id IN (0, 1))
FROM #ref_cols r
WHERE r.Indexable = 1
  AND NOT EXISTS (
        SELECT 1
        FROM sys.index_columns ic
        JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE ic.object_id = OBJECT_ID(r.TableName)
          AND ic.key_ordinal = 1
          AND ic.is_included_column = 0
          AND c.name = r.ColumnName
          AND i.is_disabled = 0
          AND i.is_hypothetical = 0
          AND i.type IN (1, 2))
  -- an index of that name on another column cannot be created again: reported by Part 1, never attempted here
  AND (EXISTS (SELECT 1 FROM sys.index_resumable_operations o WHERE o.object_id = OBJECT_ID(r.TableName) AND o.name = r.IndexName)
       OR NOT EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = OBJECT_ID(r.TableName) AND i.name = r.IndexName))
ORDER BY 7, r.TableId, r.Fid;   -- ApproxRows ascending: the small ones first

DECLARE @Total INT = (SELECT COUNT(*) FROM #ref_todo);
DECLARE @Seq INT, @TableId BIGINT, @Fid INT, @TableName NVARCHAR(128), @ColumnName NVARCHAR(128), @IndexName NVARCHAR(128);
DECLARE @Paused BIT, @ApproxRows BIGINT, @sql NVARCHAR(MAX), @msg NVARCHAR(2000), @started DATETIME2(0);
DECLARE @Built INT = 0, @Resumed INT = 0, @Skipped INT = 0, @Failed INT = 0, @Position INT = 0;

SET @msg = CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 121) + N'  Reference indexes to build: ' + CAST(@Total AS NVARCHAR(10))
         + CASE WHEN @Execute = 1 THEN N'' ELSE N'  (@Execute = 0: nothing will be built)' END;
RAISERROR('%s', 0, 1, @msg) WITH NOWAIT;

WHILE 1 = 1
BEGIN
    SELECT TOP (1)
        @Seq = Seq, @TableId = TableId, @Fid = Fid, @TableName = TableName, @ColumnName = ColumnName, @IndexName = IndexName,
        @Paused = Paused, @ApproxRows = ApproxRows
    FROM #ref_todo
    WHERE Done = 0
    ORDER BY Seq;
    IF @@ROWCOUNT = 0 BREAK;

    UPDATE #ref_todo SET Done = 1 WHERE Seq = @Seq;
    SET @Position += 1;

    -- Someone else (a field being added, another run of this script) may have built it since the list was made.
    IF @Paused = 0 AND EXISTS (
            SELECT 1
            FROM sys.index_columns ic
            JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE ic.object_id = OBJECT_ID(@TableName) AND ic.key_ordinal = 1 AND ic.is_included_column = 0
              AND c.name = @ColumnName AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.type IN (1, 2))
    BEGIN
        SET @Skipped += 1;
        SET @msg = CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 121) + N'  [' + CAST(@Position AS NVARCHAR(10)) + N'/' + CAST(@Total AS NVARCHAR(10))
                 + N'] already indexed, skipped: ' + @IndexName;
        RAISERROR('%s', 0, 1, @msg) WITH NOWAIT;
        CONTINUE;
    END

    IF @Paused = 1
        SET @sql = N'ALTER INDEX ' + @IndexName + N' ON ' + @TableName + N' RESUME WITH (MAXDOP = ' + CAST(@MaxDop AS NVARCHAR(10)) + N');';
    ELSE
        SET @sql = N'CREATE NONCLUSTERED INDEX ' + @IndexName + N' ON ' + @TableName + N'(' + @ColumnName + N') WHERE IsDeleted = 0'
                 + N' WITH (ONLINE = ON, RESUMABLE = ON, MAXDOP = ' + CAST(@MaxDop AS NVARCHAR(10)) + N');';

    SET @msg = CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 121) + N'  [' + CAST(@Position AS NVARCHAR(10)) + N'/' + CAST(@Total AS NVARCHAR(10))
             + N'] ' + CASE WHEN @Execute = 1 THEN N'' ELSE N'WOULD RUN: ' END + @sql + N'  (~' + CAST(@ApproxRows AS NVARCHAR(20)) + N' rows)';
    RAISERROR('%s', 0, 1, @msg) WITH NOWAIT;
    IF @Execute = 0 CONTINUE;

    SET @started = SYSUTCDATETIME();
    BEGIN TRY
        EXEC sys.sp_executesql @sql;
        IF @Paused = 1 SET @Resumed += 1; ELSE SET @Built += 1;
        SET @msg = CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 121) + N'  [' + CAST(@Position AS NVARCHAR(10)) + N'/' + CAST(@Total AS NVARCHAR(10))
                 + N'] done in ' + CAST(DATEDIFF(SECOND, @started, SYSUTCDATETIME()) AS NVARCHAR(10)) + N' s: ' + @IndexName;
        RAISERROR('%s', 0, 1, @msg) WITH NOWAIT;
    END TRY
    BEGIN CATCH
        -- An index is a speed-up: one that cannot be built (a lock timeout, a full log, a cancelled batch) must not stop the others.
        -- A cancelled resumable build is paused, not lost: the next run resumes it.
        SET @Failed += 1;
        SET @msg = CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 121) + N'  [' + CAST(@Position AS NVARCHAR(10)) + N'/' + CAST(@Total AS NVARCHAR(10))
                 + N'] FAILED (error ' + CAST(ERROR_NUMBER() AS NVARCHAR(10)) + N': ' + ISNULL(ERROR_MESSAGE(), N'') + N'): ' + @IndexName;
        RAISERROR('%s', 0, 1, @msg) WITH NOWAIT;
    END CATCH
END

SET @msg = CONVERT(NVARCHAR(30), SYSUTCDATETIME(), 121) + N'  Finished: built ' + CAST(@Built AS NVARCHAR(10)) + N', resumed ' + CAST(@Resumed AS NVARCHAR(10))
         + N', already there ' + CAST(@Skipped AS NVARCHAR(10)) + N', failed ' + CAST(@Failed AS NVARCHAR(10)) + N' of ' + CAST(@Total AS NVARCHAR(10));
RAISERROR('%s', 0, 1, @msg) WITH NOWAIT;

-- ── PART 3: what is still missing (should be empty, apart from NOT INDEXABLE columns, which need the type migration, T-14) ─────
SELECT
    r.TableId,
    r.Fid,
    r.TableName,
    r.ColumnName,
    r.IndexName                   AS ExpectedIndex,
    r.ColumnType,
    Status = CASE
        WHEN r.Indexable = 0 THEN 'NOT INDEXABLE'
        WHEN EXISTS (SELECT 1 FROM sys.index_resumable_operations o WHERE o.object_id = OBJECT_ID(r.TableName) AND o.name = r.IndexName) THEN 'PAUSED'
        WHEN EXISTS (SELECT 1 FROM sys.indexes i WHERE i.object_id = OBJECT_ID(r.TableName) AND i.name = r.IndexName) THEN 'NAME CONFLICT'
        ELSE 'MISSING' END
FROM #ref_cols r
WHERE NOT EXISTS (
        SELECT 1
        FROM sys.index_columns ic
        JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id
        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE ic.object_id = OBJECT_ID(r.TableName)
          AND ic.key_ordinal = 1
          AND ic.is_included_column = 0
          AND c.name = r.ColumnName
          AND i.is_disabled = 0
          AND i.is_hypothetical = 0
          AND i.type IN (1, 2))
ORDER BY r.TableId, r.Fid;

DROP TABLE #ref_todo;
DROP TABLE #ref_cols;
