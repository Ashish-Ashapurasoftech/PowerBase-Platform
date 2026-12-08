using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Fields.Commands;
using PowerBase.Application.Fields.Common;
using PowerBase.Application.Fields.Settings;
using PowerBase.Application.Formulas;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Fields.Commands.CreateField;

public class CreateFieldResult
{
    public long Id { get; init; }
    public Guid PublicId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Label { get; init; }
    public string? Description { get; init; }
    public string TypeCode { get; init; } = string.Empty;
    public string PhysicalColumnName { get; init; } = string.Empty;
    public bool IsRequired { get; init; }
    public bool IsAuditable { get; init; }
    public int? Fid { get; init; }
    public string? Settings { get; init; }
    public DateTime CreatedOn { get; init; }
    public bool IsEncrypted { get; init; }
    public bool IsAutoFill { get; init; }
}

public class CreateFieldCommandHandler
{
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;
    private readonly IFieldTypeRepository _fieldTypeRepo;
    private readonly ISchemaEngineService _schemaEngine;
    private readonly IQueryContext _queryContext;
    private readonly IAuditRepository _auditRepo;
    private readonly IFormRepository _formRepo;
    private readonly FieldSettingsValidatorRegistry _settingsRegistry;
    private readonly IFieldNameResolver _fieldNameResolver;
    private readonly FieldSettingsGuard _guard;
    private readonly IFieldReferenceIndexer _refIndexer;
    private readonly IAppVariableRepository? _variableRepo;

    public CreateFieldCommandHandler(
        IAppTableRepository tableRepo,
        IAppFieldRepository fieldRepo,
        IFieldTypeRepository fieldTypeRepo,
        ISchemaEngineService schemaEngine,
        IQueryContext queryContext,
        IAuditRepository auditRepo,
        IFormRepository formRepo,
        FieldSettingsValidatorRegistry settingsRegistry,
        IFieldNameResolver fieldNameResolver,
        FieldSettingsGuard guard,
        IFieldReferenceIndexer? refIndexer = null,
        IAppVariableRepository? variableRepo = null)
    {
        _refIndexer = refIndexer ?? NullFieldReferenceIndexer.Instance;
        _variableRepo = variableRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
        _fieldTypeRepo = fieldTypeRepo;
        _schemaEngine = schemaEngine;
        _queryContext = queryContext;
        _auditRepo = auditRepo;
        _formRepo = formRepo;
        _settingsRegistry = settingsRegistry;
        _fieldNameResolver = fieldNameResolver;
        _guard = guard;
    }

    public async Task<CreateFieldResult> HandleAsync(CreateFieldCommand command, CancellationToken ct = default)
    {
        var validator = new CreateFieldCommandValidator();
        var validation = await validator.ValidateAsync(command, ct);
        if (!validation.IsValid)
            throw new ValidationException(
                validation.Errors
                    .GroupBy(e => e.PropertyName)
                    .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray()));

        // Validate per-type Settings JSON before touching the database.
        CreateFieldCommandValidator.ValidateSettings(command.TypeCode, command.Settings, _settingsRegistry);

        // Leading/trailing whitespace is never meaningful here — trim server-side so a client that
        // bypasses the UI (a direct API call) can't persist " Full Name " verbatim. NullIfBlank also
        // collapses a whitespace-only Description down to "unset", matching what omitting it
        // altogether means.
        var label = command.Label.Trim();
        var description = NullIfBlank(command.Description);

        // Reject Required/DefaultValue values the field's type doesn't support. IsUnique isn't settable
        // at creation time, so it's not part of this check here.
        var capErrors = FieldGeneralSettingsCapability.Validate(
            command.TypeCode, command.Settings, label, command.IsRequired, null, command.DefaultValue);
        if (capErrors.Count > 0)
            throw new ValidationException(capErrors.AsReadOnly());

        var table = await _tableRepo.GetByPublicIdAsync(command.TablePublicId, ct);

        if (await _fieldRepo.LabelExistsInTableAsync(table.Id, label, ct: ct))
            throw new DuplicateException("Field", "label", label);

        // Snapshot the table's existing fields before adding this one — used below to auto-advance
        // the Identifying Records picker slots (see AutoAdvanceRecordPickerAsync).
        var existingFields = await _fieldRepo.ListByTableAsync(table.Id, ct) ?? Array.Empty<AppField>();

        _guard.ValidateActionButtonTargets(command.TypeCode, command.Settings, existingFields, selfFieldId: null);

        var fieldType = await _fieldTypeRepo.GetByCodeAsync(command.TypeCode, ct)
            ?? throw new NotFoundException("FieldType", command.TypeCode);

        // Note: the required+None+default invariant is enforced on update and on field-permission
        // changes. A brand-new field has no field-permission rows yet, so there is nothing to check here.

