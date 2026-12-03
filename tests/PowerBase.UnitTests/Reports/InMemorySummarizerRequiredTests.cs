using FluentAssertions;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Reports;

/// <summary>Which Summary / Chart reads are summarized in memory: a filter on an encrypted field (SQL would compare ciphertext), or a
/// calculated field anywhere. Everything else keeps the SQL path exactly as before.</summary>
public class InMemorySummarizerRequiredTests
{
    private static readonly AppField Name = new() { Id = 1, Fid = 6, Name = "Name", TypeCode = "Text", IsEncrypted = true };
    private static readonly AppField Region = new() { Id = 2, Fid = 7, Name = "Region", TypeCode = "Text", IsEncrypted = true };
    private static readonly AppField City = new() { Id = 3, Fid = 8, Name = "City", TypeCode = "Text" };
    private static readonly IReadOnlyList<AppField> All = [Name, Region, City];

    private static FilterGroup On(long fid) =>
        new() { Nodes = [new FilterNode { Condition = new FilterCondition { FieldId = fid, Operator = "contains", Value = "East" } }] };

    // InMemorySummarizer is internal to the Application assembly: called through reflection rather than widening its visibility.
    private static readonly System.Reflection.MethodInfo IsRequired = typeof(ReportDefinition).Assembly
        .GetType("PowerBase.Application.Reports.InMemorySummarizer")!.GetMethod("IsRequired")!;

    private static bool Call(AppField group, IReadOnlyList<AppField> all, FilterGroup? filter) =>
        (bool)IsRequired.Invoke(null, [new List<(AppField, string)> { (group, "EqualValues") }, new List<SummaryAggregation>(), null, all, filter])!;

    private static bool Required(AppField group, FilterGroup? filter) => Call(group, All, filter);

    [Fact]
    public void Filter_on_an_encrypted_field_is_summarized_in_memory()
    {
        Required(Name, On(7)).Should().BeTrue();   // role rule: Region contains East
        Required(City, On(7)).Should().BeTrue();
    }

    [Fact]
    public void Filter_on_a_plain_field_stays_in_sql()
    {
        Required(Name, On(8)).Should().BeFalse();
        Required(City, null).Should().BeFalse();
    }

    [Fact]
    public void Grouping_by_an_encrypted_field_alone_stays_in_sql()
    {
        Required(Name, null).Should().BeFalse();       // the SQL path decrypts the group labels
    }

    [Fact]
    public void Nested_conditions_are_found()
    {
        var nested = new FilterGroup { Nodes = [new FilterNode { Group = On(7) }] };
        Required(City, nested).Should().BeTrue();
    }

    [Fact]
    public void Calculated_group_still_requires_memory()
    {
        var formula = new AppField { Id = 4, Fid = 9, Name = "Age", TypeCode = "Formula_Number" };
        Call(formula, [.. All, formula], null).Should().BeTrue();
    }
}
