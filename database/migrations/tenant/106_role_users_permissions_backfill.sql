-- Migration 106: Roles > Advanced Permissions > App Administration.
--
-- The app's Users page and Users API used to be gated only by roles:manage (and the role hierarchy). They now follow
-- users:manage (see the Users page, change a user's role, remove users, user-picker visibility) and users:invite
-- (Share app / Add user / Invite). So no role loses the Users page, every role that holds roles:manage gets both.
-- The role hierarchy (rank / "manageable roles") is unchanged and still decides WHICH roles a user may assign or manage.

INSERT INTO meta.AppRolePermission (AppRoleId, PermissionId)
SELECT arp.AppRoleId, up.Id
FROM meta.AppRolePermission arp
JOIN meta.Permission rp ON rp.Id = arp.PermissionId AND rp.Code = 'roles:manage'
CROSS JOIN meta.Permission up
WHERE up.Code IN ('users:manage', 'users:invite')
  AND NOT EXISTS (SELECT 1 FROM meta.AppRolePermission x WHERE x.AppRoleId = arp.AppRoleId AND x.PermissionId = up.Id);
GO
