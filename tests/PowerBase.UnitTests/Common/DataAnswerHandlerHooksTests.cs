using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Caching;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Common.Models;
using PowerBase.Application.Formulas;
using PowerBase.Application.Records.Queries.GetDistinctFieldValues;
using PowerBase.Application.Relationships;
using PowerBase.Application.Relationships.Queries;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Common;

/// <summary>
/// What the distinct-values and Reference-picker handlers tell the shared answer cache through the open read scope (see
/// <see cref="IDataAnswerCache"/>): answers that show decrypted values, or a picker based on a report or a lookup, are kept out of it;
/// user names get only the short lifetime; an ordinary list is left alone. With no scope open (no cache learning) nothing happens.
/// </summary>
public class DataAnswerHandlerHooksTests
{
    private readonly AppTable _table = new() { Id = 10, AppId = 3, PublicId = Guid.NewGuid(), Name = "Clients" };
    private readonly IRecordRepository _recordRepo = Substitute.For<IRecordRepository>();
    private readonly IAppRepository _appRepo = Substitute.For<IAppRepository>();
    private bool _appEncrypted;

    private static AppField Field(int fid, string type, bool encrypted = false) =>
        new() { Id = 100 + fid, Fid = fid, Name = $"F{fid}", TypeCode = type, IsEncrypted = encrypted, IsReportable = true };

    public DataAnswerHandlerHooksTests()
    {
        _appRepo.GetByIdAsync(3, Arg.Any<CancellationToken>()).Returns(_ => new App { Id = 3, IsEncrypted = _appEncrypted });
        _recordRepo.GetDistinctFieldValuesAsync(default!, default!, default)
            .ReturnsForAnyArgs(((IReadOnlyList<string>)new List<string>(), false));
        _recordRepo.SearchForReferenceAsync(default!, default!, default, default, default, default, default, default, default, default, default, default, default, default, default)
            .ReturnsForAnyArgs(new List<ReferenceOption>());
    }

    // ---- distinct values ----------------------------------------------------------------------------------------------------------

    private GetDistinctFieldValuesQueryHandler Distinct(List<AppField> fields, bool withApp = true)
    {
        var tableRepo = Substitute.For<IAppTableRepository>();
        tableRepo.GetByPublicIdAsync(_table.PublicId, Arg.Any<CancellationToken>()).Returns(_table);
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        fieldRepo.ListByTableAsync(_table.Id, Arg.Any<CancellationToken>()).Returns(fields);
        var enforcer = Substitute.For<IRolePermissionEnforcer>();
        enforcer.GetTableAccessAsync(_table, fields, Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext { Unrestricted = false, ViewScope = RecordScopes.AllRecords, VisibleFields = fields });
        return new GetDistinctFieldValuesQueryHandler(tableRepo, fieldRepo, _recordRepo, Substitute.For<IUserRepository>(), enforcer,
            Substitute.For<IRelationalProjector>(), Substitute.For<IFormulaProjector>(), appRepo: withApp ? _appRepo : null);
    }

    private async Task<(bool Incomplete, bool ShortLived)> AskDistinctAsync(GetDistinctFieldValuesQueryHandler handler, int fid)
    {
        using var scope = ReportReadScope.Begin();
        await handler.HandleAsync(new GetDistinctFieldValuesQuery(_table.PublicId, fid));
        return (ReportReadScope.Current!.Incomplete, ReportReadScope.Current.ShortLived);
    }

    [Fact]
    public async Task Distinct_values_of_an_ordinary_field_are_left_for_the_cache()
    {
        var (incomplete, shortLived) = await AskDistinctAsync(Distinct([Field(6, "Text")]), 6);
        incomplete.Should().BeFalse();
        shortLived.Should().BeFalse();
    }

    [Fact]
    public async Task Distinct_values_of_an_encrypted_field_are_kept_out_of_the_cache()
    {
        (await AskDistinctAsync(Distinct([Field(6, "Text", encrypted: true)]), 6)).Incomplete.Should().BeTrue();
    }

    [Fact]
    public async Task Distinct_values_in_an_encrypted_app_are_kept_out_of_the_cache_except_for_types_the_encryption_leaves_alone()
    {
        _appEncrypted = true;
        var handler = Distinct([Field(6, "Text"), Field(7, "Number")]);
        (await AskDistinctAsync(handler, 6)).Incomplete.Should().BeTrue();
        (await AskDistinctAsync(handler, 7)).Incomplete.Should().BeFalse("numbers are stored in the clear");
    }

    [Fact]
    public async Task Without_the_app_the_answer_is_assumed_to_be_encrypted()
    {
        (await AskDistinctAsync(Distinct([Field(6, "Text")], withApp: false), 6)).Incomplete.Should().BeTrue();
    }

    [Theory]
    [InlineData("User")]
    [InlineData("MultiUser")]
    public async Task Distinct_user_lists_keep_only_the_short_lifetime(string type)
    {
        var (incomplete, shortLived) = await AskDistinctAsync(Distinct([Field(6, type)]), 6);
        incomplete.Should().BeFalse("they can be cached");
        shortLived.Should().BeTrue("a renamed user is seen by no table version");
    }

