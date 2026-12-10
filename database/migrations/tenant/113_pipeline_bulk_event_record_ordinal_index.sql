-- A Loop over a bulk trigger's records that runs more than once in a run (inside another loop, or a second loop over the same
-- records) reads them all again, in order, page by page (PipelineRepository.GetBulkEventRecordsAfterOrdinalAsync):
-- WHERE BulkEventId = @id AND Ordinal > @after ORDER BY Ordinal. IX_PipelineBulkEventRecord_Paging leads with Processed after
-- BulkEventId, so that read would sort every record of the event for each page; this index seeks straight to the next page.
SET QUOTED_IDENTIFIER ON;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PipelineBulkEventRecord_EventOrdinal' AND object_id = OBJECT_ID('meta.PipelineBulkEventRecord'))
BEGIN
    CREATE NONCLUSTERED INDEX IX_PipelineBulkEventRecord_EventOrdinal
        ON meta.PipelineBulkEventRecord(BulkEventId, Ordinal)
        WHERE SearchWorksetId IS NULL;
END
GO
