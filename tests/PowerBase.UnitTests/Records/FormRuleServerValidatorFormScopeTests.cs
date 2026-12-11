using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Records;
using PowerBase.Domain.Entities;
using PowerBase.Formula;
using Xunit;

namespace PowerBase.UnitTests.Records;

/// <summary>
/// A save checks the Require / Prevent save rules of ONE form: the form the record page shows (?dfid=, then the
/// report's form, then the role's Add/Edit form, then the default form). Before this, the server checked the rules of
/// every form on the table, so a save made on one form was blocked by copies of rules sitting on the other forms
/// (8 Dec video, point 7: the same "You can only do sessions…" message about 13 times, plus "required" messages for
/// fields that were not on the form).
/// </summary>
public class FormRuleServerValidatorFormScopeTests
{
    private static readonly Guid TableGuid = Guid.NewGuid();
    private static readonly AppTable Table = new() { Id = 5, AppId = 1, PublicId = TableGuid };
    private static readonly List<AppField> Fields = new()
    {
        new AppField { Id = 106, Fid = 6, Name = "Name", TypeCode = "Text" },
    };

    private static readonly Form FormA = new() { Id = 9, PublicId = Guid.NewGuid(), Name = "A", IsDefault = true };
    private static readonly Form FormB = new() { Id = 10, PublicId = Guid.NewGuid(), Name = "B" };
    private static readonly Form FormC = new() { Id = 11, PublicId = Guid.NewGuid(), Name = "C" };
    private static readonly Guid RoleId = Guid.NewGuid();

    private readonly IFormRuleRepository _rules = Substitute.For<IFormRuleRepository>();
    private readonly IFormRepository _forms = Substitute.For<IFormRepository>();
    private readonly IReportRepository _reports = Substitute.For<IReportRepository>();
    private readonly IAppUserRepository _appUsers = Substitute.For<IAppUserRepository>();

    public FormRuleServerValidatorFormScopeTests()
    {
        // One always-firing Prevent save rule per form, each with its own message.
        _rules.ListActiveByTableIdAsync(Table.Id, Arg.Any<CancellationToken>())
            .Returns(new[] { PreventSave(1, FormA), PreventSave(2, FormB), PreventSave(3, FormC) });
        _forms.ListByTableAsync(TableGuid, Arg.Any<CancellationToken>()).Returns(new[] { FormA, FormB, FormC });
        _forms.GetLayoutAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<FormSection>());
        _forms.GetPagesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<FormPage>());
        _appUsers.GetUserRolePublicIdAsync(Table.AppId, 1, Arg.Any<CancellationToken>()).Returns(RoleId);
    }

    private static FormRule PreventSave(long id, Form form) => new()
    {
        Id = id,
        FormId = form.Id,
        Name = $"Rule on {form.Name}",
        IsActive = true,
        ConditionLogic = "all",
        Actions = { new FormRuleAction { ActionType = "PreventSave", ActionValue = $"Form {form.Name} rule" } },
    };

    /// <summary>The role's Add form is C and its Edit form is B.</summary>
    private void RoleUsesCForAddAndBForEdit() =>
        _forms.GetRoleFormOverridesAsync(TableGuid, Arg.Any<CancellationToken>())
            .Returns(new (Guid?, Guid?, Guid?, Guid?)[] { (RoleId, FormB.PublicId, FormC.PublicId, null) });

    private async Task<IEnumerable<string>> MessagesAsync(bool create, Guid? reportId = null, Guid? formId = null)
    {
        var violations = await FormRuleServerValidator.CollectViolationsAsync(
            Table, Fields, new Dictionary<long, object?> { [6] = "x" },
            create ? null : new Dictionary<long, object?> { [6] = "old" }, currentUserId: 1,
            _rules, _forms,
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IRecordRepository>(),
            Substitute.For<IUserRepository>(), _appUsers,
            new FormulaEngine(), CancellationToken.None,
            reportRepo: _reports, reportId: reportId, formId: formId);
        return violations.Select(v => v.Message);
    }

    [Fact]
    public async Task Update_ChecksOnlyTheRolesEditForm()
    {
        RoleUsesCForAddAndBForEdit();
        (await MessagesAsync(create: false)).Should().Equal("Form B rule");
    }

    [Fact]
    public async Task Create_ChecksOnlyTheRolesAddForm()
    {
        RoleUsesCForAddAndBForEdit();
        (await MessagesAsync(create: true)).Should().Equal("Form C rule");
    }

    [Fact]
    public async Task Dfid_WinsOverTheRoleForm()
    {
        RoleUsesCForAddAndBForEdit();
        (await MessagesAsync(create: false, formId: FormA.PublicId)).Should().Equal("Form A rule");
    }

    [Fact]
    public async Task Dfid_OfAnotherTable_IsIgnored()
    {
        RoleUsesCForAddAndBForEdit();
        (await MessagesAsync(create: false, formId: Guid.NewGuid())).Should().Equal("Form B rule");
    }

    [Fact]
    public async Task ReportsOwnForm_WinsOverTheRoleForm()
    {
        RoleUsesCForAddAndBForEdit();
        var reportId = Guid.NewGuid();
        _reports.GetByPublicIdAsync(reportId, Arg.Any<CancellationToken>()).Returns(new Report { ViewEditFormId = FormA.Id });
        (await MessagesAsync(create: false, reportId: reportId)).Should().Equal("Form A rule");
    }

    [Fact]
    public async Task ReportWithoutItsOwnForm_UsesTheRoleForm()
    {
        RoleUsesCForAddAndBForEdit();
        var reportId = Guid.NewGuid();
        _reports.GetByPublicIdAsync(reportId, Arg.Any<CancellationToken>()).Returns(new Report { ViewEditFormId = null });
        (await MessagesAsync(create: false, reportId: reportId)).Should().Equal("Form B rule");
    }

    [Fact]
    public async Task NoRoleForm_UsesTheDefaultForm()
    {
        _forms.GetRoleFormOverridesAsync(TableGuid, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<(Guid?, Guid?, Guid?, Guid?)>());
        (await MessagesAsync(create: false)).Should().Equal("Form A rule");
    }

    [Fact]
    public async Task EveryoneForm_AppliesWhenTheUsersRoleHasNone()
    {
        _forms.GetRoleFormOverridesAsync(TableGuid, Arg.Any<CancellationToken>())
            .Returns(new (Guid?, Guid?, Guid?, Guid?)[] { (null, FormC.PublicId, null, null) });
        (await MessagesAsync(create: false)).Should().Equal("Form C rule");
    }
}
