using Dapper;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Persistence;

namespace PowerBase.Infrastructure.Repositories;

public class PipelineResourceLinkRepository : TenantRepositoryBase, IPipelineResourceLinkRepository
{
    public PipelineResourceLinkRepository(ITenantConnectionFactory tenantConnectionFactory, IQueryContext queryContext)
        : base(tenantConnectionFactory, queryContext) { }

    private const string UPSERT_SQL = @"
        UPDATE meta.PipelineResourceLink SET ModifiedAt = SYSUTCDATETIME()
        WHERE TenantId = @tenantId
          AND SideAChannel = @aChannel AND SideAResource = @aResource AND SideAScope = @aScope AND SideAId = @aId
          AND SideBChannel = @bChannel AND SideBResource = @bResource AND SideBScope = @bScope AND SideBId = @bId;
        IF @@ROWCOUNT = 0
            INSERT INTO meta.PipelineResourceLink
                (TenantId, SideAChannel, SideAResource, SideAScope, SideAId, SideBChannel, SideBResource, SideBScope, SideBId)
            VALUES (@tenantId, @aChannel, @aResource, @aScope, @aId, @bChannel, @bResource, @bScope, @bId);";

    private const string FIND_SQL = @"
        SELECT TOP (1) Channel, Resource, Scope, Id FROM (
            SELECT SideAChannel AS Channel, SideAResource AS Resource, SideAScope AS Scope, SideAId AS Id, ModifiedAt, Id AS RowId
            FROM meta.PipelineResourceLink
            WHERE TenantId = @tenantId AND SideBChannel = @channel AND SideBResource = @resource AND SideBScope = @scope AND SideBId = @id
              AND SideAChannel = @wantChannel AND SideAResource = @wantResource
            UNION ALL
            SELECT SideBChannel, SideBResource, SideBScope, SideBId, ModifiedAt, Id
            FROM meta.PipelineResourceLink
            WHERE TenantId = @tenantId AND SideAChannel = @channel AND SideAResource = @resource AND SideAScope = @scope AND SideAId = @id
              AND SideBChannel = @wantChannel AND SideBResource = @wantResource
        ) links
        ORDER BY ModifiedAt DESC, RowId DESC;";

    public async Task LinkAsync(PipelineResourceRef sideA, PipelineResourceRef sideB, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(UPSERT_SQL, new
        {
            tenantId = QueryContext.TenantId,
            aChannel = sideA.Channel, aResource = sideA.Resource, aScope = sideA.Scope, aId = sideA.Id,
            bChannel = sideB.Channel, bResource = sideB.Resource, bScope = sideB.Scope, bId = sideB.Id
        }, cancellationToken: ct));
    }

    public async Task<PipelineResourceRef?> FindLinkedAsync(PipelineResourceRef from, string channel, string resource, CancellationToken ct = default)
    {
        await using var connection = await ConnectionFactory.CreateAsync(ct);
        var row = await connection.QueryFirstOrDefaultAsync<LinkRow>(new CommandDefinition(FIND_SQL, new
        {
            tenantId = QueryContext.TenantId,
            channel = from.Channel, resource = from.Resource, scope = from.Scope, id = from.Id,
            wantChannel = channel, wantResource = resource
        }, cancellationToken: ct));
        return row == null ? null : new PipelineResourceRef(row.Channel, row.Resource, row.Scope, row.Id);
    }

    private sealed class LinkRow
    {
        public string Channel { get; set; } = "";
        public string Resource { get; set; } = "";
        public string Scope { get; set; } = "";
        public string Id { get; set; } = "";
    }
}