        var nextFid = await _fieldRepo.GetNextFidAsync(table.Id, ct);
        var generatedName = await _fieldNameResolver.GenerateUniqueNameAsync(table.Id, label, isSystem: false, ct);

        // Searchable/Sortable/Reportable/Filterable start from the field type's own defaults (see
        // FieldAdvancedSettingsCapability) rather than one fixed set for every type. Types outside
        // the matrix keep the old fixed defaults, unchanged.
        var advancedDefaults = FieldAdvancedSettingsCapability.Resolve(fieldType.Code, command.Settings)
            ?? new FieldAdvancedSettingsCapability.Defaults(Searchable: false, Sortable: true, Reportable: true, Filterable: true, Auditable: false);

        // Formula text is stored by field ID so a later rename can't break it (see FormulaCanonicalizer).
        var canonicalizer = new FormulaCanonicalizer(existingFields, variables: await FormulaVariables.LoadAsync(_variableRepo, table.AppId, ct));

        var field = new AppField
        {
            AppTableId = table.Id,
            FieldTypeId = fieldType.Id,
            TypeCode = fieldType.Code,
            Name = generatedName,
            Label = label,
            Description = description,
            IsRequired = command.IsRequired,
            DefaultValue = command.DefaultValue,
            Fid = nextFid,
            Settings = canonicalizer.ToStoredSettings(fieldType.Code, command.Settings),
            CreatedBy = _queryContext.UserId,
            // A Lookup / Summary / Formula is always Searchable and Filterable (decision Q4: it goes to the search index).
            IsSearchable = PowerBase.Domain.Constants.ComputedFieldSearch.Apply(advancedDefaults.Searchable, fieldType.Code),
            IsSortable = advancedDefaults.Sortable,
            IsFilterable = PowerBase.Domain.Constants.ComputedFieldSearch.Apply(advancedDefaults.Filterable, fieldType.Code),
            IsReportable = advancedDefaults.Reportable,
            IsAuditable = command.IsAuditable,
            IsEncrypted = command.IsEncrypted && !PowerBase.Domain.Constants.PhysicalNaming.IsEncryptionExemptTypeCode(fieldType.Code),
            // Auto-fill defaults to ON for every type that supports it, except a Reference (see
            // FieldAutoFillCapability.IsOnByDefault) — off for the rest, since it isn't meaningful there.
            IsAutoFill = FieldAutoFillCapability.IsOnByDefault(fieldType.Code),
        };

        var (id, publicId) = await _fieldRepo.CreateAsync(field, ct);
        field.Id = id;
        field.PublicId = publicId;

        var nextPickerSlots = RecordPickerAutoAdvancer.NextSlots(table, existingFields, field.Id);
        if (nextPickerSlots is not null)
        {
            var (f1, f2, f3) = nextPickerSlots.Value;
            await _tableRepo.SetDefaultRecordPickerFieldsAsync(table.Id, f1, f2, f3, ct);
        }

        // Computed fields (Formula) have no physical column — skip column naming and DDL.
        var physicalColumn = string.Empty;
        if (!PhysicalNaming.IsComputedTypeCode(field.TypeCode))
        {
            physicalColumn = PhysicalNaming.ColumnName(field.Fid!.Value);
            await _fieldRepo.UpdatePhysicalColumnNameAsync(id, physicalColumn, ct);
            field.PhysicalColumnName = physicalColumn;
            await _schemaEngine.AddColumnAsync(table, field, ct);
        }

        // Auto-append the new field to all forms on this table where AutoAddNewFields=true
        var formsForTable = await _formRepo.ListByTableAsync(table.PublicId, ct);
        foreach (var form in formsForTable.Where(f => f.AutoAddNewFields && !f.IsQuickPeekForm))
        {
            await _formRepo.AppendFieldToLastSectionAsync(form.Id, field.Fid!.Value, ct);
            await _refIndexer.ReindexFormAsync(form.PublicId, ct);
        }
        await _refIndexer.ReindexFieldAsync(publicId, ct);

        await _auditRepo.LogActivityAsync(
            AuditActions.SchemaChanged, AuditEntityTypes.AppField, id.ToString(), $"Field added: {label} To TableName : {table.Name}", appId: table.AppId, ct: ct, tableId: table.Id);

        return new CreateFieldResult
        {
            Id = id,
            PublicId = publicId,
            Name = field.Name,
            Label = field.Label,
            Description = field.Description,
            TypeCode = command.TypeCode,
            PhysicalColumnName = physicalColumn,
            IsRequired = field.IsRequired,
            IsAuditable = field.IsAuditable,
            Fid = field.Fid,
            Settings = canonicalizer.ToDisplaySettings(field.TypeCode, field.Settings),
            CreatedOn = DateTime.UtcNow,
            IsEncrypted = field.IsEncrypted,
            IsAutoFill = field.IsAutoFill,
        };
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
