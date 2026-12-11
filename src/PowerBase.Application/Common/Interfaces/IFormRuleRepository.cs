using PowerBase.Domain.Entities;

namespace PowerBase.Application.Common.Interfaces;

public interface IFormRuleRepository
{
    Task<FormRule> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default);
    Task<long> GetAppIdByPublicIdAsync(Guid rulePublicId, CancellationToken ct = default);
    Task<IReadOnlyList<FormRule>> ListByFormAsync(long formId, CancellationToken ct = default);
    /// <summary>Every active, non-deleted rule across every form attached to this table — used by
    /// server-side write-path enforcement, which has no "which form" context (a direct API write
    /// isn't tied to any one form), so it must enforce the full set for the table being written.</summary>
    Task<IReadOnlyList<FormRule>> ListActiveByTableIdAsync(long appTableId, CancellationToken ct = default);
    Task<(long Id, Guid PublicId)> CreateAsync(FormRule rule, CancellationToken ct = default);
    Task SaveRuleBodyAsync(Guid publicId, string name, string? description, string? tags,
        bool isActive, string runTrigger, string conditionLogic, bool isExpressionMode,
        string? expressionText, IReadOnlyList<FormRuleCondition> conditions,
        IReadOnlyList<FormRuleAction> actions, byte[] rowVersion, string? conditionGroupsJson = null, CancellationToken ct = default);
    Task<int> DeleteAsync(Guid publicId, CancellationToken ct = default);
    Task ReorderAsync(long formId, IReadOnlyList<Guid> orderedPublicIds, CancellationToken ct = default);
    Task<int> SetActiveAsync(Guid publicId, bool isActive, CancellationToken ct = default);
    Task<(long Id, Guid PublicId)> DuplicateAsync(Guid sourcePublicId, string newName, long userId, CancellationToken ct = default);
    /// <summary>Copies one rule onto another form (a copied form), as it is — name, on/off, conditions, actions — with
    /// its actions pointed at that form's layout through <paramref name="map"/>.</summary>
    Task<(long Id, Guid PublicId)> CopyToFormAsync(FormRule source, long targetFormId, PowerBase.Application.Forms.FormCopyIdMap map, long userId, CancellationToken ct = default);
}
