using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Forms.Commands.CreateForm;
using PowerBase.Domain.Constants;

namespace PowerBase.Application.Forms.Commands.DuplicateForm;

public class DuplicateFormCommandHandler
{
    private readonly IFormRepository _formRepo;
    private readonly IFormRuleRepository _ruleRepo;
    private readonly IQueryContext _queryContext;
    private readonly IAuditRepository _auditRepo;
    private readonly IFieldReferenceIndexer _refIndexer;

    public DuplicateFormCommandHandler(
        IFormRepository formRepo,
        IFormRuleRepository ruleRepo,
        IQueryContext queryContext,
        IAuditRepository auditRepo,
        IFieldReferenceIndexer? refIndexer = null)
    {
        _refIndexer = refIndexer ?? NullFieldReferenceIndexer.Instance;
        _formRepo = formRepo;
        _ruleRepo = ruleRepo;
        _queryContext = queryContext;
        _auditRepo = auditRepo;
    }

    public async Task<FormDetail> HandleAsync(DuplicateFormCommand command, CancellationToken ct = default)
    {
        var source = await _formRepo.GetByPublicIdAsync(command.FormPublicId, ct);
        var newName = command.Name ?? $"{source.Name} (copy)";

        var (newId, newPublicId, map) = await _formRepo.DuplicateAsync(
            command.FormPublicId, newName, _queryContext.UserId, ct);

        var created = await _formRepo.GetByPublicIdAsync(newPublicId, ct);

        await _auditRepo.LogActivityAsync(
            AuditActions.Created, AuditEntityTypes.Form, created.Id.ToString(),
            ct: ct, tableId: source.AppTableId);

        // The copy gets the original's rules too, in the same order and on/off state, each
        // pointed at the copy's own sections and elements.
        foreach (var rule in await _ruleRepo.ListByFormAsync(source.Id, ct))
        {
            var (ruleId, rulePublicId) = await _ruleRepo.CopyToFormAsync(rule, newId, map, _queryContext.UserId, ct);
            await _auditRepo.LogActivityAsync(
                AuditActions.Created, AuditEntityTypes.FormRule, ruleId.ToString(),
                ct: ct, tableId: source.AppTableId);
            await _refIndexer.ReindexFormRuleAsync(rulePublicId, ct);
        }

        await _refIndexer.ReindexFormAsync(newPublicId, ct);

        return CreateFormCommandHandler.MapToDetail(created);
    }
}
