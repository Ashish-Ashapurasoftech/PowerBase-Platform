-- A Search Records step inside a Loop runs once per iteration of that loop, and each run now stages its matches in its own
-- workset (the workset id includes the step's execution path, see PipelineEngine.CreateDeterministicWorksetId).
-- UX_PipelineSearchWorkset_RunStep allowed only ONE workset per (run, step ref), so the second iteration of an outer loop
-- either reused the first iteration's finished workset (its nested loop then did nothing) or could not insert its own.
-- WorksetId stays the primary key; (RunMessageId, StepRefId) keeps a plain index for lookups by run.

IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UX_PipelineSearchWorkset_RunStep'
           AND parent_object_id = OBJECT_ID('meta.PipelineSearchWorkset'))
    ALTER TABLE meta.PipelineSearchWorkset DROP CONSTRAINT UX_PipelineSearchWorkset_RunStep;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PipelineSearchWorkset_RunStep'
               AND object_id = OBJECT_ID('meta.PipelineSearchWorkset'))
    CREATE INDEX IX_PipelineSearchWorkset_RunStep ON meta.PipelineSearchWorkset(RunMessageId, StepRefId);
GO
