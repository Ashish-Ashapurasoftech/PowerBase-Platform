using FluentAssertions;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>Form rules the importer used to skip: page targets, role tests next to other conditions, relative-date and field-to-field comparisons.</summary>
public class ImportFormRuleGapsTests
{
    private static string Page(int n) => $"""
        $FormV2Page_{n}:
          Type: QB::FormV2::Page
          Properties:
            Name: Page {n}
          Sections:
            $FormV2Section_{n}:
              Type: QB::FormV2::Section
              Properties:
                Title: S{n}
              Columns:
                $FormV2Column_{n}:
                  Type: QB::FormV2::Column
                  Elements:
                    $FormV2Element_{n}:
                      Type: QB::FormV2::Element::Field
                      Properties:
                        LabelMode: Default
                        Field: !Ref
                          Field: $Field_Name
        """;

    private static string Indent(string text, int spaces) =>
        string.Join("\n", text.Split('\n').Select(l => new string(' ', spaces) + l));

    private static string App(int pages, string rule) => $"""
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
            Roles:
              $Role_Clerk:
                Type: QB::Application::Role
                Properties:
                  Name: Clerk
            Tables:
              $Table_Clients:
                Type: QB::Table
                Properties:
                  Name: Clients
                Fields:
                  $Field_Name:
                    Type: QB::Field::Text
                    Properties:
                      Label: Company Name
                  $Field_Start:
                    Type: QB::Field::Date
                    Properties:
                      Label: Start
                  $Field_End:
                    Type: QB::Field::Date
                    Properties:
                      Label: End
                  $Field_Active:
                    Type: QB::Field::Checkbox
                    Properties:
                      Label: Active
                  $Field_Opens:
                    Type: QB::Field::TimeOfDay
                    Properties:
                      Label: Opens
                  $Field_Created:
                    Type: QB::Field::DateCreated
                    Properties:
                      Label: Date Created
                Forms:
                  Resources:
                    $FormV2_Main_Form:
                      Type: QB::FormV2
                      Properties:
                        Name: Main Form
                      Pages:
        {Indent(string.Join("\n", Enumerable.Range(1, pages).Select(Page)), 18)}
                      Rules:
                        $FormV2Rule_R:
                          Type: QB::FormV2::Rule
                          Properties:
                            Name: R
                            RunOn: RecordSave
        {Indent(rule, 18)}
        """;

    private static string Rule(string when, string actions = "Hide FormV2Field") => $"""
        When:
        {Indent(when, 2)}
        Actions:
        {Indent(actions == "Hide FormV2Field" ? FieldAction : actions, 2)}
        """;

    private const string FieldAction = """
        - Type: QB::FormV2::Rule::Action::MakeReadonly
          Properties:
            Target: !Ref
              Field: $Field_Name
        """;

    private static string Field(string field, string comparison, string extra = "") => $"""
        - Type: QB::FormV2::Rule::Condition::Field
          Properties:
            Field: !Ref
              Field: ${field}
            Comparison: {comparison}
        {Indent(extra, 4)}
        """;

    private static string Typed(string type, string field, string comparison, string extra) => $"""
        - Type: QB::FormV2::Rule::Condition::{type}
          Properties:
            Field: !Ref
              Field: ${field}
            Comparison: {comparison}
        {Indent(extra, 4)}
        """;

    private static string Group(string logic, params string[] children) =>
        "- Type: QB::FormV2::Rule::Condition::Group\n  Properties:\n    TrueWhen: " + logic + "\n  When:\n" +
        string.Join("\n", children.Select(c => Indent(c, 4)));

    private static (PblFormRule Rule, PblDocument Document, List<PblIssue> Issues) Convert(int pages, string rule)
    {
        var result = QblToPblConverter.Convert(QblSerializer.Deserialize(App(pages, rule)));
        return (result.Document.Forms[0].Rules.Single(), result.Document, result.Issues);
    }

    /// <summary>A formula condition beside the others makes the whole rule a formula (subsets cannot hold one).</summary>
    private const string FormulaTrue = """
        - Type: QB::FormV2::Rule::Condition::FormulaIsTrue
          Properties:
            Formula: 'true'
        """;

