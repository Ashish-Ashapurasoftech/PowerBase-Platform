using NSubstitute;
using PowerBase.Application.Common.Configurations;
using PowerBase.Application.Common.Interfaces;

namespace PowerBase.UnitTests;

/// <summary>Test shorthand for the DataProviders setting of a substituted <see cref="IAzureSearchService"/> (an unconfigured one answers Sql for everything).</summary>
public static class AzureSearchTestExtensions
{
    private static readonly DataFeature[] RelationshipFeatures = [DataFeature.ComputedFields, DataFeature.Lookup, DataFeature.Summary];

    /// <summary>
    /// The two old switches in one call: <paramref name="grid"/> for the report page, filters, quick search, global search and pipeline steps;
    /// <paramref name="relationships"/> for stored Lookup / Summary / Formula values (follows <paramref name="grid"/> when null).
    /// </summary>
    public static void UseAzure(this IAzureSearchService service, bool grid, bool? relationships = null)
    {
        var relationshipOn = relationships ?? grid;
        service.ProviderFor(Arg.Any<DataFeature>()).Returns(call =>
            (RelationshipFeatures.Contains(call.Arg<DataFeature>()) ? relationshipOn : grid) ? DataProvider.AzureAiSearch : DataProvider.Sql);
    }

    /// <summary>One functionality set to a provider, the others left as they are.</summary>
    public static void UseProvider(this IAzureSearchService service, DataFeature feature, DataProvider provider) =>
        service.ProviderFor(feature).Returns(provider);
}
