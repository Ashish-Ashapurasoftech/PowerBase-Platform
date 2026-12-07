using System.Reflection;
using Dapper;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Services;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Repositories;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>Quickbase relative dates in a summary / report filter ("Auth End Date is before -30 days ago" = 30 days from now). The criteria
/// translator turns them into pastDays / futureDays with a day count; the import must keep that mode. Without it the count stayed as a literal
/// date "30", SQL Server could not convert it, and every record view and report that calculated the summary failed with a 500.</summary>
public class RelativeDateFilterTests
{
    private static AppField Field(string name, int fid, string typeCode) => new() { Name = name, Label = name, Fid = fid, TypeCode = typeCode };

    [Theory]
    [InlineData("futureDays", "30")]
    [InlineData("pastDays", "8")]
    public void Import_keeps_a_relative_day_count_as_its_value_mode(string mode, string days)
    {
        var fields = new List<AppField> { Field("Auth End Date", 22, "Date") };
        var pbl = new PblFilterGroup
        {
            Logic = "and",
            Conditions = [new PblFilterCondition { FieldName = "Auth End Date", Operator = "lt", Value = days, ValueMode = mode }],
        };

        var group = PblPermissionsApplier.ToFilterGroup(pbl, fields, out var problem);

        Assert.Null(problem);
        var condition = group!.Nodes.Single().Condition!;
        Assert.Equal(mode, condition.ValueMode);
        Assert.Equal(days, condition.Value);
    }

    private static readonly MethodInfo BuildWhere =
        typeof(RecordRepository).GetMethod("BuildFilterTreeWhere", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static string Where(FilterCondition condition, AppField field) =>
        (string)BuildWhere.Invoke(null, [
            new FilterGroup { Logic = "and", Nodes = [new FilterNode { Condition = condition }] },
            new DynamicParameters(),
            new Dictionary<long, AppField> { [(long)field.Fid!.Value] = field },
            null,
        ])!;

    [Theory]
    [InlineData("lt", "30", "1 = 0")]
    [InlineData("gt", "8", "1 = 0")]
    [InlineData("eq", "true", "1 = 0")]
    [InlineData("ne", "30", "1 = 1")]
    public void A_date_compared_with_a_value_that_is_not_a_date_matches_nothing_instead_of_failing_the_query(string op, string value, string expected)
    {
        var sql = Where(new FilterCondition { FieldId = 22, Operator = op, Value = value }, Field("Auth End Date", 22, "Date"));

        Assert.Contains(expected, sql);
        Assert.DoesNotContain("f_22", sql);
    }

    [Fact]
    public void A_real_date_is_still_compared()
    {
        var sql = Where(new FilterCondition { FieldId = 22, Operator = "lt", Value = "2026-12-31" }, Field("Auth End Date", 22, "Date"));

        Assert.Contains("f_22", sql);
        Assert.DoesNotContain("1 = 0", sql);
    }

    [Fact]
    public void A_number_field_with_a_number_is_untouched()
    {
        var sql = Where(new FilterCondition { FieldId = 7, Operator = "lt", Value = "30" }, Field("Hours", 7, "Number"));

        Assert.Contains("f_7", sql);
        Assert.DoesNotContain("1 = 0", sql);
    }
}
