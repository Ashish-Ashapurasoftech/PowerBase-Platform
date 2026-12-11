-- Control DB: brand rename (Powerbase -> Dynaly) of the SuperAdmin role description. Code unchanged.
UPDATE core.SystemRole
SET    Description = N'Full platform-level access. Assigned to internal Dynaly staff only.'
WHERE  Code = N'SuperAdmin'
  AND  Description = N'Full platform-level access. Assigned to internal Powerbase staff only.';
GO
