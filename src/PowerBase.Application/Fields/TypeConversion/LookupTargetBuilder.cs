using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Domain.FieldSettings;

namespace PowerBase.Application.Fields.TypeConversion;

/// <summary>Change Type → Lookup: the relationship (by its reference field) and the parent field the lookup shows.</summary>
public sealed record LookupTargetDto(Guid RelationshipPublicId, int SourceFid);

/// <summary>
/// Checks a Change Type → Lookup request's target on the server and builds the lookup's settings exactly as Add Lookup does
/// (spec 2026-12-09-change-type-to-lookup §5.2, §5.4): a linked relationship this table is the child of, and a parent field of
/// the same type that can be looked up. The same checks as a Lookup's "Lookup field options" (UpdateLookupSourceCommandHandler),
/// for a field that isn't a lookup yet. Read-only.
/// </summary>
public sealed class LookupTargetBuilder
{
    public const string ErrorKey = "lookupTarget";
    public const string MissingTargetMessage = "Choose the reference field and the field to look up.";

    private readonly IRelationshipRepository _relRepo;
    private readonly IAppTableRepository _tableRepo;
    private readonly IAppFieldRepository _fieldRepo;

    public LookupTargetBuilder(IRelationshipRepository relRepo, IAppTableRepository tableRepo, IAppFieldRepository fieldRepo)
    {
        _relRepo = relRepo;
        _tableRepo = tableRepo;
        _fieldRepo = fieldRepo;
    }

    public async Task<(string SettingsJson, Relationship Relationship, AppTable Parent, AppField Source)> BuildAsync(
        AppTable table, AppField field, LookupTargetDto? target, CancellationToken ct)
    {
        if (target is null || target.RelationshipPublicId == Guid.Empty || target.SourceFid <= 0)
            throw Invalid(MissingTargetMessage);

        var rel = await _relRepo.GetByPublicIdAsync(target.RelationshipPublicId, ct);
        if (rel is null || rel.IsDeleted || rel.ChildTableId != table.Id)
            throw Invalid($"Choose a reference field on the {table.Name} table.");
        var childFields = await _fieldRepo.ListByTableAsync(table.Id, ct);
        if (!childFields.Any(f => f.Id == rel.ReferenceFieldId && !f.IsDeleted))
            throw Invalid("The reference field of that relationship no longer exists.");
        if (!ReferenceLinkState.IsLinked(childFields, rel.ReferenceFid))
            throw Invalid(ReferenceLinkState.UnlinkedMessage);

        var parent = await _tableRepo.GetByIdAsync(rel.ParentTableId, ct);
        var source = (await _fieldRepo.ListByTableAsync(parent.Id, ct)).FirstOrDefault(f => f.Fid == target.SourceFid && !f.IsDeleted)
            ?? throw Invalid($"Field {target.SourceFid} was not found on the {parent.Name} table.");
        if (!LookupSourceCompatibility.CanBeSource(source))
            throw Invalid($"'{Display(source)}' has no value a lookup can show.");
        if (source.Id == field.Id || await LookupSourceRules.ChainReachesAsync(source, field.Id, _fieldRepo, ct))
            throw Invalid($"'{Display(source)}' reads this field, so it can't be looked up.");

        string sourceTypeCode;
        string? resultTypeCode;
        try
        {
            (sourceTypeCode, resultTypeCode) = await LookupChain.ResolveForNewLookupAsync(source, null, _fieldRepo, ct);
        }
        catch (ValidationException ex)
        {
            throw Invalid(ex.Errors.Values.SelectMany(v => v).FirstOrDefault() ?? "This field can't be looked up.");
        }

        var fieldType = FieldValueTypes.Of(field);
        if (!LookupSourceCompatibility.IsCompatible(fieldType, resultTypeCode))
            throw Invalid($"'{Display(source)}' holds {resultTypeCode ?? "an unknown type of"} values, but '{Display(field)}' holds "
                          + $"{fieldType} values. Choose a field of the same type.");

        var settings = RelationshipFieldFactory.Serialize(new LookupSettings
        {
            RelationshipId = rel.Id,
            ReferenceFid = rel.ReferenceFid,
            SourceTableId = parent.Id,
            SourceFid = source.Fid,
            SourceTypeCode = sourceTypeCode,
            ResultTypeCode = resultTypeCode,
        });
        if (await ReadsItselfAsync(table, parent, field, settings, ct))
            throw Invalid($"'{Display(source)}' is worked out from this field, so this field can't look it up.");
        return (settings, rel, parent, source);
    }

    /// <summary>True when the field, as the new lookup, would read a value worked out from itself (a parent summary of it, or of a formula
    /// that may read it): the compute dependency graph of the app's tables, with the field replaced by the lookup, has it in a cycle.
    /// The graph treats a formula as reading every field of its table, so this errs on the side of refusing.</summary>
    private async Task<bool> ReadsItselfAsync(AppTable table, AppTable parent, AppField field, string settings, CancellationToken ct)
    {
        if (field.Fid is not int fid) return false;
        var tables = (await _tableRepo.ListByAppAsync(table.AppId, ct)).ToList();
        if (tables.All(t => t.Id != parent.Id)) tables.Add(parent);
        var fields = new List<AppField>();
        foreach (var t in tables)
            fields.AddRange((await _fieldRepo.ListByTableAsync(t.Id, ct)).Where(f => !f.IsDeleted && f.Id != field.Id));
        fields.Add(new AppField
        {
            Id = field.Id, PublicId = field.PublicId, AppTableId = field.AppTableId, Fid = fid, Name = field.Name, Label = field.Label,
            TypeCode = nameof(Domain.Enums.FieldTypeCode.Lookup), Settings = settings,
        });
        var schema = new ComputeSchema(fields, tables.ToDictionary(t => t.Id, t => t.AppId), new HashSet<long>());
        return DependencyGraph.Build(schema).InCycle.Contains(new FieldKey(table.Id, fid));
    }

    public static string Display(AppField f) => string.IsNullOrWhiteSpace(f.Label) ? f.Name : f.Label!;

    private static ValidationException Invalid(string message) =>
        new(new Dictionary<string, string[]> { [ErrorKey] = [message] });
}
