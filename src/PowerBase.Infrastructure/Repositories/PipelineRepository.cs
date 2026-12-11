using Dapper;
using System.Data;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Repositories;

public class PipelineRepository : TenantRepositoryBase, IPipelineRepository
{
    private bool? _hasEnhancedStepHistoryColumns;
    private bool? _hasStepSnapshotColumns;
    public async Task<IReadOnlyList<AppField>> GetTableFieldsAsync(long tableId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT af.Id, af.PublicId, af.AppTableId, af.Name, af.Label,
                   ft.Code AS TypeCode, af.Fid, af.PhysicalColumnName,
                   af.Settings, af.DefaultValue, af.IsRequired, af.IsUnique,
                   CAST(CASE WHEN af.IsPrimary = 1 OR
                        (af.IsSystem = 1 AND af.PhysicalColumnName = 'Id')
                        THEN 1 ELSE 0 END AS bit) AS IsPrimary,
                   af.IsSystem, af.IsEncrypted, af.IsDeleted
            FROM meta.AppField af
            JOIN core.FieldType ft ON ft.Id = af.FieldTypeId
            WHERE af.AppTableId = @tableId AND af.IsDeleted = 0 AND af.IsHidden = 0
            ORDER BY af.Id
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return (await connection.QueryAsync<AppField>(new CommandDefinition(sql, new { tableId }, cancellationToken: ct))).AsList();
    }

    private const string PipelineColumns = "Id, PublicId, AppId, Name, Description, VariablesJson, IsActive, IsDeleted, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy, DeletedOn, DeletedBy, RowVersion";
    
    private const string GetByPublicIdSql = $"""
        SELECT {PipelineColumns}
        FROM meta.Pipeline
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string GetIdByPublicIdSql = """
        SELECT Id FROM meta.Pipeline
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    // Pages meta.Pipeline first, then reads first steps only for that page's pipelines — the old
    // form ranked every step in the tenant (full PipelineStep scan) on each list call.
    private const string ListByUserPagedSqlTemplate = $$"""
        WITH paged AS (
            SELECT p.Id, p.PublicId, p.Name, p.Description, p.IsActive, p.CreatedOn,
                   ROW_NUMBER() OVER (ORDER BY {0}) AS Seq
            FROM meta.Pipeline p
            WHERE p.CreatedBy = @userId AND p.IsDeleted = 0
              AND (@search IS NULL OR p.Name LIKE @search OR p.Description LIKE @search)
              AND (@isActive IS NULL OR p.IsActive = @isActive)
              AND (@appPublicId IS NULL OR p.AppId = (SELECT a.Id FROM meta.App a WHERE a.PublicId = @appPublicId))
              -- A deleted app's PowerFlows are not listed (deleting an app leaves its PowerFlows rows behind).
              AND EXISTS (SELECT 1 FROM meta.App live WHERE live.Id = p.AppId AND live.IsDeleted = 0)
            ORDER BY {0}
            OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY
        )
        SELECT pg.PublicId, pg.Name, pg.Description, pg.IsActive, pg.CreatedOn,
               s.Type AS FirstStepType,
               s.Subtype AS FirstStepSubtype
        FROM paged pg
        -- One seek per listed pipeline on IX_PipelineStep_FirstStep (PipelineId, DisplayOrder; filtered to top-level live steps)
        -- instead of ranking the page's steps: ~12x fewer reads, same first step.
        OUTER APPLY (
            SELECT TOP (1) st.Type, st.Subtype
            FROM meta.PipelineStep st
            WHERE st.PipelineId = pg.Id AND st.IsDeleted = 0 AND st.ParentStepId IS NULL
            ORDER BY st.DisplayOrder ASC
        ) s
        ORDER BY pg.Seq
        """;

    private const string CountByUserSql = """
        SELECT COUNT(1)
        FROM meta.Pipeline p
        WHERE p.CreatedBy = @userId AND p.IsDeleted = 0
          AND (@search IS NULL OR p.Name LIKE @search OR p.Description LIKE @search)
          AND (@isActive IS NULL OR p.IsActive = @isActive)
          AND (@appPublicId IS NULL OR p.AppId = (SELECT a.Id FROM meta.App a WHERE a.PublicId = @appPublicId))
          AND EXISTS (SELECT 1 FROM meta.App live WHERE live.Id = p.AppId AND live.IsDeleted = 0)
        """;

    private const string ListAllActiveSql = $"""
        SELECT {PipelineColumns}
        FROM meta.Pipeline
        WHERE IsActive = 1 AND IsDeleted = 0
        """;

    private const string InsertPipelineSql = """
        INSERT INTO meta.Pipeline (AppId, Name, Description, VariablesJson, IsActive, IsDeleted, CreatedOn, CreatedBy)
        OUTPUT INSERTED.PublicId, INSERTED.Id
        VALUES (@appId, @name, @description, @variablesJson, @isActive, 0, SYSUTCDATETIME(), @createdBy)
        """;

    private const string UpdatePipelineSql = """
        UPDATE meta.Pipeline
        SET Name = @name,
            Description = @description,
            VariablesJson = @variablesJson,
            IsActive = @isActive,
            ModifiedOn = SYSUTCDATETIME(),
            ModifiedBy = @modifiedBy
        WHERE Id = @id AND IsDeleted = 0 AND RowVersion = @rowVersion
        """;

    private const string SoftDeletePipelineSql = """
        UPDATE meta.Pipeline
        SET IsDeleted = 1,
            ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy,
            DeletedOn = SYSUTCDATETIME(), DeletedBy = @modifiedBy
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string StepColumns = "Id, PublicId, PipelineId, ParentStepId, ParentBranch, RefId, Label, Notes, IsValidated, LastTriggeredOn, DisplayOrder, Type, Subtype, ConfigJson, IsDeleted, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy, DeletedOn, DeletedBy, RowVersion";

    private const string GetStepsByPipelineIdSql = $"""
        SELECT {StepColumns}
        FROM meta.PipelineStep
        WHERE PipelineId = @pipelineId AND IsDeleted = 0
        ORDER BY ParentStepId ASC, DisplayOrder ASC
        """;

    private const string InsertStepSql = """
        INSERT INTO meta.PipelineStep (PublicId, PipelineId, ParentStepId, ParentBranch, RefId, Label, Notes, IsValidated, LastTriggeredOn, DisplayOrder, Type, Subtype, ConfigJson, IsDeleted, CreatedOn, CreatedBy)
        OUTPUT INSERTED.PublicId, INSERTED.Id
        VALUES (@publicId, @pipelineId, @parentStepId, @parentBranch, @refId, @label, @notes, @isValidated, @lastTriggeredOn, @displayOrder, @type, @subtype, @configJson, 0, SYSUTCDATETIME(), @createdBy)
        """;

    private const string UpdateStepSql = """
        UPDATE meta.PipelineStep
        SET ParentStepId = @parentStepId,
            ParentBranch = @parentBranch,
            RefId = @refId,
            Label = @label,
            Notes = @notes,
            IsValidated = @isValidated,
            LastTriggeredOn = @lastTriggeredOn,
            DisplayOrder = @displayOrder,
            Type = @type,
            Subtype = @subtype,
            ConfigJson = @configJson,
            ModifiedOn = SYSUTCDATETIME(),
            ModifiedBy = @modifiedBy
        WHERE Id = @id AND IsDeleted = 0
        """;

    private const string SoftDeleteStepSql = """
        UPDATE meta.PipelineStep
        SET IsDeleted = 1,
            ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy,
            DeletedOn = SYSUTCDATETIME(), DeletedBy = @modifiedBy
        WHERE Id = @id AND IsDeleted = 0
        """;

    private const string ConnectionColumns = "Id, PublicId, PipelineId, Name, Type, CredentialsJson, IsDeleted, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy, DeletedOn, DeletedBy, RowVersion";

    private const string GetConnectionByPublicIdSql = $"""
        SELECT {ConnectionColumns}
        FROM meta.PipelineConnection
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string GetConnectionsByPipelineIdSql = $"""
        SELECT {ConnectionColumns}
        FROM meta.PipelineConnection
        WHERE PipelineId = @pipelineId AND IsDeleted = 0
        """;

    private const string InsertConnectionSql = """
        INSERT INTO meta.PipelineConnection (PipelineId, Name, Type, CredentialsJson, IsDeleted, CreatedOn, CreatedBy)
        OUTPUT INSERTED.PublicId, INSERTED.Id
        VALUES (@pipelineId, @name, @type, @credentialsJson, 0, SYSUTCDATETIME(), @createdBy)
        """;

    private const string UpdateConnectionSql = """
        UPDATE meta.PipelineConnection
        SET Name = @name,
            Type = @type,
            CredentialsJson = @credentialsJson,
            ModifiedOn = SYSUTCDATETIME(),
            ModifiedBy = @modifiedBy
        WHERE Id = @id AND IsDeleted = 0
        """;

    private const string SoftDeleteConnectionSql = """
        UPDATE meta.PipelineConnection
        SET IsDeleted = 1,
            ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy,
            DeletedOn = SYSUTCDATETIME(), DeletedBy = @modifiedBy
        WHERE PublicId = @publicId AND IsDeleted = 0
        """;

    private const string RunColumns = "Id, PublicId, PipelineId, Status, TriggerType, StartedOn, CompletedOn, TriggeredBy, ErrorMessage, MessageId, AttemptCount, HeartbeatOn, LockedBy, LockedUntil, LastError";

    private const string InsertRunSql = """
        INSERT INTO audit.PipelineRun (PipelineId, Status, TriggerType, StartedOn, TriggeredBy, ErrorMessage, MessageId, AttemptCount, HeartbeatOn, LockedBy, LockedUntil)
        OUTPUT INSERTED.PublicId, INSERTED.Id
        VALUES (@pipelineId, @status, @triggerType, SYSUTCDATETIME(), @triggeredBy, @errorMessage, @messageId, @attemptCount, @heartbeatOn, @lockedBy, @lockedUntil)
        """;

    private const string UpdateRunSql = """
        UPDATE audit.PipelineRun
        SET Status = @status,
            CompletedOn = CASE WHEN @status = 'Waiting' THEN NULL ELSE SYSUTCDATETIME() END,
            ErrorMessage = @errorMessage,
            LockedBy = @lockedBy,
            LockedUntil = @lockedUntil,
            LastError = @lastError,
            AttemptCount = @attemptCount
        WHERE Id = @id
        """;

    private const string InsertStepRunSql = """
        INSERT INTO audit.PipelineStepRun (PipelineRunId, StepId, Status, StartedOn, InputContext, OutputContext, LogMessage,
                                           PipelineRunAttemptId, ExecutionPath, SequenceNumber, TransactionOutcome, ErrorType,
                                           StepPublicIdSnapshot, StepRefIdSnapshot, StepLabelSnapshot, StepTypeSnapshot, StepSubtypeSnapshot)
        OUTPUT INSERTED.Id
        VALUES (@pipelineRunId, @stepId, @status, SYSUTCDATETIME(), @inputContext, @outputContext, @logMessage,
                @pipelineRunAttemptId, @executionPath, @sequenceNumber, @transactionOutcome, @errorType,
                @stepPublicIdSnapshot, @stepRefIdSnapshot, @stepLabelSnapshot, @stepTypeSnapshot, @stepSubtypeSnapshot)
        """;

    private const string UpdateStepRunSql = """
        UPDATE audit.PipelineStepRun
        SET Status = @status,
            CompletedOn = SYSUTCDATETIME(),
            InputContext = @inputContext,
            OutputContext = @outputContext,
            LogMessage = @logMessage,
            ExecutionPath = COALESCE(@executionPath, ExecutionPath),
            SequenceNumber = CASE WHEN @sequenceNumber > 0 THEN @sequenceNumber ELSE SequenceNumber END,
            TransactionOutcome = COALESCE(@transactionOutcome, TransactionOutcome),
            ErrorType = @errorType
        WHERE Id = @id
        """;

    private const string InsertStepRunEnhancedSql = """
        INSERT INTO audit.PipelineStepRun (PipelineRunId, StepId, Status, StartedOn, InputContext, OutputContext, LogMessage,
                                           PipelineRunAttemptId, ExecutionPath, SequenceNumber, TransactionOutcome, ErrorType)
        OUTPUT INSERTED.Id
        VALUES (@pipelineRunId, @stepId, @status, SYSUTCDATETIME(), @inputContext, @outputContext, @logMessage,
                @pipelineRunAttemptId, @executionPath, @sequenceNumber, @transactionOutcome, @errorType)
        """;

    private const string InsertStepRunLegacySql = """
        INSERT INTO audit.PipelineStepRun (PipelineRunId, StepId, Status, StartedOn, InputContext, OutputContext, LogMessage)
        OUTPUT INSERTED.Id
        VALUES (@pipelineRunId, @stepId, @status, SYSUTCDATETIME(), @inputContext, @outputContext, @logMessage)
        """;

    private const string UpdateStepRunLegacySql = """
        UPDATE audit.PipelineStepRun
        SET Status = @status,
            CompletedOn = SYSUTCDATETIME(),
            InputContext = @inputContext,
            OutputContext = @outputContext,
            LogMessage = @logMessage
        WHERE Id = @id
        """;

    private const string ListRunsSql = $"""
        SELECT {RunColumns}
        FROM audit.PipelineRun
        WHERE PipelineId = @pipelineId
        ORDER BY StartedOn DESC, Id DESC
        OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY
        """;

    private const string CountRunsSql = """
        SELECT COUNT(1)
        FROM audit.PipelineRun
        WHERE PipelineId = @pipelineId
        """;

