using Dapper;
using FluentAssertions;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Repositories;

namespace PowerBase.UnitTests.Records;

/// <summary>A checkbox never set is empty (NULL) and reads as not checked, as in Quickbase: "= false" / "≠ true" match it
/// (an imported connected-table filter "DuplicateBSQ is false" keeps the Tasks never marked), "= true" / "≠ false" do not.</summary>
public class CheckboxFilterSqlTests
{
    private static readonly Dictionary<long, AppField> Fields = new()
    {
        [656] = new AppField { Id = 656, Fid = 656, Name = "DuplicateBSQ", TypeCode = "Boolean" },
        [12] = new AppField { Id = 12, Fid = 12, Name = "Hours", TypeCode = "Number" },
    };

    private static (string Sql, DynamicParameters Parameters) Where(long fid, string op, string value)
    {
        var parameters = new DynamicParameters();
        var group = new FilterGroup { Logic = "and", Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = fid, Operator = op, Value = value } }] };
        return (RecordRepository.BuildFilterTreeWhere(group, parameters, Fields), parameters);
    }

    [Theory]
    [InlineData("eq", "false")]
    [InlineData("ne", "true")]
    [InlineData("eq", "0")]
    public void NotChecked_AlsoMatchesAnEmptyCheckbox(string op, string value)
    {
        var (sql, parameters) = Where(656, op, value);
        sql.Should().Contain("IS NULL OR").And.Contain("<> @");
        parameters.Get<bool>(parameters.ParameterNames.Single()).Should().BeTrue();
    }

    [Theory]
    [InlineData("eq", "true")]
    [InlineData("ne", "false")]
    [InlineData("eq", "1")]
    public void Checked_IsCheckedOnly(string op, string value)
    {
        var (sql, parameters) = Where(656, op, value);
        sql.Should().NotContain("IS NULL").And.Contain(" = @");
        parameters.Get<bool>(parameters.ParameterNames.Single()).Should().BeTrue();
    }

    [Fact]
    public void OtherColumns_AreUnchanged() =>
        Where(12, "ne", "5").Sql.Should().NotContain("IS NULL");
}
