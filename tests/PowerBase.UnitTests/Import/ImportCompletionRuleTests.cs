using FluentAssertions;
using PowerBase.Application.Import.Qbl;
using Xunit;

namespace PowerBase.UnitTests.Import;

/// <summary>WP7 of the import completion work: form rules — case-insensitive names, nested groups, mixed AND/OR as a formula.</summary>
public class ImportCompletionRuleTests
{
    private const string Head = """
        Version: '0.12'
        Resources:
          $App_Test:
            Type: QB::Application
            Properties:
              Name: Test App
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
                  $Field_Qty:
                    Type: QB::Field::Number
                    Properties:
                      Label: Qty
                  $Field_Active:
                    Type: QB::Field::Checkbox
                    Properties:
                      Label: Active
                  $Field_Due:
                    Type: QB::Field::Date
                    Properties:
                      Label: Due
                  $Field_Stamp:
                    Type: QB::Field::DateTime
                    Properties:
                      Label: Stamp
                  $Field_Start:
                    Type: QB::Field::TimeOfDay
                    Properties:
                      Label: Start Time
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
                                          Field: $Field_Name
                      Rules:
                        $FormV2Rule_R:
                          Type: QB::FormV2::Rule
                          Properties:
                            Name: R
                            RunOn: RecordSave
        """;

    private const string Action = """
        Actions:
          - Type: QB::FormV2::Rule::Action::MakeReadonly
            Properties:
              Target: !Ref
                Field: $Field_Name
        """;

    private const string NameIsX = """
        - Type: QB::FormV2::Rule::Condition::Field
          Properties:
            Field: !Ref
              Field: $Field_Name
            Comparison: IsEqualTo
            Value: x
        """;

    private const string QtyOver3 = """
        - Type: QB::FormV2::Rule::Condition::Field
          Properties:
            Field: !Ref
              Field: $Field_Qty
            Comparison: IsGreaterThan
            Value: '3'
        """;

    private const string ActiveIsTrue = """
        - Type: QB::FormV2::Rule::Condition::Field
          Properties:
            Field: !Ref
              Field: $Field_Active
            Comparison: HasTrueValue
        """;

    private static string Indent(string text, int spaces) =>
        string.Join("\n", text.Split('\n').Select(l => new string(' ', spaces) + l));

    private static string Group(string logic, params string[] children) =>
        "- Type: QB::FormV2::Rule::Condition::Group\n  Properties:\n    TrueWhen: " + logic + "\n  When:\n" +
        string.Join("\n", children.Select(c => Indent(c, 4)));

    private static PowerBase.Application.Import.Pbl.PblFormRule ConvertRule(string conditions, out List<PowerBase.Application.Import.Pbl.PblIssue> issues)
    {
        var yaml = Head + "\n" + Indent("When:\n" + Indent(conditions, 2) + "\n" + Action, 18);
        var result = QblToPblConverter.Convert(QblSerializer.Deserialize(yaml));
        issues = result.Issues;
        return result.Document.Forms[0].Rules.SingleOrDefault()!;
    }

    [Fact]
    public void MakeReadonlyActionSpelledWithLowerCaseO_IsRecognised()
    {
        var rule = ConvertRule(Group("All", NameIsX), out _);

        rule.Actions.Should().ContainSingle().Which.ActionType.Should().Be("Disable");
    }

    [Fact]
    public void NestedGroupWithSameLogic_IsFlattened()
    {
        var rule = ConvertRule(Group("All", NameIsX, Group("All", QtyOver3)), out _);

        rule.IsExpressionMode.Should().BeFalse();
        rule.Conditions.Select(c => c.FieldName).Should().Equal("Company Name", "Qty");
        rule.ConditionLogic.Should().Be("all");
    }

    [Fact]
    public void MixedAndOrTree_BecomesAConditionSubset()
    {
        var rule = ConvertRule(Group("All", NameIsX, Group("Any", QtyOver3, ActiveIsTrue)), out _);

        rule.IsExpressionMode.Should().BeFalse();
        rule.ConditionLogic.Should().Be("all");
        var subset = rule.ConditionGroups.Should().ContainSingle().Subject;
        (subset.ParentKey, subset.Logic, subset.DisplayOrder).Should().Be(((string?)null, "any", 1));
        rule.Conditions.Select(c => (c.FieldName, c.GroupKey, c.DisplayOrder)).Should().Equal(
            ("Company Name", (string?)null, 0), ("Qty", subset.Key, 0), ("Active", subset.Key, 1));
    }