    private const string ListRunsByAppSql = """
        SELECT r.Id, r.PublicId, r.PipelineId, r.Status, r.TriggerType, r.StartedOn, r.CompletedOn, r.TriggeredBy, r.ErrorMessage, r.MessageId, r.AttemptCount, r.HeartbeatOn, r.LockedBy, r.LockedUntil, r.LastError,
               p.Name AS PipelineName, p.PublicId AS PipelinePublicId
        FROM audit.PipelineRun r
        INNER JOIN meta.Pipeline p ON p.Id = r.PipelineId
        WHERE p.AppId = @appId AND p.IsDeleted = 0
          AND (@pipelineId IS NULL OR r.PipelineId = @pipelineId)
          AND (@fromDate IS NULL OR r.StartedOn >= @fromDate)
          AND (@toDate IS NULL OR r.StartedOn <= @toDate)
        ORDER BY r.StartedOn DESC, r.Id DESC
        OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY
        """;

    private const string CountRunsByAppSql = """
        SELECT COUNT(1)
        FROM audit.PipelineRun r
        INNER JOIN meta.Pipeline p ON p.Id = r.PipelineId
        WHERE p.AppId = @appId AND p.IsDeleted = 0
          AND (@pipelineId IS NULL OR r.PipelineId = @pipelineId)
          AND (@fromDate IS NULL OR r.StartedOn >= @fromDate)
          AND (@toDate IS NULL OR r.StartedOn <= @toDate)
        """;

    private const string NameExistsSql = """
        SELECT CAST(CASE WHEN EXISTS (
            SELECT 1 FROM meta.Pipeline
            WHERE CreatedBy = @userId AND Name = @name AND IsDeleted = 0
        ) THEN 1 ELSE 0 END AS BIT)
        """;

    private readonly IControlConnectionFactory _controlConnectionFactory;

    public PipelineRepository(ITenantConnectionFactory connectionFactory, IQueryContext queryContext, IControlConnectionFactory controlConnectionFactory)
        : base(connectionFactory, queryContext)
    {
        _controlConnectionFactory = controlConnectionFactory;
    }

