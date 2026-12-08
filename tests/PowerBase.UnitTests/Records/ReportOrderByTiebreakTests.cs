using FluentAssertions;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Repositories;

namespace PowerBase.UnitTests.Records;

/// <summary>A report's ORDER BY is a total order: <c>Id</c> is always the last key, in the direction of the last sort (ascending when
/// there is none), so rows whose sort values tie never repeat or vanish across OFFSET pages (PB-11 / A-07).</summary>
public class ReportOrderByTiebreakTests
{
    private static readonly Dictionary<long, AppField> Fields = new()
    {
        [3] = new AppField { Id = -3, Fid = 3, Name = "Record ID#", TypeCode = "Number", IsSystem = true, PhysicalColumnName = "Id" },
        [12] = new AppField { Id = 12, Fid = 12, Name = "Hours", TypeCode = "Number" },
        [14] = new AppField { Id = 14, Fid = 14, Name = "Owner", TypeCode = "Text" },
        [13] = new AppField { Id = 13, Fid = 13, Name = "Double", TypeCode = "Formula_Number" },
    };

    private static string OrderBy(params (long Fid, bool Desc)[] sorts) =>
        RecordRepository.BuildReportOrderBy(sorts.Select(s => new SortSpec { FieldId = s.Fid, Desc = s.Desc }).ToList(), Fields, null);

    [Fact]
    public void An_ascending_sort_ends_with_id_ascending() =>
        OrderBy((12, false)).Should().Be("f_12 ASC, Id ASC");

    [Fact]
    public void A_descending_sort_ends_with_id_descending_so_an_index_on_the_column_and_id_still_serves_it() =>
        OrderBy((12, true)).Should().Be("f_12 DESC, Id DESC");

    [Fact]
    public void The_tiebreak_follows_the_direction_of_the_LAST_sort()
    {
        OrderBy((12, false), (14, true)).Should().Be("f_12 ASC, f_14 DESC, Id DESC");
        OrderBy((12, true), (14, false)).Should().Be("f_12 DESC, f_14 ASC, Id ASC");
    }

    [Fact]
    public void The_tiebreak_follows_the_last_sort_that_is_actually_applied_not_one_left_to_memory()
    {
        // Fid 13 is a formula: no column, skipped, so the last applied sort is Fid 12 (ascending).
        OrderBy((12, false), (13, true)).Should().Be("f_12 ASC, Id ASC");
    }

    [Fact]
    public void No_sort_is_id_ascending_exactly_as_before()
    {
        RecordRepository.BuildReportOrderBy(null, Fields, null).Should().Be("Id");
        RecordRepository.BuildReportOrderBy([], Fields, null).Should().Be("Id");
    }

    [Fact]
    public void Only_sorts_left_to_memory_fall_back_to_id_ascending()
    {
        OrderBy((13, true)).Should().Be("Id");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Id_is_not_added_twice_when_it_is_already_a_sort_key(bool idDesc)
    {
        // "ORDER BY Id, Id" is a SQL Server error (169), so an export that already appended Record ID# must stay as it is.
        var dir = idDesc ? "DESC" : "ASC";
        OrderBy((12, true), (3, idDesc)).Should().Be($"f_12 DESC, Id {dir}");
        OrderBy((3, idDesc), (12, false)).Should().Be($"Id {dir}, f_12 ASC");
        OrderBy((3, idDesc)).Should().Be($"Id {dir}");
    }

    [Fact]
    public void A_sort_on_a_field_missing_from_the_lookup_still_gets_the_tiebreak() =>
        OrderBy((77, true)).Should().Be("f_77 DESC, Id DESC");

    [Fact]
    public void A_lookup_read_in_sql_gets_the_tiebreak_after_the_parent_column()
    {
        var fields = new Dictionary<long, AppField>
        {
            [11] = new AppField
            {
                Id = 11, Fid = 11, Name = "Project - Name", TypeCode = "Lookup",
                Settings = """{"relationshipId":1,"referenceFid":10,"sourceTableId":99,"sourceFid":6,"sourceTypeCode":"Text"}"""
            },
        };
        var sql = RecordRepository.BuildReportOrderBy([new SortSpec { FieldId = 11, Desc = true }], fields, new HashSet<long> { 11 });
        sql.Should().Be("(SELECT lk.f_6 FROM data.t_99 lk WHERE lk.Id = t.f_10 AND lk.IsDeleted = 0) DESC, Id DESC");
    }

    [Fact]
    public void A_caller_with_its_own_tiebreak_can_ask_for_the_key_list_alone()
    {
        RecordRepository.BuildReportOrderBy([new SortSpec { FieldId = 12 }], Fields, null, idTiebreak: false).Should().Be("f_12 ASC");
        RecordRepository.BuildReportOrderBy(null, Fields, null, idTiebreak: false).Should().Be("Id");
    }

    [Theory]
    [InlineData(12, false)]
    [InlineData(12, true)]
    [InlineData(14, false)]
    [InlineData(14, true)]
    public void Every_report_order_is_total(long fid, bool desc)
    {
        var keys = OrderBy((fid, desc)).Split(',', StringSplitOptions.TrimEntries);
        keys[^1].Should().StartWith("Id ", "the last key must be unique so equal sort values keep one stable order");
        keys.Count(k => k.StartsWith("Id ", StringComparison.Ordinal)).Should().Be(1);
    }
}
