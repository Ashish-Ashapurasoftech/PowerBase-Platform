using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.TypeConversion;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Fields.TypeConversion;

public class RelationshipFieldFactsTests
{
    private readonly IRelationshipRepository _rels = Substitute.For<IRelationshipRepository>();
    private readonly IAppTableRepository _tables = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fields = Substitute.For<IAppFieldRepository>();
    private static readonly AppTable Child = new() { Id = 1, Name = "Child" };

    private Task<FieldConversionConstraints> Apply(AppField field, params AppField[] tableFields) =>
        RelationshipFieldFacts.ApplyAsync(FieldConversionConstraints.None, Child, field, tableFields, _rels, _tables, _fields, CancellationToken.None);

    private static AppField Lookup(string json) => new() { Id = 100, AppTableId = 1, Fid = 20, TypeCode = "Lookup", Settings = json };

    [Fact]
    public async Task LookupOfEncryptedSource_IsBlocked()
    {
        _fields.GetByFidInTableAsync(2, 10, Arg.Any<CancellationToken>())
            .Returns(new AppField { Id = 5, AppTableId = 2, Fid = 10, TypeCode = "Text", IsEncrypted = true });
        var c = await Apply(Lookup("""{"sourceTableId":2,"sourceFid":10,"resultTypeCode":"Text"}"""));
        c.Role.Should().Be(RelationshipRole.Lookup);
        c.ValueTypeCode.Should().Be("Text");
        c.RoleBlockedReason.Should().Be("This lookup's source field is encrypted; its values can't be kept as plain data yet.");
    }

    [Fact]
    public async Task MultiSelectLookup_IsBlocked()
    {
        var c = await Apply(Lookup("""{"sourceTableId":2,"sourceFid":10,"resultTypeCode":"MultiSelect"}"""));
        c.RoleBlockedReason.Should().Be("A multi-select lookup can't change type (Quickbase doesn't allow it either).");
    }

    [Fact]
    public async Task CombinedTextSummary_IsBlocked()
    {
        var f = new AppField { Id = 101, AppTableId = 1, Fid = 21, TypeCode = "Summary", Settings = """{"function":"CombinedText"}""" };
        var c = await Apply(f);
        c.Role.Should().Be(RelationshipRole.Summary);
        c.RoleBlockedReason.Should().Be("A Combined Text summary can't change type.");
    }

    [Fact]
    public async Task ReportLink_ValueType_IsSourceFieldsType_OrNumberForRecordId()
    {
        var src = new AppField { Id = 7, AppTableId = 1, Fid = 8, TypeCode = "Currency" };
        var link = new AppField { Id = 102, AppTableId = 1, Fid = 22, TypeCode = "ReportLink", Settings = """{"sourceFid":8}""" };
        (await Apply(link, src, link)).ValueTypeCode.Should().Be("Currency");

        var recId = new AppField { Id = 102, AppTableId = 1, Fid = 22, TypeCode = "ReportLink", Settings = "{}" };
        var c = await Apply(recId, src, recId);
        c.Role.Should().Be(RelationshipRole.ReportLink);
        c.ValueTypeCode.Should().Be("Number");
    }

    [Fact]
    public async Task Reference_KeyType_UsesDisplayKey_ThenTableKey()
    {
        var reference = new AppField { Id = 103, AppTableId = 1, Fid = 23, TypeCode = "Reference" };
        var rel = new Relationship { Id = 9, ParentTableId = 2, ChildTableId = 1, ReferenceFid = 23, DisplayKeyFieldId = 50 };
        _rels.ListByChildTableAsync(1, Arg.Any<CancellationToken>()).Returns(new[] { rel });
        _tables.GetByIdAsync(2, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = 2, KeyFieldId = 60 });
        _fields.GetByIdInTableAsync(50, 2, Arg.Any<CancellationToken>()).Returns(new AppField { Id = 50, TypeCode = "Date" });
        _fields.GetByIdInTableAsync(60, 2, Arg.Any<CancellationToken>()).Returns(new AppField { Id = 60, TypeCode = "Text" });

