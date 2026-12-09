using Microsoft.Extensions.DependencyInjection;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Application.Relationships;
using PowerBase.Application.Reports;

namespace PowerBase.Infrastructure.Services;

/// <summary>
/// Starts the workers of a parallel summary run (<c>Reports:Summary:ParallelWorkers</c> above 1). Each worker gets a new DI scope, so
/// its record repository, relational projector and formula projector are its own (they keep per-scope state and are not safe to share
/// between two workers), and that scope is given the identity of the request that started the run: tenant, user, token scope. The
/// per-request async-flow state (cache statistics, shared cache versions, read-replica lane) travels with the tasks the run starts.
/// </summary>
public sealed class ReportWorkerFactory : IReportWorkerFactory
{
    private readonly IServiceScopeFactory _scopes;
    private readonly QueryContext _current;

    public ReportWorkerFactory(IServiceScopeFactory scopes, QueryContext current)
    {
        _scopes = scopes;
        _current = current;
    }

    public SummaryWorker Create()
    {
        var scope = _scopes.CreateScope();
        try
        {
            var services = scope.ServiceProvider;
            var context = services.GetRequiredService<QueryContext>();
            context.SetTenantId(_current.TenantId);
            context.SetUserIdentity(_current.UserId, _current.IsSuperAdmin, _current.UserName, _current.UserEmail, _current.Permissions, _current.TenantRole);
            context.SetTokenScope(_current.IsUserToken, _current.TokenAccessAllApps, _current.AllowedAppIds);
            context.IpAddress = _current.IpAddress;
            context.JwtId = _current.JwtId;
            context.IsPipelineExecution = _current.IsPipelineExecution;
            context.PipelineDepth = _current.PipelineDepth;
            context.PipelineChainJson = _current.PipelineChainJson;

            return new SummaryWorker(
                services.GetRequiredService<IRecordRepository>(),
                services.GetRequiredService<IRelationalProjector>(),
                services.GetRequiredService<IFormulaProjector>(),
                scope);
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }
}