    [Fact]
    public void ChangeLabel_TakesItsTextFromLabel()
    {
        const string setLabel = """
            - Type: QB::FormV2::Rule::Action::SetLabel
              Properties:
                Label: DSS Signature
                Target: !Ref
                  Field: $Field_Name
            """;

        var (rule, _, _) = Convert(1, Rule(Group("All", Field("Field_Active", "IsNotEqualTo", "Value: 1")), setLabel));

        var action = rule.Actions.Should().ContainSingle().Subject;
        (action.ActionType, action.ActionValue).Should().Be(("ChangeLabel", "DSS Signature"));
    }

    [Fact]
    public void DateCreatedComparedWithADay_IsADateCondition_NotText()
    {
        var (rule, _, _) = Convert(1, Rule(Group("All", Field("Field_Created", "OnOrAfter", "Value: 02-27-2024"))));

        rule.IsExpressionMode.Should().BeFalse();
        var created = rule.Conditions.Should().ContainSingle().Subject;
        (created.FieldName, created.Operator, created.ValueType, created.Value).Should().Be(("Date Created", "gte", "date", "2024-02-27"));
    }

    [Fact]
    public void EqualToNothing_StaysEqualToABlankValue_AsQuickbaseShowsIt()
    {
        var (rule, _, _) = Convert(1, Rule(Group("All",
            Field("Field_Created", "IsEqualTo", "Value: "), Field("Field_Name", "IsNotEqualTo", "Value: "), Field("Field_Start", "IsEqualTo"))));

        rule.IsExpressionMode.Should().BeFalse();
        rule.Conditions.Select(c => (c.FieldName, c.Operator, string.IsNullOrEmpty(c.Value))).Should().Equal(
            ("Date Created", "eq", true), ("Company Name", "ne", true), ("Start", "eq", true));
    }

    private const string RoleClerk = """
        - Type: QB::FormV2::Rule::Condition::Role
          Properties:
            Role: !Ref
              Role: $Role_Clerk
            Comparison: IsInRole
        """;

    [Fact]
    public void RelativeToToday_BecomesATodayComparison()
    {
        var (rule, _, _) = Convert(1, Rule(Group("All", Typed("Relative", "Field_Start", "Before", "RelativeTo: Today"))));

        var condition = rule.Conditions.Should().ContainSingle().Subject;
        (condition.Operator, condition.ValueType).Should().Be(("lt", "today"));
    }

    [Fact]
    public void DaysAgo_BecomesAPastDaysComparison()
    {
        var (rule, _, _) = Convert(1, Rule(Group("All", Typed("DaysAgo", "Field_Start", "Before", "DaysAgo: '365'"))));

        var condition = rule.Conditions.Should().ContainSingle().Subject;
        (condition.Operator, condition.ValueType, condition.Value).Should().Be(("lt", "pastDays", "365"));
    }

    [Fact]
    public void NegativeDaysAgo_IsDaysAhead()
    {
        var (rule, _, _) = Convert(1, Rule(Group("All", Typed("DaysAgo", "Field_Start", "After", "DaysAgo: '-30'"))));

        var condition = rule.Conditions.Should().ContainSingle().Subject;
        (condition.Operator, condition.ValueType, condition.Value).Should().Be(("gt", "futureDays", "30"));
    }

    [Fact]
    public void DuringThisWeek_BecomesADuringCondition()
    {
        var (rule, _, _) = Convert(1, Rule(Group("All", Typed("Range", "Field_Start", "IsDuring", "RelativeTo: This\nTimeFrame: Week"))));

        var condition = rule.Conditions.Should().ContainSingle().Subject;
        (condition.Operator, condition.ValueType, condition.Value).Should().Be(("during", "duringCurrent", "1:week"));
    }

    [Fact]
    public void ComparisonWithAnotherField_KeepsTheOtherField()
    {
        var (rule, _, _) = Convert(1, Rule(Group("All", Field("Field_Start", "Before", "Value: !Ref\n  Field: $Field_End"))));

        var condition = rule.Conditions.Should().ContainSingle().Subject;
        (condition.Operator, condition.ValueType, condition.ValueFieldName).Should().Be(("lt", "field", "End"));
    }