    [Fact]
    public void ThreeLevelTree_IsTwoNestedSubsets_AndFourLevelsBecomeAFormula()
    {
        // Name = x and (Qty > 3 or (Active and Name = x))
        var three = ConvertRule(Group("All", NameIsX, Group("Any", QtyOver3, Group("All", ActiveIsTrue, NameIsX))), out _);

        three.IsExpressionMode.Should().BeFalse();
        three.ConditionGroups.Should().HaveCount(2);
        var outer = three.ConditionGroups.Single(g => g.ParentKey == null);
        var inner = three.ConditionGroups.Single(g => g.ParentKey == outer.Key);
        (outer.Logic, inner.Logic).Should().Be(("any", "all"));
        three.Conditions.Count(c => c.GroupKey == inner.Key).Should().Be(2);

        // One more level is deeper than a rule's subsets go: the rule is written as a formula.
        var four = ConvertRule(Group("All", NameIsX, Group("Any", QtyOver3, Group("All", ActiveIsTrue, Group("Any", NameIsX, QtyOver3)))), out _);

        four.IsExpressionMode.Should().BeTrue();
        four.ConditionGroups.Should().BeEmpty();
    }

    [Fact]
    public void GroupsThatAddNothing_AreMergedIntoTheirParent()
    {
        // The inner "Any" has one member and the "All" inside it matches the top level: a flat list.
        var rule = ConvertRule(Group("All", NameIsX, Group("Any", Group("All", QtyOver3, ActiveIsTrue))), out _);

        rule.IsExpressionMode.Should().BeFalse();
        rule.ConditionGroups.Should().BeEmpty();
        rule.Conditions.Select(c => c.FieldName).Should().Equal("Company Name", "Qty", "Active");
    }

    [Fact]
    public void MixedAndOrTreeWithAFormulaCondition_BecomesExpressionMode()
    {
        var rule = ConvertRule(Group("All", NameIsX, FormulaTrue, Group("Any", QtyOver3, ActiveIsTrue)), out _);

        rule.IsExpressionMode.Should().BeTrue();
        rule.Conditions.Should().BeEmpty();
        rule.ExpressionText.Should().Contain("(([Qty] > 3) or ([Active] = true))");
    }

    [Fact]
    public void MixedTreeWithARoleCondition_IsReportedNotGuessed()
    {
        const string role = """
            - Type: QB::FormV2::Rule::Condition::Role
              Properties:
                Role: !Ref
                  Role: $Role_X
                Comparison: IsInRole
            """;

        var rule = ConvertRule(Group("All", role, Group("Any", NameIsX, NameIsX)), out var issues);

        rule.Should().BeNull();
        issues.Should().Contain(i => i.Code == "QBL_UNSUPPORTED_FORM_RULE_CONDITION_STRUCTURE");
    }

    private const string FormulaTrue = """
        - Type: QB::FormV2::Rule::Condition::FormulaIsTrue
          Properties:
            Formula: '[Qty] > 3 and Contains([Company Name], "x")'
        """;

    [Fact]
    public void ConditionListedDirectlyWithoutAGroup_FormulaCondition_IsKept()
    {
        var rule = ConvertRule(FormulaTrue, out var issues);

        rule.IsExpressionMode.Should().BeTrue();
        rule.ExpressionText.Should().Contain("Contains");
        issues.Should().NotContain(i => i.Code == "QBL_UNSUPPORTED_FORM_RULE_CONDITION_STRUCTURE");
    }

    [Fact]
    public void SeveralConditionsListedDirectly_MustAllHold()
    {
        var rule = ConvertRule(NameIsX + Environment.NewLine + QtyOver3, out _);

        rule.ConditionLogic.Should().Be("all");
        rule.Conditions.Select(c => c.FieldName).Should().Equal("Company Name", "Qty");
    }

    // CFTSS Session Notes › Sessions › "Before 7am or after 11pm": a 3:00 PM session was refused, because the times were compared as
    // text ("15:00:00" < "7:00 AM").
    private const string StartBefore7 = """
        - Type: QB::FormV2::Rule::Condition::Field
          Properties:
            Field: !Ref
              Field: $Field_Start
            Comparison: Before
            Value: 7:00 AM
        """;

