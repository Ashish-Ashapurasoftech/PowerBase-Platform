using Dapper;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Repositories;

public class FormRepository : TenantRepositoryBase, IFormRepository
{
    private readonly IMetadataCache _cache;

    public FormRepository(ITenantConnectionFactory connectionFactory, IQueryContext queryContext, IMetadataCache cache)
        : base(connectionFactory, queryContext)
    {
        _cache = cache;
    }

    /// <summary>Drops the cached forms, layouts and form ids of this tenant. Called BEFORE every write below (most run in a transaction,
    /// so the group stays uncached for the transaction quarantine). Field writes drop Forms too (layouts join AppField).</summary>
    private void FormsChanging()
    {
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Forms, inTransaction: true);
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Ids, inTransaction: true);
    }

    /// <summary>Called BEFORE a write that clears Quick Peek pins (ClearReportQuickPeekPinsSql). That SQL rewrites meta.Report.Definition,
    /// and the per-user visible-report answers (visiblereport2 / firstvisiblereport) are cached in the Access group together with the whole
    /// Definition, so FormsChanging does not cover them: without this a report kept its Quick Peek icon and pin, for up to the cache
    /// lifetime, after the form stopped being a Quick Peek form (or was deleted).</summary>
    private void ReportPinsChanging() =>
        _cache.Invalidate(QueryContext.TenantId, MetadataCacheGroups.Access, inTransaction: true);

    public async Task<RecordPickerElementDto?> GetRecordPickerElementAsync(Guid elementPublicId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT f.AppTableId, fe.AppFieldId AS AppFieldFid, fe.RecordPickerMode AS Mode,
                   fe.RecordPickerReportPublicId AS ReportPublicId, fe.RecordPickerFieldId AS FieldId
            FROM meta.FormElement fe
            JOIN meta.FormSection fs ON fs.Id = fe.FormSectionId
            JOIN meta.Form f ON f.Id = fs.FormId
            WHERE fe.PublicId = @elementPublicId AND f.IsDeleted = 0
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<RecordPickerElementDto>(
            new CommandDefinition(sql, new { elementPublicId }, cancellationToken: ct));
    }

    public async Task<long?> GetTableIdByFormIdAsync(long formId, CancellationToken ct = default)
    {
        // The table of a form, asked by the table-scoped permission check for form rules (AppAccessService). A form never moves to
        // another table; every form write drops Ids (FormsChanging). A missing form answers null and is never cached.
        try
        {
            var cached = await _cache.GetOrAddAsync(QueryContext.TenantId, MetadataCacheGroups.Ids, $"formtable:{formId}", async () =>
            {
                const string sql = "SELECT AppTableId FROM meta.Form WHERE Id = @formId AND IsDeleted = 0";
                await using var connection = await ConnectionFactory.CreateAsync(ct);
                var tableId = await connection.ExecuteScalarAsync<long?>(
                    new CommandDefinition(sql, new { formId }, cancellationToken: ct));
                return new CachedId(tableId ?? throw new NotFoundException("Form", formId));
            });
            return cached.Value;
        }
        catch (NotFoundException)
        {
            return null;
        }
    }

    private const string SelectColumns = """
        Id, PublicId, AppTableId, Name, IsDefault, IsQuickPeekForm, IsQuickPeekDefault, AutoAddNewFields,
        ShowBuiltInFields, SaveOptions, DisplayOrder, IsDeleted,
        CreatedOn, CreatedBy, ModifiedOn, ModifiedBy, DeletedOn, DeletedBy, RowVersion,
        PageNavMode, AlwaysTabsOnView, ThemeJson
        """;

    private const string GetByPublicIdSql = $"""
        SELECT {SelectColumns}
        FROM meta.Form
        WHERE PublicId = @publicId
          AND IsDeleted = 0
        """;

    private const string GetAppIdByPublicIdSql = """
        SELECT t.AppId
        FROM meta.Form f
        JOIN meta.AppTable t ON t.Id = f.AppTableId
        WHERE f.PublicId = @publicId
          AND f.IsDeleted = 0
        """;

    private const string ListByTableSql = $"""
        SELECT {SelectColumns}
        FROM meta.Form
        WHERE AppTableId = (SELECT Id FROM meta.AppTable WHERE PublicId = @tablePublicId AND IsDeleted = 0)
          AND IsDeleted = 0
        ORDER BY DisplayOrder, Name
        """;

    private const string InsertSql = """
        INSERT INTO meta.Form
            (AppTableId, Name, IsDefault, AutoAddNewFields, ShowBuiltInFields,
             SaveOptions, DisplayOrder, IsDeleted, CreatedOn, CreatedBy)
        OUTPUT INSERTED.Id, INSERTED.PublicId
        VALUES
            (@appTableId, @name, @isDefault, @autoAddNewFields, @showBuiltInFields,
             @saveOptions, @displayOrder, 0, SYSUTCDATETIME(), @createdBy)
        """;

    private const string UpdateSettingsSql = """
        UPDATE meta.Form
        SET Name             = @name,
            -- A Quick Peek form is a compact preview; auto-appending every new field would clutter it.
            AutoAddNewFields = CASE WHEN ISNULL(@isQuickPeekForm, IsQuickPeekForm) = 1 THEN 0 ELSE @autoAddNewFields END,
            ShowBuiltInFields = @showBuiltInFields,
            SaveOptions      = @saveOptions,
            IsQuickPeekForm  = ISNULL(@isQuickPeekForm, IsQuickPeekForm),
            IsQuickPeekDefault = CASE WHEN @isQuickPeekForm = 0 THEN 0 ELSE IsQuickPeekDefault END,
            ModifiedOn       = SYSUTCDATETIME(),
            ModifiedBy       = @modifiedBy
        WHERE PublicId  = @publicId
          AND IsDeleted = 0
          AND RowVersion = @rowVersion
        """;

    private const string SoftDeleteSql = """
        UPDATE meta.Form
        SET IsDeleted = 1, DeletedOn = SYSUTCDATETIME(), DeletedBy = @deletedBy
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string UnsetDefaultFormSql = """
        UPDATE meta.Form
        SET IsDefault = 0, ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
        WHERE AppTableId = (SELECT Id FROM meta.AppTable WHERE PublicId = @tablePublicId AND IsDeleted = 0)
          AND IsDeleted = 0
        """;

    private const string SetDefaultFormSql = """
        UPDATE meta.Form
        SET IsDefault = 1, ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
        WHERE PublicId = @formPublicId AND IsDeleted = 0
        """;

    private const string SetQuickPeekFormSql = """
        UPDATE meta.Form
        SET IsQuickPeekForm = @enabled,
            -- Un-flagging also drops the default flag (the caller then promotes another Quick Peek form, if any).
            IsQuickPeekDefault = CASE WHEN @enabled = 1 THEN IsQuickPeekDefault ELSE 0 END,
            AutoAddNewFields = CASE WHEN @enabled = 1 THEN 0 ELSE AutoAddNewFields END,
            ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
        WHERE PublicId = @formPublicId AND IsDeleted = 0
        """;

    /// <summary>Turns Quick Peek off (icon hidden, pin cleared) on every report on the form's table
    /// that pinned this form (Definition.Options.QuickPeekFormId) - called when the form is
    /// un-flagged as a Quick Peek form or deleted. There is deliberately no fallback to another
    /// form. Not filtered by report visibility: another user's personal report pinning this form
    /// must be switched off too.</summary>
    private const string ClearReportQuickPeekPinsSql = """
        UPDATE r
        SET Definition = JSON_MODIFY(
                JSON_MODIFY(r.Definition, '$.Options.QuickPeekFormId', NULL),
                '$.Options.ShowQuickPeekIcon', CAST(0 AS BIT))
        FROM meta.Report r
        WHERE r.AppTableId = (SELECT TOP 1 AppTableId FROM meta.Form WHERE PublicId = @formPublicId)
          AND r.IsDeleted = 0
          AND UPPER(JSON_VALUE(r.Definition, '$.Options.QuickPeekFormId')) = UPPER(CAST(@formPublicId AS NVARCHAR(36)))
        """;

    private const string GetQuickPeekStateSql = """
        SELECT AppTableId, IsQuickPeekForm, IsQuickPeekDefault
        FROM meta.Form
        WHERE PublicId = @formPublicId AND IsDeleted = 0
        """;

    private const string ClearQuickPeekDefaultSql = """
        UPDATE meta.Form
        SET IsQuickPeekDefault = 0, ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
        WHERE AppTableId = @appTableId AND IsQuickPeekDefault = 1 AND IsDeleted = 0
        """;

    /// <summary>Flags the form as Quick Peek AND as its table's default (auto-add is forced off, as
    /// for every Quick Peek form). The caller clears the previous default first.</summary>
    private const string MakeQuickPeekDefaultSql = """
        UPDATE meta.Form
        SET IsQuickPeekForm = 1, IsQuickPeekDefault = 1, AutoAddNewFields = 0,
            ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
        WHERE PublicId = @formPublicId AND IsDeleted = 0
        """;

    /// <summary>After the default Quick Peek form is removed: the next Quick Peek form on the table (by display order)
    /// becomes the default. With none left the table simply has no Quick Peek form.</summary>
    private const string PromoteNextQuickPeekDefaultSql = """
        UPDATE meta.Form
        SET IsQuickPeekDefault = 1, ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy
        WHERE Id = (SELECT TOP 1 Id FROM meta.Form
                    WHERE AppTableId = @appTableId AND IsQuickPeekForm = 1 AND IsDeleted = 0 AND PublicId <> @formPublicId
                    ORDER BY DisplayOrder, Id)
        """;

    private const string HasQuickPeekDefaultSql = """
        SELECT COUNT(1) FROM meta.Form
        WHERE AppTableId = @appTableId AND IsQuickPeekDefault = 1 AND IsDeleted = 0
        """;

    private const string GetQuickPeekFormSql = $"""
        SELECT {SelectColumns}
        FROM meta.Form
        WHERE AppTableId = (SELECT Id FROM meta.AppTable WHERE PublicId = @tablePublicId AND IsDeleted = 0)
          AND IsQuickPeekForm = 1
          AND IsQuickPeekDefault = 1
          AND IsDeleted = 0
        """;

    private const string GetRoleFormOverridesSql = """
        SELECT
            r.PublicId AS RolePublicId,
            ef.PublicId AS EditFormPublicId,
            af.PublicId AS AddFormPublicId,
            vf.PublicId AS ViewFormPublicId
        FROM meta.AppRoleTableFormOverride o
        JOIN meta.AppTable t ON t.Id = o.AppTableId
        LEFT JOIN meta.AppRole r ON r.Id = o.AppRoleId
        LEFT JOIN meta.Form ef ON ef.Id = o.EditFormId
        LEFT JOIN meta.Form af ON af.Id = o.AddFormId
        LEFT JOIN meta.Form vf ON vf.Id = o.ViewFormId
        WHERE t.PublicId = @tablePublicId
          AND t.IsDeleted = 0
        """;

    private const string DeleteRoleFormOverridesSql = """
        DELETE o
        FROM meta.AppRoleTableFormOverride o
        JOIN meta.AppTable t ON t.Id = o.AppTableId
        WHERE t.PublicId = @tablePublicId
        """;

    private const string InsertRoleFormOverrideSql = """
        INSERT INTO meta.AppRoleTableFormOverride (AppTableId, AppRoleId, EditFormId, AddFormId, ViewFormId, CreatedBy)
        VALUES (
            (SELECT Id FROM meta.AppTable WHERE PublicId = @tablePublicId AND IsDeleted = 0),
            CASE WHEN @rolePublicId IS NULL THEN NULL ELSE (SELECT Id FROM meta.AppRole WHERE PublicId = @rolePublicId AND IsDeleted = 0) END,
            CASE WHEN @editFormPublicId IS NULL THEN NULL ELSE (SELECT Id FROM meta.Form WHERE PublicId = @editFormPublicId AND IsDeleted = 0) END,
            CASE WHEN @addFormPublicId IS NULL THEN NULL ELSE (SELECT Id FROM meta.Form WHERE PublicId = @addFormPublicId AND IsDeleted = 0) END,
            CASE WHEN @viewFormPublicId IS NULL THEN NULL ELSE (SELECT Id FROM meta.Form WHERE PublicId = @viewFormPublicId AND IsDeleted = 0) END,
            @createdBy
        )
        """;

    private const string GetPagesSql = """
        SELECT Id, PublicId, FormId, Heading, DisplayOrder
        FROM meta.FormPage WHERE FormId = @formId ORDER BY DisplayOrder
        """;

    private const string GetSectionsSql = """
        SELECT Id, PublicId, FormId, Name, ColumnCount, ColumnWidths, IsCollapsed, DisplayOrder,
               GridCols, FormPageId, IsPinned, BackgroundColor, BackgroundType, BackgroundImage,
               BorderColor, BorderWidth, ShowDividers, DividerColor, DividerWidthPx, ShowHeading
        FROM meta.FormSection WHERE FormId = @formId ORDER BY DisplayOrder
        """;

    private const string GetBlocksSql = """
        SELECT fsb.Id, fsb.PublicId, fsb.FormSectionId,
               fsb.Heading, fsb.BackgroundColor, fsb.Width, fsb.DisplayOrder,
               fsb.ColStart, fsb.ColSpan, fsb.BackgroundType, fsb.BackgroundImage,
               fsb.DividerMode, fsb.DividerColor, fsb.DividerWidthPx, fsb.Name, fsb.ShowHeading
        FROM meta.FormSectionBlock fsb
        JOIN meta.FormSection fs ON fs.Id = fsb.FormSectionId
        WHERE fs.FormId = @formId
        ORDER BY fsb.FormSectionId, fsb.DisplayOrder
        """;

    private const string GetElementsSql = """
        SELECT fe.Id, fe.PublicId, fe.FormSectionId, fe.FormSectionBlockId,
               fe.AppFieldId, fe.ElementType, fe.ElementContent,
               fe.LabelMode, fe.CustomLabel, fe.ShowOnAdd, fe.ShowOnEdit, fe.ShowOnView,
               fe.WidthMode, fe.WidthValue, fe.HelpTextOverride, fe.IsReadOnly,
               fe.IsRequired, fe.DisplayAs, fe.DisplayOrder,
               fe.ColStart, fe.RowStart, fe.ColSpan, fe.RowSpan, fe.GroupId, fe.CloneGroupId,
               fe.FormPageId, fe.TextStyle, fe.BackgroundColor, fe.BorderColor, fe.BorderWidth,
               fe.ContentWidthMode, fe.ContentWidthValue, fe.ContentWidthUnit, fe.Name,
               fe.RecordPickerMode, fe.RecordPickerReportPublicId, fe.RecordPickerFieldId
        FROM meta.FormElement fe
        JOIN meta.FormSection fs ON fs.Id = fe.FormSectionId
        JOIN meta.Form f ON f.Id = fs.FormId
        LEFT JOIN meta.AppField af ON af.Fid = fe.AppFieldId AND af.AppTableId = f.AppTableId
        WHERE fs.FormId = @formId
          AND (fe.AppFieldId IS NULL OR af.IsDeleted = 0)
        ORDER BY fe.FormSectionId, fe.FormSectionBlockId, fe.DisplayOrder
        """;

    private const string DeleteSectionsSql = "DELETE FROM meta.FormSection WHERE FormId = @formId";
    private const string DeletePagesSql = "DELETE FROM meta.FormPage WHERE FormId = @formId";

    private const string InsertPageSql = """
        INSERT INTO meta.FormPage (PublicId, FormId, Heading, DisplayOrder)
        OUTPUT INSERTED.Id
        VALUES (ISNULL(@publicId, NEWID()), @formId, @heading, @displayOrder)
        """;

    private const string UpdateFormLayoutMetaSql = """
        UPDATE meta.Form
        SET PageNavMode      = ISNULL(@pageNavMode, PageNavMode),
            AlwaysTabsOnView = ISNULL(@alwaysTabsOnView, AlwaysTabsOnView),
            ThemeJson        = @themeJson
        WHERE Id = @formId
        """;

    // Saving a layout re-inserts every section/block/element, so rule action targets — which are
    // FK'd to the rows about to be deleted — have to be released first and re-pointed afterwards.
    // These three statements are that round-trip: capture what each action pointed at (by
    // PublicId, the only identity that survives the delete), release, then re-point.
    private const string SelectRuleActionTargetsSql = """
        SELECT ra.Id            AS ActionId,
               el.PublicId      AS ElementPublicId,
               sec.PublicId     AS SectionPublicId,
               blk.PublicId     AS BlockPublicId
        FROM meta.FormRuleAction ra
        JOIN meta.FormRule r ON r.Id = ra.FormRuleId
        LEFT JOIN meta.FormElement      el  ON el.Id  = ra.TargetElementId
        LEFT JOIN meta.FormSection      sec ON sec.Id = ra.TargetSectionId
        LEFT JOIN meta.FormSectionBlock blk ON blk.Id = ra.TargetBlockId
        WHERE r.FormId = @formId
          AND (ra.TargetElementId IS NOT NULL OR ra.TargetSectionId IS NOT NULL OR ra.TargetBlockId IS NOT NULL)
        """;

    // TargetBlockId has no FK (added later than the other two), so the delete would leave it
    // dangling at a dead id rather than erroring — clear it here alongside the FK'd columns so a
    // target that can't be re-pointed ends up empty instead of silently aimed at another row.
    private const string NullRuleActionTargetsSql = """
        UPDATE ra
        SET ra.TargetElementId = NULL, ra.TargetSectionId = NULL, ra.TargetBlockId = NULL
        FROM meta.FormRuleAction ra
        JOIN meta.FormRule r ON r.Id = ra.FormRuleId
        WHERE r.FormId = @formId
        """;

    // Rule actions also carry their targets' PublicIds (migration 077) — authoritative, and the only
    // way a rule can point at something that was unsaved when the rule was made. Once the layout rows
    // exist, re-derive the numeric ids from those GUIDs: a GUID whose row is gone resolves to NULL.
    private const string ResolveRuleActionTargetsSql = """
        UPDATE ra
        SET ra.TargetElementId = CASE WHEN ra.TargetElementPublicId IS NOT NULL
                                      THEN (SELECT Id FROM meta.FormElement WHERE PublicId = ra.TargetElementPublicId)
                                      ELSE ra.TargetElementId END,
            ra.TargetSectionId = CASE WHEN ra.TargetSectionPublicId IS NOT NULL
                                      THEN (SELECT Id FROM meta.FormSection WHERE PublicId = ra.TargetSectionPublicId)
                                      ELSE ra.TargetSectionId END,
            ra.TargetBlockId   = CASE WHEN ra.TargetBlockPublicId IS NOT NULL
                                      THEN (SELECT Id FROM meta.FormSectionBlock WHERE PublicId = ra.TargetBlockPublicId)
                                      ELSE ra.TargetBlockId END
        FROM meta.FormRuleAction ra
        JOIN meta.FormRule r ON r.Id = ra.FormRuleId
        WHERE r.FormId = @formId
          AND (ra.TargetElementPublicId IS NOT NULL OR ra.TargetSectionPublicId IS NOT NULL OR ra.TargetBlockPublicId IS NOT NULL)
        """;

    private const string RestoreRuleActionTargetSql = """
        UPDATE meta.FormRuleAction
        SET TargetElementId = @targetElementId,
            TargetSectionId = @targetSectionId,
            TargetBlockId   = @targetBlockId
        WHERE Id = @actionId
        """;

    // PublicId is honored when the caller supplies one and generated when they don't
    // (ISNULL(@publicId, NEWID()) rather than relying on the column's NEWSEQUENTIALID() default,
    // which SQL Server only permits as a column default, not inside an expression). Callers that
    // need a saved element/section/block to keep a known identity — the importer, which matches
    // these ids back to rule action targets in a later pass, and the form designer, which already
    // sends the existing publicId for rows it is re-saving — depend on this round-tripping.
    private const string InsertSectionSql = """
        INSERT INTO meta.FormSection
            (PublicId, FormId, Name, ColumnCount, ColumnWidths, IsCollapsed, DisplayOrder,
             GridCols, FormPageId, IsPinned, BackgroundColor, BackgroundType, BackgroundImage,
             BorderColor, BorderWidth, ShowDividers, DividerColor, DividerWidthPx, ShowHeading)
        OUTPUT INSERTED.Id
        VALUES
            (ISNULL(@publicId, NEWID()), @formId, @name, @columnCount, @columnWidths, @isCollapsed, @displayOrder,
             @gridCols, @formPageId, @isPinned, @backgroundColor, @backgroundType, @backgroundImage,
             @borderColor, @borderWidth, @showDividers, @dividerColor, @dividerWidthPx, @showHeading)
        """;

    private const string InsertBlockSql = """
        INSERT INTO meta.FormSectionBlock
            (PublicId, FormSectionId, Heading, BackgroundColor, Width, DisplayOrder,
             ColStart, ColSpan, BackgroundType, BackgroundImage, DividerMode, DividerColor, DividerWidthPx,
             Name, ShowHeading)
        OUTPUT INSERTED.Id
        VALUES
            (ISNULL(@publicId, NEWID()), @formSectionId, @heading, @backgroundColor, @width, @displayOrder,
             @colStart, @colSpan, @backgroundType, @backgroundImage, @dividerMode, @dividerColor, @dividerWidthPx,
             @name, @showHeading)
        """;

    private const string InsertElementSql = """
        INSERT INTO meta.FormElement
            (PublicId, FormSectionId, FormSectionBlockId, AppFieldId, ElementType, ElementContent,
             LabelMode, CustomLabel, ShowOnAdd, ShowOnEdit, ShowOnView,
             WidthMode, WidthValue, HelpTextOverride, IsReadOnly, IsRequired, DisplayAs, DisplayOrder,
             ColStart, RowStart, ColSpan, RowSpan, GroupId, CloneGroupId, FormPageId,
             TextStyle, BackgroundColor, BorderColor, BorderWidth,
             ContentWidthMode, ContentWidthValue, ContentWidthUnit, Name,
             RecordPickerMode, RecordPickerReportPublicId, RecordPickerFieldId)
        OUTPUT INSERTED.Id
        VALUES
            (ISNULL(@publicId, NEWID()), @formSectionId, @formSectionBlockId, @appFieldId, @elementType, @elementContent,
             @labelMode, @customLabel, @showOnAdd, @showOnEdit, @showOnView,
             @widthMode, @widthValue, @helpTextOverride, @isReadOnly, @isRequired, @displayAs, @displayOrder,
             @colStart, @rowStart, @colSpan, @rowSpan, @groupId, @cloneGroupId, @formPageId,
             @textStyle, @backgroundColor, @borderColor, @borderWidth,
             @contentWidthMode, @contentWidthValue, @contentWidthUnit, @name,
             @recordPickerMode, @recordPickerReportPublicId, @recordPickerFieldId)
        """;

    private const string AppendFieldSql = """
        DECLARE @lastSectionId BIGINT = (
            SELECT TOP 1 Id FROM meta.FormSection
            WHERE FormId = @formId ORDER BY DisplayOrder DESC
        );
        IF @lastSectionId IS NOT NULL
        BEGIN
            DECLARE @lastBlockId BIGINT = (
                SELECT TOP 1 Id FROM meta.FormSectionBlock
                WHERE FormSectionId = @lastSectionId ORDER BY DisplayOrder DESC
            );
            DECLARE @nextOrder INT = (
                SELECT ISNULL(MAX(DisplayOrder), 0) + 1
                FROM meta.FormElement
                WHERE FormSectionId = @lastSectionId
                  AND (FormSectionBlockId = @lastBlockId OR (@lastBlockId IS NULL AND FormSectionBlockId IS NULL))
            );
            -- Grid-placed blocks (every element already has a row): put the new field on the first free row under
            -- everything in the block, at the block's own columns. Left null for legacy/unplaced blocks - the form
            -- designer derives their positions from the element order - and for an empty block.
            DECLARE @blockColStart INT, @blockColSpan INT;
            SELECT @blockColStart = ColStart, @blockColSpan = ColSpan FROM meta.FormSectionBlock WHERE Id = @lastBlockId;
            DECLARE @unplaced INT = (
                SELECT COUNT(*) FROM meta.FormElement
                WHERE FormSectionId = @lastSectionId
                  AND (FormSectionBlockId = @lastBlockId OR (@lastBlockId IS NULL AND FormSectionBlockId IS NULL))
                  AND RowStart IS NULL
            );
            DECLARE @nextRow INT = (
                SELECT MAX(RowStart + ISNULL(RowSpan, 1))
                FROM meta.FormElement
                WHERE FormSectionId = @lastSectionId
                  AND (FormSectionBlockId = @lastBlockId OR (@lastBlockId IS NULL AND FormSectionBlockId IS NULL))
            );
            DECLARE @placed BIT = CASE WHEN @unplaced = 0 AND @nextRow IS NOT NULL
                                        AND @blockColStart IS NOT NULL AND @blockColSpan IS NOT NULL THEN 1 ELSE 0 END;
            INSERT INTO meta.FormElement
                (FormSectionId, FormSectionBlockId, AppFieldId, LabelMode,
                 ShowOnAdd, ShowOnEdit, ShowOnView, WidthMode, IsReadOnly, IsRequired, DisplayOrder,
                 ColStart, RowStart, ColSpan, RowSpan)
            VALUES
                (@lastSectionId, @lastBlockId, @fieldId, 'Default', 1, 1, 1, 'Auto', 0, 0, @nextOrder,
                 CASE WHEN @placed = 1 THEN @blockColStart END, CASE WHEN @placed = 1 THEN @nextRow END,
                 CASE WHEN @placed = 1 THEN @blockColSpan END, CASE WHEN @placed = 1 THEN 1 END);
        END
        """;

    public async Task<Form> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        // Carries RowVersion (UpdateSettingsAsync checks it): every write to meta.Form goes through FormsChanging first, so a cached
        // copy never holds an old one. A missing form throws and is never cached.
        var cached = await _cache.GetOrAddAsync(QueryContext.TenantId, MetadataCacheGroups.Forms, $"form:{publicId}", async () =>
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            var form = await conn.QuerySingleOrDefaultAsync<Form>(
                new CommandDefinition(GetByPublicIdSql, new { publicId }, cancellationToken: ct));
            return form ?? throw new NotFoundException("Form", publicId);
        });
        return CacheCopy.Deep(cached);
    }

    public async Task<long> GetAppIdByPublicIdAsync(Guid formPublicId, CancellationToken ct = default)
    {
        // Resolved by the membership check of every form endpoint. A form never moves to another app; deletes drop Ids.
        var cached = await _cache.GetOrAddAsync(QueryContext.TenantId, MetadataCacheGroups.Ids, $"form:{formPublicId}", async () =>
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            var appId = await conn.QuerySingleOrDefaultAsync<long?>(
                new CommandDefinition(GetAppIdByPublicIdSql, new { publicId = formPublicId }, cancellationToken: ct));
            return new CachedId(appId ?? throw new NotFoundException("Form", formPublicId));
        });
        return cached.Value;
    }

    public async Task<IReadOnlyList<Form>> ListByTableAsync(Guid tablePublicId, CancellationToken ct = default)
    {
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<Form>>(QueryContext.TenantId, MetadataCacheGroups.Forms, $"table:{tablePublicId}", async () =>
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            var forms = await conn.QueryAsync<Form>(
                new CommandDefinition(ListByTableSql, new { tablePublicId }, cancellationToken: ct));
            return forms.ToList();
        });
        return CacheCopy.Deep(cached);
    }

    public async Task<(long Id, Guid PublicId)> CreateAsync(Form form, CancellationToken ct = default)
    {
        FormsChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        var row = await conn.QuerySingleAsync(
            new CommandDefinition(InsertSql, new
            {
                appTableId        = form.AppTableId,
                name              = form.Name,
                isDefault         = form.IsDefault,
                autoAddNewFields  = form.AutoAddNewFields,
                showBuiltInFields = form.ShowBuiltInFields,
                saveOptions       = form.SaveOptions,
                displayOrder      = form.DisplayOrder,
                createdBy         = form.CreatedBy,
            }, cancellationToken: ct));
        return ((long)row.Id, (Guid)row.PublicId);
    }

    private sealed record QuickPeekState(long AppTableId, bool IsQuickPeekForm, bool IsQuickPeekDefault);

    private async Task PromoteNextQuickPeekDefaultAsync(System.Data.Common.DbConnection conn, System.Data.Common.DbTransaction tx,
        long appTableId, Guid formPublicId, CancellationToken ct) =>
        await conn.ExecuteAsync(new CommandDefinition(PromoteNextQuickPeekDefaultSql,
            new { appTableId, formPublicId, modifiedBy = QueryContext.UserId }, transaction: tx, cancellationToken: ct));

    private async Task MakeQuickPeekDefaultAsync(System.Data.Common.DbConnection conn, System.Data.Common.DbTransaction tx,
        long appTableId, Guid formPublicId, CancellationToken ct)
    {
        var modifiedBy = QueryContext.UserId;
        await conn.ExecuteAsync(new CommandDefinition(ClearQuickPeekDefaultSql, new { appTableId, modifiedBy }, transaction: tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(MakeQuickPeekDefaultSql, new { formPublicId, modifiedBy }, transaction: tx, cancellationToken: ct));
    }

    public async Task<int> UpdateSettingsAsync(Guid publicId, string name, bool autoAddNewFields,
        bool showBuiltInFields, string saveOptions, byte[] rowVersion, bool? isQuickPeekForm = null,
        bool? isQuickPeekDefault = null, CancellationToken ct = default)
    {
        FormsChanging();
        if (isQuickPeekForm == false) ReportPinsChanging(); // un-flagging may clear the pins reports hold on this form
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            var state = await conn.QuerySingleOrDefaultAsync<QuickPeekState>(
                new CommandDefinition(GetQuickPeekStateSql, new { formPublicId = publicId }, transaction: tx, cancellationToken: ct))
                ?? throw new NotFoundException("Form", publicId);


            var rows = await conn.ExecuteAsync(
                new CommandDefinition(UpdateSettingsSql, new
                {
                    publicId, name, autoAddNewFields, showBuiltInFields, saveOptions, isQuickPeekForm,
                    modifiedBy = QueryContext.UserId, rowVersion,
                }, transaction: tx, cancellationToken: ct));
            if (rows == 0) throw new ConcurrencyException("Form");

            if (isQuickPeekForm == false && state.IsQuickPeekForm)
            {
                await conn.ExecuteAsync(new CommandDefinition(ClearReportQuickPeekPinsSql,
                    new { formPublicId = publicId }, transaction: tx, cancellationToken: ct));
                if (state.IsQuickPeekDefault) await PromoteNextQuickPeekDefaultAsync(conn, tx, state.AppTableId, publicId, ct);
            }
            else if (isQuickPeekForm != false)
            {
                // Explicitly asked to be the default, or flagged while the table has no default yet
                // (the first Quick Peek form on a table becomes the default automatically).
                var becomesFlagged = isQuickPeekForm == true || state.IsQuickPeekForm;
                var wantsDefault = isQuickPeekDefault == true;
                var noDefaultYet = becomesFlagged && !state.IsQuickPeekDefault
                    && await conn.ExecuteScalarAsync<int>(new CommandDefinition(HasQuickPeekDefaultSql,
                        new { appTableId = state.AppTableId }, transaction: tx, cancellationToken: ct)) == 0;
                if ((wantsDefault && !state.IsQuickPeekDefault) || noDefaultYet)
                    await MakeQuickPeekDefaultAsync(conn, tx, state.AppTableId, publicId, ct);
            }

            await tx.CommitAsync(ct);
            return rows;
        }
        catch { await tx.RollbackAsync(ct); throw; }
    }

    public async Task<int> DeleteAsync(Guid publicId, CancellationToken ct = default)
    {
        FormsChanging();
        ReportPinsChanging(); // deleting the form clears the pins reports hold on it
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        var deleted = await conn.ExecuteAsync(
            new CommandDefinition(SoftDeleteSql, new { publicId, deletedBy = QueryContext.UserId }, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(ClearReportQuickPeekPinsSql, new { formPublicId = publicId }, cancellationToken: ct));
        return deleted;
    }

    public async Task<IReadOnlyList<FormPage>> GetPagesAsync(long formId, CancellationToken ct = default)
    {
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<FormPage>>(QueryContext.TenantId, MetadataCacheGroups.Forms, $"pages:{formId}", async () =>
        {
            await using var conn = await ConnectionFactory.CreateAsync(ct);
            var pages = await conn.QueryAsync<FormPage>(
                new CommandDefinition(GetPagesSql, new { formId }, cancellationToken: ct));
            return pages.ToList();
        });
        return CacheCopy.Deep(cached);
    }

    public async Task<IReadOnlyList<FormSection>> GetLayoutAsync(long formId, CancellationToken ct = default)
    {
        // Every form render. Sections → blocks → elements (elements join AppField: field writes drop Forms). Callers get a deep copy.
        var cached = await _cache.GetOrAddAsync<IReadOnlyList<FormSection>>(QueryContext.TenantId, MetadataCacheGroups.Forms, $"layout:{formId}",
            () => LoadLayoutAsync(formId, ct));
        return CacheCopy.Deep(cached);
    }

    private async Task<IReadOnlyList<FormSection>> LoadLayoutAsync(long formId, CancellationToken ct)
    {
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        using var multi = await conn.QueryMultipleAsync(
            new CommandDefinition($"{GetSectionsSql};\n{GetBlocksSql};\n{GetElementsSql}", new { formId }, cancellationToken: ct));

        var sections = (await multi.ReadAsync<FormSection>()).ToList();
        var blocks   = (await multi.ReadAsync<FormSectionBlock>()).ToList();
        var elements = (await multi.ReadAsync<FormElement>()).ToList();

        var sectionMap = sections.ToDictionary(s => s.Id);
        var blockMap   = blocks.ToDictionary(b => b.Id);

        foreach (var block in blocks)
        {
            if (sectionMap.TryGetValue(block.FormSectionId, out var section))
                section.Blocks.Add(block);
        }

        foreach (var el in elements)
        {
            if (el.FormSectionBlockId.HasValue && blockMap.TryGetValue(el.FormSectionBlockId.Value, out var block))
            {
                block.Elements.Add(el);
            }
            else if (sectionMap.TryGetValue(el.FormSectionId, out var section))
            {
                if (section.Blocks.Count == 0)
                    section.Blocks.Add(new FormSectionBlock { FormSectionId = section.Id, DisplayOrder = 1 });
                section.Blocks[0].Elements.Add(el);
            }
        }

        return sections;
    }

    /// <summary>An unset <see cref="Guid"/> means "no PublicId supplied" — the entities carry a
    /// non-nullable Guid, so <see cref="Guid.Empty"/> is how an absent value arrives here. Maps it
    /// to SQL NULL so the insert falls back to generating one.</summary>
    private static Guid? AsSuppliedPublicId(Guid publicId) => publicId == Guid.Empty ? null : publicId;

    public async Task SaveLayoutAsync(
        long formId,
        IReadOnlyList<FormSection> sections,
        IReadOnlyList<FormPage>? pages = null,
        string? pageNavMode = null,
        bool? alwaysTabsOnView = null,
        string? themeJson = null,
        IReadOnlyDictionary<FormSection, Guid>? sectionPageLinks = null,
        IReadOnlyDictionary<FormElement, Guid>? elementPageLinks = null,
        CancellationToken ct = default)
    {
        FormsChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Remember what each rule action pointed at before the layout is torn down. PublicId is
        // the only identity that survives — Ids are IDENTITY values and every row is re-inserted.
        var priorTargets = (await conn.QueryAsync<RuleActionTargetRow>(
            new CommandDefinition(SelectRuleActionTargetsSql, new { formId }, tx, cancellationToken: ct))).ToList();

        await conn.ExecuteAsync(new CommandDefinition(NullRuleActionTargetsSql, new { formId }, tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(DeleteSectionsSql, new { formId }, tx, cancellationToken: ct));

        // Pages are re-inserted the same way sections are — ON DELETE CASCADE on FormSection/
        // FormElement's FK to FormPage means deleting the pages first would also null those FKs
        // out, so pages go first, sections/elements re-point to the fresh page ids afterwards.
        await conn.ExecuteAsync(new CommandDefinition(DeletePagesSql, new { formId }, tx, cancellationToken: ct));

        var pageIdByPublicId = new Dictionary<Guid, long>();
        if (pages is { Count: > 0 })
        {
            for (var pi = 0; pi < pages.Count; pi++)
            {
                var page = pages[pi];
                var pageId = await conn.QuerySingleAsync<long>(new CommandDefinition(InsertPageSql, new
                {
                    publicId     = AsSuppliedPublicId(page.PublicId),
                    formId,
                    heading      = page.Heading,
                    displayOrder = pi + 1,
                }, tx, cancellationToken: ct));

                // A caller-supplied PublicId round-trips identity; a brand-new page's generated
                // PublicId is unknown here, so section/element links naming it wouldn't resolve —
                // acceptable, since a link can only ever name a page the caller already knows about.
                if (page.PublicId != Guid.Empty)
                    pageIdByPublicId[page.PublicId] = pageId;
            }
        }

        // PublicId → freshly-inserted Id, for re-pointing the targets captured above. Only rows
        // whose PublicId the caller supplied can be matched; a brand-new row had no rule aimed at
        // it in the first place, so nothing is lost by leaving it out.
        var sectionIdByPublicId = new Dictionary<Guid, long>();
        var blockIdByPublicId = new Dictionary<Guid, long>();
        var elementIdByPublicId = new Dictionary<Guid, long>();

        for (var si = 0; si < sections.Count; si++)
        {
            var section = sections[si];
            long? formPageId = sectionPageLinks != null && sectionPageLinks.TryGetValue(section, out var sectionPagePublicId)
                && pageIdByPublicId.TryGetValue(sectionPagePublicId, out var sPageId) ? sPageId : null;

            var sectionId = await conn.QuerySingleAsync<long>(
                new CommandDefinition(InsertSectionSql, new
                {
                    publicId        = AsSuppliedPublicId(section.PublicId),
                    formId,
                    name            = section.Name,
                    columnCount     = section.Blocks.Count,
                    columnWidths    = (string?)null,
                    isCollapsed     = section.IsCollapsed,
                    displayOrder    = si + 1,
                    gridCols        = section.GridCols,
                    formPageId,
                    isPinned        = section.IsPinned,
                    backgroundColor = section.BackgroundColor,
                    backgroundType  = section.BackgroundType,
                    backgroundImage = section.BackgroundImage,
                    borderColor     = section.BorderColor,
                    borderWidth     = section.BorderWidth,
                    showDividers    = section.ShowDividers,
                    dividerColor    = section.DividerColor,
                    dividerWidthPx  = section.DividerWidthPx,
                    showHeading     = section.ShowHeading,
                }, tx, cancellationToken: ct));

            if (section.PublicId != Guid.Empty)
                sectionIdByPublicId[section.PublicId] = sectionId;

            for (var bi = 0; bi < section.Blocks.Count; bi++)
            {
                var block = section.Blocks[bi];
                var blockId = await conn.QuerySingleAsync<long>(
                    new CommandDefinition(InsertBlockSql, new
                    {
                        publicId        = AsSuppliedPublicId(block.PublicId),
                        formSectionId   = sectionId,
                        heading         = block.Heading,
                        backgroundColor = block.BackgroundColor,
                        width           = block.Width,
                        displayOrder    = bi + 1,
                        colStart        = block.ColStart,
                        colSpan         = block.ColSpan,
                        backgroundType  = block.BackgroundType,
                        backgroundImage = block.BackgroundImage,
                        dividerMode     = block.DividerMode,
                        dividerColor    = block.DividerColor,
                        dividerWidthPx  = block.DividerWidthPx,
                        name            = block.Name,
                        showHeading     = block.ShowHeading,
                    }, tx, cancellationToken: ct));

                if (block.PublicId != Guid.Empty)
                    blockIdByPublicId[block.PublicId] = blockId;

                for (var ei = 0; ei < block.Elements.Count; ei++)
                {
                    var el = block.Elements[ei];
                    long? elFormPageId = elementPageLinks != null && elementPageLinks.TryGetValue(el, out var elPagePublicId)
                        && pageIdByPublicId.TryGetValue(elPagePublicId, out var ePageId) ? ePageId : null;

                    var elementId = await conn.QuerySingleAsync<long>(new CommandDefinition(InsertElementSql, new
                    {
                        publicId           = AsSuppliedPublicId(el.PublicId),
                        formSectionId      = sectionId,
                        formSectionBlockId = blockId,
                        appFieldId         = el.AppFieldId,
                        elementType        = el.ElementType,
                        elementContent     = el.ElementContent,
                        labelMode          = el.LabelMode,
                        customLabel        = el.CustomLabel,
                        showOnAdd          = el.ShowOnAdd,
                        showOnEdit         = el.ShowOnEdit,
                        showOnView         = el.ShowOnView,
                        widthMode          = el.WidthMode,
                        widthValue         = el.WidthValue,
                        helpTextOverride   = el.HelpTextOverride,
                        isReadOnly         = el.IsReadOnly,
                        isRequired         = el.IsRequired,
                        displayAs          = el.DisplayAs,
                        displayOrder       = ei + 1,
                        colStart           = el.ColStart,
                        rowStart           = el.RowStart,
                        colSpan            = el.ColSpan,
                        rowSpan            = el.RowSpan,
                        groupId            = el.GroupId,
                        cloneGroupId       = el.CloneGroupId,
                        formPageId         = elFormPageId,
                        textStyle          = el.TextStyle,
                        backgroundColor    = el.BackgroundColor,
                        borderColor        = el.BorderColor,
                        borderWidth        = el.BorderWidth,
                        contentWidthMode   = el.ContentWidthMode,
                        contentWidthValue  = el.ContentWidthValue,
                        contentWidthUnit   = el.ContentWidthUnit,
                        name               = el.Name,
                        recordPickerMode            = el.RecordPickerMode,
                        recordPickerReportPublicId  = el.RecordPickerReportPublicId,
                        recordPickerFieldId         = el.RecordPickerFieldId,
                    }, tx, cancellationToken: ct));

                    if (el.PublicId != Guid.Empty)
                        elementIdByPublicId[el.PublicId] = elementId;
                }
            }
        }

        // Re-point the captured targets at the rows that replaced them. A target whose row is
        // genuinely gone (the user deleted that element/section/column) resolves to nothing and
        // stays null, which is the honest outcome — the rule now points at nothing because the
        // thing it pointed at no longer exists.
        foreach (var prior in priorTargets)
        {
            var elementId = Lookup(elementIdByPublicId, prior.ElementPublicId);
            var sectionId = Lookup(sectionIdByPublicId, prior.SectionPublicId);
            var blockId = Lookup(blockIdByPublicId, prior.BlockPublicId);

            if (elementId is null && sectionId is null && blockId is null)
                continue; // nothing to restore; the null already written above stands

            await conn.ExecuteAsync(new CommandDefinition(RestoreRuleActionTargetSql, new
            {
                actionId        = prior.ActionId,
                targetElementId = elementId,
                targetSectionId = sectionId,
                targetBlockId   = blockId,
            }, tx, cancellationToken: ct));
        }

        await conn.ExecuteAsync(new CommandDefinition(ResolveRuleActionTargetsSql, new { formId }, tx, cancellationToken: ct));

        // Skipped entirely while the caller sends none of the three (today: every existing client),
        // so an old client's save never touches these columns. themeJson is a plain overwrite (not
        // ISNULL-guarded like the other two) once this block does run — Phase 8.8's "reset to
        // Branding default" UI will need a way to request that overwrite with a null value
        // specifically, which this null-means-omitted signature doesn't yet distinguish; revisit
        // when that UI lands rather than adding an unused sentinel now.
        if (pageNavMode != null || alwaysTabsOnView != null || themeJson != null)
        {
            await conn.ExecuteAsync(new CommandDefinition(UpdateFormLayoutMetaSql, new
            {
                formId, pageNavMode, alwaysTabsOnView, themeJson,
            }, tx, cancellationToken: ct));
        }

        await tx.CommitAsync(ct);

        static long? Lookup(Dictionary<Guid, long> map, Guid? publicId) =>
            publicId is { } id && map.TryGetValue(id, out var newId) ? newId : null;
    }

    /// <summary>What a single rule action pointed at before its form's layout was re-saved,
    /// captured by PublicId so it can be re-pointed at the replacement rows.</summary>
    private sealed record RuleActionTargetRow(long ActionId, Guid? ElementPublicId, Guid? SectionPublicId, Guid? BlockPublicId);

    public async Task AppendFieldToLastSectionAsync(long formId, int fieldFid, CancellationToken ct = default)
    {
        FormsChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        await conn.ExecuteAsync(
            new CommandDefinition(AppendFieldSql, new { formId, fieldId = fieldFid }, cancellationToken: ct));
    }

    private const string DeleteReportElementsSql = """
        UPDATE ra SET ra.TargetElementId = NULL
        FROM meta.FormRuleAction ra
        JOIN meta.FormElement fe ON fe.Id = ra.TargetElementId
        WHERE fe.ElementType = 'Report' AND fe.ElementContent LIKE @pattern;

        DELETE FROM meta.FormElement
        WHERE ElementType = 'Report' AND ElementContent LIKE @pattern;
        """;

    public async Task DeleteReportElementsAsync(Guid reportPublicId, CancellationToken ct = default)
    {
        FormsChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(DeleteReportElementsSql,
            new { pattern = $"%{reportPublicId}%" }, cancellationToken: ct));
    }

    public async Task AppendSectionAsync(long formId, FormSection section, CancellationToken ct = default)
    {
        FormsChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Lands after the last section, on that section's page (null when the form isn't paged).
        var last = await conn.QuerySingleOrDefaultAsync<(int? DisplayOrder, long? FormPageId)>(new CommandDefinition(
            "SELECT TOP 1 DisplayOrder, FormPageId FROM meta.FormSection WHERE FormId = @formId ORDER BY DisplayOrder DESC",
            new { formId }, tx, cancellationToken: ct));
        var formPageId = last.FormPageId;

        var sectionId = await conn.QuerySingleAsync<long>(new CommandDefinition(InsertSectionSql, new
        {
            publicId        = AsSuppliedPublicId(section.PublicId),
            formId,
            name            = section.Name,
            columnCount     = section.Blocks.Count,
            columnWidths    = (string?)null,
            isCollapsed     = section.IsCollapsed,
            displayOrder    = (last.DisplayOrder ?? 0) + 1,
            gridCols        = section.GridCols,
            formPageId,
            isPinned        = section.IsPinned,
            backgroundColor = section.BackgroundColor,
            backgroundType  = section.BackgroundType,
            backgroundImage = section.BackgroundImage,
            borderColor     = section.BorderColor,
            borderWidth     = section.BorderWidth,
            showDividers    = section.ShowDividers,
            dividerColor    = section.DividerColor,
            dividerWidthPx  = section.DividerWidthPx,
            showHeading     = section.ShowHeading,
        }, tx, cancellationToken: ct));

        for (var bi = 0; bi < section.Blocks.Count; bi++)
        {
            var block = section.Blocks[bi];
            var blockId = await conn.QuerySingleAsync<long>(new CommandDefinition(InsertBlockSql, new
            {
                publicId        = AsSuppliedPublicId(block.PublicId),
                formSectionId   = sectionId,
                heading         = block.Heading,
                backgroundColor = block.BackgroundColor,
                width           = block.Width,
                displayOrder    = bi + 1,
                colStart        = block.ColStart,
                colSpan         = block.ColSpan,
                backgroundType  = block.BackgroundType,
                backgroundImage = block.BackgroundImage,
                dividerMode     = block.DividerMode,
                dividerColor    = block.DividerColor,
                dividerWidthPx  = block.DividerWidthPx,
                name            = block.Name,
                showHeading     = block.ShowHeading,
            }, tx, cancellationToken: ct));

            for (var ei = 0; ei < block.Elements.Count; ei++)
            {
                var el = block.Elements[ei];
                await conn.ExecuteAsync(new CommandDefinition(InsertElementSql, new
                {
                    publicId           = AsSuppliedPublicId(el.PublicId),
                    formSectionId      = sectionId,
                    formSectionBlockId = blockId,
                    appFieldId         = el.AppFieldId,
                    elementType        = el.ElementType,
                    elementContent     = el.ElementContent,
                    labelMode          = el.LabelMode,
                    customLabel        = el.CustomLabel,
                    showOnAdd          = el.ShowOnAdd,
                    showOnEdit         = el.ShowOnEdit,
                    showOnView         = el.ShowOnView,
                    widthMode          = el.WidthMode,
                    widthValue         = el.WidthValue,
                    helpTextOverride   = el.HelpTextOverride,
                    isReadOnly         = el.IsReadOnly,
                    isRequired         = el.IsRequired,
                    displayAs          = el.DisplayAs,
                    displayOrder       = ei + 1,
                    colStart           = el.ColStart,
                    rowStart           = el.RowStart,
                    colSpan            = el.ColSpan,
                    rowSpan            = el.RowSpan,
                    groupId            = el.GroupId,
                    cloneGroupId       = el.CloneGroupId,
                    formPageId,
                    textStyle          = el.TextStyle,
                    backgroundColor    = el.BackgroundColor,
                    borderColor        = el.BorderColor,
                    borderWidth        = el.BorderWidth,
                    contentWidthMode   = el.ContentWidthMode,
                    contentWidthValue  = el.ContentWidthValue,
                    contentWidthUnit   = el.ContentWidthUnit,
                    name               = el.Name,
                    recordPickerMode            = el.RecordPickerMode,
                    recordPickerReportPublicId  = el.RecordPickerReportPublicId,
                    recordPickerFieldId         = el.RecordPickerFieldId,
                }, tx, cancellationToken: ct));
            }
        }

        await tx.CommitAsync(ct);
    }

    public async Task<(long Id, Guid PublicId, PowerBase.Application.Forms.FormCopyIdMap Map)> DuplicateAsync(Guid sourcePublicId, string newName, long userId, CancellationToken ct = default)
    {
        FormsChanging();
        var source = await GetByPublicIdAsync(sourcePublicId, ct);
        var sourceLayout = await GetLayoutAsync(source.Id, ct);
        var sourcePages = await GetPagesAsync(source.Id, ct);
        var map = new PowerBase.Application.Forms.FormCopyIdMap();

        // Sections/blocks/elements need fresh PublicIds for the same reason pages already get
        // them below — meta.FormSection/FormSectionBlock/FormElement.PublicId are each unique
        // across the whole table, not scoped per form, so re-inserting sourceLayout as-is (the
        // *original* form's rows) collides on UX_FormSection_PublicId the instant SaveLayoutAsync
        // tries to insert the first section, since the source form's own row under that exact
        // PublicId still exists. Mutated in place (not copied into new objects) so sectionPageLinks/
        // elementPageLinks below — keyed by object reference — still resolve correctly.
        // The old → new pairs are kept (map) so the original's rules can be pointed at the copy's layout.
        foreach (var section in sourceLayout)
        {
            var newSection = Guid.NewGuid();
            map.Sections[section.PublicId] = newSection;
            map.SectionIds[section.Id] = newSection;
            section.PublicId = newSection;
            foreach (var block in section.Blocks)
            {
                var newBlock = Guid.NewGuid();
                map.Blocks[block.PublicId] = newBlock;
                map.BlockIds[block.Id] = newBlock;
                block.PublicId = newBlock;
                foreach (var element in block.Elements)
                {
                    var newElement = Guid.NewGuid();
                    map.Elements[element.PublicId] = newElement;
                    map.ElementIds[element.Id] = newElement;
                    element.PublicId = newElement;
                }
            }
        }

        var newForm = new Form
        {
            AppTableId        = source.AppTableId,
            Name              = newName,
            IsDefault         = false,
            AutoAddNewFields  = source.AutoAddNewFields,
            ShowBuiltInFields = source.ShowBuiltInFields,
            SaveOptions       = source.SaveOptions,
            DisplayOrder      = source.DisplayOrder + 1,
            CreatedBy         = userId,
        };

        var (newId, newPublicId) = await CreateAsync(newForm, ct);

        // Pages get fresh PublicIds — meta.FormPage.PublicId is unique across the whole table, not
        // scoped per form, so reusing the source's would collide. Sections/elements link to a page
        // via the *old* FormPageId (populated on the entities by GetLayoutAsync), remapped here to
        // the new page's fresh identity so SaveLayoutAsync can resolve it against the rows it's
        // about to (re-)insert.
        var newPages = sourcePages.Select(p => new FormPage
        {
            PublicId = Guid.NewGuid(), FormId = newId, Heading = p.Heading, DisplayOrder = p.DisplayOrder,
        }).ToList();
        var newPageIdByOldPageId = sourcePages.Zip(newPages, (old, fresh) => (old.Id, fresh.PublicId))
            .ToDictionary(x => x.Id, x => x.PublicId);
        foreach (var (old, fresh) in sourcePages.Zip(newPages))
            map.Pages[old.PublicId] = fresh.PublicId;

        var sectionPageLinks = sourceLayout
            .Where(s => s.FormPageId.HasValue && newPageIdByOldPageId.ContainsKey(s.FormPageId.Value))
            .ToDictionary(s => s, s => newPageIdByOldPageId[s.FormPageId!.Value]);
        var elementPageLinks = sourceLayout.SelectMany(s => s.Blocks).SelectMany(b => b.Elements)
            .Where(e => e.FormPageId.HasValue && newPageIdByOldPageId.ContainsKey(e.FormPageId.Value))
            .ToDictionary(e => e, e => newPageIdByOldPageId[e.FormPageId!.Value]);

        await SaveLayoutAsync(newId, sourceLayout, newPages, source.PageNavMode, source.AlwaysTabsOnView,
            source.ThemeJson, sectionPageLinks, elementPageLinks, ct);
        return (newId, newPublicId, map);
    }

    public async Task SetDefaultAsync(Guid tablePublicId, Guid formPublicId, CancellationToken ct = default)
    {
        FormsChanging();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(UnsetDefaultFormSql, new { tablePublicId, modifiedBy = QueryContext.UserId }, transaction: transaction, cancellationToken: ct));
            await connection.ExecuteAsync(new CommandDefinition(SetDefaultFormSql, new { formPublicId, modifiedBy = QueryContext.UserId }, transaction: transaction, cancellationToken: ct));
            await transaction.CommitAsync(ct);
        }
        catch { await transaction.RollbackAsync(ct); throw; }
    }

    public async Task SetQuickPeekFormAsync(Guid formPublicId, bool enabled, CancellationToken ct = default)
    {
        FormsChanging();
        if (!enabled) ReportPinsChanging(); // switching Quick Peek off clears the pins reports hold on this form
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            var state = await conn.QuerySingleOrDefaultAsync<QuickPeekState>(
                new CommandDefinition(GetQuickPeekStateSql, new { formPublicId }, transaction: tx, cancellationToken: ct))
                ?? throw new NotFoundException("Form", formPublicId);

            if (enabled)
            {
                await conn.ExecuteAsync(new CommandDefinition(SetQuickPeekFormSql,
                    new { formPublicId, enabled = true, modifiedBy = QueryContext.UserId }, transaction: tx, cancellationToken: ct));
                // The first Quick Peek form on a table becomes its default automatically.
                var hasDefault = await conn.ExecuteScalarAsync<int>(new CommandDefinition(HasQuickPeekDefaultSql,
                    new { appTableId = state.AppTableId }, transaction: tx, cancellationToken: ct)) > 0;
                if (!hasDefault) await MakeQuickPeekDefaultAsync(conn, tx, state.AppTableId, formPublicId, ct);
            }
            else
            {
                await conn.ExecuteAsync(new CommandDefinition(SetQuickPeekFormSql,
                    new { formPublicId, enabled = false, modifiedBy = QueryContext.UserId }, transaction: tx, cancellationToken: ct));
                await conn.ExecuteAsync(new CommandDefinition(ClearReportQuickPeekPinsSql,
                    new { formPublicId }, transaction: tx, cancellationToken: ct));
                // Removing the default Quick Peek form is allowed: the next Quick Peek form (if any) takes over.
                if (state.IsQuickPeekDefault) await PromoteNextQuickPeekDefaultAsync(conn, tx, state.AppTableId, formPublicId, ct);
            }
            await tx.CommitAsync(ct);
        }
        catch { await tx.RollbackAsync(ct); throw; }
    }

    public async Task SetQuickPeekDefaultAsync(Guid formPublicId, CancellationToken ct = default)
    {
        FormsChanging();
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            var state = await conn.QuerySingleOrDefaultAsync<QuickPeekState>(
                new CommandDefinition(GetQuickPeekStateSql, new { formPublicId }, transaction: tx, cancellationToken: ct))
                ?? throw new NotFoundException("Form", formPublicId);
            if (!state.IsQuickPeekDefault)
                await MakeQuickPeekDefaultAsync(conn, tx, state.AppTableId, formPublicId, ct);
            await tx.CommitAsync(ct);
        }
        catch { await tx.RollbackAsync(ct); throw; }
    }

    public async Task<Form?> GetQuickPeekFormAsync(Guid tablePublicId, CancellationToken ct = default)
    {
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        return await conn.QueryFirstOrDefaultAsync<Form?>(
            new CommandDefinition(GetQuickPeekFormSql, new { tablePublicId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<(Guid? RolePublicId, Guid? EditFormPublicId, Guid? AddFormPublicId, Guid? ViewFormPublicId)>> GetRoleFormOverridesAsync(Guid tablePublicId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var overrides = await connection.QueryAsync<(Guid? RolePublicId, Guid? EditFormPublicId, Guid? AddFormPublicId, Guid? ViewFormPublicId)>(
            new CommandDefinition(GetRoleFormOverridesSql, new { tablePublicId }, cancellationToken: ct));
        return overrides.ToList();
    }

    public async Task UpdateRoleFormOverridesAsync(Guid tablePublicId, IEnumerable<(Guid? RolePublicId, Guid? EditFormPublicId, Guid? AddFormPublicId, Guid? ViewFormPublicId)> overrides, CancellationToken ct = default)
    {
        FormsChanging();
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(DeleteRoleFormOverridesSql, new { tablePublicId }, transaction: transaction, cancellationToken: ct));
            foreach (var o in overrides)
            {
                await connection.ExecuteAsync(new CommandDefinition(InsertRoleFormOverrideSql,
                    new { tablePublicId, rolePublicId = o.RolePublicId, editFormPublicId = o.EditFormPublicId, addFormPublicId = o.AddFormPublicId, viewFormPublicId = o.ViewFormPublicId, createdBy = QueryContext.UserId },
                    transaction: transaction, cancellationToken: ct));
            }
            await transaction.CommitAsync(ct);
        }
        catch { await transaction.RollbackAsync(ct); throw; }
    }
}
