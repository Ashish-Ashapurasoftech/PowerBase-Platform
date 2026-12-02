using System.Globalization;
using PowerBase.Application.Common.Interfaces;

namespace PowerBase.Application.Common.Configurations;

/// <summary>Where a functionality reads its data from. <see cref="Sql"/> is the default (and what an unconfigured substitute answers).</summary>
public enum DataProvider
{
    Sql = 0,
    AzureAiSearch = 1,
}

/// <summary>Every functionality that can read from Azure AI Search instead of Azure SQL. One <c>DataProviders:{name}</c> setting each.</summary>
public enum DataFeature
{
    /// <summary>The report page itself: paging, sorting and filters on plain fields, read from the index (also what exports and dashboards run through).</summary>
    ReportGrid,
    /// <summary>A report filter the index answers with a list of record ids, which SQL then reads (used when the whole page cannot come from the index).</summary>
    ReportFilter,
    /// <summary>The quick-search box of a report.</summary>
    QuickSearch,
    /// <summary>Stored Lookup / Summary / Formula values held in the index: read, filtered and sorted there instead of from the stored c_ columns.</summary>
    ComputedFields,
    /// <summary>Parent values behind a Lookup, read from the index instead of SQL.</summary>
    Lookup,
    /// <summary>Child records behind a Summary (aggregates and filtered children), read from the index instead of SQL.</summary>
    Summary,
    /// <summary>The search across every table.</summary>
    GlobalSearch,
    /// <summary>The pipeline Search Records step.</summary>
    PipelineSearchRecords,
    /// <summary>The pipeline Copy Records step (finding the source records).</summary>
    PipelineCopyRecords,
}

/// <summary>The tuning numbers of index reads. Each has a default; <c>DataProviders:Limits:{name}</c> overrides it.</summary>
public enum DataLimit
{
    /// <summary>Most parent / key values a Lookup or Summary read through the index handles at once; more go to SQL.</summary>
    RelationshipMaxParents,
    /// <summary>Most documents one Lookup / Summary index read may return; more matches go to SQL.</summary>
    RelationshipMaxDocuments,
    /// <summary>Most record ids a report quick search or filter pre-search takes from the index; more matches are searched in SQL.</summary>
    ReportMaxHandOver,
    /// <summary>Most records changed but not yet confirmed in the index that a report re-checks in SQL; more and the report reads SQL only.</summary>
    ReportLagRecheckLimit,
    /// <summary>Seconds after a change before the index is trusted to show it.</summary>
    ReportIndexVisibilitySeconds,
    /// <summary>Candidates asked of the index per round in the global search.</summary>
    GlobalSearchCandidateBatch,
    /// <summary>Most candidates one global search looks at.</summary>
    GlobalSearchMaxCandidates,
    /// <summary>Records with an unconfirmed change that every global search checks in SQL.</summary>
    GlobalSearchPendingLimit,
    /// <summary>Global search through SQL: most tables searched.</summary>
    GlobalSearchSqlMaxTables,
    /// <summary>Global search through SQL: most records taken from each table.</summary>
    GlobalSearchSqlPerTable,
}

/// <summary>
/// The central switchboard read from appsettings.json (<c>DataProviders</c>). A functionality's provider is, in order:
/// its own <c>DataProviders:{name}</c> if it says <c>Sql</c> or <c>AzureAiSearch</c>; else <c>DataProviders:Default</c> if that does; else the
/// older switches (<c>UseAzureAiForGridSearch</c>; <c>UseAzureAiForRelationships</c>, which follows it when unset). <c>Auto</c>, a blank or any
/// other text counts as "not set", so a file that lists every key with <c>Auto</c> behaves exactly as before.
/// </summary>
public sealed class DataProviderSettings
{
    public const string SectionName = "DataProviders";

    private readonly Dictionary<DataFeature, (DataProvider Provider, string Source)> _providers = [];
    private readonly Dictionary<DataLimit, int> _limits = [];

    /// <summary>The value of <see cref="DataLimit"/> when nothing is configured.</summary>
    public static int DefaultLimit(DataLimit limit) => limit switch
    {
        DataLimit.RelationshipMaxParents => 50,
        DataLimit.RelationshipMaxDocuments => 2000,
        DataLimit.ReportMaxHandOver => 2000,
        DataLimit.ReportLagRecheckLimit => 100,
        DataLimit.ReportIndexVisibilitySeconds => 5,
        DataLimit.GlobalSearchCandidateBatch => 100,
        DataLimit.GlobalSearchMaxCandidates => 1000,
        DataLimit.GlobalSearchPendingLimit => 200,
        DataLimit.GlobalSearchSqlMaxTables => 100,
        DataLimit.GlobalSearchSqlPerTable => 50,
        _ => throw new ArgumentOutOfRangeException(nameof(limit)),
    };

