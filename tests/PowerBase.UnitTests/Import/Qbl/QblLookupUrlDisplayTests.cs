using FluentAssertions;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import.Qbl;

/// <summary>A Quickbase lookup of a URL field has its own link options (link text, "Don't show 'http://'" = Abbreviate, display as a button,
/// embed as iframe, open target) — checked live 10 Dec 2026. The converter carries them onto the lookup, so an imported lookup shows the
/// same link (e.g. a "Goals And Objectives 1" button) instead of the full address.</summary>
public class QblLookupUrlDisplayTests
{
    private static QblConversionResult Convert(string yaml) => QblToPblConverter.Convert(QblSerializer.Deserialize(yaml));

    private const string App = """
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Tables:
              $Table_Programs:
                Type: QB::Table
                Properties:
                  Name: Programs
                Fields:
                  $Field_Record_ID:
                    Type: QB::Field::RecordID
                    Id: 3
                  $Field_Goals:
                    Type: QB::Field::URL
                    Id: 6
                    Properties:
                      Label: Goals
                Relationships:
                  $Relationship_to_Sessions_1:
                    Type: QB::Relationship::Parent
                    Properties:
                      Child: !Ref
                        Table: $Table_Sessions
                        Relationship: $Relationship_to_Programs
              $Table_Sessions:
                Type: QB::Table
                Properties:
                  Name: Sessions
                Fields:
                  $Field_Program:
                    Type: QB::Field::Reference
                    Id: 8
                    Properties:
                      Label: Program
                      Reference:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Programs
                  $Field_Goals_Lookup:
                    Type: QB::Field::Lookup
                    Id: 9
                    Properties:
                      Label: Goals And Objectives 1
                      LinkText: Goals And Objectives 1
                      DisplayAsButton: true
                      EmbedAsIframe: true
                      Abbreviate: true
                      Target: Popup
                      Lookup:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Programs
                        TargetField: !Ref
                          Field: $Field_Goals
                  $Field_Plain_Lookup:
                    Type: QB::Field::Lookup
                    Id: 10
                    Properties:
                      Label: Goals Address
                      Lookup:
                        Relationship: !Ref
                          Relationship: $Relationship_to_Programs
                        TargetField: !Ref
                          Field: $Field_Goals
                Relationships:
                  $Relationship_to_Programs:
                    Type: QB::Relationship::Child
                    Properties:
                      Parent: !Ref
                        Table: $Table_Programs
                        Relationship: $Relationship_to_Sessions_1
        """;

    [Fact]
    public void Convert_UrlLookup_CarriesItsOwnLinkOptions()
    {
        var lookup = Convert(App).Document.Relationships.Single().Lookups.Single(l => l.SourceId == 9);

        lookup.UrlDisplay.Should().NotBeNull();
        lookup.UrlDisplay!.LinkText.Should().Be("Goals And Objectives 1");
        lookup.UrlDisplay.DisplayAsButton.Should().BeTrue();
        lookup.UrlDisplay.EmbedAsIframe.Should().BeTrue();
        lookup.UrlDisplay.HideProtocol.Should().BeTrue();
        lookup.UrlDisplay.OpenTarget.Should().Be("Popup");
    }

    [Fact]
    public void Convert_LookupWithoutLinkOptions_HasNone()
    {
        Convert(App).Document.Relationships.Single().Lookups.Single(l => l.SourceId == 10).UrlDisplay.Should().BeNull();
    }

    [Fact]
    public void Convert_UrlLookupAbbreviate_IsNoLongerReportedAsNotCarried()
    {
        Convert(App).Issues.Should().NotContain(i => i.Message.Contains("Abbreviate") && i.Message.Contains("Goals And Objectives 1"));
    }
}
