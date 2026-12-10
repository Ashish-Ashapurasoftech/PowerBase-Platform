using PowerBase.Domain.Entities;

namespace PowerBase.Application.Forms;

/// <summary>
/// When a form is copied every section, block, element and page gets a new identity. This maps each one of the
/// original form to its copy, so the original's rules can be copied too and still act on the copy's own layout
/// (a copied "Show section X" shows the copy's section X, not the original form's).
/// </summary>
public sealed class FormCopyIdMap
{
    public Dictionary<Guid, Guid> Sections { get; } = new();
    public Dictionary<Guid, Guid> Blocks { get; } = new();
    public Dictionary<Guid, Guid> Elements { get; } = new();
    public Dictionary<Guid, Guid> Pages { get; } = new();

    /// <summary>The original's numeric ids, for rule actions that only hold the numeric id (older rules).</summary>
    public Dictionary<long, Guid> SectionIds { get; } = new();
    public Dictionary<long, Guid> BlockIds { get; } = new();
    public Dictionary<long, Guid> ElementIds { get; } = new();

    /// <summary>
    /// A copy of <paramref name="action"/> pointing at the copied form's layout. A target that maps is given as its new
    /// GUID only (the numeric id is resolved from it on insert); a target that doesn't map (already gone from the
    /// original form) is kept as it was, so the copy behaves as the original does. Fields belong to the table, so field
    /// ids are kept as they are.
    /// </summary>
    public FormRuleAction Remap(FormRuleAction action)
    {
        var copy = new FormRuleAction
        {
            ActionType = action.ActionType,
            TargetType = action.TargetType,
            TargetElementId = action.TargetElementId,
            TargetSectionId = action.TargetSectionId,
            TargetBlockId = action.TargetBlockId,
            TargetElementPublicId = action.TargetElementPublicId,
            TargetSectionPublicId = action.TargetSectionPublicId,
            TargetBlockPublicId = action.TargetBlockPublicId,
            TargetPagePublicId = action.TargetPagePublicId,
            TargetFieldId = action.TargetFieldId,
            ActionValue = action.ActionValue,
            RunOnceOnActivation = action.RunOnceOnActivation,
            IsExpressionValue = action.IsExpressionValue,
            ValueSource = action.ValueSource,
            SourceFieldId = action.SourceFieldId,
            MessageType = action.MessageType,
            MessageSeverity = action.MessageSeverity,
            DisplayOrder = action.DisplayOrder,
        };

        if (Resolve(action.TargetElementPublicId, action.TargetElementId, Elements, ElementIds) is { } element)
        {
            copy.TargetElementPublicId = element;
            copy.TargetElementId = null;
        }
        if (Resolve(action.TargetSectionPublicId, action.TargetSectionId, Sections, SectionIds) is { } section)
        {
            copy.TargetSectionPublicId = section;
            copy.TargetSectionId = null;
        }
        if (Resolve(action.TargetBlockPublicId, action.TargetBlockId, Blocks, BlockIds) is { } block)
        {
            copy.TargetBlockPublicId = block;
            copy.TargetBlockId = null;
        }
        if (action.TargetPagePublicId is { } page && Pages.TryGetValue(page, out var newPage))
            copy.TargetPagePublicId = newPage;

        return copy;
    }

    private static Guid? Resolve(Guid? publicId, long? id, Dictionary<Guid, Guid> byPublicId, Dictionary<long, Guid> byId)
    {
        if (publicId is { } p && byPublicId.TryGetValue(p, out var fromPublicId)) return fromPublicId;
        if (publicId is null && id is { } i && byId.TryGetValue(i, out var fromId)) return fromId;
        return null;
    }
}