    [Fact]
    public async Task Distinct_values_without_a_read_scope_need_no_app_lookup()
    {
        await Distinct([Field(6, "Text", encrypted: true)]).HandleAsync(new GetDistinctFieldValuesQuery(_table.PublicId, 6));
        ReportReadScope.Current.Should().BeNull();
        await _appRepo.DidNotReceiveWithAnyArgs().GetByIdAsync(default);
    }

    // ---- Reference picker options -------------------------------------------------------------------------------------------------

    private readonly Relationship _rel = new() { Id = 1, PublicId = Guid.NewGuid(), ParentTableId = 10, ChildTableId = 20, ReferenceFieldId = 205 };
    private static readonly Guid Element = Guid.NewGuid();

    private GetParentOptionsQueryHandler Picker(List<AppField> parentFields, RecordPickerElementDto? element = null)
    {
        var parent = new AppTable
        {
            Id = 10, AppId = 3, PublicId = Guid.NewGuid(), Name = "Clients",
            DefaultRecordPickerField1Id = parentFields[0].Id,
        };
        var tableRepo = Substitute.For<IAppTableRepository>();
        tableRepo.GetByIdAsync(10, Arg.Any<CancellationToken>()).Returns(parent);
        var fieldRepo = Substitute.For<IAppFieldRepository>();
        fieldRepo.ListByTableAsync(10, Arg.Any<CancellationToken>()).Returns(parentFields);
        fieldRepo.ListByTableAsync(20, Arg.Any<CancellationToken>()).Returns(new List<AppField> { new() { Id = 205, Fid = 9, Name = "Client", TypeCode = "Reference" } });
        var relRepo = Substitute.For<IRelationshipRepository>();
        relRepo.GetByPublicIdAsync(_rel.PublicId, Arg.Any<CancellationToken>()).Returns(_rel);
        var enforcer = Substitute.For<IRolePermissionEnforcer>();
        enforcer.GetTableAccessAsync(parent, Arg.Any<IReadOnlyList<AppField>>(), Arg.Any<CancellationToken>())
            .Returns(new TableAccessContext { Unrestricted = true });
        var forms = Substitute.For<IFormRepository>();
        forms.GetRecordPickerElementAsync(Element, Arg.Any<CancellationToken>()).Returns(element);
        return new GetParentOptionsQueryHandler(tableRepo, fieldRepo, relRepo, _recordRepo, Substitute.For<IRelationalProjector>(),
            Substitute.For<IFormulaProjector>(), Substitute.For<IQueryContext>(), enforcer, forms, appRepo: _appRepo);
    }

    private async Task<(bool Incomplete, bool ShortLived)> AskPickerAsync(GetParentOptionsQueryHandler handler, Guid? elementId = null)
    {
        using var scope = ReportReadScope.Begin();
        await handler.HandleAsync(_rel.PublicId, null, 50, null, null, elementId);
        return (ReportReadScope.Current!.Incomplete, ReportReadScope.Current.ShortLived);
    }

    private static RecordPickerElementDto ChoiceOf(string? mode) =>
        new() { AppTableId = 20, AppFieldFid = 9, Mode = mode, ReportPublicId = Guid.NewGuid() };

    [Fact]
    public async Task The_default_picker_is_left_for_the_cache()
    {
        var (incomplete, shortLived) = await AskPickerAsync(Picker([Field(6, "Text")]));
        incomplete.Should().BeFalse();
        shortLived.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("default")]
    public async Task An_element_that_chose_the_default_picker_is_left_for_the_cache(string? mode)
    {
        (await AskPickerAsync(Picker([Field(6, "Text")], ChoiceOf(mode)), Element)).Incomplete.Should().BeFalse();
    }

    [Theory]
    [InlineData("report")]
    [InlineData("field")]
    public async Task A_picker_based_on_a_report_or_a_lookup_is_kept_out_of_the_cache(string mode)
    {
        (await AskPickerAsync(Picker([Field(6, "Text")], ChoiceOf(mode)), Element)).Incomplete.Should().BeTrue();
    }

    [Fact]
    public async Task A_picker_listing_an_encrypted_column_is_kept_out_of_the_cache()
    {
        (await AskPickerAsync(Picker([Field(6, "Text", encrypted: true)]))).Incomplete.Should().BeTrue();
    }

    [Fact]
    public async Task A_picker_in_an_encrypted_app_is_kept_out_of_the_cache()
    {
        _appEncrypted = true;
        (await AskPickerAsync(Picker([Field(6, "Text")]))).Incomplete.Should().BeTrue();
    }

    [Fact]
    public async Task A_picker_listing_user_names_keeps_only_the_short_lifetime()
    {
        var (incomplete, shortLived) = await AskPickerAsync(Picker([Field(6, "User")]));
        incomplete.Should().BeFalse();
        shortLived.Should().BeTrue();
    }

    [Fact]
    public async Task A_picker_without_a_read_scope_needs_no_app_lookup()
    {
        await Picker([Field(6, "Text", encrypted: true)]).HandleAsync(_rel.PublicId, null, 50);
        await _appRepo.DidNotReceiveWithAnyArgs().GetByIdAsync(default);
    }
}
