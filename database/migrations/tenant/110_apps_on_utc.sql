-- Migration 110: every app is on UTC for now (decision 4 Dec 2026, docs/timezone-per-app-plan.md).
--   Migration 109 copied a zone already named in an app's Formatting JSON (Date.TimeZone) into meta.App.TimeZoneId. For now every
--   app reads, shows and writes its dates in UTC, so the column and the JSON mirror go back to UTC here. A zone chosen later in
--   App Properties is never touched by this script: the migration runner applies it once, and the WHERE clauses make a repeat
--   a no-op for apps already on UTC.
-- No stored date is changed (D1: UAT only, no data rewrite).

UPDATE meta.App
SET TimeZoneId = N'UTC'
WHERE TimeZoneId <> N'UTC';
GO

-- The JSON mirror, in either spelling (the application writes Date.TimeZone; older saves from a screen may hold date.timeZone).
UPDATE meta.App
SET Formatting = JSON_MODIFY(Formatting, '$.Date.TimeZone', N'UTC')
WHERE ISJSON(Formatting) = 1
  AND JSON_VALUE(Formatting, '$.Date.TimeZone') IS NOT NULL
  AND JSON_VALUE(Formatting, '$.Date.TimeZone') <> N'UTC';
GO

UPDATE meta.App
SET Formatting = JSON_MODIFY(Formatting, '$.date.timeZone', N'UTC')
WHERE ISJSON(Formatting) = 1
  AND JSON_VALUE(Formatting, '$.date.timeZone') IS NOT NULL
  AND JSON_VALUE(Formatting, '$.date.timeZone') <> N'UTC';
GO
