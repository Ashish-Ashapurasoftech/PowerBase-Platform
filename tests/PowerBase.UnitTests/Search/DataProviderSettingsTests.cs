using FluentAssertions;
using Microsoft.Extensions.Configuration;
using PowerBase.Application.Common.Configurations;
using PowerBase.Infrastructure.Services;
using Xunit;

namespace PowerBase.UnitTests.Search;

/// <summary>
/// appsettings.json "DataProviders": one provider (Sql / AzureAiSearch) per functionality, a Default, tuning limits, and the older
/// UseAzureAiForGridSearch / UseAzureAiForRelationships switches as the fallback (a file that lists every key as Auto behaves as before).
/// </summary>
public class DataProviderSettingsTests
{
    private static DataProviderSettings Settings(params (string Key, string? Value)[] values) =>
        DataProviderSettings.From(key => values.FirstOrDefault(v => v.Key == key).Value);

    private static readonly DataFeature[] Grid =
        [DataFeature.ReportGrid, DataFeature.ReportFilter, DataFeature.QuickSearch, DataFeature.PipelineSearchRecords, DataFeature.PipelineCopyRecords];
    private static readonly DataFeature[] Relationship = [DataFeature.ComputedFields, DataFeature.Lookup, DataFeature.Summary];

    // ── the older switches ────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, null, false, false)]      // nothing set: the index is not used (global search aside)
    [InlineData("true", null, true, true)]      // grid only: relationships follow it, so an existing setup does not change
    [InlineData("false", null, false, false)]
    [InlineData("true", "false", true, false)]  // reports on the index, relationship data from SQL
    [InlineData("true", "true", true, true)]
    [InlineData("false", "true", false, true)]
    [InlineData("true", "", true, true)]        // blank or not a boolean counts as not set
    [InlineData("true", "maybe", true, true)]
    public void The_older_switches_still_decide_when_DataProviders_is_empty(string? grid, string? relationships, bool expectedGrid, bool expectedRelationships)
    {
        var settings = Settings(("UseAzureAiForGridSearch", grid), ("UseAzureAiForRelationships", relationships));

        foreach (var f in Grid) settings.Of(f).Should().Be(expectedGrid ? DataProvider.AzureAiSearch : DataProvider.Sql, f.ToString());
        foreach (var f in Relationship) settings.Of(f).Should().Be(expectedRelationships ? DataProvider.AzureAiSearch : DataProvider.Sql, f.ToString());
    }

    [Fact]
    public void The_older_switches_can_sit_in_the_AzureAiSearch_section()
    {
        var settings = Settings(("AzureAiSearch:UseAzureAiForGridSearch", "true"), ("AzureAiSearch:UseAzureAiForRelationships", "false"));

        settings.Of(DataFeature.ReportGrid).Should().Be(DataProvider.AzureAiSearch);
        settings.Of(DataFeature.Lookup).Should().Be(DataProvider.Sql);
    }

    [Fact]
    public void Global_search_keeps_asking_the_index_until_it_is_set()
    {
        Settings().Of(DataFeature.GlobalSearch).Should().Be(DataProvider.AzureAiSearch, "it never had a switch");
        Settings(("UseAzureAiForGridSearch", "false")).Of(DataFeature.GlobalSearch).Should().Be(DataProvider.AzureAiSearch);
    }

    // ── DataProviders ─────────────────────────────────────────────────────────

    [Fact]
    public void Every_functionality_can_be_set_on_its_own()
    {
        var settings = Settings(
            ("DataProviders:ReportGrid", "AzureAiSearch"), ("DataProviders:QuickSearch", "Sql"), ("DataProviders:GlobalSearch", "Sql"),
            ("DataProviders:Lookup", "Sql"), ("DataProviders:Summary", "AzureAiSearch"), ("DataProviders:PipelineSearchRecords", "AzureAiSearch"));

        settings.Of(DataFeature.ReportGrid).Should().Be(DataProvider.AzureAiSearch);
        settings.Of(DataFeature.QuickSearch).Should().Be(DataProvider.Sql);
        settings.Of(DataFeature.GlobalSearch).Should().Be(DataProvider.Sql);
        settings.Of(DataFeature.Lookup).Should().Be(DataProvider.Sql);
        settings.Of(DataFeature.Summary).Should().Be(DataProvider.AzureAiSearch);
        settings.Of(DataFeature.PipelineSearchRecords).Should().Be(DataProvider.AzureAiSearch);
        settings.SourceOf(DataFeature.Summary).Should().Be("DataProviders:Summary");
    }

