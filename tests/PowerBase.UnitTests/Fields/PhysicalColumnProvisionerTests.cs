using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.Common;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Fields;

/// <summary>
/// The metadata row and the ALTER TABLE are two commands, so a failed ALTER used to leave a field without a column
/// (UAT Sessions table, 10 Dec 2026: every single-record read failed with "Invalid column name 'f_1046'").
/// </summary>
public class PhysicalColumnProvisionerTests
{
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly ISchemaEngineService _schemaEngine = Substitute.For<ISchemaEngineService>();
    private readonly AppTable _table = new() { Id = 244, PublicId = Guid.NewGuid(), Name = "Sessions" };
    private readonly AppField _field = new() { Id = 16872, PublicId = Guid.NewGuid(), AppTableId = 244, Fid = 1046, TypeCode = "Reference" };

    [Fact]
    public async Task Success_NamesTheColumnAddsItAndKeepsTheField()
    {
        await PhysicalColumnProvisioner.AddColumnOrDiscardFieldAsync(_schemaEngine, _fieldRepo, _table, _field, CancellationToken.None);

        _field.PhysicalColumnName.Should().Be(PhysicalNaming.ColumnName(1046));
        await _fieldRepo.Received(1).UpdatePhysicalColumnNameAsync(16872L, PhysicalNaming.ColumnName(1046), Arg.Any<CancellationToken>());
        await _schemaEngine.Received(1).AddColumnAsync(_table, _field, Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceiveWithAnyArgs().DeleteAsync(default, default);
    }

    [Fact]
    public async Task AddColumnFails_SoftDeletesTheFieldAndRethrows()
    {
        var original = new InvalidOperationException("ALTER TABLE timed out");
        _schemaEngine.AddColumnAsync(_table, _field, Arg.Any<CancellationToken>()).Returns<Task>(_ => throw original);

        var act = () => PhysicalColumnProvisioner.AddColumnOrDiscardFieldAsync(_schemaEngine, _fieldRepo, _table, _field, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(original);
        await _fieldRepo.Received(1).DeleteAsync(_field.PublicId, _table.Id, Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>());
    }

    [Fact]
    public async Task NamingTheColumnFails_AlsoDiscardsTheField()
    {
        var original = new TimeoutException("metadata update timed out");
        _fieldRepo.UpdatePhysicalColumnNameAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns<Task>(_ => throw original);

        var act = () => PhysicalColumnProvisioner.AddColumnOrDiscardFieldAsync(_schemaEngine, _fieldRepo, _table, _field, CancellationToken.None);

        (await act.Should().ThrowAsync<TimeoutException>()).Which.Should().BeSameAs(original);
        await _schemaEngine.DidNotReceiveWithAnyArgs().AddColumnAsync(default!, default!);
        await _fieldRepo.Received(1).DeleteAsync(_field.PublicId, _table.Id, Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>());
    }

    [Fact]
    public async Task CallerCancelled_DiscardIgnoresTheCancelledToken()
    {
        using var cts = new CancellationTokenSource();
        _schemaEngine.AddColumnAsync(_table, _field, Arg.Any<CancellationToken>())
            .Returns<Task>(_ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); });

        var act = () => PhysicalColumnProvisioner.AddColumnOrDiscardFieldAsync(_schemaEngine, _fieldRepo, _table, _field, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await _fieldRepo.Received(1).DeleteAsync(_field.PublicId, _table.Id, Arg.Is<CancellationToken>(t => !t.CanBeCanceled), Arg.Any<System.Data.IDbTransaction?>());
    }

    [Fact]
    public async Task DiscardFails_TheOriginalErrorIsStillTheOneReported()
    {
        var original = new InvalidOperationException("ALTER TABLE timed out");
        _schemaEngine.AddColumnAsync(_table, _field, Arg.Any<CancellationToken>()).Returns<Task>(_ => throw original);
        _fieldRepo.DeleteAsync(Arg.Any<Guid>(), Arg.Any<long>(), Arg.Any<CancellationToken>(), Arg.Any<System.Data.IDbTransaction?>())
            .Returns<Task<int>>(_ => throw new TimeoutException("database unreachable"));

        var act = () => PhysicalColumnProvisioner.AddColumnOrDiscardFieldAsync(_schemaEngine, _fieldRepo, _table, _field, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(original);
    }
}
