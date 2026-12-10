using System.Text.Json;
using FluentAssertions;
using PowerBase.Application.Import.Services;
using PowerBase.Application.Relationships;
using PowerBase.Domain.FieldSettings;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>An imported URL lookup gets its Quickbase link options on its display settings, next to the relationship wiring and any
/// display option it already has.</summary>
public class LookupUrlDisplayImportTests
{
    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };

    private static readonly string LookupJson = RelationshipFieldFactory.Serialize(new LookupSettings
    {
        RelationshipId = 7, ReferenceFid = 8, SourceTableId = 2, SourceFid = 6, SourceTypeCode = "Url", ResultTypeCode = "Url",
        DisplayAsLinkToParent = true, Display = new RelationshipDisplaySettings { DisplayBold = true },
    });

    [Fact]
    public void WithUrlDisplay_AddsTheLinkOptions_AndKeepsTheWiringAndOtherDisplayOptions()
    {
        var merged = PblSettingsApplier.WithUrlDisplay(LookupJson, new RelationshipDisplaySettings
        {
            LinkText = "Goals And Objectives 1", DisplayAsButton = true, HideProtocol = true, EmbedAsIframe = true, OpenTarget = "Popup",
        });

        var s = JsonSerializer.Deserialize<LookupSettings>(merged, ReadOpts)!;
        s.RelationshipId.Should().Be(7);
        s.SourceFid.Should().Be(6);
        s.DisplayAsLinkToParent.Should().BeTrue();
        s.Display!.DisplayBold.Should().BeTrue();
        s.Display.LinkText.Should().Be("Goals And Objectives 1");
        s.Display.DisplayAsButton.Should().BeTrue();
        s.Display.HideProtocol.Should().BeTrue();
        s.Display.EmbedAsIframe.Should().BeTrue();
        s.Display.OpenTarget.Should().Be("Popup");
    }

    [Fact]
    public void WithUrlDisplay_OnALookupWithNoDisplayYet()
    {
        var bare = RelationshipFieldFactory.Serialize(new LookupSettings { RelationshipId = 7, SourceFid = 6, ResultTypeCode = "Url" });

        var s = JsonSerializer.Deserialize<LookupSettings>(PblSettingsApplier.WithUrlDisplay(bare, new RelationshipDisplaySettings { LinkText = "Open" }), ReadOpts)!;

        s.Display!.LinkText.Should().Be("Open");
        s.RelationshipId.Should().Be(7);
    }
}
