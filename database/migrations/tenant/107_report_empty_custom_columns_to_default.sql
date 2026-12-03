-- Migration 107: Table reports with an empty column list move to "Default columns".
--
-- A Table report in Custom columns mode now shows exactly its own columns, and when none of them can be shown it shows
-- "Report not available" (as Quickbase does) instead of every field of the table. Before this, an empty Columns list
-- meant "every reportable field", and many reports were stored that way: the seeded "List All" / "List Changes",
-- Quickbase imports of reports on "Default columns" (saved as Custom with no columns), and reports saved before
-- ColumnsMode existed (no ColumnsMode key, which reads as Custom). They are switched to Default columns, so they keep
-- showing fields: the table's Default Report Settings columns, or every reportable non-system field when those were never set.
-- A report that has its own columns, or is already on Default, is untouched. Safe to run more than once.

UPDATE meta.Report
SET Definition = JSON_MODIFY(Definition, '$.ColumnsMode', 'Default')
WHERE ReportType = 'Table'
  AND IsDefaultSettingsRecord = 0
  AND Definition IS NOT NULL
  AND ISJSON(Definition) = 1
  AND ISNULL(JSON_VALUE(Definition, '$.ColumnsMode'), 'Custom') = 'Custom'
  AND NOT EXISTS (SELECT 1 FROM OPENJSON(Definition, '$.Columns'));
GO
