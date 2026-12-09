-- Migration 109: a Lookup of a Reference shows the parent key that Reference holds (FieldValueTypes.OfLookupSource).
-- Until now every such lookup saved "Reference", which is shown as Number, even when the parent is keyed by a text field:
-- "Session - Related Program" (a lookup of Related Program, keyed by Programs' text "Program ID") showed
-- "Number (Lookup)" while Quickbase and the Reference itself say Text. This saves the Reference's own type on those
-- lookups, and then on lookups of those lookups down a chain. References keyed by Record ID# (Number) are left as
-- "Reference". Rewrites only a lookup that still says "Reference". Safe to run again.
SET NOCOUNT ON;

DECLARE @hop INT = 0, @changed INT = 1;
WHILE @hop < 6 AND @changed > 0
BEGIN
    UPDATE lk SET Settings = JSON_MODIFY(lk.Settings, '$.resultTypeCode', JSON_VALUE(src.Settings, '$.resultTypeCode'))
    FROM meta.AppField lk
    JOIN core.FieldType lft ON lft.Id = lk.FieldTypeId AND lft.Code = 'Lookup'
    JOIN meta.AppField src ON src.AppTableId = TRY_CAST(JSON_VALUE(lk.Settings, '$.sourceTableId') AS BIGINT)
                          AND src.Fid = TRY_CAST(JSON_VALUE(lk.Settings, '$.sourceFid') AS INT)
                          AND src.IsDeleted = 0
    JOIN core.FieldType sft ON sft.Id = src.FieldTypeId AND sft.Code IN ('Reference', 'Lookup')
    WHERE lk.IsDeleted = 0
      AND ISJSON(lk.Settings) = 1 AND ISJSON(src.Settings) = 1
      AND JSON_VALUE(lk.Settings, '$.sourceSubField') IS NULL
      AND JSON_VALUE(lk.Settings, '$.resultTypeCode') = 'Reference'
      AND JSON_VALUE(src.Settings, '$.sourceSubField') IS NULL
      AND ISNULL(JSON_VALUE(src.Settings, '$.resultTypeCode'), N'') NOT IN (N'', N'Number', N'Reference');

    SET @changed = @@ROWCOUNT;
    SET @hop += 1;
END;
