using System.Text.Json;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Reports;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Common.Services;

public class AppSeeder : IAppSeeder
{
    /// <summary>The labels of the system fields every table is seeded with — no other field on a table may use one.</summary>
    public static readonly IReadOnlyList<string> SystemFieldLabels = ["Record ID#", "Date Created", "Date Modified", "Record Owner", "Last Modified By"];

    private readonly IAppTableRepository _tableRepo;
    private readonly ISchemaEngineService _schemaEngine;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IReportRepository _reportRepo;
    private readonly IFieldTypeRepository _fieldTypeRepo;
    private readonly IFormRepository _formRepo;
    private readonly IAppRolePermissionRepository _permRepo;
    private readonly IFieldNameResolver _fieldNameResolver;

    public AppSeeder(
        IAppTableRepository tableRepo,
        ISchemaEngineService schemaEngine,
        IAppFieldRepository fieldRepo,
        IReportRepository reportRepo,
        IFieldTypeRepository fieldTypeRepo,
        IFormRepository formRepo,
        IAppRolePermissionRepository permRepo,
        IFieldNameResolver fieldNameResolver)
    {
        _tableRepo = tableRepo;
        _schemaEngine = schemaEngine;
        _fieldRepo = fieldRepo;
        _reportRepo = reportRepo;
        _fieldTypeRepo = fieldTypeRepo;
        _formRepo = formRepo;
        _permRepo = permRepo;
        _fieldNameResolver = fieldNameResolver;
    }

