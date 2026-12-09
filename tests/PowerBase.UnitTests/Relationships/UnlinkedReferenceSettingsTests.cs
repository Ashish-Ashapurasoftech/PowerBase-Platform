using System.Data;
using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.Commands.UpdateField;
using PowerBase.Application.Fields.Common;
using PowerBase.Application.Fields.Settings;
using PowerBase.Application.Fields.Versioning;
using PowerBase.Application.Relationships;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Relationships;

/// <summary>An unlinked reference field keeps its Reference settings under one reserved key, beside its new type's settings.</summary>
public class UnlinkedReferenceSettingsTests
{
    private const string Kept = """{"relationshipId":9,"originalFid":30,"filterDisabled":true}""";

    [Fact]
    public void Attach_KeepsTheNewTypesSettings_AndReadGivesTheReferenceSettingsBack()
    {
        var json = UnlinkedReferenceSettings.Attach("""{"displayBold":true}""", Kept);

        UnlinkedReferenceSettings.Read(json)!.OriginalFid.Should().Be(30);
        UnlinkedReferenceSettings.Strip(json).Should().Be("""{"displayBold":true}""");
        UnlinkedReferenceSettings.Strip(UnlinkedReferenceSettings.Attach(null, Kept)).Should().BeNull();
    }

    [Fact]
    public void Validators_IgnoreTheReservedKey()
    {
        var json = UnlinkedReferenceSettings.Attach("""{"displayBold":true}""", Kept);

        new TextSettingsValidator().Validate(json).Should().BeEmpty();
        new TextSettingsValidator().Validate("""{"somethingElse":1}""").Should().NotBeEmpty("other unknown properties are still refused");
    }

    [Fact]
    public void CarryOver_AddsTheKeptSettings_OnlyWhenTheNewSettingsHaveNone()
    {
        var from = UnlinkedReferenceSettings.Attach(null, Kept);

        UnlinkedReferenceSettings.Read(UnlinkedReferenceSettings.CarryOver(from, """{"noWrap":true}"""))!.OriginalFid.Should().Be(30);
        UnlinkedReferenceSettings.CarryOver("""{"noWrap":true}""", """{"displayBold":true}""").Should().Be("""{"displayBold":true}""");
    }

    [Fact]
    public async Task FieldPageSave_OfAnUnlinkedField_KeepsTheReferenceSettings()
    {
        var tableRepo = Substitute.For<IAppTableRepository>();
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        var queryContext = Substitute.For<IQueryContext>();
        var uow = Substitute.For<ITenantUnitOfWork>();
        uow.Transaction.Returns((IDbTransaction?)null);
        var table = new AppTable { Id = 5, PublicId = Guid.NewGuid(), Name = "Task" };
        var field = new AppField
        {
            Id = 42, PublicId = Guid.NewGuid(), AppTableId = table.Id, TypeCode = "Text", Label = "Client", IsSearchable = true, IsReportable = true,
            Settings = UnlinkedReferenceSettings.Attach(null, Kept),
        };
        tableRepo.GetByPublicIdAsync(table.PublicId, Arg.Any<CancellationToken>()).Returns(table);
        fieldRepo.GetByPublicIdAsync(field.PublicId, Arg.Any<CancellationToken>()).Returns(field);
        string? saved = null;
        fieldRepo.UpdateAsync(
                field.PublicId, table.Id, Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<string?>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(),
                Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Do<string?>(s => saved = s),
                Arg.Any<CancellationToken>(), Arg.Any<IDbTransaction?>())
            .Returns(1);
        var handler = new UpdateFieldCommandHandler(
            tableRepo, fieldRepo, Substitute.For<IRecordRepository>(), Substitute.For<IAuditRepository>(), Substitute.For<ISchemaEngineService>(),
            new FieldSettingsGuard(Substitute.For<IAppRolePermissionRepository>(), Substitute.For<IRecordRepository>(),
                new FieldSettingsValidatorRegistry([new TextSettingsValidator()])),
            new FieldVersionService(Substitute.For<IFieldVersionRepository>(), queryContext),
            uow, Substitute.For<IFieldTypeRepository>(), Substitute.For<IMessagePublisher>(), queryContext, Substitute.For<IAzureSearchService>(),
            Substitute.For<IRelationshipRepository>());

        await handler.HandleAsync(new UpdateFieldCommand(table.PublicId, field.PublicId, "Client", null, false, null, true, true, true, true, true,
            false, false, false, """{"displayBold":true}""", "bold"));

        UnlinkedReferenceSettings.Read(saved)!.OriginalFid.Should().Be(30);
        saved.Should().Contain("displayBold");
    }
}
