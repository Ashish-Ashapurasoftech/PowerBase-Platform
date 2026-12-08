using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.ConnectedTables;
using PowerBase.Application.ConnectedTables.Interfaces;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.UnitTests.ConnectedTables;

/// <summary>The plug-icon markers ask on every page load, so they are built from cached reads only: the connected tables with their
/// field ids, then each destination table and its fields by id. The old paths (the app's whole table list joined with every field,
/// and one connected-field query per table) are never used any more.</summary>
public class ConnectedMarkersTests
{
    private const long AppId = 4;
    private readonly IConnectedTableRepository _connected = Substitute.For<IConnectedTableRepository>();
    private readonly IAppTableRepository _tables = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fields = Substitute.For<IAppFieldRepository>();

    private static ConnectedMarkerSource Source(long connectedId, long tableId, params long[] fieldIds) =>
        new() { ConnectedTableId = connectedId, AppTableId = tableId, AppFieldIds = [.. fieldIds] };

    private static AppField Field(long id, int? fid, bool deleted = false) =>
        new() { Id = id, PublicId = Guid.NewGuid(), Fid = fid, IsDeleted = deleted };

    private AppTable Table(long id, long appId = AppId)
    {
        var table = new AppTable { Id = id, PublicId = Guid.NewGuid(), AppId = appId };
        _tables.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(table);
        return table;
    }

    private Task<ConnectedMarkersResult> Build() => ConnectedMarkers.BuildAsync(AppId, _connected, _tables, _fields, default);

    [Fact]
    public async Task An_app_without_connected_tables_is_empty_and_reads_nothing_else()
    {
        _connected.ListMarkerSourcesAsync(AppId, Arg.Any<CancellationToken>()).Returns(new List<ConnectedMarkerSource>());

        var result = await Build();

        result.TablePublicIds.Should().BeEmpty();
        result.FieldPublicIds.Should().BeEmpty();
        result.TableFields.Should().BeEmpty();
        await _tables.DidNotReceiveWithAnyArgs().GetByIdAsync(default);
        await _fields.DidNotReceiveWithAnyArgs().ListByTableAsync(default);
    }

    [Fact]
    public async Task Connected_tables_and_only_their_live_connected_fields_are_marked()
    {
        var first = Table(10);
        var second = Table(20);
        _connected.ListMarkerSourcesAsync(AppId, Arg.Any<CancellationToken>()).Returns(new List<ConnectedMarkerSource>
        {
            Source(1, 10, 100, 101, 102), Source(2, 20, 200),
        });
        var connectedA = Field(100, 7);
        var connectedNoFid = Field(101, null);
        var deleted = Field(102, 9, deleted: true);
        var notConnected = Field(103, 11);
        var connectedB = Field(200, 5);
        _fields.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(new List<AppField> { connectedA, connectedNoFid, deleted, notConnected });
        _fields.ListByTableAsync(20, Arg.Any<CancellationToken>()).Returns(new List<AppField> { connectedB, Field(201, 6) });

        var result = await Build();

        result.TablePublicIds.Should().Equal(first.PublicId, second.PublicId);
        result.FieldPublicIds.Should().Equal(connectedA.PublicId, connectedNoFid.PublicId, connectedB.PublicId);
        result.TableFields.Should().HaveCount(2);
        result.TableFields[0].TablePublicId.Should().Be(first.PublicId);
        result.TableFields[0].Fids.Should().Equal(7); // a field without a FID is marked but has none to list; a deleted one is neither
        result.TableFields[1].Fids.Should().Equal(5);
    }

    [Fact]
    public async Task A_destination_table_that_was_deleted_is_skipped_without_failing_the_others()
    {
        var live = Table(20);
        _tables.GetByIdAsync(10, Arg.Any<CancellationToken>()).Returns<AppTable>(_ => throw new NotFoundException("Table", 10L));
        _connected.ListMarkerSourcesAsync(AppId, Arg.Any<CancellationToken>()).Returns(new List<ConnectedMarkerSource> { Source(1, 10, 100), Source(2, 20, 200) });
        _fields.ListByTableAsync(20, Arg.Any<CancellationToken>()).Returns(new List<AppField> { Field(200, 5) });

        var result = await Build();

        result.TablePublicIds.Should().Equal(live.PublicId);
        await _fields.DidNotReceive().ListByTableAsync(10, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_destination_table_of_another_app_is_skipped()
    {
        Table(10, appId: 99);
        _connected.ListMarkerSourcesAsync(AppId, Arg.Any<CancellationToken>()).Returns(new List<ConnectedMarkerSource> { Source(1, 10, 100) });

        var result = await Build();

        result.TablePublicIds.Should().BeEmpty();
        await _fields.DidNotReceiveWithAnyArgs().ListByTableAsync(default);
    }

    [Fact]
    public async Task The_uncached_reads_of_the_old_build_are_not_used()
    {
        Table(10);
        _connected.ListMarkerSourcesAsync(AppId, Arg.Any<CancellationToken>()).Returns(new List<ConnectedMarkerSource> { Source(1, 10, 100) });
        _fields.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(new List<AppField> { Field(100, 7) });

        await Build();

        await _connected.DidNotReceiveWithAnyArgs().ListByAppAsync(default);
        await _connected.DidNotReceiveWithAnyArgs().ListFieldsAsync(default);
        await _tables.DidNotReceiveWithAnyArgs().ListByAppAsync(default);
    }
}
