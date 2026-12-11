using Dapper;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Repositories;

public class FormRuleRepository : TenantRepositoryBase, IFormRuleRepository
{
    private readonly IMetadataCache _cache;

    public FormRuleRepository(ITenantConnectionFactory connectionFactory, IQueryContext queryContext, IMetadataCache cache)
        : base(connectionFactory, queryContext)
    {
        _cache = cache;
    }

    /// <summary>Drops the cached rule lists (Forms group, shared with FormRepository: a form delete hides its rules) and rule ids.
    /// Called BEFORE every write below; most run in a transaction.</summary>
    private void FormsChanging()
    {
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Forms, inTransaction: true);
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Ids, inTransaction: true);
    }

    private const string RuleSelectColumns = """
        Id, PublicId, FormId, Name, Description, Tags, IsActive,
        IsExpressionMode, ExpressionText, RunTrigger, ConditionLogic, ConditionGroupsJson, DisplayOrder,
        IsDeleted, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy, RowVersion
        """;

    private const string GetByPublicIdSql = $"""
        SELECT {RuleSelectColumns}
        FROM meta.FormRule
        WHERE PublicId = @publicId
          AND IsDeleted = 0
        """;

    private const string GetAppIdByPublicIdSql = """
        SELECT t.AppId
        FROM meta.FormRule r
        JOIN meta.Form f     ON f.Id = r.FormId
        JOIN meta.AppTable t ON t.Id = f.AppTableId
        WHERE r.PublicId = @publicId AND r.IsDeleted = 0
        """;

    private const string ListByFormRulesSql = $"""
        SELECT {RuleSelectColumns}
        FROM meta.FormRule
        WHERE FormId = @formId AND IsDeleted = 0
        ORDER BY DisplayOrder, Id
        """;

    private const string ListActiveByTableIdRulesSql = """
        SELECT r.Id, r.PublicId, r.FormId, r.Name, r.Description, r.Tags, r.IsActive,
               r.IsExpressionMode, r.ExpressionText, r.RunTrigger, r.ConditionLogic, r.ConditionGroupsJson, r.DisplayOrder,
               r.IsDeleted, r.CreatedOn, r.CreatedBy, r.ModifiedOn, r.ModifiedBy, r.RowVersion
        FROM meta.FormRule r
        JOIN meta.Form f ON f.Id = r.FormId
        WHERE f.AppTableId = @appTableId AND f.IsDeleted = 0 AND r.IsDeleted = 0 AND r.IsActive = 1
        ORDER BY r.FormId, r.DisplayOrder, r.Id
        """;

    private const string ListActiveByTableIdConditionsSql = """
        SELECT c.Id, c.FormRuleId, c.ConditionKind, c.AppFieldId, c.Operator, c.Value, c.ValueType, c.ValueFieldId, c.DisplayOrder, c.GroupKey,
               c.ChangeFromOperator, c.ChangeFromValue, c.ChangeFromValueType, c.ChangeFromValueFieldId,
               c.ChangeToOperator, c.ChangeToValue, c.ChangeToValueType, c.ChangeToValueFieldId
        FROM meta.FormRuleCondition c
        JOIN meta.FormRule r ON r.Id = c.FormRuleId
        JOIN meta.Form f ON f.Id = r.FormId
        WHERE f.AppTableId = @appTableId AND f.IsDeleted = 0 AND r.IsDeleted = 0 AND r.IsActive = 1
        ORDER BY c.FormRuleId, c.DisplayOrder
        """;

    private const string ListActiveByTableIdActionsSql = """
        SELECT a.Id, a.FormRuleId, a.ActionType, a.TargetType,
               a.TargetElementId, a.TargetSectionId, a.TargetBlockId,
               a.TargetElementPublicId, a.TargetSectionPublicId, a.TargetBlockPublicId, a.TargetPagePublicId, a.ActionValue,
               a.RunOnceOnActivation, a.IsExpressionValue, a.ValueSource, a.SourceFieldId, a.MessageType, a.MessageSeverity, a.TargetFieldId, a.DisplayOrder
        FROM meta.FormRuleAction a
        JOIN meta.FormRule r ON r.Id = a.FormRuleId
        JOIN meta.Form f ON f.Id = r.FormId
        WHERE f.AppTableId = @appTableId AND f.IsDeleted = 0 AND r.IsDeleted = 0 AND r.IsActive = 1
        ORDER BY a.FormRuleId, a.DisplayOrder
        """;

    private const string ListConditionsSql = """
        SELECT c.Id, c.FormRuleId, c.ConditionKind, c.AppFieldId, c.Operator, c.Value, c.ValueType, c.ValueFieldId, c.DisplayOrder, c.GroupKey,
               c.ChangeFromOperator, c.ChangeFromValue, c.ChangeFromValueType, c.ChangeFromValueFieldId,
               c.ChangeToOperator, c.ChangeToValue, c.ChangeToValueType, c.ChangeToValueFieldId
        FROM meta.FormRuleCondition c
        JOIN meta.FormRule r ON r.Id = c.FormRuleId
        WHERE r.FormId = @formId AND r.IsDeleted = 0
        ORDER BY c.FormRuleId, c.DisplayOrder
        """;

    private const string ListActionsSql = """
        SELECT a.Id, a.FormRuleId, a.ActionType, a.TargetType,
               a.TargetElementId, a.TargetSectionId, a.TargetBlockId,
               a.TargetElementPublicId, a.TargetSectionPublicId, a.TargetBlockPublicId, a.TargetPagePublicId, a.ActionValue,
               a.RunOnceOnActivation, a.IsExpressionValue, a.ValueSource, a.SourceFieldId, a.MessageType, a.MessageSeverity, a.TargetFieldId, a.DisplayOrder
        FROM meta.FormRuleAction a
        JOIN meta.FormRule r ON r.Id = a.FormRuleId
        WHERE r.FormId = @formId AND r.IsDeleted = 0
        ORDER BY a.FormRuleId, a.DisplayOrder
        """;

    private const string InsertRuleSql = """
        INSERT INTO meta.FormRule
            (FormId, Name, Description, Tags, IsActive, IsExpressionMode,
             ExpressionText, RunTrigger, ConditionLogic, ConditionGroupsJson, DisplayOrder, IsDeleted,
             CreatedOn, CreatedBy)
        OUTPUT INSERTED.Id, INSERTED.PublicId
        VALUES
            (@formId, @name, @description, @tags, @isActive, @isExpressionMode,
             @expressionText, @runTrigger, @conditionLogic, @conditionGroupsJson, @displayOrder, 0,
             SYSUTCDATETIME(), @createdBy)
        """;

    private const string UpdateRuleHeaderSql = """
        UPDATE meta.FormRule
        SET Name             = @name,
            Description      = @description,
            Tags             = @tags,
            IsActive         = @isActive,
            IsExpressionMode = @isExpressionMode,
            ExpressionText   = @expressionText,
            RunTrigger       = @runTrigger,
            ConditionLogic   = @conditionLogic,
            ConditionGroupsJson = @conditionGroupsJson,
            ModifiedOn       = SYSUTCDATETIME(),
            ModifiedBy       = @modifiedBy
        WHERE PublicId = @publicId AND IsDeleted = 0 AND RowVersion = @rowVersion
        """;

    private const string DeleteConditionsSql = "DELETE FROM meta.FormRuleCondition WHERE FormRuleId = @formRuleId";
    private const string DeleteActionsSql    = "DELETE FROM meta.FormRuleAction    WHERE FormRuleId = @formRuleId";

    private const string InsertConditionSql = """
        INSERT INTO meta.FormRuleCondition (FormRuleId, ConditionKind, AppFieldId, Operator, Value, ValueType, ValueFieldId, DisplayOrder, GroupKey,
                                             ChangeFromOperator, ChangeFromValue, ChangeFromValueType, ChangeFromValueFieldId,
                                             ChangeToOperator, ChangeToValue, ChangeToValueType, ChangeToValueFieldId)
        VALUES (@formRuleId, @conditionKind, @appFieldId, @operator, @value, @valueType, @valueFieldId, @displayOrder, @groupKey,
                @changeFromOperator, @changeFromValue, @changeFromValueType, @changeFromValueFieldId,
                @changeToOperator, @changeToValue, @changeToValueType, @changeToValueFieldId)
        """;

    private const string InsertActionSql = """
        INSERT INTO meta.FormRuleAction (FormRuleId, ActionType, TargetType, TargetElementId, TargetSectionId, TargetBlockId,
                                         TargetElementPublicId, TargetSectionPublicId, TargetBlockPublicId, TargetPagePublicId,
                                         ActionValue, RunOnceOnActivation, IsExpressionValue, ValueSource, SourceFieldId, MessageType, MessageSeverity, TargetFieldId, DisplayOrder)
        VALUES (@formRuleId, @actionType, @targetType,
                -- The GUID is authoritative: the numeric id is resolved from it (NULL while the target is not saved yet
                -- or was deleted). A caller that only knows the numeric id (importer, older clients) gets its GUID filled in.
                CASE WHEN @targetElementPublicId IS NOT NULL THEN (SELECT Id FROM meta.FormElement WHERE PublicId = @targetElementPublicId) ELSE @targetElementId END,
                CASE WHEN @targetSectionPublicId IS NOT NULL THEN (SELECT Id FROM meta.FormSection WHERE PublicId = @targetSectionPublicId) ELSE @targetSectionId END,
                CASE WHEN @targetBlockPublicId   IS NOT NULL THEN (SELECT Id FROM meta.FormSectionBlock WHERE PublicId = @targetBlockPublicId) ELSE @targetBlockId END,
                COALESCE(@targetElementPublicId, (SELECT PublicId FROM meta.FormElement WHERE Id = @targetElementId)),
                COALESCE(@targetSectionPublicId, (SELECT PublicId FROM meta.FormSection WHERE Id = @targetSectionId)),
                COALESCE(@targetBlockPublicId,   (SELECT PublicId FROM meta.FormSectionBlock WHERE Id = @targetBlockId)),
                @targetPagePublicId,
                @actionValue, @runOnceOnActivation, @isExpressionValue, @valueSource, @sourceFieldId, @messageType, @messageSeverity, @targetFieldId, @displayOrder)
        """;

    private const string SoftDeleteSql = """
        UPDATE meta.FormRule
        SET IsDeleted = 1, DeletedOn = SYSUTCDATETIME(), DeletedBy = @deletedBy
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string SetActiveSql = """
        UPDATE meta.FormRule
        SET IsActive = @isActive, ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string GetRuleIdSql = "SELECT Id FROM meta.FormRule WHERE PublicId = @publicId AND IsDeleted = 0";

    private const string UpdateDisplayOrderSql = """
        UPDATE meta.FormRule SET DisplayOrder = @displayOrder WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    public async Task<FormRule> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        var rule = await conn.QuerySingleOrDefaultAsync<FormRule>(
            new CommandDefinition(GetByPublicIdSql, new { publicId }, cancellationToken: ct));
        if (rule is null) throw new NotFoundException("FormRule", publicId);

        var conditions = await conn.QueryAsync<FormRuleCondition>(
            new CommandDefinition("SELECT Id, FormRuleId, ConditionKind, AppFieldId, Operator, Value, ValueType, ValueFieldId, DisplayOrder, GroupKey, ChangeFromOperator, ChangeFromValue, ChangeFromValueType, ChangeFromValueFieldId, ChangeToOperator, ChangeToValue, ChangeToValueType, ChangeToValueFieldId FROM meta.FormRuleCondition WHERE FormRuleId = @ruleId ORDER BY DisplayOrder",
                new { ruleId = rule.Id }, cancellationToken: ct));
        rule.Conditions = conditions.ToList();

        var actions = await conn.QueryAsync<FormRuleAction>(
            new CommandDefinition("SELECT Id, FormRuleId, ActionType, TargetType, TargetElementId, TargetSectionId, TargetBlockId, TargetElementPublicId, TargetSectionPublicId, TargetBlockPublicId, TargetPagePublicId, ActionValue, RunOnceOnActivation, IsExpressionValue, ValueSource, SourceFieldId, MessageType, MessageSeverity, TargetFieldId, DisplayOrder FROM meta.FormRuleAction WHERE FormRuleId = @ruleId ORDER BY DisplayOrder",
                new { ruleId = rule.Id }, cancellationToken: ct));
        rule.Actions = actions.ToList();

        return rule;
    }

    public async Task<long> GetAppIdByPublicIdAsync(Guid rulePublicId, CancellationToken ct = default)
    {
        var cached = await _cache.GetOrAddAsync(QueryContext.TenantId, MetadataCacheGroups.Ids, $"formrule:{rulePublicId}", async () =>
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            var appId = await conn.QuerySingleOrDefaultAsync<long?>(
                new CommandDefinition(GetAppIdByPublicIdSql, new { publicId = rulePublicId }, cancellationToken: ct));
            return new CachedId(appId ?? throw new NotFoundException("FormRule", rulePublicId));
        });
        return cached.Value;
    }

    public async Task<IReadOnlyList<FormRule>> ListByFormAsync(long formId, CancellationToken ct = default)
    {
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<FormRule>>(QueryContext.TenantId, MetadataCacheGroups.Forms, $"rules:form:{formId}",
            () => LoadByFormAsync(formId, ct));
        return CacheCopy.Deep(cached);
    }

    public async Task<IReadOnlyList<FormRule>> ListActiveByTableIdAsync(long appTableId, CancellationToken ct = default)
    {
        // Every record save / form open runs the table's active rules.
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<FormRule>>(QueryContext.TenantId, MetadataCacheGroups.Forms, $"rules:table:{appTableId}",
            () => LoadActiveByTableIdAsync(appTableId, ct));
        return CacheCopy.Deep(cached);
    }

    private async Task<IReadOnlyList<FormRule>> LoadByFormAsync(long formId, CancellationToken ct)
    {
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        using var multi = await conn.QueryMultipleAsync(
            new CommandDefinition($"{ListByFormRulesSql};\n{ListConditionsSql};\n{ListActionsSql}", new { formId }, cancellationToken: ct));

        var rules      = (await multi.ReadAsync<FormRule>()).ToList();
        var conditions = (await multi.ReadAsync<FormRuleCondition>()).ToList();
        var actions    = (await multi.ReadAsync<FormRuleAction>()).ToList();

        var ruleMap = rules.ToDictionary(r => r.Id);
        foreach (var c in conditions)
            if (ruleMap.TryGetValue(c.FormRuleId, out var rule)) rule.Conditions.Add(c);
        foreach (var a in actions)
            if (ruleMap.TryGetValue(a.FormRuleId, out var rule)) rule.Actions.Add(a);
        return rules;
    }

    private async Task<IReadOnlyList<FormRule>> LoadActiveByTableIdAsync(long appTableId, CancellationToken ct)
    {
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        using var multi = await conn.QueryMultipleAsync(
            new CommandDefinition(
                $"{ListActiveByTableIdRulesSql};\n{ListActiveByTableIdConditionsSql};\n{ListActiveByTableIdActionsSql}",
                new { appTableId }, cancellationToken: ct));

        var rules      = (await multi.ReadAsync<FormRule>()).ToList();
        var conditions = (await multi.ReadAsync<FormRuleCondition>()).ToList();
        var actions    = (await multi.ReadAsync<FormRuleAction>()).ToList();

        var ruleMap = rules.ToDictionary(r => r.Id);
        foreach (var c in conditions)
            if (ruleMap.TryGetValue(c.FormRuleId, out var rule)) rule.Conditions.Add(c);
        foreach (var a in actions)
            if (ruleMap.TryGetValue(a.FormRuleId, out var rule)) rule.Actions.Add(a);
        return rules;
    }

    public async Task<(long Id, Guid PublicId)> CreateAsync(FormRule rule, CancellationToken ct = default)
    {
        FormsChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        var maxOrder = await conn.QuerySingleOrDefaultAsync<int?>(
            new CommandDefinition("SELECT ISNULL(MAX(DisplayOrder),0) FROM meta.FormRule WHERE FormId=@formId AND IsDeleted=0",
                new { formId = rule.FormId }, cancellationToken: ct)) ?? 0;

        var row = await conn.QuerySingleAsync(
            new CommandDefinition(InsertRuleSql, new
            {
                formId           = rule.FormId,
                name             = rule.Name,
                description      = rule.Description,
                tags             = rule.Tags,
                isActive         = rule.IsActive,
                isExpressionMode = rule.IsExpressionMode,
                expressionText   = rule.ExpressionText,
                runTrigger       = rule.RunTrigger,
                conditionLogic   = rule.ConditionLogic,
                conditionGroupsJson = rule.ConditionGroupsJson,
                displayOrder     = maxOrder + 1,
                createdBy        = rule.CreatedBy,
            }, cancellationToken: ct));
        return ((long)row.Id, (Guid)row.PublicId);
    }

    public async Task SaveRuleBodyAsync(Guid publicId, string name, string? description, string? tags,
        bool isActive, string runTrigger, string conditionLogic, bool isExpressionMode,
        string? expressionText, IReadOnlyList<FormRuleCondition> conditions,
        IReadOnlyList<FormRuleAction> actions, byte[] rowVersion, string? conditionGroupsJson = null, CancellationToken ct = default)
    {
        FormsChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var rows = await conn.ExecuteAsync(
            new CommandDefinition(UpdateRuleHeaderSql, new
            {
                publicId, name, description, tags, isActive, isExpressionMode,
                expressionText, runTrigger, conditionLogic, conditionGroupsJson,
                modifiedBy = QueryContext.UserId, rowVersion,
            }, tx, cancellationToken: ct));

        if (rows == 0) { await tx.RollbackAsync(ct); throw new ConcurrencyException("FormRule"); }

        var ruleId = await conn.QuerySingleAsync<long>(
            new CommandDefinition(GetRuleIdSql, new { publicId }, tx, cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition(DeleteConditionsSql, new { formRuleId = ruleId }, tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(DeleteActionsSql,    new { formRuleId = ruleId }, tx, cancellationToken: ct));

        foreach (var c in conditions)
            await conn.ExecuteAsync(new CommandDefinition(InsertConditionSql, new { formRuleId = ruleId, conditionKind = c.ConditionKind, appFieldId = c.AppFieldId, @operator = c.Operator, value = c.Value, valueType = c.ValueType, valueFieldId = c.ValueFieldId, displayOrder = c.DisplayOrder, groupKey = c.GroupKey,
                changeFromOperator = c.ChangeFromOperator, changeFromValue = c.ChangeFromValue, changeFromValueType = c.ChangeFromValueType, changeFromValueFieldId = c.ChangeFromValueFieldId,
                changeToOperator = c.ChangeToOperator, changeToValue = c.ChangeToValue, changeToValueType = c.ChangeToValueType, changeToValueFieldId = c.ChangeToValueFieldId }, tx, cancellationToken: ct));

        foreach (var a in actions)
            await conn.ExecuteAsync(new CommandDefinition(InsertActionSql, new { formRuleId = ruleId, actionType = a.ActionType, targetType = a.TargetType, targetElementId = a.TargetElementId, targetSectionId = a.TargetSectionId, targetBlockId = a.TargetBlockId, targetElementPublicId = a.TargetElementPublicId, targetSectionPublicId = a.TargetSectionPublicId, targetBlockPublicId = a.TargetBlockPublicId, targetPagePublicId = a.TargetPagePublicId, actionValue = a.ActionValue, runOnceOnActivation = a.RunOnceOnActivation, isExpressionValue = a.IsExpressionValue, valueSource = a.ValueSource, sourceFieldId = a.SourceFieldId, messageType = a.MessageType, messageSeverity = a.MessageSeverity, targetFieldId = a.TargetFieldId, displayOrder = a.DisplayOrder }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
    }

    public async Task<int> DeleteAsync(Guid publicId, CancellationToken ct = default)
    {
        FormsChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        return await conn.ExecuteAsync(
            new CommandDefinition(SoftDeleteSql, new { publicId, deletedBy = QueryContext.UserId }, cancellationToken: ct));
    }

    public async Task ReorderAsync(long formId, IReadOnlyList<Guid> orderedPublicIds, CancellationToken ct = default)
    {
        FormsChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        for (var i = 0; i < orderedPublicIds.Count; i++)
            await conn.ExecuteAsync(new CommandDefinition(UpdateDisplayOrderSql, new { publicId = orderedPublicIds[i], displayOrder = i + 1 }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    public async Task<int> SetActiveAsync(Guid publicId, bool isActive, CancellationToken ct = default)
    {
        FormsChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        return await conn.ExecuteAsync(
            new CommandDefinition(SetActiveSql, new { publicId, isActive, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
    }

    public async Task<(long Id, Guid PublicId)> CopyToFormAsync(FormRule source, long targetFormId, PowerBase.Application.Forms.FormCopyIdMap map, long userId, CancellationToken ct = default)
    {
        FormsChanging();
        // Unlike "Duplicate" on one rule (which starts the copy switched off), a copied form keeps each rule's
        // on/off state, so the copy behaves like the original. CreateAsync appends, so copying in the original's
        // order keeps the order.
        var (newId, newPublicId) = await CreateAsync(new FormRule
        {
            FormId              = targetFormId,
            Name                = source.Name,
            Description         = source.Description,
            Tags                = source.Tags,
            IsActive            = source.IsActive,
            IsExpressionMode    = source.IsExpressionMode,
            ExpressionText      = source.ExpressionText,
            RunTrigger          = source.RunTrigger,
            ConditionLogic      = source.ConditionLogic,
            ConditionGroupsJson = source.ConditionGroupsJson,
            CreatedBy           = userId,
        }, ct);

        if (source.Conditions.Count > 0 || source.Actions.Count > 0)
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            await conn.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            foreach (var c in source.Conditions)
                await conn.ExecuteAsync(new CommandDefinition(InsertConditionSql, new { formRuleId = newId, conditionKind = c.ConditionKind, appFieldId = c.AppFieldId, @operator = c.Operator, value = c.Value, valueType = c.ValueType, valueFieldId = c.ValueFieldId, displayOrder = c.DisplayOrder, groupKey = c.GroupKey,
                changeFromOperator = c.ChangeFromOperator, changeFromValue = c.ChangeFromValue, changeFromValueType = c.ChangeFromValueType, changeFromValueFieldId = c.ChangeFromValueFieldId,
                changeToOperator = c.ChangeToOperator, changeToValue = c.ChangeToValue, changeToValueType = c.ChangeToValueType, changeToValueFieldId = c.ChangeToValueFieldId }, tx, cancellationToken: ct));
            foreach (var a in source.Actions.Select(map.Remap))
                await conn.ExecuteAsync(new CommandDefinition(InsertActionSql, new { formRuleId = newId, actionType = a.ActionType, targetType = a.TargetType, targetElementId = a.TargetElementId, targetSectionId = a.TargetSectionId, targetBlockId = a.TargetBlockId, targetElementPublicId = a.TargetElementPublicId, targetSectionPublicId = a.TargetSectionPublicId, targetBlockPublicId = a.TargetBlockPublicId, targetPagePublicId = a.TargetPagePublicId, actionValue = a.ActionValue, runOnceOnActivation = a.RunOnceOnActivation, isExpressionValue = a.IsExpressionValue, valueSource = a.ValueSource, sourceFieldId = a.SourceFieldId, messageType = a.MessageType, messageSeverity = a.MessageSeverity, targetFieldId = a.TargetFieldId, displayOrder = a.DisplayOrder }, tx, cancellationToken: ct));
            await tx.CommitAsync(ct);
        }

        return (newId, newPublicId);
    }

    public async Task<(long Id, Guid PublicId)> DuplicateAsync(Guid sourcePublicId, string newName, long userId, CancellationToken ct = default)
    {
        FormsChanging();
        var source = await GetByPublicIdAsync(sourcePublicId, ct);

        var newRule = new FormRule
        {
            FormId           = source.FormId,
            Name             = newName,
            Description      = source.Description,
            Tags             = source.Tags,
            IsActive         = false,
            IsExpressionMode = source.IsExpressionMode,
            ExpressionText   = source.ExpressionText,
            RunTrigger       = source.RunTrigger,
            ConditionLogic   = source.ConditionLogic,
            ConditionGroupsJson = source.ConditionGroupsJson,
            CreatedBy        = userId,
        };

        var (newId, newPublicId) = await CreateAsync(newRule, ct);

        if (source.Conditions.Count > 0 || source.Actions.Count > 0)
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            await conn.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            foreach (var c in source.Conditions)
                await conn.ExecuteAsync(new CommandDefinition(InsertConditionSql, new { formRuleId = newId, conditionKind = c.ConditionKind, appFieldId = c.AppFieldId, @operator = c.Operator, value = c.Value, valueType = c.ValueType, valueFieldId = c.ValueFieldId, displayOrder = c.DisplayOrder, groupKey = c.GroupKey,
                changeFromOperator = c.ChangeFromOperator, changeFromValue = c.ChangeFromValue, changeFromValueType = c.ChangeFromValueType, changeFromValueFieldId = c.ChangeFromValueFieldId,
                changeToOperator = c.ChangeToOperator, changeToValue = c.ChangeToValue, changeToValueType = c.ChangeToValueType, changeToValueFieldId = c.ChangeToValueFieldId }, tx, cancellationToken: ct));
            foreach (var a in source.Actions)
                await conn.ExecuteAsync(new CommandDefinition(InsertActionSql, new { formRuleId = newId, actionType = a.ActionType, targetType = a.TargetType, targetElementId = a.TargetElementId, targetSectionId = a.TargetSectionId, targetBlockId = a.TargetBlockId, targetElementPublicId = a.TargetElementPublicId, targetSectionPublicId = a.TargetSectionPublicId, targetBlockPublicId = a.TargetBlockPublicId, targetPagePublicId = a.TargetPagePublicId, actionValue = a.ActionValue, runOnceOnActivation = a.RunOnceOnActivation, isExpressionValue = a.IsExpressionValue, valueSource = a.ValueSource, sourceFieldId = a.SourceFieldId, messageType = a.MessageType, messageSeverity = a.MessageSeverity, targetFieldId = a.TargetFieldId, displayOrder = a.DisplayOrder }, tx, cancellationToken: ct));
            await tx.CommitAsync(ct);
        }

        return (newId, newPublicId);
    }
}
