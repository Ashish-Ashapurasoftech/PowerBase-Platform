-- Tenant DB: brand rename, second part: seeded text no longer says "workflow" (users see DynaFlow). Codes unchanged.
SET QUOTED_IDENTIFIER ON;
GO

UPDATE meta.Permission
SET    Description = REPLACE(REPLACE(Description, N'workflow automation PowerFlows', N'DynaFlows'), N'workflow automation DynaFlows', N'DynaFlows')
WHERE  Code LIKE N'PowerFlows:%' AND Description LIKE N'%workflow automation%';
GO

UPDATE meta.Capability
SET    Description = N'Controls DynaFlow automations and dynamic form rules.'
WHERE  Code = N'automation' AND Description = N'Controls workflow automation pipelines and dynamic form rules.';
GO
