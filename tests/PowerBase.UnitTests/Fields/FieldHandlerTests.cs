using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Fields.Commands.CreateField;
using PowerBase.Application.Fields.Common;
using PowerBase.Application.Fields.Queries.ListFields;
using PowerBase.Application.Fields.Settings;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.UnitTests.Fields;

public class FieldHandlerTests
{
    private readonly IAppTableRepository _tableRepo = Substitute.For<IAppTableRepository>();
    private readonly IAppFieldRepository _fieldRepo = Substitute.For<IAppFieldRepository>();
    private readonly IFieldTypeRepository _fieldTypeRepo = Substitute.For<IFieldTypeRepository>();
    private readonly ISchemaEngineService _schemaEngine = Substitute.For<ISchemaEngineService>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly IAuditRepository _auditRepo = Substitute.For<IAuditRepository>();
    private readonly IFormRepository _formRepo = Substitute.For<IFormRepository>();
    private readonly FieldSettingsValidatorRegistry _settingsRegistry = new(Array.Empty<IFieldSettingsValidator>());
    private readonly IFieldNameResolver _fieldNameResolver = Substitute.For<IFieldNameResolver>();
    private readonly FieldSettingsGuard _guard = new(
        Substitute.For<IAppRolePermissionRepository>(), Substitute.For<IRecordRepository>(),
        new FieldSettingsValidatorRegistry(Array.Empty<IFieldSettingsValidator>()));

    private static AppTable MakeTable(long id = 5) => new() { Id = id, PublicId = Guid.NewGuid(), Name = "T" };
    private static FieldType MakeFieldType() => new() { Id = 1, Code = "Text", SqlDataType = "NVARCHAR(500)" };

    public FieldHandlerTests()
    {
        _queryContext.TenantId.Returns(1L);
        _queryContext.UserId.Returns(1L);
        _formRepo.ListByTableAsync(Arg.Any<Guid>()).Returns(Array.Empty<Form>());
        // Default next FID for new user fields
        _fieldRepo.GetNextFidAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(6);
        PowerBase.UnitTests.Common.AtomicFieldCreateStub.Install(_schemaEngine, _fieldRepo);
    }

    private CreateFieldCommandHandler MakeSut() =>
        new(_tableRepo, _fieldRepo, _fieldTypeRepo, _schemaEngine, _queryContext, _auditRepo, _formRepo, _settingsRegistry, _fieldNameResolver, _guard);

    // --- CreateFieldCommandHandler ---

