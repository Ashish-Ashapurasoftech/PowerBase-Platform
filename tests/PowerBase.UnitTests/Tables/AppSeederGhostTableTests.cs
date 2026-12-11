using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Services;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Tables;

public class AppSeederGhostTableTests
{
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly ISchemaEngineService _schemaEngine = Substitute.For<ISchemaEngineService>();

    private AppSeeder MakeSut() => new(_tableRepo, _schemaEngine, Substitute.For<IAppFieldRepository>(), Substitute.For<IReportRepository>(),
        Substitute.For<IFieldTypeRepository>(), Substitute.For<IFormRepository>(), Substitute.For<IAppRolePermissionRepository>(),
        Substitute.For<IFieldNameResolver>());

    [Fact]
    public async Task CreateTable_DataTableCannotBeCreated_TakesTheTableRowBackOutAndRethrows()
    {
        var publicId = Guid.NewGuid();
        _tableRepo.CreateAsync(Arg.Any<AppTable>(), Arg.Any<CancellationToken>()).Returns((44L, publicId));
        using var cts = new CancellationTokenSource();
        var original = new OperationCanceledException("request aborted");
        _schemaEngine.CreateTableAsync(Arg.Any<AppTable>(), Arg.Any<CancellationToken>()).Returns<Task>(_ => { cts.Cancel(); throw original; });

        var act = () => MakeSut().CreateTableWithDefaultsAsync(new AppTable { AppId = 1, Name = "Sessions", Alias = "_DBID_SESSIONS" }, 1, ct: cts.Token);

        (await act.Should().ThrowAsync<OperationCanceledException>()).Which.Should().BeSameAs(original);
        await _tableRepo.Received(1).DeleteAsync(publicId, Arg.Is<CancellationToken>(t => !t.CanBeCanceled));
    }

    [Fact]
    public async Task CreateTable_DiscardFailsToo_ReportsTheOriginalError()
    {
        _tableRepo.CreateAsync(Arg.Any<AppTable>(), Arg.Any<CancellationToken>()).Returns((44L, Guid.NewGuid()));
        var original = new InvalidOperationException("CREATE TABLE failed");
        _schemaEngine.CreateTableAsync(Arg.Any<AppTable>(), Arg.Any<CancellationToken>()).Returns<Task>(_ => throw original);
        _tableRepo.DeleteAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns<Task>(_ => throw new TimeoutException("db down"));

        var act = () => MakeSut().CreateTableWithDefaultsAsync(new AppTable { AppId = 1, Name = "Sessions", Alias = "_DBID_SESSIONS" }, 1);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(original);
    }
}
