namespace PowerBase.API.Models.Forms;

public class FormRuleDetailResponse
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string? Tags { get; init; }
    public bool IsActive { get; init; }
    public string RunTrigger { get; init; } = string.Empty;
    public string ConditionLogic { get; init; } = string.Empty;
    /// <summary>Nested subsets of conditions (FormRuleConditionTree); empty = a flat list.</summary>
    public List<PowerBase.Domain.Entities.FormRuleConditionGroup> ConditionGroups { get; init; } = [];
    public bool IsExpressionMode { get; init; }
    public string? ExpressionText { get; init; }
    public int DisplayOrder { get; init; }
    public string RowVersion { get; init; } = string.Empty;
    public List<FormRuleConditionResponse> Conditions { get; init; } = [];
    public List<FormRuleActionResponse> Actions { get; init; } = [];
    public DateTime CreatedOn { get; init; }
}

public class FormRuleConditionResponse
{
    public string ConditionKind { get; init; } = "field";
    public long? AppFieldId { get; init; }
    public string Operator { get; init; } = string.Empty;
    public string? Value { get; init; }
    public string? ValueType { get; init; }
    public long? ValueFieldId { get; init; }
    public int DisplayOrder { get; init; }
    public string? GroupKey { get; init; }
    public string? ChangeFromOperator { get; init; }
    public string? ChangeFromValue { get; init; }
    public string? ChangeFromValueType { get; init; }
    public long? ChangeFromValueFieldId { get; init; }
    public string? ChangeToOperator { get; init; }
    public string? ChangeToValue { get; init; }
    public string? ChangeToValueType { get; init; }
    public long? ChangeToValueFieldId { get; init; }
}

public class FormRuleActionResponse
{
    public string ActionType { get; init; } = string.Empty;
    public string TargetType { get; init; } = string.Empty;
    public long? TargetElementId { get; init; }
    public long? TargetSectionId { get; init; }
    public long? TargetBlockId { get; init; }
    public Guid? TargetElementPublicId { get; init; }
    public Guid? TargetSectionPublicId { get; init; }
    public Guid? TargetBlockPublicId { get; init; }
    public Guid? TargetPagePublicId { get; init; }
    public long? TargetFieldId { get; init; }
    public string? ActionValue { get; init; }
    public bool RunOnceOnActivation { get; init; }
    public string? ValueSource { get; init; }
    public long? SourceFieldId { get; init; }
    public string? MessageType { get; init; }
    public string? MessageSeverity { get; init; }
    public bool IsExpressionValue { get; init; }
    public int DisplayOrder { get; init; }
}