        var c = await Apply(reference);
        c.Role.Should().Be(RelationshipRole.Reference);
        c.ReferenceKeyTypeCode.Should().Be("Date");

        rel.DisplayKeyFieldId = null;
        (await Apply(reference)).ReferenceKeyTypeCode.Should().Be("Text");

        _tables.GetByIdAsync(2, Arg.Any<CancellationToken>()).Returns(new AppTable { Id = 2, KeyFieldId = null });
        (await Apply(reference)).ReferenceKeyTypeCode.Should().Be("Number");
    }

    [Fact]
    public async Task Reference_WithoutItsRelationship_IsBlocked()
    {
        var reference = new AppField { Id = 104, AppTableId = 1, Fid = 24, TypeCode = "Reference" };
        _rels.ListByChildTableAsync(1, Arg.Any<CancellationToken>()).Returns(Array.Empty<Relationship>());

        var c = await Apply(reference);

        c.Role.Should().Be(RelationshipRole.Reference);
        c.RoleBlockedReason.Should().Be("This reference's relationship is missing; it can't change type.");
    }

    [Fact]
    public async Task TextFieldThatIsARelationshipsReference_IsUnlinkedReference()
    {
        var unlinked = new AppField { Id = 105, AppTableId = 1, Fid = 25, TypeCode = "Text" };
        var rel = new Relationship { Id = 9, ParentTableId = 2, ChildTableId = 1, ReferenceFieldId = 105, ReferenceFid = 25, DisplayKeyFieldId = 50 };
        _rels.ListByChildTableAsync(1, Arg.Any<CancellationToken>()).Returns(new[] { rel });
        _fields.GetByIdInTableAsync(50, 2, Arg.Any<CancellationToken>()).Returns(new AppField { Id = 50, TypeCode = "Date" });

        var c = await Apply(unlinked, unlinked);

        c.Role.Should().Be(RelationshipRole.UnlinkedReference);
        c.ReferenceKeyTypeCode.Should().Be("Date");
        c.RoleBlockedReason.Should().BeNull();
    }

    [Fact]
    public async Task TextFieldThatIsNoRelationshipsReference_StaysRoleNone()
    {
        var plain = new AppField { Id = 106, AppTableId = 1, Fid = 26, TypeCode = "Text" };
        _rels.ListByChildTableAsync(1, Arg.Any<CancellationToken>())
            .Returns(new[] { new Relationship { Id = 9, ParentTableId = 2, ChildTableId = 1, ReferenceFieldId = 999, ReferenceFid = 99 } });

        (await Apply(plain, plain)).Role.Should().Be(RelationshipRole.None);
    }

    private const long ClientTableId = 200;

    private static string Camel(object o) =>
        System.Text.Json.JsonSerializer.Serialize(o, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });

    private static AppField RefField(int fid, long id, object settings) =>
        new() { Id = id, AppTableId = 1, Fid = fid, Name = $"Ref {fid}", TypeCode = "Reference", Settings = Camel(settings) };

    private void RelationshipFor(AppField reference) =>
        _rels.ListByChildTableAsync(1, Arg.Any<CancellationToken>()).Returns(new[]
            { new Relationship { Id = 9, ParentTableId = 2, ChildTableId = 1, ReferenceFid = reference.Fid ?? 0, ReferenceFieldId = reference.Id } });

    [Fact]
    public async Task HiddenReferenceOfLookupAsReference_IsBlocked()
    {
        var hidden = RefField(8, 80, new PowerBase.Domain.FieldSettings.ReferenceSettings { RelationshipId = 9, ParentTableId = 2, SourceLookupFid = 7 });
        RelationshipFor(hidden);

        var c = await Apply(hidden, hidden);

        c.Role.Should().Be(RelationshipRole.Reference);
        c.RoleBlockedReason.Should().Be("'Ref 8' is worked out from a lookup field used as a reference; its type can't be changed.");
    }

    [Fact]
    public async Task UpstreamReferenceOfLookupAsReference_IsBlocked()
    {
        var upstream = RefField(6, 60, new PowerBase.Domain.FieldSettings.ReferenceSettings { RelationshipId = 9, ParentTableId = ClientTableId });
        var lookup = new AppField
        {
            Id = 70, AppTableId = 1, Fid = 7, Name = "Client - Name", TypeCode = "Lookup",
            Settings = Camel(new PowerBase.Domain.FieldSettings.LookupSettings
                { RelationshipId = 9, ReferenceFid = 6, SourceTableId = ClientTableId, SourceFid = 30, SourceTypeCode = "Text", UsedAsReferenceFid = 8 }),
        };
        RelationshipFor(upstream);

        var c = await Apply(upstream, upstream, lookup);

        c.Role.Should().Be(RelationshipRole.Reference);
        c.RoleBlockedReason.Should().Be("'Ref 6' is used by a lookup field that is the reference of another relationship. Delete that relationship before changing its type.");
    }

    [Fact]
    public async Task ReferenceNoLookupAsReferenceUses_IsNotBlocked()
    {
        var plainRef = RefField(6, 60, new PowerBase.Domain.FieldSettings.ReferenceSettings { RelationshipId = 9, ParentTableId = ClientTableId });
        RelationshipFor(plainRef);

        (await Apply(plainRef, plainRef)).RoleBlockedReason.Should().BeNull();
    }

    // ---- multi-value / compound values can't be frozen (they'd be stored as raw ids / JSON) ----------------------

    [Fact]
    public async Task MultiUserLookup_IsBlocked()
    {
        var c = await Apply(Lookup("""{"sourceTableId":2,"sourceFid":10,"resultTypeCode":"MultiUser"}"""));
        c.ValueTypeCode.Should().Be("MultiUser");
        c.RoleBlockedReason.Should().Be("This field's values (MultiUser) can't be kept as plain data.");
    }

    [Fact]
    public async Task LookupOfListUserFormula_IsBlockedAsMultiUser()
    {
        var c = await Apply(Lookup("""{"sourceTableId":2,"sourceFid":10,"sourceTypeCode":"Formula_ListUser"}"""));
        c.RoleBlockedReason.Should().Be("This field's values (MultiUser) can't be kept as plain data.");
    }

    [Fact]
    public async Task AddressLookup_IsBlocked()
    {
        _fields.GetByFidInTableAsync(2, 10, Arg.Any<CancellationToken>())
            .Returns(new AppField { Id = 5, AppTableId = 2, Fid = 10, TypeCode = "Address" });
        var c = await Apply(Lookup("""{"sourceTableId":2,"sourceFid":10,"sourceTypeCode":"Address","resultTypeCode":"Address"}"""));
        c.RoleBlockedReason.Should().Be("This field's values (Address) can't be kept as plain data.");
    }

    [Fact]
    public async Task LookupOfOneAddressPart_IsText_NotBlocked()
    {
        var c = await Apply(Lookup("""{"sourceTableId":2,"sourceFid":10,"sourceTypeCode":"Address","sourceSubField":"city"}"""));
        c.ValueTypeCode.Should().Be("Text");
        c.RoleBlockedReason.Should().BeNull();
    }

    [Fact]
    public async Task ReportLink_WithAddressSource_IsBlocked()
    {
        var src = new AppField { Id = 7, AppTableId = 1, Fid = 8, TypeCode = "Address" };
        var link = new AppField { Id = 102, AppTableId = 1, Fid = 22, TypeCode = "ReportLink", Settings = """{"sourceFid":8}""" };
        var c = await Apply(link, src, link);
        c.Role.Should().Be(RelationshipRole.ReportLink);
        c.RoleBlockedReason.Should().Be("This field's values (Address) can't be kept as plain data.");
    }

    [Fact]
    public async Task ReportLink_WithEncryptedSource_IsBlocked()
    {
        var src = new AppField { Id = 7, AppTableId = 1, Fid = 8, TypeCode = "Text", IsEncrypted = true };
        var link = new AppField { Id = 102, AppTableId = 1, Fid = 22, TypeCode = "ReportLink", Settings = """{"sourceFid":8}""" };
        var c = await Apply(link, src, link);
        c.RoleBlockedReason.Should().Be("This report link's source field is encrypted; its values can't be kept as plain data yet.");
    }

    [Fact]
    public async Task ReportLink_WithLookupSourceOfAnEncryptedField_IsBlocked()
    {
        _fields.GetByFidInTableAsync(2, 10, Arg.Any<CancellationToken>())
            .Returns(new AppField { Id = 5, AppTableId = 2, Fid = 10, TypeCode = "Text", IsEncrypted = true });
        var src = new AppField { Id = 7, AppTableId = 1, Fid = 8, TypeCode = "Lookup",
            Settings = """{"sourceTableId":2,"sourceFid":10,"resultTypeCode":"Text"}""" };
        var link = new AppField { Id = 102, AppTableId = 1, Fid = 22, TypeCode = "ReportLink", Settings = """{"sourceFid":8}""" };
        var c = await Apply(link, src, link);
        c.RoleBlockedReason.Should().Be("This report link's source field is encrypted; its values can't be kept as plain data yet.");
    }

    [Fact]
    public async Task ReportLink_WithPlainSource_IsNotBlocked()
    {
        var src = new AppField { Id = 7, AppTableId = 1, Fid = 8, TypeCode = "Text" };
        var link = new AppField { Id = 102, AppTableId = 1, Fid = 22, TypeCode = "ReportLink", Settings = """{"sourceFid":8}""" };
        (await Apply(link, src, link)).RoleBlockedReason.Should().BeNull();
    }

    // ---- summaries of encrypted values ------------------------------------------------------------------------------

    private const string EncryptedSummaryReason = "This summary's field is encrypted; its values can't be kept as plain data yet.";

    private static AppField Summary(string function) => new()
    {
        Id = 101, AppTableId = 1, Fid = 21, TypeCode = "Summary",
        Settings = $$"""{"function":"{{function}}","childTableId":3,"targetFid":9,"targetTypeCode":"Text","resultTypeCode":"Text"}""",
    };

    private void ChildFieldIsEncrypted() =>
        _fields.GetByFidInTableAsync(3, 9, Arg.Any<CancellationToken>())
            .Returns(new AppField { Id = 9, AppTableId = 3, Fid = 9, TypeCode = "Text", IsEncrypted = true });

    [Fact]
    public async Task SummaryMaxOfAnEncryptedField_IsBlocked()
    {
        ChildFieldIsEncrypted();
        (await Apply(Summary("Max"))).RoleBlockedReason.Should().Be(EncryptedSummaryReason);
    }

    [Fact]
    public async Task SummaryMaxOfALookupOfAnEncryptedField_IsBlocked()
    {
        _fields.GetByFidInTableAsync(3, 9, Arg.Any<CancellationToken>()).Returns(new AppField
        {
            Id = 9, AppTableId = 3, Fid = 9, TypeCode = "Lookup", Settings = """{"sourceTableId":2,"sourceFid":10,"resultTypeCode":"Text"}""",
        });
        _fields.GetByFidInTableAsync(2, 10, Arg.Any<CancellationToken>())
            .Returns(new AppField { Id = 5, AppTableId = 2, Fid = 10, TypeCode = "Text", IsEncrypted = true });

        (await Apply(Summary("Max"))).RoleBlockedReason.Should().Be(EncryptedSummaryReason);
    }

    [Theory]
    [InlineData("Count")]
    [InlineData("DistinctCount")]
    public async Task SummaryCountOfAnEncryptedField_IsNotBlocked(string function)
    {
        // A count reveals no value of the encrypted field.
        ChildFieldIsEncrypted();
        var f = Summary(function);
        f.Settings = f.Settings!.Replace("\"resultTypeCode\":\"Text\"", "\"resultTypeCode\":\"Number\"");

        (await Apply(f)).RoleBlockedReason.Should().BeNull();
    }

    [Fact]
    public async Task SummaryMaxOfAPlainField_IsNotBlocked()
    {
        _fields.GetByFidInTableAsync(3, 9, Arg.Any<CancellationToken>())
            .Returns(new AppField { Id = 9, AppTableId = 3, Fid = 9, TypeCode = "Text" });
        (await Apply(Summary("Max"))).RoleBlockedReason.Should().BeNull();
    }

    [Fact]
    public async Task ReportLink_WithASummarySourceOfAnEncryptedField_IsBlocked()
    {
        ChildFieldIsEncrypted();
        var src = Summary("Max");
        src.Id = 7; src.Fid = 8;
        var link = new AppField { Id = 102, AppTableId = 1, Fid = 22, TypeCode = "ReportLink", Settings = """{"sourceFid":8}""" };

        (await Apply(link, src, link)).RoleBlockedReason
            .Should().Be("This report link's source field is encrypted; its values can't be kept as plain data yet.");
    }

    [Fact]
    public async Task Summary_WithRangeValue_IsBlocked()
    {
        var f = new AppField { Id = 101, AppTableId = 1, Fid = 21, TypeCode = "Summary", Settings = """{"function":"Max","resultTypeCode":"DateRange"}""" };
        (await Apply(f)).RoleBlockedReason.Should().Be("This field's values (DateRange) can't be kept as plain data.");
    }

    // ---- the settings a computed value is read with are its source field's ---------------------------------------

    [Fact]
    public async Task Lookup_ValueSourceSettings_AreTheRootSourceFieldsSettings_ThroughAChain()
    {
        // Child lookup (fid 20) -> lookup in table 2 (fid 10) -> Duration in table 3 (fid 4), shown in Days.
        _fields.GetByFidInTableAsync(2, 10, Arg.Any<CancellationToken>()).Returns(new AppField
        {
            Id = 5, AppTableId = 2, Fid = 10, TypeCode = "Lookup", Settings = """{"sourceTableId":3,"sourceFid":4}""",
        });
        _fields.GetByFidInTableAsync(3, 4, Arg.Any<CancellationToken>())
            .Returns(new AppField { Id = 6, AppTableId = 3, Fid = 4, TypeCode = "Duration", Settings = """{"display":"Days"}""" });

        var c = await Apply(Lookup("""{"sourceTableId":2,"sourceFid":10,"sourceTypeCode":"Lookup"}"""));

        c.ValueTypeCode.Should().Be("Duration");   // no saved result type: read from the root source
        c.ValueSourceSettingsJson.Should().Be("""{"display":"Days"}""");
        c.RoleBlockedReason.Should().BeNull();
    }

    [Fact]
    public async Task Lookup_WithUnknownValueType_IsBlocked()
    {
        // No saved result type, a Summary source, and the source can't be loaded: its value type can't be told.
        var c = await Apply(Lookup("""{"sourceTableId":2,"sourceFid":10,"sourceTypeCode":"Summary"}"""));
        c.ValueTypeCode.Should().BeNull();
        c.RoleBlockedReason.Should().Be("This lookup's value type is unknown; it can't change type.");
    }

    [Fact]
    public async Task ReportLink_ValueSourceSettings_AreTheSourceFieldsSettings()
    {
        var src = new AppField { Id = 7, AppTableId = 1, Fid = 8, TypeCode = "Duration", Settings = """{"display":"Hours"}""" };
        var link = new AppField { Id = 102, AppTableId = 1, Fid = 22, TypeCode = "ReportLink", Settings = """{"sourceFid":8}""" };
        var c = await Apply(link, src, link);
        c.ValueTypeCode.Should().Be("Duration");
        c.ValueSourceSettingsJson.Should().Be("""{"display":"Hours"}""");
    }
}