    /// <summary>Reads the settings through <paramref name="read"/> (a configuration lookup by key such as <c>DataProviders:ReportGrid</c>; null when absent).</summary>
    public static DataProviderSettings From(Func<string, string?> read)
    {
        var settings = new DataProviderSettings();

        // The older switches. The grid one is on when either spelling says true; the relationships one is the first spelling that says true or false.
        var legacyGrid = IsTrue(read("UseAzureAiForGridSearch")) || IsTrue(read("AzureAiSearch:UseAzureAiForGridSearch"));
        var legacyRelationships = ReadBool(read("UseAzureAiForRelationships")) ?? ReadBool(read("AzureAiSearch:UseAzureAiForRelationships")) ?? legacyGrid;
        var configuredDefault = Parse(read($"{SectionName}:Default"));

        foreach (var feature in Enum.GetValues<DataFeature>())
        {
            var explicitValue = Parse(read($"{SectionName}:{feature}"));
            if (explicitValue is { } own) { settings._providers[feature] = (own, $"{SectionName}:{feature}"); continue; }
            if (configuredDefault is { } fallback) { settings._providers[feature] = (fallback, $"{SectionName}:Default"); continue; }

            var (legacyOn, legacyName) = feature switch
            {
                DataFeature.ComputedFields or DataFeature.Lookup or DataFeature.Summary => (legacyRelationships, "UseAzureAiForRelationships"),
                // Global search had no switch: it always asked the index, and still does until it is set.
                DataFeature.GlobalSearch => (true, "built-in default"),
                _ => (legacyGrid, "UseAzureAiForGridSearch"),
            };
            settings._providers[feature] = (legacyOn ? DataProvider.AzureAiSearch : DataProvider.Sql, legacyName);
        }

        foreach (var limit in Enum.GetValues<DataLimit>())
        {
            var text = read($"{SectionName}:Limits:{limit}");
            settings._limits[limit] = int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
                ? value : DefaultLimit(limit);
        }
        return settings;
    }

    public DataProvider Of(DataFeature feature) => _providers[feature].Provider;

    /// <summary>Which setting decided <see cref="Of"/> (for logs and health output).</summary>
    public string SourceOf(DataFeature feature) => _providers[feature].Source;

    public int Limit(DataLimit limit) => _limits[limit];

    /// <summary>One line per functionality, e.g. <c>ReportGrid=AzureAiSearch (UseAzureAiForGridSearch)</c>.</summary>
    public IReadOnlyList<string> Describe() =>
        Enum.GetValues<DataFeature>().Select(f => $"{f}={_providers[f].Provider} ({_providers[f].Source})").ToList();

    /// <summary>Sql / AzureSql → Sql; AzureAiSearch / AiSearch / Search → AzureAiSearch; anything else (Auto, blank) → null (not set).</summary>
    public static DataProvider? Parse(string? text)
    {
        var key = new string((text ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return key switch
        {
            "sql" or "azuresql" or "database" or "db" => DataProvider.Sql,
            "azureaisearch" or "aisearch" or "ai" or "search" or "azuresearch" => DataProvider.AzureAiSearch,
            _ => null,
        };
    }

    private static bool? ReadBool(string? text) => bool.TryParse(text, out var value) ? value : null;
    private static bool IsTrue(string? text) => ReadBool(text) == true;
}

public static class DataProviderExtensions
{
    /// <summary>Whether <paramref name="feature"/> reads from Azure AI Search. A missing service (null) reads from SQL.</summary>
    public static bool UsesAzureAi(this IAzureSearchService? service, DataFeature feature) =>
        service is not null && service.ProviderFor(feature) == DataProvider.AzureAiSearch;

    /// <summary>The configured number, or its default when the service answers nothing (≤ 0).</summary>
    public static int Limit(this IAzureSearchService? service, DataLimit limit)
    {
        var value = service?.LimitFor(limit) ?? 0;
        return value > 0 ? value : DataProviderSettings.DefaultLimit(limit);
    }
}
