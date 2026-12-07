-- Migration 110: URLRoot() now ends with "/" as in Quickbase, so imported formulas like URLRoot() & "up/" & Dbid() & ...
-- and URLRoot() & "db/" & ... build a proper address (they gave "…azurestaticapps.netup/…" before). Formulas written for
-- the old slash-free value — the "Add {child}" link PowerBase makes for a relationship, URLRoot() & "/app/" & AppID() …,
-- and any typed the same way — would now give "//app/". This drops that extra slash in field settings (the JSON holds the
-- formula with its quotes escaped as \"). The frontend also accepts a doubled slash, for formulas kept elsewhere.
-- Safe to run again: a formula already without the slash is not matched.
SET NOCOUNT ON;

UPDATE meta.AppField
SET Settings = REPLACE(REPLACE(Settings, N'URLRoot() & \"/', N'URLRoot() & \"'), N'URLRoot()&\"/', N'URLRoot()&\"')
WHERE IsDeleted = 0
  AND (Settings LIKE N'%URLRoot() & \"/%' OR Settings LIKE N'%URLRoot()&\"/%');
