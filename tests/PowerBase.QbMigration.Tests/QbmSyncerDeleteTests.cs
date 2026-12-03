using FluentAssertions;
using PowerBase.Infrastructure.QbMigration;
using Xunit;

namespace PowerBase.QbMigration.Tests;

/// <summary>The final sync's delete check only ever considers records the migration copied: a record created in PowerBase was
/// never in QuickBase, so "not in QuickBase" must not mark it deleted.</summary>
public sealed class QbmSyncerDeleteTests
{
    private const long Table = 441;

    [Fact]
    public void Records_created_in_PowerBase_are_never_delete_candidates()
    {
        var rows = new List<(long Id, Guid PublicId)>
        {
            (1, QbmChunkLoader.StablePublicId(Table, 1)),
            (2, QbmChunkLoader.StablePublicId(Table, 2)),
            (4, Guid.NewGuid()),                              // added in PowerBase after the load
            (5, Guid.NewGuid()),
            (7, QbmChunkLoader.StablePublicId(Table, 7)),
        };

        QbmSyncer.MigratedIds(Table, rows).Should().Equal(1, 2, 7);
    }

    [Fact]
    public void A_stable_id_of_another_table_does_not_count_as_migrated()
    {
        var rows = new List<(long Id, Guid PublicId)> { (3, QbmChunkLoader.StablePublicId(Table + 1, 3)) };

        QbmSyncer.MigratedIds(Table, rows).Should().BeEmpty();
    }

    [Fact]
    public void Migrated_ids_come_back_in_id_order()
    {
        var rows = new List<(long Id, Guid PublicId)>
        {
            (9, QbmChunkLoader.StablePublicId(Table, 9)),
            (3, QbmChunkLoader.StablePublicId(Table, 3)),
        };

        QbmSyncer.MigratedIds(Table, rows).Should().Equal(3, 9);
    }
}