    [Fact]
    public void A_functionality_setting_wins_over_Default_and_Default_wins_over_the_older_switches()
    {
        var settings = Settings(
            ("DataProviders:Default", "Sql"), ("DataProviders:ReportGrid", "AzureAiSearch"),
            ("UseAzureAiForGridSearch", "true"));

        settings.Of(DataFeature.ReportGrid).Should().Be(DataProvider.AzureAiSearch);
        settings.Of(DataFeature.QuickSearch).Should().Be(DataProvider.Sql, "Default beats UseAzureAiForGridSearch");
        settings.SourceOf(DataFeature.QuickSearch).Should().Be("DataProviders:Default");
        settings.Of(DataFeature.GlobalSearch).Should().Be(DataProvider.Sql);
    }

    [Theory]
    [InlineData("Auto")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("nonsense")]
    public void Auto_blank_or_unknown_text_counts_as_not_set(string text)
    {
        var settings = Settings(("DataProviders:Default", text), ("DataProviders:ReportGrid", text), ("UseAzureAiForGridSearch", "true"));

        settings.Of(DataFeature.ReportGrid).Should().Be(DataProvider.AzureAiSearch);
        settings.SourceOf(DataFeature.ReportGrid).Should().Be("UseAzureAiForGridSearch");
    }

    [Theory]
    [InlineData("sql", DataProvider.Sql)]
    [InlineData("SQL", DataProvider.Sql)]
    [InlineData("Azure SQL", DataProvider.Sql)]
    [InlineData("AzureAiSearch", DataProvider.AzureAiSearch)]
    [InlineData("azure-ai-search", DataProvider.AzureAiSearch)]
    [InlineData("AI Search", DataProvider.AzureAiSearch)]
    public void Provider_names_are_forgiving_about_case_spaces_and_dashes(string text, DataProvider expected) =>
        DataProviderSettings.Parse(text).Should().Be(expected);

    // ── limits ────────────────────────────────────────────────────────────────

    [Fact]
    public void Limits_default_to_the_values_that_were_hard_coded()
    {
        var settings = Settings();

        settings.Limit(DataLimit.RelationshipMaxParents).Should().Be(50);
        settings.Limit(DataLimit.RelationshipMaxDocuments).Should().Be(2000);
        settings.Limit(DataLimit.ReportMaxHandOver).Should().Be(2000);
        settings.Limit(DataLimit.ReportLagRecheckLimit).Should().Be(100);
        settings.Limit(DataLimit.ReportIndexVisibilitySeconds).Should().Be(5);
        settings.Limit(DataLimit.GlobalSearchCandidateBatch).Should().Be(100);
        settings.Limit(DataLimit.GlobalSearchMaxCandidates).Should().Be(1000);
        settings.Limit(DataLimit.GlobalSearchPendingLimit).Should().Be(200);
    }

    [Fact]
    public void A_limit_can_be_set_and_a_bad_value_falls_back_to_the_default()
    {
        var settings = Settings(
            ("DataProviders:Limits:RelationshipMaxParents", "200"), ("DataProviders:Limits:ReportMaxHandOver", "0"),
            ("DataProviders:Limits:ReportLagRecheckLimit", "-3"), ("DataProviders:Limits:GlobalSearchMaxCandidates", "many"));

        settings.Limit(DataLimit.RelationshipMaxParents).Should().Be(200);
        settings.Limit(DataLimit.ReportMaxHandOver).Should().Be(2000);
        settings.Limit(DataLimit.ReportLagRecheckLimit).Should().Be(100);
        settings.Limit(DataLimit.GlobalSearchMaxCandidates).Should().Be(1000);
    }

    [Fact]
    public void Describe_lists_every_functionality_with_the_setting_that_decided_it()
    {
        var lines = Settings(("DataProviders:Lookup", "Sql")).Describe();

        lines.Should().HaveCount(Enum.GetValues<DataFeature>().Length);
        lines.Should().Contain("Lookup=Sql (DataProviders:Lookup)");
    }

    // ── through the real service and IConfiguration ───────────────────────────

    [Fact]
    public void The_service_reads_the_section_from_configuration_and_double_underscore_style_keys()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataProviders:ReportGrid"] = "AzureAiSearch",
            ["DataProviders:Lookup"] = "Sql",
            ["DataProviders:Limits:RelationshipMaxParents"] = "75",
            ["UseAzureAiForGridSearch"] = "false",
        }).Build();

        var service = new AzureSearchService(config);

        service.ProviderFor(DataFeature.ReportGrid).Should().Be(DataProvider.AzureAiSearch);
        service.ProviderFor(DataFeature.Lookup).Should().Be(DataProvider.Sql);
        service.ProviderFor(DataFeature.QuickSearch).Should().Be(DataProvider.Sql);
        service.LimitFor(DataLimit.RelationshipMaxParents).Should().Be(75);
    }
}