    private const string StartAfter11Pm = """
        - Type: QB::FormV2::Rule::Condition::Field
          Properties:
            Field: !Ref
              Field: $Field_Start
            Comparison: After
            Value: 11:00 PM
        """;

    [Fact]
    public void TimeBeforeALiteral_InARuleFormula_IsComparedAsATime()
    {
        var rule = ConvertRule(Group("Any", FormulaTrue, StartBefore7, StartAfter11Pm), out _);

        rule.IsExpressionMode.Should().BeTrue();
        rule.ExpressionText.Should().Contain("[Start Time] < ToTimeOfDay(\"7:00 AM\")")
            .And.Contain("[Start Time] > ToTimeOfDay(\"11:00 PM\")")
            .And.NotContain("ToText([Start Time])");
    }

    [Fact]
    public void TimeBeforeALiteral_InTheList_IsATimeCondition()
    {
        var rule = ConvertRule(Group("Any", StartBefore7, StartAfter11Pm), out _);

        rule.IsExpressionMode.Should().BeFalse();
        rule.Conditions.Select(c => (c.Operator, c.Value)).Should().Equal(("lt", "07:00:00"), ("gt", "23:00:00"));
    }

    private const string DueBefore = """
        - Type: QB::FormV2::Rule::Condition::Field
          Properties:
            Field: !Ref
              Field: $Field_Due
            Comparison: Before
            Value: '2025-01-01'
        """;

    [Fact]
    public void BeforeALiteralDate_StaysAConditionOnTheDate()
    {
        var listed = ConvertRule(Group("All", NameIsX, DueBefore), out _);
        listed.IsExpressionMode.Should().BeFalse();
        var due = listed.Conditions.Should().ContainSingle(c => c.FieldName == "Due").Subject;
        (due.Operator, due.ValueType, due.Value).Should().Be(("lt", "date", "2025-01-01"));

        // In a rule written as a formula, the comparison is written there.
        var rule = ConvertRule(Group("Any", NameIsX, FormulaTrue, Group("All", NameIsX, DueBefore)), out var issues);

        rule.IsExpressionMode.Should().BeTrue();
        rule.ExpressionText.Should().Contain("[Due] < ToDate(\"2025-01-01\")").And.Contain("[Company Name]");
        issues.Should().NotContain(i => i.Code == "QBL_UNSUPPORTED_FORM_RULE_OPERATOR");
    }

    private const string StampOnOrBefore = """
        - Type: QB::FormV2::Rule::Condition::Field
          Properties:
            Field: !Ref
              Field: $Field_Stamp
            Comparison: OnOrBefore
            Value: '2025-01-01'
        """;

    private const string StampAfterDue = """
        - Type: QB::FormV2::Rule::Condition::Field
          Properties:
            Field: !Ref
              Field: $Field_Stamp
            Comparison: After
            Value: !Ref
              Field: $Field_Due
        """;

    [Fact]
    public void DateTimeComparedWithADay_IsComparedByItsDay_NotAsText()
    {
        // In the list: "on or before the date" (the form compares a date & time by its day).
        var listed = ConvertRule(Group("All", NameIsX, StampOnOrBefore), out _);
        var stamp = listed.Conditions.Should().ContainSingle(c => c.FieldName == "Stamp").Subject;
        (stamp.Operator, stamp.ValueType, stamp.Value).Should().Be(("lte", "date", "2025-01-01"));

        // In a formula: ToDate on both sides, never text.
        var rule = ConvertRule(Group("Any", NameIsX, FormulaTrue, Group("All", NameIsX, StampOnOrBefore)), out _);

        rule.IsExpressionMode.Should().BeTrue();
        rule.ExpressionText.Should().Contain("ToDate([Stamp]) <= ToDate(\"2025-01-01\")").And.NotContain("ToText([Stamp])");
    }

    [Fact]
    public void DateTimeComparedWithADateField_IsComparedByItsDay()
    {
        // In a rule written as a formula, the field-to-field part is written there too.
        var rule = ConvertRule(Group("Any", NameIsX, FormulaTrue, Group("All", StampOnOrBefore, StampAfterDue)), out _);

        rule.IsExpressionMode.Should().BeTrue();
        rule.ExpressionText.Should().Contain("ToDate([Stamp]) > [Due]");
    }
}
