-- Runtime field cache, phase 2 of the cache plan (automatic cleanup): when did a report last read a cached field?
-- rt.RuntimeFieldCacheState.LastReadOn is set by the report path at most once an hour per field and process; the cleanup removes a field
-- nobody has read for RuntimeCache:Cleanup:UnusedDays (shared copy) or UserIdleHours (a user's own copy). Additive and safe to re-run.
--
-- Every existing row starts "read now": the deployment is the grace period, so no field is removed for being unused before reports had a
-- chance to mark it as used.

IF OBJECT_ID('rt.RuntimeFieldCacheState') IS NOT NULL AND COL_LENGTH('rt.RuntimeFieldCacheState', 'LastReadOn') IS NULL
    ALTER TABLE rt.RuntimeFieldCacheState ADD LastReadOn DATETIME2(3) NULL;
GO

IF OBJECT_ID('rt.RuntimeFieldCacheState') IS NOT NULL AND COL_LENGTH('rt.RuntimeFieldCacheState', 'LastReadOn') IS NOT NULL
    UPDATE rt.RuntimeFieldCacheState SET LastReadOn = SYSUTCDATETIME() WHERE LastReadOn IS NULL;
GO
