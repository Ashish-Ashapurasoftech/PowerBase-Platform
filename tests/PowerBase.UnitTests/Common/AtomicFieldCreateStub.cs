using System.Data;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Common;

/// <summary>
/// Makes a substitute <see cref="ISchemaEngineService"/> behave like the real atomic create for handler tests: it runs the metadata
/// callback with a fake transaction and then calls <see cref="ISchemaEngineService.AddColumnAsync"/> (so a test that makes AddColumn
/// throw still sees the create fail). The repository's transaction overloads answer like their plain twins, so existing
/// <c>CreateAsync(field, ct)</c> / <c>GetNextFidAsync(tableId, ct)</c> setups keep working.
/// </summary>
public static class AtomicFieldCreateStub
{
    public static ISchemaEngineService Engine(IAppFieldRepository repo)
    {
        var engine = Substitute.For<ISchemaEngineService>();
        Install(engine, repo);
        return engine;
    }

    public static void Install(ISchemaEngineService engine, IAppFieldRepository repo)
    {
        engine.CreateFieldWithColumnAsync(Arg.Any<AppTable>(), Arg.Any<AppField>(), Arg.Any<Func<IDbTransaction, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                await ci.Arg<Func<IDbTransaction, Task>>()(Substitute.For<IDbTransaction>());
                await engine.AddColumnAsync(ci.Arg<AppTable>(), ci.Arg<AppField>(), ci.Arg<CancellationToken>());
            });
        repo.GetNextFidAsync(Arg.Any<long>(), Arg.Any<IDbTransaction>(), Arg.Any<CancellationToken>())
            .Returns(ci => repo.GetNextFidAsync(ci.ArgAt<long>(0), ci.ArgAt<CancellationToken>(2)));
        repo.CreateAsync(Arg.Any<AppField>(), Arg.Any<IDbTransaction>(), Arg.Any<CancellationToken>())
            .Returns(ci => repo.CreateAsync(ci.ArgAt<AppField>(0), ci.ArgAt<CancellationToken>(2)));
    }
}
