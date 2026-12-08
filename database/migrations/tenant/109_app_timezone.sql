-- Migration 109: one time zone per app (docs/timezone-per-app-plan.md, Phase 1).
--   meta.App.TimeZoneId  — the app's zone as an IANA id ("America/New_York"), 'UTC' until one is chosen. The single source of truth;
--                          the Date.TimeZone inside meta.App.Formatting only mirrors it for readers of that JSON.
-- Until now the zone lived only in the Formatting JSON (Date.TimeZone, default "UTC") and every Save App Properties wrote the
-- whole JSON back, so a screen that did not know the field reset it to UTC. A column the general update never touches ends that.
-- Backfilled from the JSON: only rows still on the default whose JSON names a zone other than UTC. The text is copied as it
-- is (an IANA id, or a Windows id / Quickbase label from an older import); the application reads all three and writes the IANA
-- id the next time the zone is saved. No stored date is changed (D1: UAT only, no data rewrite). Additive and safe to re-run.

IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('meta.App') AND name = 'TimeZoneId')
    ALTER TABLE meta.App ADD TimeZoneId NVARCHAR(100) NOT NULL CONSTRAINT DF_App_TimeZoneId DEFAULT N'UTC';
GO

UPDATE a
SET a.TimeZoneId = z.Zone
FROM meta.App a
CROSS APPLY (
    SELECT Zone = CASE WHEN ISJSON(a.Formatting) = 1
                       THEN NULLIF(LTRIM(RTRIM(COALESCE(JSON_VALUE(a.Formatting, '$.Date.TimeZone'), JSON_VALUE(a.Formatting, '$.date.timeZone')))), '')
                  END
) z
WHERE a.TimeZoneId = N'UTC'
  AND z.Zone IS NOT NULL
  AND z.Zone <> N'UTC'
  AND LEN(z.Zone) <= 100;
GO

-- Copy App keeps the zone: patch the procedure's App insert in place (the procedure is far too long to restate here), the way
-- migration 096 patches its FormRuleAction insert.
DECLARE @def NVARCHAR(MAX) = OBJECT_DEFINITION(OBJECT_ID('meta.usp_CopyAppSchema'));
IF @def IS NOT NULL AND CHARINDEX('TimeZoneId', @def) = 0
BEGIN
    SET @def = REPLACE(@def, 'LayoutSettings, IsEncrypted, CreatedOn, CreatedBy)', 'LayoutSettings, IsEncrypted, CreatedOn, CreatedBy, TimeZoneId)');
    SET @def = REPLACE(@def, 'a.Branding, a.LayoutSettings, a.IsEncrypted, @now, @UserId', 'a.Branding, a.LayoutSettings, a.IsEncrypted, @now, @UserId, a.TimeZoneId');
    IF CHARINDEX('CreatedBy, TimeZoneId)', @def) = 0 OR CHARINDEX('@UserId, a.TimeZoneId', @def) = 0
        THROW 50000, 'Migration 109: could not patch usp_CopyAppSchema', 1;
    -- OBJECT_DEFINITION returns the text as "CREATE PROCEDURE ..." (the original CREATE OR ALTER is not kept), which fails on an
    -- existing procedure: turn the leading CREATE into ALTER.
    DECLARE @pos INT = CHARINDEX('CREATE', @def);
    IF @pos = 0 THROW 50000, 'Migration 109: usp_CopyAppSchema has no CREATE header', 1;
    IF UPPER(SUBSTRING(@def, @pos, 15)) = 'CREATE OR ALTER' SET @def = STUFF(@def, @pos, 15, 'ALTER');
    ELSE SET @def = STUFF(@def, @pos, 6, 'ALTER');
    SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON;
    EXEC sys.sp_executesql @def;
END
GO