    [Fact]
    public void RoleNextToADateComparisonOnALiteral_StaysAListWithADateCondition()
    {
        var (listed, _, _) = Convert(1, Rule(Group("All", RoleClerk, Field("Field_Start", "OnOrAfter", "Value: 09-01-2024"))));

        listed.IsExpressionMode.Should().BeFalse();
        var date = listed.Conditions.Should().ContainSingle(c => c.FieldName == "Start").Subject;
        (date.Operator, date.ValueType, date.Value).Should().Be(("gte", "date", "2024-09-01"));
        listed.Conditions.Should().Contain(c => c.Kind == "role");
    }

    [Fact]
    public void RoleNextToADateComparisonOnALiteral_InANestedGroup_IsASubset()
    {
        var (listed, _, _) = Convert(1, Rule(Group("Any", RoleClerk, Group("All", Field("Field_Name", "IsEqualTo", "Value: x"), Field("Field_Start", "OnOrAfter", "Value: 09-01-2024")))));

        listed.IsExpressionMode.Should().BeFalse();
        listed.ConditionLogic.Should().Be("any");
        var subset = listed.ConditionGroups.Should().ContainSingle().Subject;
        (subset.ParentKey, subset.Logic).Should().Be(((string?)null, "all"));
        listed.Conditions.Should().ContainSingle(c => c.Kind == "role").Which.GroupKey.Should().BeNull();
        var date = listed.Conditions.Should().ContainSingle(c => c.FieldName == "Start").Subject;
        (date.Operator, date.ValueType, date.Value, date.GroupKey).Should().Be(("gte", "date", "2024-09-01", subset.Key));
    }

    [Fact]
    public void RoleNextToADateComparisonOnALiteral_WithAFormulaCondition_BecomesAFormulaWithTheRoleTest()
    {
        var (rule, _, issues) = Convert(1, Rule(Group("Any", RoleClerk, FormulaTrue, Group("All", Field("Field_Name", "IsEqualTo", "Value: x"), Field("Field_Start", "OnOrAfter", "Value: 09-01-2024")))));

        rule.IsExpressionMode.Should().BeTrue();
        rule.ExpressionText.Should().Contain("UserRoles(\"Name\")").And.Contain(";Clerk;").And.Contain("[Start] >= ToDate(\"2024-09-01\")");
        issues.Should().NotContain(i => i.Message.Contains("role condition cannot be part of a formula"));
    }

    [Fact]
    public void RoleInAMixedTree_IsPartOfTheFormula()
    {
        var (rule, _, _) = Convert(1, Rule(Group("Any", RoleClerk, FormulaTrue, Group("All", Field("Field_Name", "IsEqualTo", "Value: x"), Field("Field_Active", "HasTrueValue")))));

        rule.IsExpressionMode.Should().BeTrue();
        rule.ExpressionText.Should().Contain(" or ").And.Contain(";Clerk;");
    }

    [Fact]
    public void HasTrueValueOnANonCheckbox_MeansTheFieldHoldsSomething()
    {
        var (rule, _, _) = Convert(1, Rule(Group("Any", RoleClerk, Field("Field_Name", "HasTrueValue"))));

        rule.IsExpressionMode.Should().BeFalse();
        rule.Conditions.Should().ContainSingle(c => c.FieldName == "Company Name").Which.Operator.Should().Be("isNotEmpty");
    }

    [Fact]
    public void RuleHidingAPageOfAMultiPageForm_TargetsThePage()
    {
        var (rule, document, _) = Convert(2, Rule(Group("All", Field("Field_Name", "IsEqualTo", "Value: x")), """
            - Type: QB::FormV2::Rule::Action::Hide
              Properties:
                Target: !Ref
                  FormV2Page: $FormV2Page_2
            """));

        var action = rule.Actions.Should().ContainSingle().Subject;
        action.TargetType.Should().Be("Page");
        document.Forms[0].Pages.Select(p => p.LogicalRef).Should().Contain(action.TargetPageRef);
        new PblValidator().Validate(document).Issues.Should().NotContain(i => i.Code == "UNKNOWN_FORM_RULE_ACTION_TARGET");
    }

