-- [DRAFT, NOT RUN] Ghost-field scan (handover 0.2, Appendix A1-A3), read-only.
-- Run in ONE tenant database at a time (Powerbase_17 included), after review. Nothing here writes.
-- Changes from the handover draft (checked against PhysicalNaming in the code, 2026-12-11):
--   * system fields are checked against their own PhysicalColumnName instead of being skipped;
--   * range fields (DateRange, NumericRange) must also have the end column f_{fid}_e (A1b);
--   * rows with Fid NULL are listed separately (A1c): they cannot have a column at all.
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED; -- metadata scan only; never blocks the app
SET LOCK_TIMEOUT 5000;

-- A1 ghost fields: live field rows whose physical column does not exist
SELECT t.Id AS TableId, t.PublicId AS TablePublicId, t.Name AS TableName,
       f.Id AS FieldId, f.PublicId AS FieldPublicId, f.Fid, f.Name, ft.Code AS TypeCode,
       f.IsSystem, f.CreatedOn
FROM meta.AppField f
JOIN meta.AppTable t   ON t.Id = f.AppTableId AND t.IsDeleted = 0
JOIN core.FieldType ft ON ft.Id = f.FieldTypeId
WHERE f.IsDeleted = 0
  AND f.Fid IS NOT NULL
  AND ft.Code NOT IN ('Formula','Lookup','Summary','ReportLink','ActionButton')
  AND ft.Code NOT LIKE 'Formula[_]%'
  AND ft.Code NOT LIKE 'ActionButton[_]%'
  AND COL_LENGTH(CONCAT('data.t_', t.Id),
                 CASE WHEN f.IsSystem = 1 AND NULLIF(LTRIM(f.PhysicalColumnName), '') IS NOT NULL
                      THEN f.PhysicalColumnName ELSE CONCAT('f_', f.Fid) END) IS NULL
ORDER BY f.CreatedOn DESC;

-- A1b range fields missing their end column
SELECT t.Id AS TableId, t.Name AS TableName, f.Id AS FieldId, f.Fid, f.Name, ft.Code AS TypeCode, f.CreatedOn
FROM meta.AppField f
JOIN meta.AppTable t   ON t.Id = f.AppTableId AND t.IsDeleted = 0
JOIN core.FieldType ft ON ft.Id = f.FieldTypeId
WHERE f.IsDeleted = 0 AND f.Fid IS NOT NULL
  AND ft.Code IN ('DateRange','NumericRange')
  AND COL_LENGTH(CONCAT('data.t_', t.Id), CONCAT('f_', f.Fid, '_e')) IS NULL;

-- A1c live stored fields without a Fid
SELECT f.AppTableId AS TableId, f.Id AS FieldId, f.Name, ft.Code AS TypeCode, f.CreatedOn
FROM meta.AppField f
JOIN meta.AppTable t   ON t.Id = f.AppTableId AND t.IsDeleted = 0
JOIN core.FieldType ft ON ft.Id = f.FieldTypeId
WHERE f.IsDeleted = 0 AND f.Fid IS NULL AND f.IsSystem = 0
  AND ft.Code NOT IN ('Formula','Lookup','Summary','ReportLink','ActionButton')
  AND ft.Code NOT LIKE 'Formula[_]%' AND ft.Code NOT LIKE 'ActionButton[_]%';

-- A1d [informational] calculated fields that still have an unused f_ column (harmless: a Formula never reads it, and Change Type
--     drops it). Left by a relationship change that could not drop the column.
SELECT t.Id AS TableId, t.Name AS TableName, f.Id AS FieldId, f.Fid, f.Name, ft.Code AS TypeCode
FROM meta.AppField f
JOIN meta.AppTable t   ON t.Id = f.AppTableId AND t.IsDeleted = 0
JOIN core.FieldType ft ON ft.Id = f.FieldTypeId
WHERE f.IsDeleted = 0 AND f.Fid IS NOT NULL AND f.IsSystem = 0
  AND (ft.Code IN ('Formula','Lookup','Summary') OR ft.Code LIKE 'Formula[_]%')
  AND COL_LENGTH(CONCAT('data.t_', t.Id), CONCAT('f_', f.Fid)) IS NOT NULL;

-- A2 ghost tables: live table rows without a physical table
SELECT t.Id, t.PublicId, t.Name
FROM meta.AppTable t
WHERE t.IsDeleted = 0 AND OBJECT_ID(CONCAT('data.t_', t.Id), 'U') IS NULL;

-- A3 [informational only] f_N columns with no field row at all (soft-deleted fields keep their row and
--    their column, so they are not listed). Do NOT drop anything from this list without a separate review.
SELECT t.name AS TableName, c.name AS ColumnName
FROM sys.columns c
JOIN sys.tables t  ON t.object_id = c.object_id
JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE s.name = 'data' AND t.name LIKE 't[_]%' AND c.name LIKE 'f[_][0-9]%'
  AND c.name NOT LIKE '%[_]e' AND c.name NOT LIKE '%unique[_]hash'
  AND NOT EXISTS (SELECT 1 FROM meta.AppField f
                  WHERE CONCAT('t_', f.AppTableId) = t.name AND CONCAT('f_', f.Fid) = c.name);
