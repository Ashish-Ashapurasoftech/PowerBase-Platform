-- Migration 105: meta.AppRole.IsDisabled — independent toggle for "Disable access to app for users with this role".
-- Previously, disabling access deleted all rows in meta.AppRolePermission (0 permissions = disabled), wiping the
-- role's saved permissions when re-enabling. Storing IsDisabled separately preserves all role permissions and settings.
IF COL_LENGTH('meta.AppRole', 'IsDisabled') IS NULL
BEGIN
    ALTER TABLE meta.AppRole ADD IsDisabled BIT NOT NULL CONSTRAINT DF_AppRole_IsDisabled DEFAULT 0;
END
GO

-- Separate GO batch so SQL Server compiles UPDATE after IsDisabled exists on meta.AppRole.
IF COL_LENGTH('meta.AppRole', 'IsDisabled') IS NOT NULL
BEGIN
    UPDATE r
    SET r.IsDisabled = 1
    FROM meta.AppRole r
    WHERE r.IsDeleted = 0
      AND r.Name <> 'Administrator'
      AND NOT EXISTS (
          SELECT 1 FROM meta.AppRolePermission arp WHERE arp.AppRoleId = r.Id
      );
END
GO