    [Fact]
    public void RuleHidingTheOnlyPage_HidesItsSections()
    {
        var (rule, document, _) = Convert(1, Rule(Group("All", Field("Field_Name", "IsEqualTo", "Value: x")), """
            - Type: QB::FormV2::Rule::Action::Show
              Properties:
                Target: !Ref
                  FormV2Page: $FormV2Page_1
            """));

        var action = rule.Actions.Should().ContainSingle().Subject;
        (action.ActionType, action.TargetType).Should().Be(("Show", "Section"));
        document.Forms[0].Sections.Select(s => s.LogicalRef).Should().Contain(action.TargetSectionRef);
    }

    [Fact]
    public void EmptyDateTimeFormula_IsKeptWithABlankResult()
    {
        const string yaml = """
            Version: '0.12'
            Resources:
              $App_Test:
                Type: QB::Application
                Properties:
                  Name: Test App
                Tables:
                  $Table_Tasks:
                    Type: QB::Table
                    Properties:
                      Name: Tasks
                    Fields:
                      $Field_Reminder:
                        Type: QB::Field::DateTime::Formula
                        Properties:
                          Label: Reminder
                          Formula:
            """;

        var result = QblToPblConverter.Convert(QblSerializer.Deserialize(yaml));

        result.Document.Tables.Single().Fields.Single(f => f.Label == "Reminder").FormulaExpression.Should().Be("ToTimestamp(\"\")");
    }

    [Fact]
    public void FieldNameWithTrailingSpace_IsFoundByItsTrimmedLabel()
    {
        var fields = new List<PowerBase.Domain.Entities.AppField> { new() { Name = "C_x", Label = "Social Worker for # of Clients", Fid = 7 } };

        var map = PowerBase.Application.Import.Services.FieldFids.ByNameOrLabel(fields);

        map["Social Worker for # of Clients "].Should().Be(7);
    }

    [Fact]
    public void FormElementShowingAReportLink_IsTiedToTheChildTableAndItsReferenceField()
    {
        const string yaml = """
            Version: '0.12'
            Resources:
              $App_Test:
                Type: QB::Application
                Properties:
                  Name: Test App
                Tables:
                  $Table_Files:
                    Type: QB::Table
                    Properties:
                      Name: Files
                    Fields:
                      $Field_Related_Folder:
                        Type: QB::Field::Text
                        Properties:
                          Label: Related Folder
                  $Table_Folders:
                    Type: QB::Table
                    Properties:
                      Name: Folders
                    Fields:
                      $Field_File_records:
                        Type: QB::Field::ReportLink
                        Properties:
                          Label: File records
                          FieldRelationship:
                            Target: !Ref
                              Table: $Table_Files
                              Field: $Field_Related_Folder
                    Forms:
                      Resources:
                        $FormV2_Main_Form:
                          Type: QB::FormV2
                          Properties:
                            Name: Main Form
                          Pages:
                            $FormV2Page_1:
                              Type: QB::FormV2::Page
                              Sections:
                                $FormV2Section_1:
                                  Type: QB::FormV2::Section
                                  Properties:
                                    Title: S1
                                  Columns:
                                    $FormV2Column_1:
                                      Type: QB::FormV2::Column
                                      Elements:
                                        $FormV2Element_1:
                                          Type: QB::FormV2::Element::Field
                                          Properties:
                                            LabelMode: Default
                                            Field: !Ref
                                              Field: $Field_File_records
            """;

        var result = QblToPblConverter.Convert(QblSerializer.Deserialize(yaml));

        var element = result.Document.Forms.Single().Sections.SelectMany(s => s.Blocks).SelectMany(b => b.Elements).Should().ContainSingle().Subject;
        element.FieldName.Should().BeNull();
        element.ReportLinkChildTableRef.Should().Be("$Table_Files");
        element.ReportLinkReferenceFieldName.Should().Be("Related Folder");
    }

    [Fact]
    public void EmptyComparisonValueOnADate_MeansTheDateIsBlank()
    {
        // an IsEqualTo / IsNotEqualTo with no value, next to a role test so the rule is written as a formula
        var (rule, _, _) = Convert(1, Rule(Group("Any", RoleClerk, FormulaTrue, Group("All", Field("Field_Start", "IsNotEqualTo"), Field("Field_End", "OnOrAfter", "Value: 09-01-2024")))));

        rule.ExpressionText.Should().Contain("ToText([Start]) <> \"\"");
    }

