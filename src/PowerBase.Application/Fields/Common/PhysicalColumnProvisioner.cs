using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Fields.Common;

/// <summary>
/// Gives a field that was just inserted into <c>meta.AppField</c> its physical column, and takes the field back out again if that fails.
/// The metadata row and the <c>ALTER TABLE ... ADD</c> are two separate commands (the DDL cannot join the metadata transaction), so a
/// failed or cancelled ALTER — a lock wait or timeout on a big table, a dropped connection, the caller going away — used to leave a field
/// whose column never existed. Every read that selects all of the table's fields then failed with <c>Invalid column name 'f_N'</c>
/// (UAT Sessions table, 10 Dec 2026: ~4 errors a second until the field was deleted by hand).
/// </summary>
public static class PhysicalColumnProvisioner
{
    /// <summary>
    /// Inserts a new field and, for a stored type, its column as ONE unit (<see cref="ISchemaEngineService.CreateFieldWithColumnAsync"/>):
    /// the row and the column are committed together or not at all, and <paramref name="field"/> gets its Id, PublicId and column name.
    /// <paramref name="keepFid"/> = the caller asked for this exact Fid; otherwise the next free Fid is read again inside the table's DDL
    /// lock, so two creates on one table never collide. During an import (no single transaction, see ImportAppFromPbl) the old two-step
    /// path with <see cref="AddColumnOrDiscardFieldAsync"/> is used instead.
    /// </summary>
    public static async Task CreateFieldAsync(
        ISchemaEngineService schemaEngine, IAppFieldRepository fieldRepo, AppTable table, AppField field, bool keepFid, CancellationToken ct)
    {
        if (PhysicalNaming.IsComputedTypeCode(field.TypeCode))
        {
            (field.Id, field.PublicId) = await fieldRepo.CreateAsync(field, ct);
            return;
        }

        if (PowerBase.Application.Import.Jobs.ImportRuntime.Fids is not null)
        {
            (field.Id, field.PublicId) = await fieldRepo.CreateAsync(field, ct);
            await AddColumnOrDiscardFieldAsync(schemaEngine, fieldRepo, table, field, ct);
            return;
        }

        await schemaEngine.CreateFieldWithColumnAsync(table, field, async transaction =>
        {
            if (!keepFid)
                field.Fid = await fieldRepo.GetNextFidAsync(table.Id, transaction, ct);
            field.PhysicalColumnName = PhysicalNaming.ColumnName(field.Fid!.Value);
            (field.Id, field.PublicId) = await fieldRepo.CreateAsync(field, transaction, ct);
        }, ct);
    }

    /// <summary>
    /// Names the field's column on the row and adds it to the data table. Not for computed types (they have no column).
    /// On any failure the field is soft-deleted with <see cref="CancellationToken.None"/> — the caller's token is often the very reason
    /// for the failure — and the original exception is rethrown. A column the ALTER did manage to add before failing is left in place:
    /// the ADD is guarded by IF NOT EXISTS, so a later field that takes the same Fid reuses it.
    /// </summary>
    public static async Task AddColumnOrDiscardFieldAsync(
        ISchemaEngineService schemaEngine, IAppFieldRepository fieldRepo, AppTable table, AppField field, CancellationToken ct)
    {
        try
        {
            var physicalColumn = PhysicalNaming.ColumnName(field.Fid!.Value);
            await fieldRepo.UpdatePhysicalColumnNameAsync(field.Id, physicalColumn, ct);
            field.PhysicalColumnName = physicalColumn;
            await schemaEngine.AddColumnAsync(table, field, ct);
        }
        catch
        {
            try
            {
                await fieldRepo.DeleteAsync(field.PublicId, table.Id, CancellationToken.None);
            }
            catch (Exception)
            {
                // The original failure is the one to report; a field that could not be removed here is still deletable by hand.
            }
            throw;
        }
    }
}