    public async Task<Pipeline> GetByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var pipeline = await connection.QuerySingleOrDefaultAsync<Pipeline>(
            new CommandDefinition(GetByPublicIdSql, new { publicId }, cancellationToken: ct));
        return pipeline ?? throw new NotFoundException("PowerFlow", publicId, "DynaFlow");
    }

    public async Task<Pipeline?> GetByIdAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = "SELECT * FROM meta.Pipeline WHERE Id = @id AND IsDeleted = 0";
        return await connection.QuerySingleOrDefaultAsync<Pipeline>(
            new CommandDefinition(sql, new { id }, cancellationToken: ct));
    }

    public async Task<long> GetIdByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var id = await connection.ExecuteScalarAsync<long?>(
            new CommandDefinition(GetIdByPublicIdSql, new { publicId }, cancellationToken: ct));
        return id ?? throw new NotFoundException("PowerFlow", publicId, "DynaFlow");
    }

    public async Task<IReadOnlyList<PipelineListItemDetail>> ListByUserPagedAsync(
        long userId,
        int page,
        int pageSize,
        string? search,
        string sortBy,
        bool sortDesc,
        bool? isActive,
        CancellationToken ct = default,
        Guid? appPublicId = null)
    {
        var column = sortBy switch
        {
            "description" => "p.Description",
            "isActive"    => "p.IsActive",
            "createdOn"   => "p.CreatedOn",
            _             => "p.Name",
        };

        var sql = string.Format(
            ListByUserPagedSqlTemplate,
            $"{column} {(sortDesc ? "DESC" : "ASC")}, p.Id");

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<PipelineListItemDetail>(
            new CommandDefinition(
                sql,
                new
                {
                    userId,
                    search = string.IsNullOrWhiteSpace(search)
                        ? null
                        : $"%{search.Trim()}%",
                    isActive,
                    appPublicId,
                    offset = (page - 1) * pageSize,
                    pageSize
                },
                cancellationToken: ct));
        return results.AsList();
    }

    public async Task<int> CountByUserAsync(
        long userId,
        string? search,
        bool? isActive,
        CancellationToken ct = default,
        Guid? appPublicId = null)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                CountByUserSql,
                new
                {
                    userId,
                    search = string.IsNullOrWhiteSpace(search)
                        ? null
                        : $"%{search.Trim()}%",
                    isActive,
                    appPublicId
                },
                cancellationToken: ct));
    }

    private const string ListNamesByAppIdSql = """
        SELECT PublicId, Name
        FROM meta.Pipeline
        WHERE AppId = @appId AND IsDeleted = 0
        ORDER BY Name
        """;

    public async Task<IReadOnlyList<(Guid PublicId, string Name)>> ListNamesByAppIdAsync(long appId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<(Guid PublicId, string Name)>(
            new CommandDefinition(ListNamesByAppIdSql, new { appId }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<IReadOnlyList<Pipeline>> ListByAppIdAsync(long appId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<Pipeline>(new CommandDefinition("""
            SELECT Id, PublicId, AppId, Name, Description, IsActive, IsDeleted, CreatedOn, CreatedBy, ModifiedOn, ModifiedBy
            FROM meta.Pipeline
            WHERE AppId = @appId AND IsDeleted = 0
            ORDER BY Id
            """, new { appId }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<IReadOnlyList<Pipeline>> FindCallablePipelinesAsync(long ownerId, string callDefinition, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<Pipeline>(new CommandDefinition("""
            SELECT p.* FROM meta.Pipeline p
            WHERE p.CreatedBy = @ownerId AND p.IsDeleted = 0 AND p.IsActive = 1
              AND EXISTS (
                SELECT 1 FROM meta.PipelineStep s
                WHERE s.PipelineId = p.Id AND s.IsDeleted = 0 AND s.IsValidated = 1
                  AND s.ParentStepId IS NULL AND s.Type = 'trigger' AND s.Subtype = 'pipeline-called'
                  AND LTRIM(RTRIM(JSON_VALUE(CASE WHEN ISJSON(s.ConfigJson) = 1 THEN s.ConfigJson ELSE '{}' END, '$.callDefinition')))
                    COLLATE Latin1_General_100_BIN2 = @callDefinition COLLATE Latin1_General_100_BIN2
              )
            ORDER BY p.Id
            """, new { ownerId, callDefinition }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<IReadOnlyList<Pipeline>> ListAllActiveAsync(CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<Pipeline>(
            new CommandDefinition(ListAllActiveSql, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<SchedulerMetadataDto> GetSchedulerMetadataAsync(CancellationToken ct = default)
    {
        var sql = $"""
            -- Active pipelines
            SELECT {PipelineColumns}
            FROM meta.Pipeline
            WHERE IsActive = 1 AND IsDeleted = 0;

            -- Route 1 schedule steps
            SELECT s.* 
            FROM meta.PipelineStep s
            INNER JOIN meta.Pipeline p ON p.Id = s.PipelineId
            WHERE p.IsActive = 1 AND p.IsDeleted = 0 
              AND s.IsDeleted = 0 AND s.Type = 'trigger' AND s.Subtype = 'schedule';

            -- Route 2 schedules
            SELECT s.*
            FROM meta.PipelineSchedule s
            INNER JOIN meta.Pipeline p ON p.Id = s.PipelineId
            WHERE p.IsActive = 1 AND p.IsDeleted = 0;
            """;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        using var multi = await connection.QueryMultipleAsync(new CommandDefinition(sql, cancellationToken: ct));
        
        return new SchedulerMetadataDto
        {
            ActivePipelines = (await multi.ReadAsync<Pipeline>()).AsList(),
            ActiveScheduleSteps = (await multi.ReadAsync<PipelineStep>()).AsList(),
            ActiveSchedules = (await multi.ReadAsync<PipelineSchedule>()).AsList()
        };
    }

    public async Task<IReadOnlyList<long>> GetDeletedPipelineIdsAsync(CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var sql = "SELECT Id FROM meta.Pipeline WHERE IsDeleted = 1;";
        var results = await connection.QueryAsync<long>(new CommandDefinition(sql, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<IReadOnlyList<Pipeline>> GetPipelineStatesAsync(IEnumerable<long> ids, CancellationToken ct = default)
    {
        if (ids == null) return Array.Empty<Pipeline>();
        var list = ids.ToList();
        if (list.Count == 0) return Array.Empty<Pipeline>();

        var results = new List<Pipeline>();
        const string sql = "SELECT Id, IsActive, IsDeleted FROM meta.Pipeline WHERE Id IN @batchIds";
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        // Chunk to 500 to stay well below SQL Server parameter limits
        for (int i = 0; i < list.Count; i += 500)
        {
            var batch = list.Skip(i).Take(500).ToList();
            var batchResults = await connection.QueryAsync<Pipeline>(
                new CommandDefinition(sql, new { batchIds = batch }, cancellationToken: ct));
            results.AddRange(batchResults);
        }
        return results;
    }

    public async Task<(Guid PublicId, long Id)> CreateAsync(Pipeline pipeline, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var parameters = new
        {
            appId = pipeline.AppId,
            name = pipeline.Name,
            description = pipeline.Description,
            variablesJson = pipeline.VariablesJson,
            isActive = pipeline.IsActive,
            createdBy = QueryContext.UserId
        };

        if (transaction is not null)
        {
            return await transaction.Connection!.QuerySingleAsync<(Guid PublicId, long Id)>(
                new CommandDefinition(InsertPipelineSql, parameters, transaction, cancellationToken: ct));
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleAsync<(Guid PublicId, long Id)>(
            new CommandDefinition(InsertPipelineSql, parameters, cancellationToken: ct));
    }

    public async Task<int> UpdateAsync(Pipeline pipeline, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var parameters = new
        {
            id = pipeline.Id,
            name = pipeline.Name,
            description = pipeline.Description,
            variablesJson = pipeline.VariablesJson,
            isActive = pipeline.IsActive,
            modifiedBy = QueryContext.UserId,
            rowVersion = pipeline.RowVersion
        };

        if (transaction is not null)
        {
            var affected1 = await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(UpdatePipelineSql, parameters, transaction, cancellationToken: ct));
            if (affected1 > 0)
            {
                await SyncTriggerSubscriptionsAsync(pipeline.Id, transaction, ct);
            }
            return affected1;
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(UpdatePipelineSql, parameters, cancellationToken: ct));
        if (affected > 0)
        {
            await SyncTriggerSubscriptionsAsync(pipeline.Id, null, ct);
        }
        return affected;
    }

    public async Task DeleteAsync(Guid publicId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var pipelineId = await GetIdByPublicIdAsync(publicId, ct);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(SoftDeletePipelineSql, new { publicId, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
        if (affected == 0)
            throw new NotFoundException("PowerFlow", publicId, "DynaFlow");
        await SyncTriggerSubscriptionsAsync(pipelineId, null, ct);
    }

    public async Task SoftDeleteManyAsync(IEnumerable<Guid> publicIds, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE meta.Pipeline
            SET IsDeleted = 1,
                ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @modifiedBy,
                DeletedOn = SYSUTCDATETIME(), DeletedBy = @modifiedBy
            WHERE PublicId IN @publicIds AND IsDeleted = 0
            """;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var pipelineIds = new List<long>();
        foreach (var publicId in publicIds)
        {
            try
            {
                var id = await GetIdByPublicIdAsync(publicId, ct);
                pipelineIds.Add(id);
            }
            catch {}
        }

        var affected = await connection.ExecuteAsync(new CommandDefinition(
            sql, new { publicIds, modifiedBy = QueryContext.UserId }, cancellationToken: ct));

        if (affected < publicIds.Count())
        {
            throw new ConcurrencyException("One or more DynaFlows were modified or deleted by another process.");
        }

        foreach (var id in pipelineIds)
        {
            await SyncTriggerSubscriptionsAsync(id, null, ct);
        }
    }

    public async Task<IReadOnlyList<PipelineStep>> GetStepsByPipelineIdAsync(long pipelineId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<PipelineStep>(
            new CommandDefinition(GetStepsByPipelineIdSql, new { pipelineId }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task SaveStepsAsync(long pipelineId, IEnumerable<PipelineStep> steps, byte[] rowVersion, bool deactivate = false, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        // Internal helper to perform step saves
        async Task DoSaveAsync(IDbConnection connection, IDbTransaction? trans)
        {
            // 0. Concurrency check on meta.Pipeline using rowVersion
            var updatePipelineSql = deactivate ? """
                UPDATE meta.Pipeline
                SET IsActive = 0, ModifiedOn = SYSUTCDATETIME()
                WHERE Id = @pipelineId AND RowVersion = @rowVersion
                """ : """
                UPDATE meta.Pipeline
                SET ModifiedOn = SYSUTCDATETIME()
                WHERE Id = @pipelineId AND RowVersion = @rowVersion
                """;

            var affected = await connection.ExecuteAsync(new CommandDefinition(updatePipelineSql, new { pipelineId, rowVersion }, trans, cancellationToken: ct));
            if (affected == 0)
            {
                throw new ConcurrencyException("Pipeline steps have been modified by another process. Please reload and try again.");
            }

            // 1. Get existing active steps (always unique PublicId per active step!)
            var dbSteps = (await connection.QueryAsync<PipelineStep>(
                new CommandDefinition(GetStepsByPipelineIdSql, new { pipelineId }, trans, cancellationToken: ct)))
                .ToList();

            // Detect duplicate active PublicIds in DB
            var dbPublicIdGroups = dbSteps.GroupBy(s => s.PublicId).Where(g => g.Count() > 1).ToList();
            if (dbPublicIdGroups.Any())
            {
                var duplicateIds = string.Join(", ", dbPublicIdGroups.Select(g => g.Key.ToString()));
                throw new ValidationException(new Dictionary<string, string[]>
                {
                    { "Database", new[] { $"Database integrity error: Duplicate active Step PublicId(s) '{duplicateIds}' found in database." } }
                });
            }

            var existingSteps = dbSteps.ToDictionary(s => s.PublicId);

            // 2. Process incoming steps and check for duplicate PublicIds
            var incomingStepsList = steps.ToList();
            var incomingPublicIds = new HashSet<Guid>();
            foreach (var step in incomingStepsList)
            {
                if (incomingPublicIds.Contains(step.PublicId))
                {
                    throw new ValidationException(new Dictionary<string, string[]>
                    {
                        { "Steps", new[] { $"Duplicate Step PublicId '{step.PublicId}' found in payload." } }
                    });
                }
                incomingPublicIds.Add(step.PublicId);
            }

            // 3. Soft-delete active steps in the DB that are no longer present in the incoming payload
            foreach (var existing in existingSteps.Values)
            {
                if (!incomingPublicIds.Contains(existing.PublicId))
                {
                    await connection.ExecuteAsync(new CommandDefinition(SoftDeleteStepSql, new
                    {
                        id = existing.Id,
                        modifiedBy = QueryContext.UserId
                    }, trans, cancellationToken: ct));
                }
            }

            // 4. Update or Insert remaining steps (without parent references first)
            var guidToIdMap = new Dictionary<Guid, long>();
            foreach (var step in incomingStepsList)
            {
                step.PipelineId = pipelineId;
                if (existingSteps.TryGetValue(step.PublicId, out var existing))
                {
                    step.Id = existing.Id;
                    
                    // Update active step (setting IsDeleted = 0, clearing deletion metadata)
                    var updateSql = """
                        UPDATE meta.PipelineStep
                        SET ParentStepId = @parentStepId,
                            ParentBranch = @parentBranch,
                            RefId = @refId,
                            Label = @label,
                            Notes = @notes,
                            IsValidated = @isValidated,
                            LastTriggeredOn = @lastTriggeredOn,
                            DisplayOrder = @displayOrder,
                            Type = @type,
                            Subtype = @subtype,
                            ConfigJson = @configJson,
                            IsDeleted = 0,
                            ModifiedOn = SYSUTCDATETIME(),
                            ModifiedBy = @modifiedBy,
                            DeletedOn = NULL,
                            DeletedBy = NULL
                        WHERE Id = @id
                        """;

                    await connection.ExecuteAsync(new CommandDefinition(updateSql, new
                    {
                        id = step.Id,
                        parentStepId = (long?)null,
                        parentBranch = step.ParentBranch,
                        refId = step.RefId,
                        label = step.Label,
                        notes = step.Notes,
                        isValidated = step.IsValidated,
                        lastTriggeredOn = step.LastTriggeredOn,
                        displayOrder = step.DisplayOrder,
                        type = step.Type,
                        subtype = step.Subtype,
                        configJson = step.ConfigJson,
                        modifiedBy = QueryContext.UserId
                    }, trans, cancellationToken: ct));
                    guidToIdMap[step.PublicId] = step.Id;
                }
                else
                {
                    // Check if there is a soft-deleted record with this PublicId to reactivate
                    var softDeleted = await connection.QueryFirstOrDefaultAsync<PipelineStep>(new CommandDefinition(
                        $"SELECT TOP 1 {StepColumns} FROM meta.PipelineStep WHERE PipelineId = @pipelineId AND PublicId = @publicId AND IsDeleted = 1 ORDER BY ModifiedOn DESC, CreatedOn DESC",
                        new { pipelineId, publicId = step.PublicId }, trans, cancellationToken: ct));

                    if (softDeleted != null)
                    {
                        step.Id = softDeleted.Id;

                        // Update and reactivate step (setting IsDeleted = 0, clearing deletion metadata)
                        var updateSql = """
                            UPDATE meta.PipelineStep
                            SET ParentStepId = @parentStepId,
                                ParentBranch = @parentBranch,
                                RefId = @refId,
                                Label = @label,
                                Notes = @notes,
                                IsValidated = @isValidated,
                                LastTriggeredOn = @lastTriggeredOn,
                                DisplayOrder = @displayOrder,
                                Type = @type,
                                Subtype = @subtype,
                                ConfigJson = @configJson,
                                IsDeleted = 0,
                                ModifiedOn = SYSUTCDATETIME(),
                                ModifiedBy = @modifiedBy,
                                DeletedOn = NULL,
                                DeletedBy = NULL
                            WHERE Id = @id
                            """;

                        await connection.ExecuteAsync(new CommandDefinition(updateSql, new
                        {
                            id = step.Id,
                            parentStepId = (long?)null,
                            parentBranch = step.ParentBranch,
                            refId = step.RefId,
                            label = step.Label,
                            notes = step.Notes,
                            isValidated = step.IsValidated,
                            lastTriggeredOn = step.LastTriggeredOn,
                            displayOrder = step.DisplayOrder,
                            type = step.Type,
                            subtype = step.Subtype,
                            configJson = step.ConfigJson,
                            modifiedBy = QueryContext.UserId
                        }, trans, cancellationToken: ct));
                        guidToIdMap[step.PublicId] = step.Id;
                    }
                    else
                    {
                        // Insert new step (set parent pointer to null temporarily)
                        var inserted = await connection.QuerySingleAsync<(Guid PublicId, long Id)>(new CommandDefinition(InsertStepSql, new
                        {
                            publicId = step.PublicId,
                            pipelineId = step.PipelineId,
                            parentStepId = (long?)null,
                            parentBranch = step.ParentBranch,
                            refId = step.RefId,
                            label = step.Label,
                            notes = step.Notes,
                            isValidated = step.IsValidated,
                            lastTriggeredOn = step.LastTriggeredOn,
                            displayOrder = step.DisplayOrder,
                            type = step.Type,
                            subtype = step.Subtype,
                            configJson = step.ConfigJson,
                            createdBy = QueryContext.UserId
                        }, trans, cancellationToken: ct));
                        
                        step.Id = inserted.Id;
                        guidToIdMap[step.PublicId] = step.Id;
                    }
                }
            }

            // 5. Second pass: Link parent relations using ParentPublicId
            foreach (var step in incomingStepsList)
            {
                if (step.ParentPublicId.HasValue && guidToIdMap.TryGetValue(step.ParentPublicId.Value, out var parentId))
                {
                    step.ParentStepId = parentId;
                    await connection.ExecuteAsync(new CommandDefinition(
                        "UPDATE meta.PipelineStep SET ParentStepId = @parentStepId, ParentBranch = @parentBranch WHERE Id = @id",
                        new { id = step.Id, parentStepId = parentId, parentBranch = step.ParentBranch },
                        trans,
                        cancellationToken: ct));
                }
            }
        }

        if (transaction is not null)
        {
            await DoSaveAsync(transaction.Connection!, transaction);
            await SyncTriggerSubscriptionsAsync(pipelineId, transaction, ct);
            return;
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        await using var localTx = await connection.BeginTransactionAsync(ct);
        try
        {
            await DoSaveAsync(connection, localTx);
            await SyncTriggerSubscriptionsAsync(pipelineId, localTx, ct);
            await localTx.CommitAsync(ct);
        }
        catch
        {
            await localTx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<PipelineConnection?> GetConnectionByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<PipelineConnection>(
            new CommandDefinition(GetConnectionByPublicIdSql, new { publicId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PipelineConnection>> GetConnectionsByPipelineIdAsync(long pipelineId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<PipelineConnection>(
            new CommandDefinition(GetConnectionsByPipelineIdSql, new { pipelineId }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<IReadOnlyList<PipelineConnection>> ListConnectionsByCreatorAsync(long userId, string type, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<PipelineConnection>(new CommandDefinition(
            """
            SELECT c.Id, c.PublicId, c.PipelineId, c.Name, c.Type, c.CredentialsJson, c.IsDeleted, c.CreatedOn, c.CreatedBy, c.ModifiedOn, c.ModifiedBy, c.DeletedOn, c.DeletedBy, c.RowVersion
            FROM meta.PipelineConnection c JOIN meta.Pipeline p ON p.Id = c.PipelineId
            WHERE c.CreatedBy = @userId AND c.Type = @type AND c.IsDeleted = 0 AND p.IsDeleted = 0
            ORDER BY c.Id DESC
            """, new { userId, type }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<(Guid PublicId, long Id)> CreateConnectionAsync(PipelineConnection conn, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var parameters = new
        {
            pipelineId = conn.PipelineId,
            name = conn.Name,
            type = conn.Type,
            credentialsJson = conn.CredentialsJson,
            createdBy = QueryContext.UserId
        };

        if (transaction is not null)
        {
            return await transaction.Connection!.QuerySingleAsync<(Guid PublicId, long Id)>(
                new CommandDefinition(InsertConnectionSql, parameters, transaction, cancellationToken: ct));
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleAsync<(Guid PublicId, long Id)>(
            new CommandDefinition(InsertConnectionSql, parameters, cancellationToken: ct));
    }

    public async Task<int> UpdateConnectionAsync(PipelineConnection conn, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var parameters = new
        {
            id = conn.Id,
            name = conn.Name,
            type = conn.Type,
            credentialsJson = conn.CredentialsJson,
            modifiedBy = QueryContext.UserId
        };

        if (transaction is not null)
        {
            return await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(UpdateConnectionSql, parameters, transaction, cancellationToken: ct));
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteAsync(
            new CommandDefinition(UpdateConnectionSql, parameters, cancellationToken: ct));
    }

    public async Task DeleteConnectionAsync(Guid publicId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(SoftDeleteConnectionSql, new { publicId, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
        if (affected == 0)
            throw new NotFoundException("PowerFlowConnection", publicId, "DynaFlow connection");
    }

    public async Task<(Guid PublicId, long Id)> CreateRunAsync(PipelineRun run, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleAsync<(Guid PublicId, long Id)>(
            new CommandDefinition(InsertRunSql, new
            {
                pipelineId = run.PipelineId,
                status = run.Status,
                triggerType = run.TriggerType,
                triggeredBy = run.TriggeredBy != 0 ? run.TriggeredBy : QueryContext.UserId,
                errorMessage = run.ErrorMessage,
                messageId = run.MessageId,
                attemptCount = run.AttemptCount,
                heartbeatOn = run.HeartbeatOn,
                lockedBy = run.LockedBy,
                lockedUntil = run.LockedUntil
            }, cancellationToken: ct));
    }

    public async Task UpdateRunAsync(PipelineRun run, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(UpdateRunSql, new
            {
                id = run.Id,
                status = run.Status,
                errorMessage = run.ErrorMessage,
                lockedBy = run.LockedBy,
                lockedUntil = run.LockedUntil,
                lastError = run.LastError,
                attemptCount = run.AttemptCount
            }, cancellationToken: ct));
    }

    public async Task<PipelineRun?> GetRunByMessageIdAsync(Guid messageId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = "SELECT * FROM audit.PipelineRun WHERE MessageId = @messageId";
        return await connection.QuerySingleOrDefaultAsync<PipelineRun>(
            new CommandDefinition(sql, new { messageId }, cancellationToken: ct));
    }

    public async Task<long> CreateRunAttemptAsync(PipelineRunAttempt attempt, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            INSERT INTO audit.PipelineRunAttempt (PipelineRunId, AttemptNumber, Status, StartedOn)
            OUTPUT inserted.Id
            VALUES (@PipelineRunId, @AttemptNumber, @Status, SYSUTCDATETIME())
            """;
        return await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(sql, attempt, cancellationToken: ct));
    }

    public async Task UpdateRunAttemptAsync(PipelineRunAttempt attempt, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            UPDATE audit.PipelineRunAttempt
            SET Status = @Status,
                CompletedOn = SYSUTCDATETIME(),
                LastError = @LastError
            WHERE Id = @Id
            """;
        await connection.ExecuteAsync(
            new CommandDefinition(sql, attempt, cancellationToken: ct));
    }

    public async Task<bool> ReclaimStaleRunAsync(Guid messageId, string workerId, CancellationToken ct = default, int maxAttempts = 5)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            UPDATE audit.PipelineRun
            SET LockedBy = @workerId,
                LockedUntil = DATEADD(second, 45, SYSUTCDATETIME()),
                HeartbeatOn = SYSUTCDATETIME(),
                AttemptCount = AttemptCount + 1
            OUTPUT inserted.Id
            WHERE MessageId = @messageId
              AND Status = 'Running'
              AND LockedUntil <= SYSUTCDATETIME()
              AND AttemptCount < @maxAttempts;
            """;
        var id = await connection.ExecuteScalarAsync<long?>(
            new CommandDefinition(sql, new { messageId, workerId, maxAttempts }, cancellationToken: ct));
        return id.HasValue;
    }

    public async Task<bool> ClaimFailedRunRetryAsync(Guid messageId, string workerId, CancellationToken ct = default, int maxAttempts = 5)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            UPDATE audit.PipelineRun
            SET LockedBy = @workerId,
                LockedUntil = DATEADD(second, 45, SYSUTCDATETIME()),
                HeartbeatOn = SYSUTCDATETIME(),
                Status = 'Running',
                AttemptCount = AttemptCount + 1
            OUTPUT inserted.Id
            WHERE MessageId = @messageId
              AND Status = 'Failed'
              AND AttemptCount < @maxAttempts;
            """;
        var id = await connection.ExecuteScalarAsync<long?>(
            new CommandDefinition(sql, new { messageId, workerId, maxAttempts }, cancellationToken: ct));
        return id.HasValue;
    }

    public async Task<bool> ClaimWaitingRunAsync(Guid messageId, string workerId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            UPDATE audit.PipelineRun
            SET LockedBy = @workerId,
                LockedUntil = DATEADD(second, 45, SYSUTCDATETIME()),
                HeartbeatOn = SYSUTCDATETIME(),
                Status = 'Running',
                ErrorMessage = NULL
            OUTPUT inserted.Id
            WHERE MessageId = @messageId
              AND Status = 'Waiting';
            """;
        var id = await connection.ExecuteScalarAsync<long?>(
            new CommandDefinition(sql, new { messageId, workerId }, cancellationToken: ct));
        return id.HasValue;
    }

    public async Task<bool> ExtendRunLeaseAsync(Guid messageId, string workerId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            UPDATE audit.PipelineRun
            SET HeartbeatOn = SYSUTCDATETIME(),
                LockedUntil = DATEADD(second, 45, SYSUTCDATETIME())
            WHERE MessageId = @messageId
              AND LockedBy = @workerId
              AND Status = 'Running';
            """;
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(sql, new { messageId, workerId }, cancellationToken: ct));
        return affected == 1;
    }

    public async Task<long> CreateStepRunAsync(PipelineStepRun stepRun, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await DetectStepHistorySchemaAsync(connection, ct);
        var insertSql = _hasStepSnapshotColumns == true
            ? InsertStepRunSql
            : _hasEnhancedStepHistoryColumns == true
                ? InsertStepRunEnhancedSql
                : InsertStepRunLegacySql;
        return await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(insertSql, new
            {
                pipelineRunId = stepRun.PipelineRunId,
                stepId = stepRun.StepId,
                status = stepRun.Status,
                inputContext = stepRun.InputContext,
                outputContext = stepRun.OutputContext,
                logMessage = stepRun.LogMessage,
                pipelineRunAttemptId = stepRun.PipelineRunAttemptId,
                executionPath = stepRun.ExecutionPath,
                sequenceNumber = stepRun.SequenceNumber,
                transactionOutcome = stepRun.TransactionOutcome,
                errorType = stepRun.ErrorType,
                stepPublicIdSnapshot = stepRun.StepPublicIdSnapshot,
                stepRefIdSnapshot = stepRun.StepRefIdSnapshot,
                stepLabelSnapshot = stepRun.StepLabelSnapshot,
                stepTypeSnapshot = stepRun.StepTypeSnapshot,
                stepSubtypeSnapshot = stepRun.StepSubtypeSnapshot
            }, cancellationToken: ct));
    }

    public async Task UpdateStepRunAsync(PipelineStepRun stepRun, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await DetectStepHistorySchemaAsync(connection, ct);
        var updateSql = _hasEnhancedStepHistoryColumns == true ? UpdateStepRunSql : UpdateStepRunLegacySql;
        await connection.ExecuteAsync(
            new CommandDefinition(updateSql, new
            {
                id = stepRun.Id,
                status = stepRun.Status,
                inputContext = stepRun.InputContext,
                outputContext = stepRun.OutputContext,
                logMessage = stepRun.LogMessage,
                executionPath = stepRun.ExecutionPath,
                sequenceNumber = stepRun.SequenceNumber,
                transactionOutcome = stepRun.TransactionOutcome,
                errorType = stepRun.ErrorType
            }, cancellationToken: ct));
    }

    public async Task CreateCompletedStepRunsAsync(IReadOnlyList<PipelineStepRun> stepRuns, CancellationToken ct = default)
    {
        if (stepRuns.Count == 0) return;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await DetectStepHistorySchemaAsync(connection, ct);
        var snapshots = _hasStepSnapshotColumns == true;
        var enhanced = snapshots || _hasEnhancedStepHistoryColumns == true;
        var columns = "PipelineRunId, StepId, Status, StartedOn, CompletedOn, InputContext, OutputContext, LogMessage"
            + (enhanced ? ", PipelineRunAttemptId, ExecutionPath, SequenceNumber, TransactionOutcome, ErrorType" : "")
            + (snapshots ? ", StepPublicIdSnapshot, StepRefIdSnapshot, StepLabelSnapshot, StepTypeSnapshot, StepSubtypeSnapshot" : "");
        var perRow = 8 + (enhanced ? 5 : 0) + (snapshots ? 5 : 0);
        foreach (var chunk in stepRuns.Chunk(Math.Max(1, 2000 / perRow)))
        {
            var parameters = new BulkParameters();
            var tuples = new List<string>(chunk.Length);
            for (var i = 0; i < chunk.Length; i++)
            {
                var run = chunk[i];
                var names = new List<string>(perRow);
                void Add(string name, object? value) { parameters.Add($"{name}{i}", value); names.Add($"@{name}{i}"); }
                Add("pipelineRunId", run.PipelineRunId); Add("stepId", run.StepId); Add("status", run.Status);
                Add("startedOn", run.StartedOn); Add("completedOn", run.CompletedOn ?? DateTime.UtcNow);
                Add("inputContext", run.InputContext); Add("outputContext", run.OutputContext); Add("logMessage", run.LogMessage);
                if (enhanced)
                {
                    Add("pipelineRunAttemptId", run.PipelineRunAttemptId); Add("executionPath", run.ExecutionPath);
                    Add("sequenceNumber", run.SequenceNumber); Add("transactionOutcome", run.TransactionOutcome); Add("errorType", run.ErrorType);
                }
                if (snapshots)
                {
                    Add("stepPublicIdSnapshot", run.StepPublicIdSnapshot); Add("stepRefIdSnapshot", run.StepRefIdSnapshot);
                    Add("stepLabelSnapshot", run.StepLabelSnapshot); Add("stepTypeSnapshot", run.StepTypeSnapshot);
                    Add("stepSubtypeSnapshot", run.StepSubtypeSnapshot);
                }
                tuples.Add("(" + string.Join(", ", names) + ")");
            }
            await connection.ExecuteAsync(new CommandDefinition(
                $"INSERT INTO audit.PipelineStepRun ({columns}) VALUES {string.Join(", ", tuples)}", parameters, cancellationToken: ct));
        }
    }

    public Task<IReadOnlyList<PipelineStepRun>> GetStepRunsByRunIdAsync(long runId, CancellationToken ct = default)
    {
        return GetStepRunsByRunIdAsync(runId, 1, 2000, ct);
    }

    public async Task<IReadOnlyList<PipelineStepRun>> GetStepRunsByRunIdAsync(long runId, int page, int pageSize, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await DetectStepHistorySchemaAsync(connection, ct);
        var enhancedColumns = _hasEnhancedStepHistoryColumns == true
            ? "PipelineRunAttemptId, ExecutionPath, SequenceNumber, TransactionOutcome, ErrorType"
            : "CAST(NULL AS BIGINT) AS PipelineRunAttemptId, CAST(NULL AS NVARCHAR(1000)) AS ExecutionPath, 0 AS SequenceNumber, 'Legacy' AS TransactionOutcome, CAST(NULL AS NVARCHAR(300)) AS ErrorType";
        var snapshotColumns = _hasStepSnapshotColumns == true
            ? "StepPublicIdSnapshot, StepRefIdSnapshot, StepLabelSnapshot, StepTypeSnapshot, StepSubtypeSnapshot"
            : "CAST(NULL AS UNIQUEIDENTIFIER) AS StepPublicIdSnapshot, CAST(NULL AS NVARCHAR(100)) AS StepRefIdSnapshot, CAST(NULL AS NVARCHAR(500)) AS StepLabelSnapshot, CAST(NULL AS NVARCHAR(100)) AS StepTypeSnapshot, CAST(NULL AS NVARCHAR(100)) AS StepSubtypeSnapshot";
        var sql = $"""
            SELECT Id, PipelineRunId, StepId, Status, StartedOn, CompletedOn, InputContext, OutputContext, LogMessage,
                   {enhancedColumns}, {snapshotColumns}
            FROM audit.PipelineStepRun
            WHERE PipelineRunId = @runId
            ORDER BY StartedOn ASC, Id ASC
            OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY
            """;
        var offset = (page - 1) * pageSize;
        var results = await connection.QueryAsync<PipelineStepRun>(
            new CommandDefinition(sql, new { runId, offset, pageSize }, cancellationToken: ct));
        return results.AsList();
    }

    private async Task DetectStepHistorySchemaAsync(IDbConnection connection, CancellationToken ct)
    {
        if (_hasEnhancedStepHistoryColumns.HasValue && _hasStepSnapshotColumns.HasValue) return;

        const string sql = """
            SELECT
                CAST(CASE WHEN COL_LENGTH('audit.PipelineStepRun', 'ExecutionPath') IS NOT NULL
                                AND COL_LENGTH('audit.PipelineStepRun', 'TransactionOutcome') IS NOT NULL
                          THEN 1 ELSE 0 END AS bit) AS HasEnhanced,
                CAST(CASE WHEN COL_LENGTH('audit.PipelineStepRun', 'StepPublicIdSnapshot') IS NOT NULL
                          THEN 1 ELSE 0 END AS bit) AS HasSnapshots
            """;
        var schema = await connection.QuerySingleAsync<(bool HasEnhanced, bool HasSnapshots)>(
            new CommandDefinition(sql, cancellationToken: ct));
        _hasEnhancedStepHistoryColumns = schema.HasEnhanced;
        _hasStepSnapshotColumns = schema.HasSnapshots;
    }

    public async Task<int> CountStepRunsByRunIdAsync(long runId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = "SELECT COUNT(*) FROM audit.PipelineStepRun WHERE PipelineRunId = @runId";
        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(sql, new { runId }, cancellationToken: ct));
    }

    public async Task<PipelineStatistics> GetStatisticsAsync(long pipelineId, DateTime asOfUtc, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await DetectStepHistorySchemaAsync(connection, ct);
        var type = _hasStepSnapshotColumns == true ? "COALESCE(NULLIF(sr.StepTypeSnapshot, ''), s.Type)" : "s.Type";
        var subtype = _hasStepSnapshotColumns == true ? "COALESCE(NULLIF(sr.StepSubtypeSnapshot, ''), s.Subtype)" : "s.Subtype";
        var sql = $$"""
            SELECT (SELECT MAX(StartedOn) FROM audit.PipelineRun WHERE PipelineId = @pipelineId AND StartedOn <= @asOfUtc) AS LastTriggeredOn,
                   COUNT_BIG(*) AS TotalStepRuns,
                   COALESCE(SUM(CONVERT(bigint, CASE WHEN sr.Status = 'Success'
                     AND {{subtype}} IN ('send-email', 'send-email-outlook')
                     THEN 1 ELSE 0 END)), 0) AS BillableStepRuns,
                   @asOfUtc AS UpdatedOn
            FROM audit.PipelineStepRun sr
            JOIN audit.PipelineRun r ON r.Id = sr.PipelineRunId
            LEFT JOIN meta.PipelineStep s ON s.Id = sr.StepId
            WHERE r.PipelineId = @pipelineId
              AND sr.StartedOn >= @fromUtc AND sr.StartedOn <= @asOfUtc
              AND sr.Status IN ('Success', 'Failed')
              AND {{type}} NOT IN ('condition', 'loop')
              AND {{subtype}} NOT IN ('stop', 'handle-errors')
            ;
            SELECT JSON_VALUE(CASE WHEN ISJSON(sr.InputContext) = 1 THEN sr.InputContext ELSE '{}' END, '$.RequestMode') AS RequestMode,
                   JSON_VALUE(CASE WHEN ISJSON(sr.InputContext) = 1 THEN sr.InputContext ELSE '{}' END, '$.Url') AS Url,
                   COUNT_BIG(*) AS Runs
            FROM audit.PipelineStepRun sr
            JOIN audit.PipelineRun r ON r.Id = sr.PipelineRunId
            LEFT JOIN meta.PipelineStep s ON s.Id = sr.StepId
            WHERE r.PipelineId = @pipelineId AND sr.StartedOn >= @fromUtc AND sr.StartedOn <= @asOfUtc
              AND sr.Status = 'Success' AND {{subtype}} = 'make-request'
            GROUP BY JSON_VALUE(CASE WHEN ISJSON(sr.InputContext) = 1 THEN sr.InputContext ELSE '{}' END, '$.RequestMode'),
                     JSON_VALUE(CASE WHEN ISJSON(sr.InputContext) = 1 THEN sr.InputContext ELSE '{}' END, '$.Url')
            """;
        using var results = await connection.QueryMultipleAsync(new CommandDefinition(
            sql, new { pipelineId, asOfUtc, fromUtc = asOfUtc.AddDays(-30) }, cancellationToken: ct));
        var statistics = await results.ReadSingleAsync<PipelineStatistics>();
        var requests = await results.ReadAsync<StatisticsRequestGroup>();
        foreach (var request in requests)
        {
            // Use the recorded, resolved destination, never today's editable config.
            var config = System.Text.Json.JsonSerializer.Serialize(new { requestMode = request.RequestMode, url = request.Url });
            if (PowerBase.Application.Pipelines.PipelineStepUsage.IsBillable(new PipelineStep { Subtype = "make-request", ConfigJson = config }))
                statistics.BillableStepRuns += request.Runs;
        }
        return statistics;
    }

    private sealed class StatisticsRequestGroup
    {
        public string? RequestMode { get; set; }
        public string? Url { get; set; }
        public long Runs { get; set; }
    }

    public async Task<PipelineRun?> GetRunByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = "SELECT * FROM audit.PipelineRun WHERE PublicId = @publicId";
        return await connection.QuerySingleOrDefaultAsync<PipelineRun>(
            new CommandDefinition(sql, new { publicId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PipelineRun>> GetRunsByPipelineIdAsync(long pipelineId, int page, int pageSize, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<PipelineRun>(
            new CommandDefinition(ListRunsSql, new { pipelineId, offset = (page - 1) * pageSize, pageSize }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<int> CountRunsByPipelineIdAsync(long pipelineId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(CountRunsSql, new { pipelineId }, cancellationToken: ct));
    }

    private class PipelineRunWithPipelineRow : PipelineRun
    {
        public string PipelineName { get; set; } = string.Empty;
        public Guid PipelinePublicId { get; set; }
    }

    public async Task<IReadOnlyList<(PipelineRun Run, string PipelineName, Guid PipelinePublicId)>> GetRunsByAppIdAsync(
        long appId, long? pipelineId, DateTime? fromDate, DateTime? toDate, int page, int pageSize, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<PipelineRunWithPipelineRow>(
            new CommandDefinition(ListRunsByAppSql, new { appId, pipelineId, fromDate, toDate, offset = (page - 1) * pageSize, pageSize }, cancellationToken: ct));
        return rows.Select(r => ((PipelineRun)r, r.PipelineName, r.PipelinePublicId)).ToList();
    }

    public async Task<int> CountRunsByAppIdAsync(long appId, long? pipelineId, DateTime? fromDate, DateTime? toDate, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(CountRunsByAppSql, new { appId, pipelineId, fromDate, toDate }, cancellationToken: ct));
    }

    private const string TriggerRecordRefsSql = """
        SELECT sr.PipelineRunId AS RunId,
               CASE WHEN ISJSON(sr.InputContext) = 1 THEN JSON_VALUE(sr.InputContext, '$.TechnicalDetails.TablePublicId') END AS TablePublicId,
               CASE WHEN ISJSON(sr.InputContext) = 1 THEN JSON_VALUE(sr.InputContext, '$.TechnicalDetails.RecordPublicId') END AS RecordPublicId
        FROM audit.PipelineStepRun sr
        WHERE sr.Id IN (SELECT MIN(x.Id) FROM audit.PipelineStepRun x WHERE x.PipelineRunId IN @runIds GROUP BY x.PipelineRunId)
        """;

    private sealed class TriggerRecordRefRow
    {
        public long RunId { get; set; }
        public string? TablePublicId { get; set; }
        public string? RecordPublicId { get; set; }
    }

    public async Task<IReadOnlyDictionary<long, PipelineTriggerRecordRef>> GetTriggerRecordRefsByRunIdsAsync(IReadOnlyCollection<long> runIds, CancellationToken ct = default)
    {
        var result = new Dictionary<long, PipelineTriggerRecordRef>();
        if (runIds.Count == 0) return result;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = (await connection.QueryAsync<TriggerRecordRefRow>(
            new CommandDefinition(TriggerRecordRefsSql, new { runIds }, cancellationToken: ct))).AsList();

        var refs = new List<(long RunId, Guid TablePublicId, Guid RecordPublicId)>();
        foreach (var row in rows)
        {
            if (Guid.TryParse(row.TablePublicId, out var tablePublicId) && Guid.TryParse(row.RecordPublicId, out var recordPublicId))
                refs.Add((row.RunId, tablePublicId, recordPublicId));
        }

        foreach (var byTable in refs.GroupBy(r => r.TablePublicId))
        {
            var recordIds = new Dictionary<Guid, long>();
            try
            {
                var tableId = await connection.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
                    "SELECT Id FROM meta.AppTable WHERE PublicId = @publicId", new { publicId = byTable.Key }, cancellationToken: ct));
                if (tableId.HasValue)
                {
                    var publicIds = byTable.Select(r => r.RecordPublicId).Distinct().ToList();
                    // Deleted records are deliberately included: history of a "record deleted" run should still show its RID.
                    var found = await connection.QueryAsync<(Guid PublicId, long Id)>(new CommandDefinition(
                        $"SELECT PublicId, Id FROM {PowerBase.Domain.Constants.PhysicalNaming.FullTableName(tableId.Value)} WHERE PublicId IN @publicIds",
                        new { publicIds }, cancellationToken: ct));
                    foreach (var f in found) recordIds[f.PublicId] = f.Id;
                }
            }
            catch (Exception)
            {
                // Table dropped / not resolvable — still show the public id, just without a numeric RID.
            }

            foreach (var r in byTable)
                result[r.RunId] = new PipelineTriggerRecordRef(r.RecordPublicId, recordIds.TryGetValue(r.RecordPublicId, out var rid) ? rid : null);
        }

        return result;
    }

    private sealed class FieldReferenceStepRow
    {
        public Guid PipelinePublicId { get; set; }
        public string PipelineName { get; set; } = string.Empty;
        public string RefId { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string Subtype { get; set; } = string.Empty;
        public string? ConfigJson { get; set; }
        public bool IsMatch { get; set; }
    }

    /// <summary>The steps (label, pipeline) that really use field <paramref name="fid"/> of the given table. The SQL only narrows
    /// to pipelines whose text mentions fid_N; which table each mention belongs to is decided by <see cref="PipelineFieldReferenceMatcher"/>.</summary>
    private async Task<List<(Guid PipelinePublicId, string PipelineName, string StepLabel)>> FindFieldReferencesAsync(AppField field, Guid tablePublicId, CancellationToken ct)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = (await connection.QueryAsync<FieldReferenceStepRow>(
            new CommandDefinition(GetStepsOfPipelinesUsingTableSql, new { tableText = tablePublicId.ToString() }, cancellationToken: ct))).AsList();

        var references = new List<(Guid, string, string)>();
        foreach (var byPipeline in rows.GroupBy(r => r.PipelinePublicId))
        {
            var pipelineRows = byPipeline.ToList();
            var steps = pipelineRows.Select(r => new PipelineStepSnapshot(r.RefId, r.Label, r.Type, r.Subtype, r.ConfigJson)).ToList();
            for (var i = 0; i < pipelineRows.Count; i++)
            {
                if (pipelineRows[i].IsMatch && PipelineFieldReferenceMatcher.ReferencesField(steps[i], steps, field, tablePublicId))
                    references.Add((pipelineRows[i].PipelinePublicId, pipelineRows[i].PipelineName, pipelineRows[i].Label));
            }
        }
        return references;
    }

    private const string GetActivePipelinesByPublicIdsSql = $"""
        SELECT {PipelineColumns}
        FROM meta.Pipeline
        WHERE PublicId IN @ids AND IsActive = 1 AND IsDeleted = 0
        """;

    // Steps of every ACTIVE pipeline that has at least one step mentioning the table's id. A field of the table can only be
    // used by a pipeline that names the table somewhere (directly, or via a step/trigger the {{...}} token reads from).
    // A disabled (inactive) PowerFlow is left out on purpose: it does not run, so it must not block deleting a field or table
    // (flows imported from Quickbase arrive disabled). Re-enabling it is refused while a step is marked invalid - see
    // InvalidateStepsReferencingFieldAsync / InvalidateStepsUsingTableAsync, which the delete handlers call.
    private const string GetStepsOfPipelinesUsingTableSql = """
        SELECT p.PublicId AS PipelinePublicId, p.Name AS PipelineName, s.RefId, s.Label, s.Type, s.Subtype, s.ConfigJson,
               CAST(1 AS BIT) AS IsMatch
        FROM meta.PipelineStep s
        JOIN meta.Pipeline p ON s.PipelineId = p.Id
        WHERE p.IsDeleted = 0 AND p.IsActive = 1 AND s.IsDeleted = 0
          AND p.Id IN (
              SELECT m.PipelineId FROM meta.PipelineStep m
              WHERE m.IsDeleted = 0 AND m.ConfigJson LIKE '%' + @tableText + '%')
        """;

    public async Task<int> GetCrossAccountTriggerCountAsync(Guid tablePublicId, IReadOnlyCollection<int>? fids = null, CancellationToken ct = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("tableId", tablePublicId);
        parameters.Add("tenantId", QueryContext.TenantId);
        var fidFilter = string.Empty;
        if (fids is { Count: > 0 })
        {
            var parts = new List<string>();
            var index = 0;
            foreach (var fid in fids)
            {
                parameters.Add($"f{index}", $"%fid[_]{fid}%");
                parameters.Add($"q{index}", $"%{{{fid}.%");
                parts.Add($"CONCAT(TriggerFieldsJson, FiltersJson, FilterGroupsJson, AdvancedQuery) LIKE @f{index} OR AdvancedQuery LIKE @q{index}");
                index++;
            }
            fidFilter = $" AND ({string.Join(" OR ", parts)})";
        }
        var sql = $"""
            SELECT COUNT(*) FROM meta.PipelineTriggerSubscription
            WHERE TargetTablePublicId = @tableId AND OwnerTenantId <> @tenantId{fidFilter}
            """;
        await using var controlConn = _controlConnectionFactory.Create();
        await controlConn.OpenAsync(ct);
        return await controlConn.ExecuteScalarAsync<int>(new CommandDefinition(sql, parameters, cancellationToken: ct));
    }

    /// <summary>Steps of ACTIVE PowerFlows (any kind: trigger, search, create/update, copy records…) whose configuration names the table at all.
    /// A disabled PowerFlow does not run, so it is not counted.</summary>
    public async Task<IReadOnlyList<(string PipelineName, string StepLabel)>> GetActivePipelineStepsUsingTableAsync(Guid tablePublicId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT p.Name AS PipelineName, s.Label AS StepLabel
            FROM meta.PipelineStep s
            JOIN meta.Pipeline p ON s.PipelineId = p.Id
            WHERE p.IsDeleted = 0 AND p.IsActive = 1 AND s.IsDeleted = 0
              AND s.ConfigJson LIKE '%' + @tableText + '%'
            ORDER BY p.Name, s.DisplayOrder
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = await connection.QueryAsync<(string PipelineName, string StepLabel)>(
            new CommandDefinition(sql, new { tableText = tablePublicId.ToString() }, cancellationToken: ct));
        return rows.AsList();
    }

    /// <summary>Marks every step whose configuration names the table as not validated, so a disabled PowerFlow that used a deleted table cannot
    /// be switched on again until its steps are fixed (enabling is refused while a step is not validated).</summary>
    public async Task InvalidateStepsUsingTableAsync(Guid tablePublicId, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE meta.PipelineStep
            SET IsValidated = 0,
                ModifiedOn = SYSUTCDATETIME()
            WHERE IsDeleted = 0
              AND ConfigJson LIKE '%' + @tableText + '%'
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, new { tableText = tablePublicId.ToString() }, cancellationToken: ct));
    }

    /// <summary>One query for all of a table's fields (used by table delete): which of <paramref name="fids"/> each PowerFlow step uses.</summary>
    public async Task<IReadOnlyList<(int Fid, string PipelineName, string StepLabel)>> GetActivePipelineReferencesForTableFieldsAsync(
        IReadOnlyCollection<AppField> fields, Guid tablePublicId, CancellationToken ct = default)
    {
        if (fields.Count == 0) return Array.Empty<(int, string, string)>();

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var rows = (await connection.QueryAsync<FieldReferenceStepRow>(
            new CommandDefinition(GetStepsOfPipelinesUsingTableSql, new { tableText = tablePublicId.ToString() }, cancellationToken: ct))).AsList();

        var references = new List<(int, string, string)>();
        foreach (var byPipeline in rows.GroupBy(r => r.PipelinePublicId))
        {
            var pipelineRows = byPipeline.ToList();
            var steps = pipelineRows.Select(r => new PipelineStepSnapshot(r.RefId, r.Label, r.Type, r.Subtype, r.ConfigJson)).ToList();
            for (var i = 0; i < steps.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(steps[i].ConfigJson)) continue;
                foreach (var field in fields.Where(f => f.Fid.HasValue))
                    if (PipelineFieldReferenceMatcher.ReferencesField(steps[i], steps, field, tablePublicId))
                        references.Add((field.Fid!.Value, pipelineRows[i].PipelineName, pipelineRows[i].Label));
            }
        }
        return references;
    }

    public async Task<IReadOnlyList<(string PipelineName, string StepLabel)>> GetActivePipelineReferencesForFieldAsync(AppField field, Guid tablePublicId, CancellationToken ct = default)
    {
        var references = await FindFieldReferencesAsync(field, tablePublicId, ct);
        return references.Select(r => (r.PipelineName, r.StepLabel)).ToList();
    }

    public async Task<IReadOnlyList<Pipeline>> GetActivePipelinesReferencingFieldAsync(AppField field, Guid tablePublicId, CancellationToken ct = default)
    {
        var referencedIds = (await FindFieldReferencesAsync(field, tablePublicId, ct)).Select(r => r.PipelinePublicId).ToHashSet();
        if (referencedIds.Count == 0) return Array.Empty<Pipeline>();

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var results = await connection.QueryAsync<Pipeline>(
            new CommandDefinition(GetActivePipelinesByPublicIdsSql, new { ids = referencedIds.ToList() }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<IReadOnlyList<string>> GetPipelineNamesForUserAsync(long userId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var sql = "SELECT Name FROM meta.Pipeline WHERE CreatedBy = @userId AND IsDeleted = 0";
        var results = await connection.QueryAsync<string>(new CommandDefinition(sql, new { userId }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<bool> NameExistsForUserAsync(long userId, string name, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(NameExistsSql, new { userId, name }, cancellationToken: ct));
    }

    public async Task<byte[]> GetRowVersionAsync(long pipelineId, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var sql = "SELECT RowVersion FROM meta.Pipeline WHERE Id = @pipelineId AND IsDeleted = 0";
        if (transaction is not null)
        {
            return await transaction.Connection!.ExecuteScalarAsync<byte[]>(
                new CommandDefinition(sql, new { pipelineId }, transaction, cancellationToken: ct));
        }
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<byte[]>(
            new CommandDefinition(sql, new { pipelineId }, cancellationToken: ct));
    }

    public async Task InvalidateStepsReferencingFieldAsync(int fid, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        var sql = """
            UPDATE meta.PipelineStep
            SET IsValidated = 0,
                ModifiedOn = SYSUTCDATETIME()
            WHERE IsDeleted = 0
              AND ConfigJson LIKE '%fid[_]' + CAST(@fid AS VARCHAR(10)) + '%'
              AND ConfigJson NOT LIKE '%fid[_]' + CAST(@fid AS VARCHAR(10)) + '[0-9]%'
            """;
        var cmd = new CommandDefinition(sql, new { fid }, transaction, cancellationToken: ct);
        if (transaction is not null)
        {
            await transaction.Connection!.ExecuteAsync(cmd);
            return;
        }
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(cmd);
    }

    public async Task<PipelineStep?> GetStepByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            SELECT s.*
            FROM meta.PipelineStep s
            INNER JOIN meta.Pipeline p ON s.PipelineId = p.Id
            WHERE s.PublicId = @publicId AND s.IsDeleted = 0 AND p.IsDeleted = 0
            """;
        return await connection.QuerySingleOrDefaultAsync<PipelineStep>(
            new CommandDefinition(sql, new { publicId }, cancellationToken: ct));
    }

    public async Task<bool> UpdateStepLastTriggeredOnAsync(long stepId, DateTime? oldTime, DateTime newTime, byte[] rowVersion, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            UPDATE meta.PipelineStep
            SET LastTriggeredOn = @newTime, ModifiedOn = SYSUTCDATETIME()
            WHERE Id = @stepId AND (LastTriggeredOn = @oldTime OR (LastTriggeredOn IS NULL AND @oldTime IS NULL)) AND RowVersion = @rowVersion
            """;
        var parameters = new DynamicParameters();
        parameters.Add("stepId", stepId, DbType.Int64);
        parameters.Add("oldTime", oldTime, DbType.DateTime2);
        parameters.Add("newTime", newTime, DbType.DateTime2);
        parameters.Add("rowVersion", rowVersion, DbType.Binary, size: 8);

        var affected = await connection.ExecuteAsync(
            new CommandDefinition(sql, parameters, cancellationToken: ct));
        return affected > 0;
    }

    public async Task<bool> UpdateStepConfigJsonAsync(long stepId, string configJson, byte[] rowVersion, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            UPDATE meta.PipelineStep
            SET ConfigJson = @configJson, ModifiedOn = SYSUTCDATETIME()
            WHERE Id = @stepId AND RowVersion = @rowVersion
            """;
        var parameters = new DynamicParameters();
        parameters.Add("stepId", stepId, DbType.Int64);
        parameters.Add("configJson", configJson, DbType.String);
        parameters.Add("rowVersion", rowVersion, DbType.Binary, size: 8);

        var affected = await connection.ExecuteAsync(
            new CommandDefinition(sql, parameters, cancellationToken: ct));
        return affected > 0;
    }

    public async Task<IReadOnlyList<PipelineStep>> GetActiveScheduleStepsAsync(CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            SELECT s.*
            FROM meta.PipelineStep s
            INNER JOIN meta.Pipeline p ON s.PipelineId = p.Id
            WHERE s.Subtype = 'schedule' AND s.IsDeleted = 0 AND p.IsDeleted = 0 AND p.IsActive = 1
            """;
        var steps = await connection.QueryAsync<PipelineStep>(
            new CommandDefinition(sql, cancellationToken: ct));
        return steps.ToList();
    }

    public async Task<PipelineSchedule?> GetScheduleByPipelineIdAsync(long pipelineId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = "SELECT * FROM meta.PipelineSchedule WHERE PipelineId = @pipelineId AND IsDeleted = 0";
        return await connection.QuerySingleOrDefaultAsync<PipelineSchedule>(
            new CommandDefinition(sql, new { pipelineId }, cancellationToken: ct));
    }

    public async Task<PipelineSchedule?> GetScheduleByPublicIdAsync(Guid publicId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = "SELECT * FROM meta.PipelineSchedule WHERE PublicId = @publicId AND IsDeleted = 0";
        return await connection.QuerySingleOrDefaultAsync<PipelineSchedule>(
            new CommandDefinition(sql, new { publicId }, cancellationToken: ct));
    }

    public async Task<(Guid PublicId, long Id)> CreateScheduleAsync(PipelineSchedule schedule, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO meta.PipelineSchedule (PipelineId, ScheduleType, Interval, TimeOfDay, Weekdays, MonthDay, MonthOfYear, RelativeWeek, RelativeDay, TimeZone, CronExpression, NextRunOn, LastRunOn, IsDeleted, CreatedOn, CreatedBy)
            OUTPUT INSERTED.PublicId, INSERTED.Id
            VALUES (@pipelineId, @scheduleType, @interval, @timeOfDay, @weekdays, @monthDay, @monthOfYear, @relativeWeek, @relativeDay, @timeZone, @cronExpression, @nextRunOn, @lastRunOn, 0, SYSUTCDATETIME(), @createdBy)
            """;

        var parameters = new DynamicParameters();
        parameters.Add("pipelineId", schedule.PipelineId, DbType.Int64);
        parameters.Add("scheduleType", schedule.ScheduleType, DbType.String);
        parameters.Add("interval", schedule.Interval, DbType.Int32);
        parameters.Add("timeOfDay", schedule.TimeOfDay, DbType.Time);
        parameters.Add("weekdays", schedule.Weekdays, DbType.String);
        parameters.Add("monthDay", schedule.MonthDay, DbType.String);
        parameters.Add("monthOfYear", schedule.MonthOfYear, DbType.Int32);
        parameters.Add("relativeWeek", schedule.RelativeWeek, DbType.Int32);
        parameters.Add("relativeDay", schedule.RelativeDay, DbType.Int32);
        parameters.Add("timeZone", schedule.TimeZone, DbType.String);
        parameters.Add("cronExpression", schedule.CronExpression, DbType.String);
        parameters.Add("nextRunOn", schedule.NextRunOn, DbType.DateTime2);
        parameters.Add("lastRunOn", schedule.LastRunOn, DbType.DateTime2);
        parameters.Add("createdBy", QueryContext.UserId, DbType.Int64);

        if (transaction is not null)
        {
            return await transaction.Connection!.QuerySingleAsync<(Guid PublicId, long Id)>(
                new CommandDefinition(sql, parameters, transaction, cancellationToken: ct));
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleAsync<(Guid PublicId, long Id)>(
            new CommandDefinition(sql, parameters, cancellationToken: ct));
    }

    public async Task<int> UpdateScheduleAsync(PipelineSchedule schedule, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE meta.PipelineSchedule
            SET ScheduleType = @scheduleType,
                Interval = @interval,
                TimeOfDay = @timeOfDay,
                Weekdays = @weekdays,
                MonthDay = @monthDay,
                MonthOfYear = @monthOfYear,
                RelativeWeek = @relativeWeek,
                RelativeDay = @relativeDay,
                TimeZone = @timeZone,
                CronExpression = @cronExpression,
                NextRunOn = @nextRunOn,
                LastRunOn = @lastRunOn,
                ModifiedOn = SYSUTCDATETIME(),
                ModifiedBy = @modifiedBy
            WHERE Id = @id AND IsDeleted = 0
            """;

        var parameters = new DynamicParameters();
        parameters.Add("id", schedule.Id, DbType.Int64);
        parameters.Add("scheduleType", schedule.ScheduleType, DbType.String);
        parameters.Add("interval", schedule.Interval, DbType.Int32);
        parameters.Add("timeOfDay", schedule.TimeOfDay, DbType.Time);
        parameters.Add("weekdays", schedule.Weekdays, DbType.String);
        parameters.Add("monthDay", schedule.MonthDay, DbType.String);
        parameters.Add("monthOfYear", schedule.MonthOfYear, DbType.Int32);
        parameters.Add("relativeWeek", schedule.RelativeWeek, DbType.Int32);
        parameters.Add("relativeDay", schedule.RelativeDay, DbType.Int32);
        parameters.Add("timeZone", schedule.TimeZone, DbType.String);
        parameters.Add("cronExpression", schedule.CronExpression, DbType.String);
        parameters.Add("nextRunOn", schedule.NextRunOn, DbType.DateTime2);
        parameters.Add("lastRunOn", schedule.LastRunOn, DbType.DateTime2);
        parameters.Add("modifiedBy", QueryContext.UserId, DbType.Int64);

        if (transaction is not null)
        {
            return await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(sql, parameters, transaction, cancellationToken: ct));
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteAsync(
            new CommandDefinition(sql, parameters, cancellationToken: ct));
    }

    public async Task DeleteScheduleAsync(Guid publicId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            UPDATE meta.PipelineSchedule
            SET IsDeleted = 1,
                ModifiedOn = SYSUTCDATETIME(),
                ModifiedBy = @modifiedBy
            WHERE PublicId = @publicId AND IsDeleted = 0
            """;
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(sql, new { publicId, modifiedBy = QueryContext.UserId }, cancellationToken: ct));
        if (affected == 0)
            throw new NotFoundException("PowerFlowSchedule", publicId, "DynaFlow schedule");
    }

    public async Task<IReadOnlyList<PipelineSchedule>> GetActivePipelineSchedulesAsync(CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            SELECT s.*
            FROM meta.PipelineSchedule s
            INNER JOIN meta.Pipeline p ON s.PipelineId = p.Id
            WHERE s.IsDeleted = 0 AND p.IsActive = 1 AND p.IsDeleted = 0
            """;
        var schedules = await connection.QueryAsync<PipelineSchedule>(
            new CommandDefinition(sql, cancellationToken: ct));
        return schedules.ToList();
    }

    public async Task<bool> UpdateScheduleLastAndNextRunOnAsync(long scheduleId, DateTime? oldLastRun, DateTime newLastRun, DateTime? newNextRun, byte[] rowVersion, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            UPDATE meta.PipelineSchedule
            SET LastRunOn = @newLastRun,
                NextRunOn = @newNextRun,
                ModifiedOn = SYSUTCDATETIME()
            WHERE Id = @scheduleId 
              AND (LastRunOn = @oldLastRun OR (LastRunOn IS NULL AND @oldLastRun IS NULL))
              AND RowVersion = @rowVersion
            """;
        var parameters = new DynamicParameters();
        parameters.Add("scheduleId", scheduleId, DbType.Int64);
        parameters.Add("oldLastRun", oldLastRun, DbType.DateTime2);
        parameters.Add("newLastRun", newLastRun, DbType.DateTime2);
        parameters.Add("newNextRun", newNextRun, DbType.DateTime2);
        parameters.Add("rowVersion", rowVersion, DbType.Binary, size: 8);

        var affected = await connection.ExecuteAsync(
            new CommandDefinition(sql, parameters, cancellationToken: ct));
        return affected > 0;
    }

    public async Task<long> CreateOutboxItemAsync(PipelineOutboxItem item, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO meta.PipelineOutbox (
                PipelineId, TriggerEvent, TriggerPayloadJson, TriggeredBy, TriggerTablePublicId,
                CorrelationId, Depth, PipelineChain, MessageId, BatchId, PayloadVersion, CreatedOn, Published
            )
            OUTPUT inserted.Id
            VALUES (
                @PipelineId, @TriggerEvent, @TriggerPayloadJson, @TriggeredBy, @TriggerTablePublicId,
                @CorrelationId, @Depth, @PipelineChain, @MessageId, @BatchId, @PayloadVersion, SYSUTCDATETIME(), 0
            )
            """;

        if (transaction is not null)
        {
            return await transaction.Connection!.ExecuteScalarAsync<long>(
                new CommandDefinition(sql, item, transaction, cancellationToken: ct));
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(sql, item, cancellationToken: ct));
    }

    public async Task CreateOutboxItemsAsync(IReadOnlyList<PipelineOutboxItem> items, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        if (items.Count == 0) return;
        // 12 parameters per row; SQL Server allows 2,100 per statement.
        const int rowsPerStatement = 150;
        IDbConnection? own = null;
        try
        {
            var connection = transaction?.Connection ?? (own = await ConnectionFactory.CreateAsync(ct));
            foreach (var chunk in items.Chunk(rowsPerStatement))
            {
                var parameters = new DynamicParameters();
                var tuples = new string[chunk.Length];
                for (var i = 0; i < chunk.Length; i++)
                {
                    var item = chunk[i];
                    tuples[i] = $"(@p{i}, @e{i}, @j{i}, @u{i}, @t{i}, @c{i}, @d{i}, @h{i}, @m{i}, @b{i}, @v{i}, SYSUTCDATETIME(), 0)";
                    parameters.Add("p" + i, item.PipelineId);
                    parameters.Add("e" + i, item.TriggerEvent);
                    parameters.Add("j" + i, item.TriggerPayloadJson);
                    parameters.Add("u" + i, item.TriggeredBy);
                    parameters.Add("t" + i, item.TriggerTablePublicId);
                    parameters.Add("c" + i, item.CorrelationId);
                    parameters.Add("d" + i, item.Depth);
                    parameters.Add("h" + i, item.PipelineChain);
                    parameters.Add("m" + i, item.MessageId);
                    parameters.Add("b" + i, item.BatchId);
                    parameters.Add("v" + i, item.PayloadVersion);
                }
                var sql = """
                    INSERT INTO meta.PipelineOutbox (
                        PipelineId, TriggerEvent, TriggerPayloadJson, TriggeredBy, TriggerTablePublicId,
                        CorrelationId, Depth, PipelineChain, MessageId, BatchId, PayloadVersion, CreatedOn, Published
                    ) VALUES
                    """ + string.Join(",", tuples);
                await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct));
            }
        }
        finally { own?.Dispose(); }
    }

    public async Task<IReadOnlyList<PipelineOutboxItem>> ClaimOutboxItemsAsync(
        string workerId, CancellationToken ct = default, int batchSize = 50)
    {
        const string sql = """
            UPDATE meta.PipelineOutbox
            SET LockedBy = @workerId, LockedUntil = DATEADD(minute, 2, SYSUTCDATETIME())
            OUTPUT inserted.*
            WHERE Id IN (
                SELECT TOP (@batchSize) Id
                FROM meta.PipelineOutbox WITH (UPDLOCK, READPAST)
                WHERE Published = 0 
                  AND (LockedUntil IS NULL OR LockedUntil <= SYSUTCDATETIME()) 
                  AND (NextAttemptOn IS NULL OR NextAttemptOn <= SYSUTCDATETIME())
                  AND AttemptCount < 5
                ORDER BY Id ASC
            );
            """;

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var items = await connection.QueryAsync<PipelineOutboxItem>(
            new CommandDefinition(sql, new { workerId, batchSize }, cancellationToken: ct));
        return items.ToList();
    }

    public async Task UpdateOutboxItemStatusAsync(long id, string workerId, byte status, DateTime? publishedOn = null, DateTime? failedOn = null, string? error = null, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE meta.PipelineOutbox
            SET Published = CASE
                    WHEN @status = 0 AND AttemptCount + 1 >= 5 THEN 2
                    ELSE @status
                END,
                PublishedOn = @publishedOn,
                FailedOn = CASE
                    WHEN @status = 0 AND AttemptCount + 1 >= 5 THEN COALESCE(@failedOn, SYSUTCDATETIME())
                    ELSE @failedOn
                END,
                LastError = @error,
                LockedBy = NULL,
                LockedUntil = NULL,
                AttemptCount = CASE WHEN @status = 1 THEN AttemptCount ELSE AttemptCount + 1 END,
                NextAttemptOn = CASE
                    WHEN @status IN (1, 2) OR (@status = 0 AND AttemptCount + 1 >= 5) THEN NULL
                    ELSE DATEADD(second, POWER(2, AttemptCount + 2), SYSUTCDATETIME())
                END
            WHERE Id = @id AND LockedBy = @workerId;
            """;

        var parameters = new { id, workerId, status, publishedOn, failedOn, error };

        if (transaction is not null)
        {
            await transaction.Connection!.ExecuteAsync(
                new CommandDefinition(sql, parameters, transaction, cancellationToken: ct));
            return;
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(sql, parameters, cancellationToken: ct));
    }

    public async Task PruneOutboxItemsAsync(DateTime olderThan, CancellationToken ct = default)
    {
        const string sql = """
            DELETE FROM meta.PipelineOutbox
            WHERE Published IN (1, 2)
              AND COALESCE(PublishedOn, FailedOn) <= @olderThan
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, new { olderThan }, cancellationToken: ct));
    }

    public async Task SyncTriggerSubscriptionsAsync(long pipelineId, IDbTransaction? tenantTransaction = null, CancellationToken ct = default)
    {
        Pipeline? pipeline;
        if (tenantTransaction != null)
        {
            const string sql = "SELECT * FROM meta.Pipeline WHERE Id = @pipelineId";
            pipeline = await tenantTransaction.Connection!.QuerySingleOrDefaultAsync<Pipeline>(
                new CommandDefinition(sql, new { pipelineId }, tenantTransaction, cancellationToken: ct));
        }
        else
        {
            pipeline = await GetByIdAsync(pipelineId, ct);
        }

        IReadOnlyList<PipelineStep> steps;
        if (tenantTransaction != null)
        {
            steps = (await tenantTransaction.Connection!.QueryAsync<PipelineStep>(
                new CommandDefinition(GetStepsByPipelineIdSql, new { pipelineId }, tenantTransaction, cancellationToken: ct))).ToList();
        }
        else
        {
            steps = await GetStepsByPipelineIdAsync(pipelineId, ct);
        }

        var triggerStep = (pipeline == null || pipeline.IsDeleted) 
            ? null 
            : steps.FirstOrDefault(s => !s.IsDeleted && s.Type == "trigger" && (s.Subtype == "new-event" || s.Subtype == "new-bulk-event"));

        if (pipeline == null || pipeline.IsDeleted || !pipeline.IsActive || triggerStep == null || string.IsNullOrEmpty(triggerStep.ConfigJson))
        {
            var deleteSql = "DELETE FROM meta.PipelineTriggerSubscription WHERE OwnerTenantId = @ownerTenantId AND PipelinePublicId = @pipelinePublicId";
            await using var controlConn = _controlConnectionFactory.Create();
            await controlConn.OpenAsync(ct);
            var pipelinePublicId = pipeline?.PublicId ?? await GetPublicIdFromIdHelperAsync(pipelineId, tenantTransaction, ct);
            if (pipelinePublicId != Guid.Empty)
            {
                await controlConn.ExecuteAsync(new CommandDefinition(deleteSql, new { ownerTenantId = QueryContext.TenantId, pipelinePublicId }, cancellationToken: ct));
            }
            return;
        }

        NewEventStepConfig config;
        try
        {
            config = System.Text.Json.JsonSerializer.Deserialize<NewEventStepConfig>(triggerStep.ConfigJson, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidOperationException();
        }
        catch
        {
            var deleteSql = "DELETE FROM meta.PipelineTriggerSubscription WHERE OwnerTenantId = @ownerTenantId AND PipelinePublicId = @pipelinePublicId";
            await using var controlConn = _controlConnectionFactory.Create();
            await controlConn.OpenAsync(ct);
            await controlConn.ExecuteAsync(new CommandDefinition(deleteSql, new { ownerTenantId = QueryContext.TenantId, pipelinePublicId = pipeline.PublicId }, cancellationToken: ct));
            return;
        }

        long targetTenantId = QueryContext.TenantId;
        if (Guid.TryParse(config.ConnectionPublicId, out var connectionGuid) && !PowerBase.Application.Pipelines.PipelineStepValidator.SystemConnectionIds.Contains(connectionGuid))
        {
            PipelineAccount? account;
            if (tenantTransaction != null)
            {
                const string sql = "SELECT * FROM meta.PipelineAccount WHERE PublicId = @connectionGuid AND IsDeleted = 0";
                account = await tenantTransaction.Connection!.QuerySingleOrDefaultAsync<PipelineAccount>(
                    new CommandDefinition(sql, new { connectionGuid }, tenantTransaction, cancellationToken: ct));
            }
            else
            {
                const string sql = "SELECT * FROM meta.PipelineAccount WHERE PublicId = @connectionGuid AND IsDeleted = 0";
                await using var tenantConn = await ConnectionFactory.CreateAsync(ct);
                account = await tenantConn.QuerySingleOrDefaultAsync<PipelineAccount>(
                    new CommandDefinition(sql, new { connectionGuid }, cancellationToken: ct));
            }

            if (account != null)
            {
                targetTenantId = account.TargetTenantId;
            }
            else
            {
                const string sql = "SELECT Id FROM meta.Tenant WHERE PublicId = @connectionGuid AND IsDeleted = 0";
                await using var controlConnForTenant = _controlConnectionFactory.Create();
                await controlConnForTenant.OpenAsync(ct);
                var resolvedId = await controlConnForTenant.QuerySingleOrDefaultAsync<long?>(
                    new CommandDefinition(sql, new { connectionGuid }, cancellationToken: ct));
                if (resolvedId.HasValue)
                {
                    targetTenantId = resolvedId.Value;
                }
            }
        }

        if (string.IsNullOrEmpty(config.AppPublicId) || !Guid.TryParse(config.AppPublicId, out var targetAppPublicId) ||
            string.IsNullOrEmpty(config.TablePublicId) || !Guid.TryParse(config.TablePublicId, out var targetTablePublicId))
        {
            return;
        }

        var upsertSql = """
            MERGE meta.PipelineTriggerSubscription AS target
            USING (SELECT @OwnerTenantId AS OwnerTenantId, @PipelinePublicId AS PipelinePublicId, @TriggerStepRefId AS TriggerStepRefId) AS source
            ON target.OwnerTenantId = source.OwnerTenantId 
               AND target.PipelinePublicId = source.PipelinePublicId 
               AND target.TriggerStepRefId = source.TriggerStepRefId
            WHEN MATCHED THEN
                UPDATE SET 
                    OwnerPipelineId = @OwnerPipelineId,
                    TriggerStepPublicId = @TriggerStepPublicId,
                    TargetTenantId = @TargetTenantId,
                    TargetAppPublicId = @TargetAppPublicId,
                    TargetTablePublicId = @TargetTablePublicId,
                    TargetConnectionPublicId = @TargetConnectionPublicId,
                    TriggerOnAdded = @TriggerOnAdded,
                    TriggerOnModified = @TriggerOnModified,
                    TriggerOnDeleted = @TriggerOnDeleted,
                    TriggerOnAnyField = @TriggerOnAnyField,
                    TriggerFieldsJson = @TriggerFieldsJson,
                    FiltersJson = @FiltersJson,
                    FilterGroupsJson = @FilterGroupsJson,
                    IsSimpleFilter = @IsSimpleFilter,
                    AdvancedQuery = @AdvancedQuery,
                    LimitRecords = @LimitRecords,
                    MaxRecords = @MaxRecords,
                    TriggerSubtype = @TriggerSubtype,
                    IsActive = @IsActive,
                    LastModifiedOn = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN
                INSERT (OwnerTenantId, OwnerPipelineId, PipelinePublicId, TriggerStepPublicId, TriggerStepRefId, TargetTenantId, TargetAppPublicId, TargetTablePublicId, TargetConnectionPublicId, TriggerOnAdded, TriggerOnModified, TriggerOnDeleted, TriggerOnAnyField, TriggerFieldsJson, FiltersJson, FilterGroupsJson, IsSimpleFilter, AdvancedQuery, LimitRecords, MaxRecords, TriggerSubtype, IsActive, CreatedOn, LastModifiedOn)
                VALUES (@OwnerTenantId, @OwnerPipelineId, @PipelinePublicId, @TriggerStepPublicId, @TriggerStepRefId, @TargetTenantId, @TargetAppPublicId, @TargetTablePublicId, @TargetConnectionPublicId, @TriggerOnAdded, @TriggerOnModified, @TriggerOnDeleted, @TriggerOnAnyField, @TriggerFieldsJson, @FiltersJson, @FilterGroupsJson, @IsSimpleFilter, @AdvancedQuery, @LimitRecords, @MaxRecords, @TriggerSubtype, @IsActive, SYSUTCDATETIME(), SYSUTCDATETIME());
            """;

        var parameters = new
        {
            OwnerTenantId = QueryContext.TenantId,
            OwnerPipelineId = pipelineId,
            PipelinePublicId = pipeline.PublicId,
            TriggerStepPublicId = triggerStep.PublicId,
            TriggerStepRefId = triggerStep.RefId,
            TargetTenantId = targetTenantId,
            TargetAppPublicId = targetAppPublicId,
            TargetTablePublicId = targetTablePublicId,
            TargetConnectionPublicId = connectionGuid,
            TriggerOnAdded = config.TriggerOnAdded,
            TriggerOnModified = config.TriggerOnModified,
            TriggerOnDeleted = config.TriggerOnDeleted,
            TriggerOnAnyField = config.TriggerOnAnyField,
            TriggerFieldsJson = config.TriggerFields != null ? System.Text.Json.JsonSerializer.Serialize(config.TriggerFields) : null,
            FiltersJson = config.Filters != null ? System.Text.Json.JsonSerializer.Serialize(config.Filters) : null,
            FilterGroupsJson = config.FilterGroups != null ? System.Text.Json.JsonSerializer.Serialize(config.FilterGroups) : null,
            IsSimpleFilter = config.IsSimpleFilter,
            AdvancedQuery = config.AdvancedQuery,
            LimitRecords = config.LimitRecords,
            MaxRecords = config.MaxRecords,
            TriggerSubtype = triggerStep.Subtype,
            IsActive = pipeline.IsActive
        };

        await using var controlConn2 = _controlConnectionFactory.Create();
        await controlConn2.OpenAsync(ct);
        await controlConn2.ExecuteAsync(new CommandDefinition(upsertSql, parameters, cancellationToken: ct));
    }

    private async Task<Guid> GetPublicIdFromIdHelperAsync(long pipelineId, IDbTransaction? transaction, CancellationToken ct)
    {
        const string sql = "SELECT PublicId FROM meta.Pipeline WHERE Id = @pipelineId";
        if (transaction != null)
        {
            return await transaction.Connection!.QuerySingleOrDefaultAsync<Guid>(
                new CommandDefinition(sql, new { pipelineId }, transaction, cancellationToken: ct));
        }
        await using var conn = await ConnectionFactory.CreateAsync(ct);
        return await conn.QuerySingleOrDefaultAsync<Guid>(new CommandDefinition(sql, new { pipelineId }, cancellationToken: ct));
    }

    private class NewEventStepConfig
    {
        public string? ConnectionPublicId { get; set; }
        public string? AppPublicId { get; set; }
        public string? TablePublicId { get; set; }
        public bool TriggerOnAdded { get; set; }
        public bool TriggerOnModified { get; set; }
        public bool TriggerOnDeleted { get; set; }
        public bool TriggerOnAnyField { get; set; }
        public List<string>? TriggerFields { get; set; }
        public List<string>? SubsequentFields { get; set; }
        public bool LimitRecords { get; set; }
        [System.Text.Json.Serialization.JsonConverter(typeof(PowerBase.Application.Pipelines.RecordLimitJsonConverter))]
        public int? MaxRecords { get; set; }
        public List<PowerBase.Application.Pipelines.TriggerFilterRule>? Filters { get; set; }
        public List<PowerBase.Application.Pipelines.TriggerFilterGroup>? FilterGroups { get; set; }
        public bool IsSimpleFilter { get; set; } = true;
        public string? AdvancedQuery { get; set; }
    }

    public async Task InsertBulkEventRecordsAsync(List<PipelineBulkEventRecord> records, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        if (records == null || !records.Any()) return;
        const string sql = PipelineBulkEventSql.Insert;

        if (transaction != null)
        {
            await transaction.Connection!.ExecuteAsync(new CommandDefinition(sql, records, transaction, cancellationToken: ct));
            return;
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, records, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PipelineBulkEventRecord>> GetBulkEventRecordsPreviewAsync(Guid bulkEventId, int limit, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            SELECT TOP (@limit) Id, BulkEventId, Ordinal, RecordPublicId, EventType, BeforeValuesJson, AfterValuesJson, ChangedFieldsJson, Processed, CreatedOn
            FROM meta.PipelineBulkEventRecord
            WHERE BulkEventId = @bulkEventId
            ORDER BY Ordinal ASC
            """;
        var results = await connection.QueryAsync<PipelineBulkEventRecord>(new CommandDefinition(sql, new { bulkEventId, limit }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<IReadOnlyList<PipelineBulkEventRecord>> GetPendingBulkEventRecordsPageAsync(Guid bulkEventId, int page, int pageSize, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            SELECT Id, BulkEventId, Ordinal, RecordPublicId, EventType, BeforeValuesJson, AfterValuesJson, ChangedFieldsJson, Processed, CreatedOn
            FROM meta.PipelineBulkEventRecord
            WHERE BulkEventId = @bulkEventId AND Processed IN (0, 2)
            ORDER BY Ordinal ASC
            OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY
            """;
        var offset = (page - 1) * pageSize;
        var results = await connection.QueryAsync<PipelineBulkEventRecord>(new CommandDefinition(sql, new { bulkEventId, offset, pageSize }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task<IReadOnlyList<PipelineBulkEventRecord>> GetBulkEventRecordsAfterOrdinalAsync(Guid bulkEventId, int afterOrdinal, int pageSize, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        const string sql = """
            SELECT TOP (@pageSize) Id, BulkEventId, Ordinal, RecordPublicId, EventType, BeforeValuesJson, AfterValuesJson, ChangedFieldsJson, Processed, CreatedOn
            FROM meta.PipelineBulkEventRecord
            WHERE BulkEventId = @bulkEventId AND SearchWorksetId IS NULL AND Ordinal > @afterOrdinal
            ORDER BY Ordinal ASC
            """;
        var results = await connection.QueryAsync<PipelineBulkEventRecord>(new CommandDefinition(sql, new { bulkEventId, afterOrdinal, pageSize }, cancellationToken: ct));
        return results.AsList();
    }

    public async Task MarkBulkEventRecordsProcessedAsync(List<long> ids, byte processedStatus, IDbTransaction? transaction = null, CancellationToken ct = default)
    {
        if (ids == null || !ids.Any()) return;
        const string sql = "UPDATE meta.PipelineBulkEventRecord SET Processed = @processedStatus WHERE Id IN @ids";

        if (transaction != null)
        {
            if (transaction.Connection == null)
            {
                throw new InvalidOperationException("Cannot mark bulk event records using a completed or disposed transaction.");
            }
            await transaction.Connection.ExecuteAsync(new CommandDefinition(sql, new { ids, processedStatus }, transaction, cancellationToken: ct));
            return;
        }

        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, new { ids, processedStatus }, cancellationToken: ct));
    }

    public async Task DeleteExpiredBulkEventRecordsAsync(DateTime createdBefore, CancellationToken ct = default)
    {
        // Deleted in small batches, each its own short statement. One DELETE of every expired row (over a million search-staging
        // rows, ~2 GB, locally) escalated to a TABLE lock, ran past the 30 s command timeout and rolled back: while it held the
        // lock, Search Records' staging INSERT into this table waited and timed out too, and the rows were never pruned.
        // Under 5,000 row locks per statement SQL Server does not escalate, so running PowerFlows keep writing between batches.
        const string bulkSql = """
            DELETE TOP (@batchSize) r
            FROM meta.PipelineBulkEventRecord r
            INNER JOIN audit.PipelineRun run ON run.MessageId = r.BulkEventId
            WHERE run.Status IN ('Success', 'Failed', 'Skipped', 'Stopped')
              AND r.CreatedOn <= @createdBefore;
            """;
        const string searchSql = """
            DELETE TOP (@batchSize) r
            FROM meta.PipelineBulkEventRecord r
            INNER JOIN meta.PipelineSearchWorkset w ON w.WorksetId = r.SearchWorksetId
            INNER JOIN audit.PipelineRun run ON run.MessageId = w.RunMessageId
            WHERE run.Status IN ('Success', 'Failed', 'Skipped', 'Stopped')
              AND r.CreatedOn <= @createdBefore;
            """;
        const string worksetSql = """
            DELETE TOP (@batchSize) w
            FROM meta.PipelineSearchWorkset w
            INNER JOIN audit.PipelineRun run ON run.MessageId = w.RunMessageId
            WHERE run.Status IN ('Success', 'Failed', 'Skipped', 'Stopped')
              AND w.CreatedOn <= @createdBefore
              AND NOT EXISTS (
                  SELECT 1 FROM meta.PipelineBulkEventRecord r WHERE r.SearchWorksetId = w.WorksetId
              );
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        foreach (var sql in new[] { bulkSql, searchSql, worksetSql })
        {
            int deleted;
            do
            {
                deleted = await connection.ExecuteAsync(new CommandDefinition(sql,
                    new { createdBefore, batchSize = BulkEventPruneBatchSize }, cancellationToken: ct));
            }
            while (deleted == BulkEventPruneBatchSize && !ct.IsCancellationRequested);
        }
    }

    /// <summary>Rows per pruning statement: below SQL Server's 5,000-lock escalation threshold.</summary>
    internal const int BulkEventPruneBatchSize = 4000;

    public async Task<PipelineSearchWorkset> GetOrCreateSearchWorksetAsync(
        Guid worksetId, Guid runMessageId, string stepRefId, long snapshotMaxRecordId, CancellationToken ct = default)
    {
        const string insertSql = """
            IF NOT EXISTS (SELECT 1 FROM meta.PipelineSearchWorkset WITH (UPDLOCK, HOLDLOCK) WHERE WorksetId = @worksetId)
                INSERT INTO meta.PipelineSearchWorkset (WorksetId, RunMessageId, StepRefId, SnapshotMaxRecordId)
                VALUES (@worksetId, @runMessageId, @stepRefId, @snapshotMaxRecordId);
            SELECT WorksetId, RunMessageId, StepRefId, Status, LastRecordId, DiscoverySource, LastSearchCursor,
                SnapshotMaxRecordId, DiscoveredCount, CreatedOn, DiscoveryCompletedOn
            FROM meta.PipelineSearchWorkset WHERE WorksetId = @worksetId;
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        return await connection.QuerySingleAsync<PipelineSearchWorkset>(
            new CommandDefinition(insertSql, new { worksetId, runMessageId, stepRefId, snapshotMaxRecordId }, cancellationToken: ct));
    }

    /// <summary>Stages discovered search records, a few hundred rows per statement. One statement per row (Dapper's behaviour for a list)
    /// costs a round trip per record: a 500-record page was 500 of them.</summary>
    private static async Task InsertSearchStagingRowsAsync(
        IDbConnection connection, IDbTransaction transaction, IReadOnlyList<PipelineBulkEventRecord> records, CancellationToken ct)
    {
        if (records.Count == 0) return;
        // 6 parameters per row; SQL Server allows 2,100 per statement.
        const int rowsPerStatement = 300;
        foreach (var chunk in records.Chunk(rowsPerStatement))
        {
            var parameters = new BulkParameters();
            var tuples = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                var record = chunk[i];
                tuples[i] = $"(@b{i}, @w{i}, @o{i}, @r{i}, 'Search', @a{i}, 0, @c{i})";
                parameters.Add("b" + i, record.BulkEventId);
                parameters.Add("w" + i, record.SearchWorksetId);
                parameters.Add("o" + i, record.Ordinal);
                parameters.Add("r" + i, record.RecordPublicId);
                parameters.Add("a" + i, record.AfterValuesJson);
                parameters.Add("c" + i, record.CreatedOn);
            }
            var sql = """
                INSERT INTO meta.PipelineBulkEventRecord
                    (BulkEventId, SearchWorksetId, Ordinal, RecordPublicId, EventType, AfterValuesJson, Processed, CreatedOn)
                VALUES
                """ + string.Join(",", tuples);
            await connection.ExecuteAsync(new CommandDefinition(sql, parameters, transaction, cancellationToken: ct));
        }
    }

    public async Task AppendSearchWorksetPageAsync(
        PipelineSearchWorkset workset, List<PipelineBulkEventRecord> records, long lastRecordId, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        const string updateSql = """
            UPDATE meta.PipelineSearchWorkset
            SET LastRecordId = @lastRecordId,
                DiscoveredCount = DiscoveredCount + @count
            WHERE WorksetId = @worksetId AND Status = 'Discovering'
              AND LastRecordId = @expectedLastRecordId AND LastRecordId < @lastRecordId;
            """;
        try
        {
            var updated = await connection.ExecuteAsync(new CommandDefinition(updateSql,
                new { lastRecordId, expectedLastRecordId = workset.LastRecordId, count = records.Count,
                    worksetId = workset.WorksetId }, transaction, cancellationToken: ct));
            if (updated != 1)
                throw new InvalidOperationException($"Search workset {workset.WorksetId} checkpoint changed concurrently.");
            await InsertSearchStagingRowsAsync(connection, transaction, records, ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

    public async Task BeginAiSearchWorksetDiscoveryAsync(Guid worksetId, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE meta.PipelineSearchWorkset SET DiscoverySource = 'Ai'
            WHERE WorksetId = @worksetId AND Status = 'Discovering' AND DiscoveredCount = 0 AND LastRecordId = 0;
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, new { worksetId }, cancellationToken: ct));
    }

    public async Task UseSqlForSearchWorksetDiscoveryAsync(Guid worksetId, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE meta.PipelineSearchWorkset SET DiscoverySource = 'Sql', LastSearchCursor = NULL, LastRecordId = 0
            WHERE WorksetId = @worksetId AND Status = 'Discovering' AND DiscoveredCount = 0;
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, new { worksetId }, cancellationToken: ct));
    }

    public async Task AppendSearchWorksetAiPageAsync(
        PipelineSearchWorkset workset, List<PipelineBulkEventRecord> records, string nextCursor, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        const string updateSql = """
            UPDATE meta.PipelineSearchWorkset
            SET LastSearchCursor = @nextCursor,
                DiscoveredCount = DiscoveredCount + @count
            WHERE WorksetId = @worksetId AND Status = 'Discovering' AND DiscoverySource = 'Ai'
              AND ISNULL(LastSearchCursor, '') = @expectedCursor AND @nextCursor <> ISNULL(LastSearchCursor, '');
            """;
        try
        {
            var updated = await connection.ExecuteAsync(new CommandDefinition(updateSql,
                new { nextCursor, expectedCursor = workset.LastSearchCursor ?? string.Empty, count = records.Count,
                    worksetId = workset.WorksetId }, transaction, cancellationToken: ct));
            if (updated != 1)
                throw new InvalidOperationException($"Search workset {workset.WorksetId} AI cursor changed concurrently.");
            await InsertSearchStagingRowsAsync(connection, transaction, records, ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<IReadOnlySet<Guid>> GetStagedSearchWorksetRecordsAsync(
        Guid worksetId, IReadOnlyCollection<Guid> recordPublicIds, CancellationToken ct = default)
    {
        var staged = new HashSet<Guid>();
        if (recordPublicIds.Count == 0) return staged;
        const string sql = """
            SELECT RecordPublicId FROM meta.PipelineBulkEventRecord
            WHERE SearchWorksetId = @worksetId AND RecordPublicId IN @ids;
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        foreach (var ids in recordPublicIds.Chunk(2000))
            staged.UnionWith(await connection.QueryAsync<Guid>(new CommandDefinition(sql, new { worksetId, ids }, cancellationToken: ct)));
        return staged;
    }

    public async Task CompleteSearchWorksetDiscoveryAsync(Guid worksetId, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE meta.PipelineSearchWorkset
            SET Status = CASE WHEN DiscoveredCount = 0 THEN 'Completed' ELSE 'Ready' END,
                DiscoveryCompletedOn = SYSUTCDATETIME()
            WHERE WorksetId=@worksetId AND Status='Discovering';
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, new { worksetId }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PipelineBulkEventRecord>> GetPendingSearchWorksetPageAsync(
        Guid worksetId, int pageSize, CancellationToken ct = default, long afterOrdinal = 0)
    {
        // The pending rows are looked for in a bounded range of ordinals after the caller's cursor, never in the whole workset:
        // asked for "the first pending rows" of a 110,000-row workset, SQL Server read every pending (or every processed) row
        // before taking the first page — 3 ms for the first page and 140 ms by the 900th, so a long loop slowed down as it went.
        // A range with nothing pending (rows processed by an earlier attempt) doubles the next one, so a resume skips them quickly.
        const string sql = """
            SELECT TOP (@pageSize) Id, BulkEventId, SearchWorksetId, Ordinal, RecordPublicId,
                EventType, BeforeValuesJson, AfterValuesJson, ChangedFieldsJson, Processed, CreatedOn
            FROM meta.PipelineBulkEventRecord
            WHERE SearchWorksetId=@worksetId AND Processed IN (0,2)
              AND Ordinal > @afterOrdinal AND Ordinal <= @upToOrdinal
            ORDER BY Ordinal;
            """;
        const string lastOrdinalSql = "SELECT ISNULL(MAX(Ordinal), 0) FROM meta.PipelineBulkEventRecord WHERE SearchWorksetId=@worksetId;";
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var lastOrdinal = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(lastOrdinalSql, new { worksetId }, cancellationToken: ct));
        var rows = new List<PipelineBulkEventRecord>();
        var range = Math.Max(1L, pageSize) * 4;
        while (rows.Count < pageSize && afterOrdinal < lastOrdinal)
        {
            var upToOrdinal = afterOrdinal + range;
            var found = (await connection.QueryAsync<PipelineBulkEventRecord>(new CommandDefinition(sql,
                new { worksetId, pageSize = pageSize - rows.Count, afterOrdinal, upToOrdinal }, cancellationToken: ct))).AsList();
            rows.AddRange(found);
            afterOrdinal = upToOrdinal;
            if (found.Count == 0) range *= 2;
        }
        return rows;
    }

    public async Task MarkSearchWorksetRecordsProcessedAsync(
        Guid worksetId, List<long> ids, byte processedStatus, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;
        const string sql = """
            UPDATE meta.PipelineBulkEventRecord SET Processed=@processedStatus
            WHERE SearchWorksetId=@worksetId AND Id IN @ids;
            IF NOT EXISTS (SELECT 1 FROM meta.PipelineBulkEventRecord WHERE SearchWorksetId=@worksetId AND Processed IN (0,2))
                UPDATE meta.PipelineSearchWorkset SET Status='Completed' WHERE WorksetId=@worksetId AND Status='Ready';
            """;
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, new { worksetId, ids, processedStatus }, cancellationToken: ct));
    }
}

