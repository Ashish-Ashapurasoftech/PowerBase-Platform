using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Relationships;
using PowerBase.Application.Formulas;

namespace PowerBase.Application.Reports;

/// <summary>
/// What one parallel worker of an in-memory summary run reads and projects with: its own repository and projectors, taken from its own
/// DI scope (the projectors keep per-scope state, so two workers must not share them). Disposing it ends the scope.
/// </summary>
public sealed class SummaryWorker : IDisposable
{
    private readonly IDisposable? _owner;

    public SummaryWorker(IRecordRepository records, IRelationalProjector relational, IFormulaProjector formulas, IDisposable? owner = null)
    {
        Records = records;
        Relational = relational;
        Formulas = formulas;
        _owner = owner;
    }

    public IRecordRepository Records { get; }
    public IRelationalProjector Relational { get; }
    public IFormulaProjector Formulas { get; }

    public void Dispose() => _owner?.Dispose();
}

/// <summary>Creates the <see cref="SummaryWorker"/>s of a parallel summary run, each in a new scope that carries the current request's
/// identity (tenant, user, token scope). Implemented next to the DI container; without one a run is always sequential.</summary>
public interface IReportWorkerFactory
{
    SummaryWorker Create();
}
