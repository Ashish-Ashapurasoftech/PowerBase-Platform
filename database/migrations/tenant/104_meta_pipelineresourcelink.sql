-- PowerFlows "Link (advanced)": a resource instance created / read by one step (side A, e.g. an Outlook calendar
-- event) linked to another resource instance of the same run (side B, e.g. a PowerBase record), so that later
-- "Fetch a Linked ..." steps — in any PowerFlow of the tenant — can fetch one from the other (Quickbase parity:
-- links outlive the run; the newest link of a resource wins).
IF NOT EXISTS (SELECT 1 FROM sys.tables WHERE name = 'PipelineResourceLink' AND schema_id = SCHEMA_ID('meta'))
BEGIN
    CREATE TABLE meta.PipelineResourceLink (
        Id              BIGINT IDENTITY(1,1) PRIMARY KEY,
        TenantId        BIGINT NOT NULL,
        SideAChannel    NVARCHAR(50)  NOT NULL,
        SideAResource   NVARCHAR(50)  NOT NULL,
        SideAScope      NVARCHAR(200) NOT NULL DEFAULT N'',
        SideAId         NVARCHAR(450) NOT NULL,
        SideBChannel    NVARCHAR(50)  NOT NULL,
        SideBResource   NVARCHAR(50)  NOT NULL,
        SideBScope      NVARCHAR(200) NOT NULL DEFAULT N'',
        SideBId         NVARCHAR(450) NOT NULL,
        CreatedAt       DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
        ModifiedAt      DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME()
    );

    CREATE UNIQUE INDEX UX_PipelineResourceLink_Pair ON meta.PipelineResourceLink
        (TenantId, SideAChannel, SideAResource, SideBChannel, SideBResource, SideBScope, SideBId, SideAScope, SideAId);
    CREATE INDEX IX_PipelineResourceLink_SideA ON meta.PipelineResourceLink
        (TenantId, SideAChannel, SideAResource, SideAScope, SideAId) INCLUDE (ModifiedAt);
END