    [Fact]
    public void DateFieldComparedWithAnotherDateField_IsComparedAsDates()
    {
        var (rule, _, _) = Convert(1, Rule(Group("Any", RoleClerk, FormulaTrue, Group("All", Field("Field_Start", "OnOrBefore", "Value: !Ref\n  Field: $Field_End"), Field("Field_End", "OnOrAfter", "Value: 09-01-2024")))));

        rule.ExpressionText.Should().Contain("[Start] <= [End]").And.NotContain("ToText([Start])");
    }

    [Theory]
    [InlineData("IsEqualTo", "1", "eq", "true")]
    [InlineData("IsNotEqualTo", "1", "ne", "true")]
    [InlineData("IsEqualTo", "0", "eq", "false")]
    [InlineData("IsEqualTo", "Yes", "eq", "true")]
    [InlineData("IsEqualTo", "No", "eq", "false")]
    public void CheckboxCondition_ValueIsWrittenAsTrueOrFalse(string comparison, string quickbaseValue, string expectedOperator, string expectedValue)
    {
        var (rule, _, _) = Convert(1, Rule(Group("All", Field("Field_Active", comparison, $"Value: {quickbaseValue}"))));

        var condition = rule.Conditions.Should().ContainSingle().Subject;
        (condition.Operator, condition.Value).Should().Be((expectedOperator, expectedValue));
    }

    [Fact]
    public void CheckboxCondition_WithNoValue_StaysBlank()
    {
        var (rule, _, _) = Convert(1, Rule(Group("All", Field("Field_Active", "IsEqualTo"))));

        rule.Conditions.Should().ContainSingle().Which.Value.Should().BeNull();
    }

    [Fact]
    public void TextCondition_WithTheValueOne_KeepsItAsText()
    {
        var (rule, _, _) = Convert(1, Rule(Group("All", Field("Field_Name", "IsEqualTo", "Value: 1"))));

        rule.Conditions.Should().ContainSingle().Which.Value.Should().Be("1");
    }

    [Theory]
    [InlineData("12:00 AM", "00:00:00")]
    [InlineData("1:30 PM", "13:30:00")]
    [InlineData("09:15:30", "09:15:30")]
    public void TimeCondition_ValueIsWrittenAsHoursMinutesSeconds(string quickbaseValue, string expected)
    {
        var (rule, _, _) = Convert(1, Rule(Group("All", Field("Field_Opens", "IsEqualTo", $"Value: {quickbaseValue}"))));

        rule.Conditions.Should().ContainSingle().Which.Value.Should().Be(expected);
    }

