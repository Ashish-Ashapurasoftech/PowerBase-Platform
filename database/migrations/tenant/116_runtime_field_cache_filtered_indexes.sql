-- Runtime field cache, phase 1 of the cache plan (store only what is needed): the three value indexes of rt.RuntimeFieldValue become
-- filtered indexes. A cached row fills exactly one of ValueText / ValueNum / ValueDate, so each full index also held a NULL-keyed entry for
-- every row of the other two types (and for every empty value); measured on UAT, a Date index over a table with no date at all was 1.3 GiB.
-- A filtered index (WHERE <column> IS NOT NULL) keeps the same key and the same INCLUDE and is still chosen for every comparison a report
-- makes on the value (= <> > < LIKE, IS NOT NULL, also with parameters; checked against the stand-in subquery of RuntimeCacheValues.StandIn);
-- IS NULL is answered from the primary key, as before. The primary key (CacheKey, TableId, Fid, RecordId) is not touched: it serves the
-- scalar subquery that reads one record's value, and the batched deletes by field.
--
-- The cache store no longer writes a row for an empty value (a missing row reads as NULL), so new rows are not indexed at all unless they
-- hold something. Empty rows written earlier stay until their field is rebuilt (or until the one-time clean-up deletes them); they are
-- no longer in any value index once the index is filtered.
--
-- A table with more than @maxRows rows is left alone: an offline rebuild of a big table can run past the migration runner's command timeout
-- and would then roll the whole script back. Convert such a tenant with a maintenance run instead (same CREATE INDEX ... WITH
-- (DROP_EXISTING = ON, ONLINE = ON) statements, without a transaction). The limit can be changed for one run:
--   EXEC sp_set_session_context N'RuntimeCacheIndexMaxRows', 20000000;
-- Idempotent: an index that is already filtered is skipped. Additive: no data is changed.

SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID('rt.RuntimeFieldValue') IS NOT NULL
BEGIN
    DECLARE @maxRows BIGINT = ISNULL(TRY_CAST(SESSION_CONTEXT(N'RuntimeCacheIndexMaxRows') AS BIGINT), 5000000);
    DECLARE @rows BIGINT = (SELECT ISNULL(SUM(row_count), 0) FROM sys.dm_db_partition_stats
                            WHERE object_id = OBJECT_ID('rt.RuntimeFieldValue') AND index_id IN (0, 1));

    IF @rows > @maxRows
        PRINT CONCAT('rt.RuntimeFieldValue has ', @rows, ' rows (limit ', @maxRows, '): its value indexes were NOT made filtered by this script. Convert them in a maintenance run.');
    ELSE
    BEGIN
        DECLARE @indexes TABLE (IndexName SYSNAME NOT NULL, ColumnName SYSNAME NOT NULL);
        INSERT @indexes VALUES (N'IX_RuntimeFieldValue_Text', N'ValueText'), (N'IX_RuntimeFieldValue_Num', N'ValueNum'), (N'IX_RuntimeFieldValue_Date', N'ValueDate');

        DECLARE @name SYSNAME, @column SYSNAME, @sql NVARCHAR(MAX);
        DECLARE index_cursor CURSOR LOCAL FAST_FORWARD FOR SELECT IndexName, ColumnName FROM @indexes;
        OPEN index_cursor;
        FETCH NEXT FROM index_cursor INTO @name, @column;
        WHILE @@FETCH_STATUS = 0
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = @name AND object_id = OBJECT_ID('rt.RuntimeFieldValue') AND has_filter = 1)
            BEGIN
                SET @sql = N'CREATE INDEX ' + QUOTENAME(@name) + N' ON rt.RuntimeFieldValue (CacheKey, TableId, Fid, ' + QUOTENAME(@column) + N') INCLUDE (RecordId) WHERE '
                         + QUOTENAME(@column) + N' IS NOT NULL'
                         + CASE WHEN EXISTS (SELECT 1 FROM sys.indexes WHERE name = @name AND object_id = OBJECT_ID('rt.RuntimeFieldValue'))
                                THEN N' WITH (DROP_EXISTING = ON)' ELSE N'' END;
                EXEC sys.sp_executesql @sql;
            END
            FETCH NEXT FROM index_cursor INTO @name, @column;
        END
        CLOSE index_cursor;
        DEALLOCATE index_cursor;
    END
END
GO