    public async Task<AppTable> CreateTableWithDefaultsAsync(AppTable table, long userId, bool seedDefaultViews = true, CancellationToken ct = default,
        bool seedDefaultReports = true, bool seedDefaultForm = true)
    {
        // Generated here rather than by each caller — this is the one place that actually inserts
        // an AppTable row (IAppTableRepository.CreateAsync has no other caller in the codebase), so
        // it's the only spot guaranteed to run for every table-creation path (single "add table",
        // the "create app with tables" wizard, …). It used to be computed only by
        // CreateTableCommandHandler; CreateAppCommandHandler's own table-seeding path never set it
        // at all, so every table created via that wizard got the entity default (empty string) —
        // fine for the first table in an app, but the second one collided on
        // UX_AppTable_AppId_Alias since both had the same (AppId, '') key.
        // An alias supplied by the caller (QBL/PBL import keeps the source table's _DBID_* alias) wins when it is free.
        if (string.IsNullOrWhiteSpace(table.Alias) || await _tableRepo.AliasExistsInAppAsync(table.AppId, table.Alias, ct))
            table.Alias = await GenerateUniqueAliasAsync(table.AppId, table.Name, ct);

        var (id, publicId) = await _tableRepo.CreateAsync(table, ct);
        table.Id = id;
        table.PublicId = publicId;

        // A table row whose data table could not be created would fail every read of it (a "ghost table", the table-level twin of the
        // UAT ghost field of 10 Dec 2026). A brand-new table has no other users, so nothing can hold it and one transaction is not
        // needed: if the CREATE fails or is cancelled, the row is taken back out with CancellationToken.None and the error rethrown.
        try
        {
            var physicalName = PhysicalNaming.TableName(id);
            await _tableRepo.UpdatePhysicalNameAsync(id, physicalName, ct);
            table.PhysicalTableName = physicalName;

            await _schemaEngine.CreateTableAsync(table, ct);
        }
        catch
        {
            try
            {
                await _tableRepo.DeleteAsync(publicId, CancellationToken.None);
            }
            catch (Exception)
            {
                // The original failure is the one to report; the consistency check lists a table row left without its table.
            }
            throw;
        }

        // Seed system fields (Quickbase FID equivalents)
        var userTypeId = await _fieldTypeRepo.GetIdByCodeAsync("User", ct);
        var numberTypeId = await _fieldTypeRepo.GetIdByCodeAsync("Number", ct);
        var dateTimeTypeId = await _fieldTypeRepo.GetIdByCodeAsync("DateTime", ct);

        // Fid values match Quickbase conventions: Record ID# = 3, system fields occupy 1–5.
        // "Label" here is the human-readable display value; Name is auto-generated from it
        // (S_<slug>, since these are system fields) and never shown to users.
        (string Label, int TypeId, string PhysCol, int Order, int Fid)[] systemFieldDefs =
        [
            ("Record ID#",       numberTypeId,   "Id",         1, 3),
            ("Date Created",     dateTimeTypeId, "CreatedOn",  2, 1),
            ("Date Modified",    dateTimeTypeId, "ModifiedOn", 3, 2),
            ("Record Owner",     userTypeId,     "CreatedBy",  4, 4),
            ("Last Modified By", userTypeId,     "ModifiedBy", 5, 5),
        ];

        var seededFids = new Dictionary<string, int>();
        long? recordIdFieldId = null;
        foreach (var (label, typeId, physCol, order, fid) in systemFieldDefs)
        {
            var f = new AppField
            {
                AppTableId = table.Id,
                FieldTypeId = typeId,
                Name = await _fieldNameResolver.GenerateUniqueNameAsync(table.Id, label, isSystem: true, ct),
                Label = label,
                PhysicalColumnName = physCol,
                IsSystem = true,
                // Only Searchable/Reportable are meaningful (and user-togglable) for a system field
                // on the Field Detail page — everything else starts off, matching what
                // UpdateFieldCommandHandler now enforces on every subsequent save (see
                // SystemFieldSettingsPolicy and the system-field coercion block there). Previously
                // Sortable/Filterable varied per field and IsAuditable inherited AppField's `= true`
                // entity default — a table created before that policy existed had those flags fixed
                // by migration 052; this keeps newly-created tables consistent with it from the start.
                IsReportable = true,
                IsSearchable = false,
                IsRequired = false,
                IsUnique = false,
                IsSortable = false,
                IsFilterable = false,
                IsAuditable = false,
                IsEncrypted = false,
                DisplayOrder = order,
                Fid = fid,
            };
            var (fieldId, _) = await _fieldRepo.CreateAsync(f, ct);
            seededFids[label] = fid;
            if (label == "Record ID#") recordIdFieldId = fieldId;
        }

        // Identifying Records starts out pointing at Record ID# — the first real field the user
        // adds takes over slot 1 automatically (see CreateFieldCommandHandler), same as Quickbase.
        if (recordIdFieldId.HasValue)
        {
            await _tableRepo.SetDefaultRecordPickerFieldsAsync(table.Id, recordIdFieldId.Value, null, null, ct);
            table.DefaultRecordPickerField1Id = recordIdFieldId;
        }

        // Default reports and Main Form are skipped when the caller is supplying its own (import) —
        // see IAppSeeder.CreateTableWithDefaultsAsync. Everything above and below this block is
        // structural and always seeded.
        if (!seedDefaultViews)
        {
            await _permRepo.SeedDefaultsForTableAsync(table.Id, table.AppId, ct);
            return table;
        }

        // Seed default reports — sort/filter use FIDs, not internal Ids
        var dateModifiedFid = seededFids["Date Modified"];

        if (seedDefaultReports)
        {
            await _reportRepo.CreateAsync(new Report
            {
                AppTableId = table.Id,
                OwnerId = userId,
                Name = "List All",
                ReportType = "Table",
                Visibility = "Shared",
                // Default columns: the table's Default Report Settings columns (a Custom report with no columns shows nothing).
                Definition = JsonSerializer.Serialize(new ReportDefinition { ColumnsMode = "Default" }),
                IsDefault = true,
                DisplayOrder = 1,
            }, ct);

            await _reportRepo.CreateAsync(new Report
            {
                AppTableId = table.Id,
                OwnerId = userId,
                Name = "List Changes",
                ReportType = "Table",
                Visibility = "Shared",
                Definition = JsonSerializer.Serialize(new ReportDefinition
                {
                    ColumnsMode = "Default",
                    SortFields = [new SortSpec { FieldId = dateModifiedFid, Desc = true }],
                }),
                IsDefault = false,
                DisplayOrder = 2,
            }, ct);
        }

        // The hidden row backing "Default Report Settings" (see Report.IsDefaultSettingsRecord) —
        // deliberately its own row, never "List All" above, so editing List All's own settings
        // (or any other report's) never bleeds into what other reports' "Default columns"/"Default
        // dynamic filters" mode inherits, and vice versa. Never shown in any reports list.
        await _reportRepo.CreateAsync(new Report
        {
            AppTableId = table.Id,
            OwnerId = userId,
            Name = "Default Report Settings",
            ReportType = "Table",
            Visibility = "Shared",
            Definition = JsonSerializer.Serialize(new ReportDefinition()),
            IsDefault = false,
            IsDefaultSettingsRecord = true,
            DisplayOrder = 0,
        }, ct);

        if (!seedDefaultForm)
        {
            await _permRepo.SeedDefaultsForTableAsync(table.Id, table.AppId, ct);
            return table;
        }

        // Auto-create "Main Form" with all seeded system fields in a default section
        var mainForm = new Form
        {
            AppTableId        = table.Id,
            Name              = "Main Form",
            IsDefault         = true,
            AutoAddNewFields  = true,
            ShowBuiltInFields = false,
            SaveOptions       = "SaveKeepWorking,SaveNew,SaveNext,SaveView",
            DisplayOrder      = 1,
            CreatedBy         = userId,
        };
        var (formId, _) = await _formRepo.CreateAsync(mainForm, ct);

        var defaultBlock = new FormSectionBlock
        {
            Width        = 1,
            DisplayOrder = 1,
            Elements     = [],
            // Grid-snap coordinates (Phase 8) — seeded directly instead of leaving these null,
            // which used to make the frontend's legacy-layout migration (deriveGridFromLegacy)
            // give this lone block the section's FULL grid width the first time the form was
            // opened in the designer. 4 matches DEFAULT_SECTION_COL_SPAN, the same default a
            // manually-added section's first column already gets.
            ColStart     = 1,
            ColSpan      = 4,
        };
        var defaultSection = new FormSection
        {
            FormId       = formId,
            Name         = "Section 1",
            DisplayOrder = 1,
            Blocks       = [defaultBlock],
        };
        await _formRepo.SaveLayoutAsync(formId, [defaultSection], ct: ct);

        // Seed default table-permission rows for every existing role in the app
        await _permRepo.SeedDefaultsForTableAsync(table.Id, table.AppId, ct);

        return table;
    }

    /// <summary>Generates a table's stable formula alias from its name (see
    /// <see cref="TableAliasNaming.Generate"/>), appending _2, _3, ... on collision with another
    /// table already in the app. The alias is immutable after creation — a later rename never
    /// regenerates it, so existing Custom Data Rules referencing it keep working.</summary>
    private async Task<string> GenerateUniqueAliasAsync(long appId, string name, CancellationToken ct)
    {
        var baseAlias = TableAliasNaming.Generate(name);
        var alias = baseAlias;
        var suffix = 2;
        while (await _tableRepo.AliasExistsInAppAsync(appId, alias, ct))
        {
            alias = $"{baseAlias}_{suffix}";
            suffix++;
        }
        return alias;
    }
}