    [Theory]
    [InlineData("1", "true")]
    [InlineData("0", "false")]
    public void ChangeActionOnACheckbox_ValueIsWrittenAsTrueOrFalse(string quickbaseValue, string expected)
    {
        // the form's one element is the checkbox, so the action has a target on this form
        var action = $"""
            - Type: QB::FormV2::Rule::Action::Change
              Properties:
                Field: !Ref
                  Field: $Field_Active
                Value: {quickbaseValue}
            """;
        var yaml = App(1, Rule(Group("All", Field("Field_Name", "IsEqualTo", "Value: x")), action)).Replace("Field: $Field_Name", "Field: $Field_Active");
        var rule = QblToPblConverter.Convert(QblSerializer.Deserialize(yaml)).Document.Forms[0].Rules.Single();

        rule.Actions.Should().ContainSingle().Which.ActionValue.Should().Be(expected);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void FireOnlyOnChange_IsRunOnceOnEachChangeValueAction(string fireOnlyOnChange, bool expected)
    {
        // Quickbase's "Run change actions when a condition changes from false to true" is one tick for the rule; PowerBase keeps it on
        // each Change value action ("Run this action when the condition changes from false to true"). It was never imported.
        var actions = FieldAction + "\n" + """
            - Type: QB::FormV2::Rule::Action::Change
              Properties:
                Field: !Ref
                  Field: $Field_Name
                Value: x
            """;
        var yaml = App(1, Rule(Group("All", Field("Field_Name", "IsEqualTo", "Value: y")), actions))
            .Replace("RunOn: RecordSave", $"FireOnlyOnChange: {fireOnlyOnChange}\n{new string(' ', 20)}RunOn: RecordSave");
        var rule = QblToPblConverter.Convert(QblSerializer.Deserialize(yaml)).Document.Forms[0].Rules.Single();

        rule.Actions.Select(a => (a.ActionType, a.RunOnceOnActivation)).Should().Equal(("Disable", false), ("ChangeValue", expected));
    }

    [Theory]
    [InlineData("", "clear", null)]
    [InlineData("1", null, "true")]
    public void ChangeActionWithNoValue_IsClearValue(string quickbaseValue, string? expectedSource, string? expectedValue)
    {
        // "Change value … to clear value in the field" is exported as an empty Value:. It used to be a static value with nothing in it.
        var action = $"""
            - Type: QB::FormV2::Rule::Action::Change
              Properties:
                Field: !Ref
                  Field: $Field_Active
                Value: {quickbaseValue}
            """;
        var yaml = App(1, Rule(Group("All", Field("Field_Name", "IsEqualTo", "Value: x")), action)).Replace("Field: $Field_Name", "Field: $Field_Active");
        var rule = QblToPblConverter.Convert(QblSerializer.Deserialize(yaml)).Document.Forms[0].Rules.Single();

        var change = rule.Actions.Should().ContainSingle().Subject;
        (change.ActionType, change.ValueSource, change.ActionValue).Should().Be(("ChangeValue", expectedSource, expectedValue));
    }

    [Fact]
    public void ChangeActionCopyingADeletedField_IsSkippedNotClearValue()
    {
        // Quickbase exports a copy from a field it deleted as Value: !BadRef. That action copies nothing in Quickbase; read as an empty
        // value it became "Clear value" and wiped the target each time the rule ran (5.yaml "Set Edit Form By", on every save).
        var actions = FieldAction + "\n" + """
            - Type: QB::FormV2::Rule::Action::Change
              Properties:
                Field: !Ref
                  Field: $Field_Name
                Value: !BadRef "Referenced field was deleted"
            """;
        var yaml = App(1, Rule(Group("All", Field("Field_Name", "IsEqualTo", "Value: y")), actions));
        var result = QblToPblConverter.Convert(QblSerializer.Deserialize(yaml));

        result.Document.Forms[0].Rules.Single().Actions.Select(a => a.ActionType).Should().Equal("Disable");
        result.Issues.Should().Contain(i => i.Code == "QBL_FORM_RULE_ACTION_VALUE_UNRESOLVABLE" && i.Message.Contains("deleted in Quickbase"));
    }

    [Theory]
    [InlineData("Field_Start", "Current: true", "Today()")]
    [InlineData("Field_Name", "Formula: '[Name] & \"!\"'", "[Name] & \"!\"")]
    public void ChangeActionToTheCurrentDateOrAFormula_IsAFormulaValue(string target, string valueMap, string expected)
    {
        // "Change value to the current date" / "to a formula": Value is a mapping, not a literal. It used to land in a static value
        // box as "System.Collections.Generic.Dictionary…".
        var action = $"""
            - Type: QB::FormV2::Rule::Action::Change
              Properties:
                Field: !Ref
                  Field: ${target}
                Value:
                  {valueMap}
            """;
        var (rule, _, _) = Convert(1, Rule(Group("All", Field("Field_Name", "IsEqualTo", "Value: x")), action));

        var changed = rule.Actions.Should().ContainSingle().Subject;
        (changed.ValueSource, changed.ActionValue).Should().Be(("formula", expected));
    }

    [Theory]
    [InlineData("User", "User()")]
    [InlineData("Date", "Today()")]
    [InlineData("DateTime", "Now()")]
    [InlineData("Text", null)]
    public void TheCurrentValue_IsTheFormulaForTheTargetsType(string targetType, string? expected) =>
        QblToPblConverter.CurrentValueFormula(targetType).Should().Be(expected);
}