    [Fact]
    public async Task CreateField_ValidCommand_CreatesFieldWithItsColumnInOneUnit()
    {
        var table = MakeTable();
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.LabelExistsInTableAsync(table.Id, "Email", Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns(false);
        _fieldTypeRepo.GetByCodeAsync("Text").Returns(MakeFieldType());
        _fieldRepo.CreateAsync(Arg.Any<AppField>()).Returns((100L, Guid.NewGuid()));
        _fieldNameResolver.GenerateUniqueNameAsync(table.Id, "Email", false, Arg.Any<CancellationToken>()).Returns("C_email");

        var result = await MakeSut().HandleAsync(new CreateFieldCommand(table.PublicId, "Text", "Email", null, false));

        result.Id.Should().Be(100L);
        result.Name.Should().Be("C_email");
        result.Label.Should().Be("Email");
        // Physical column name is based on FID (6), not DB identity (100)
        result.PhysicalColumnName.Should().Be(PhysicalNaming.ColumnName(6));
        result.TypeCode.Should().Be("Text");
        // The row is inserted with its column name inside the create transaction: no separate update afterwards.
        await _schemaEngine.Received(1).CreateFieldWithColumnAsync(Arg.Any<AppTable>(), Arg.Any<AppField>(), Arg.Any<Func<System.Data.IDbTransaction, Task>>(), Arg.Any<CancellationToken>());
        await _fieldRepo.Received(1).CreateAsync(Arg.Is<AppField>(f => f.PhysicalColumnName == PhysicalNaming.ColumnName(6)), Arg.Any<System.Data.IDbTransaction>(), Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceive().UpdatePhysicalColumnNameAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // A field row without its column made every read that selects all of the table's fields fail with
    // "Invalid column name 'f_N'" (UAT Sessions table, 10 Dec 2026). The row and the column are now one unit: when the column
    // cannot be added the transaction rolls the row back, so there is nothing to delete afterwards.
    [Fact]
    public async Task CreateField_ColumnCannotBeAdded_LeavesNothingAndRethrowsTheOriginalError()
    {
        var table = MakeTable();
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.LabelExistsInTableAsync(table.Id, "Email", Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns(false);
        _fieldRepo.ListByTableAsync(table.Id, Arg.Any<CancellationToken>()).Returns(Array.Empty<AppField>());
        _fieldTypeRepo.GetByCodeAsync("Text").Returns(MakeFieldType());
        _fieldNameResolver.GenerateUniqueNameAsync(table.Id, "Email", false, Arg.Any<CancellationToken>()).Returns("C_email");
        var original = new InvalidOperationException("ALTER TABLE timed out");
        _schemaEngine.CreateFieldWithColumnAsync(Arg.Any<AppTable>(), Arg.Any<AppField>(), Arg.Any<Func<System.Data.IDbTransaction, Task>>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw original);

        var act = () => MakeSut().HandleAsync(new CreateFieldCommand(table.PublicId, "Text", "Email", null, false));

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(original);
        // Never inserted outside the transaction, so nothing to discard.
        await _fieldRepo.DidNotReceive().CreateAsync(Arg.Any<AppField>(), Arg.Any<CancellationToken>());
        await _fieldRepo.DidNotReceiveWithAnyArgs().DeleteAsync(default, default, default, default);
        await _tableRepo.DidNotReceive().SetDefaultRecordPickerFieldsAsync(Arg.Any<long>(), Arg.Any<long?>(), Arg.Any<long?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());
        await _formRepo.DidNotReceive().AppendFieldToLastSectionAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _auditRepo.DidNotReceiveWithAnyArgs().LogActivityAsync(default!, default!, default!);
    }

    // Two creates on one table used to read the same MAX(Fid)+1 outside any lock. The Fid is now read again inside the create
    // transaction (which holds the table's DDL lock), and that number is the one the field and its column get.
    [Fact]
    public async Task CreateField_FidIsReadAgainInsideTheCreateTransaction()
    {
        var table = MakeTable();
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.LabelExistsInTableAsync(table.Id, "Email", Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns(false);
        _fieldTypeRepo.GetByCodeAsync("Text").Returns(MakeFieldType());
        _fieldRepo.CreateAsync(Arg.Any<AppField>()).Returns((100L, Guid.NewGuid()));
        _fieldNameResolver.GenerateUniqueNameAsync(table.Id, "Email", false, Arg.Any<CancellationToken>()).Returns("C_email");
        _fieldRepo.GetNextFidAsync(table.Id, Arg.Any<System.Data.IDbTransaction>(), Arg.Any<CancellationToken>()).Returns(9);

        var result = await MakeSut().HandleAsync(new CreateFieldCommand(table.PublicId, "Text", "Email", null, false));

        result.PhysicalColumnName.Should().Be(PhysicalNaming.ColumnName(9));
        await _schemaEngine.Received(1).AddColumnAsync(Arg.Any<AppTable>(), Arg.Is<AppField>(f => f.Fid == 9), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateField_DuplicateLabel_ThrowsDuplicateException()
    {
        var table = MakeTable();
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.LabelExistsInTableAsync(table.Id, "Email", Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns(true);

        await MakeSut().Invoking(s => s.HandleAsync(new CreateFieldCommand(table.PublicId, "Text", "Email", null, false)))
            .Should().ThrowAsync<DuplicateException>();
    }

    [Fact]
    public async Task CreateField_InvalidTypeCode_ThrowsNotFoundException()
    {
        var table = MakeTable();
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.LabelExistsInTableAsync(table.Id, "File", Arg.Any<long?>(), Arg.Any<CancellationToken>()).Returns(false);
        _fieldTypeRepo.GetByCodeAsync("Blob", Arg.Any<CancellationToken>()).Returns((FieldType?)null);

        await MakeSut().Invoking(s => s.HandleAsync(new CreateFieldCommand(table.PublicId, "Blob", "File", null, false)))
            .Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task CreateField_EmptyLabel_ThrowsValidationException()
    {
        await MakeSut().Invoking(s => s.HandleAsync(new CreateFieldCommand(Guid.NewGuid(), "Text", "", null, false)))
            .Should().ThrowAsync<ValidationException>();
    }

    // --- ListFieldsQueryHandler ---

    [Fact]
    public async Task ListFields_ReturnsFieldsForTable()
    {
        var table = MakeTable();
        var fields = new List<PowerBase.Application.Common.Models.AppFieldListItemDto>
        {
            new() { Id = 1, Name = "C_name", Label = "Name" },
            new() { Id = 2, Name = "C_age", Label = "Age" },
        };
        _tableRepo.GetByPublicIdAsync(table.PublicId).Returns(table);
        _fieldRepo.ListByTablePagedAsync(table.Id, 1, 20, null, "name", false, null, Arg.Any<CancellationToken>()).Returns(fields);
        _fieldRepo.CountByTableAsync(table.Id, null, null, Arg.Any<CancellationToken>()).Returns(2);
        var sut = new ListFieldsQueryHandler(_tableRepo, _fieldRepo);

        var result = await sut.HandleAsync(new ListFieldsQuery(table.PublicId));

        result.Items.Should().HaveCount(2);
        result.Total.Should().Be(2);
    }
}
