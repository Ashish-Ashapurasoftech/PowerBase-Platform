using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using PowerBase.Application.Pipelines;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

public class PipelineFilterEvaluatorTests
{
    private readonly List<AppField> _fields;

    public PipelineFilterEvaluatorTests()
    {
        _fields = new List<AppField>
        {
            new() { Id = 1, Fid = 1, Name = "Name", TypeCode = "TEXT" },
            new() { Id = 2, Fid = 2, Name = "Price", TypeCode = "NUMBER" },
            new() { Id = 3, Fid = 3, Name = "Category", TypeCode = "TEXT" },
            new() { Id = 4, Fid = 4, Name = "Active", TypeCode = "BOOLEAN" }
        };
    }

    // Quickbase (pipeline FTC, field changed Number → Text, rule "number greater 5"): numeric text compares as a number,
    // other text is in no numeric order and fails every ordering rule.
    // Real Quickbase results (app "Test", table "Filter Matrix", 2026-12-09): one trigger pipeline per rule, ten records,
    // the records each rule let through. Values are the record values Quickbase handed the pipeline.
    private static readonly string[] QbText = { "", "abc", "ab mid yz", "5", "ABC", "7", "aXc", "test 7", " 8 ", "Abd mid" };
    private static readonly string[] QbNum = { "", "7", "5", "3", "8", "10", "0", "-2", "5.0001", "5.5" };
    private static readonly string[] QbCheck = { "false", "true", "false", "false", "false", "false", "false", "false", "false", "false" };
    private static readonly string[] QbChoice = { "", "Red", "Green", "Blue", "", "", "", "", "red", "" };
    private static readonly string[] QbMulti = { "", "Red", "Green;Blue", "Red;Blue", "", "", "", "", "", "" };
    private static readonly string[] QbDate = { "", "2026-12-09", "2026-12-05", "2026-12-10", "2026-12-01", "2026-12-07", "2026-11-01", "2026-12-08", "", "2026-12-11" };

    [Theory]
    [InlineData("TEXT", "starts_with", "ab", "2,3,5,10")]
    [InlineData("TEXT", "not_starts_with", "ab", "1,4,6,7,8,9")]
    [InlineData("TEXT", "ends_with", "yz", "3")]
    [InlineData("TEXT", "contains", "mid", "3,10")]
    [InlineData("TEXT", "not_contains", "mid", "1,2,4,5,6,7,8,9")]
    [InlineData("TEXT", "equals", "abc", "2,5")]
    [InlineData("TEXT", "not_equals", "abc", "1,3,4,6,7,8,9,10")]
    [InlineData("TEXT", "is_not_blank", "", "2,3,4,5,6,7,8,9,10")]
    [InlineData("TEXT", "is_blank", "", "1")]
    [InlineData("TEXT", "greater_than", "5", "6")]
    [InlineData("TEXT", "less_than", "5", "")]
    [InlineData("TEXT", "equals", "5", "4")]
    [InlineData("NUMBER", "greater_than", "5", "2,5,6,9,10")]
    [InlineData("NUMBER", "less_than", "5", "4,7,8")]
    [InlineData("NUMBER", "equals", "5", "3")]
    [InlineData("NUMBER", "not_equals", "5", "1,2,4,5,6,7,8,9,10")]
    [InlineData("NUMBER", "is_not_blank", "", "2,3,4,5,6,7,8,9,10")]
    [InlineData("NUMBER", "is_blank", "", "1")]
    [InlineData("BOOLEAN", "is_true", "", "2")]
    [InlineData("BOOLEAN", "is_false", "", "1,3,4,5,6,7,8,9,10")]
    [InlineData("CHOICE", "equals", "Red", "2,9")]
    [InlineData("CHOICE", "contains", "re", "2,3,9")]
    [InlineData("MULTI", "contains", "Red", "2,4")]
    [InlineData("MULTI", "not_contains", "Red", "1,3,5,6,7,8,9,10")]
    [InlineData("MULTI", "is_blank", "", "1,5,6,7,8,9,10")]
    [InlineData("MULTI", "is_not_blank", "", "2,3,4")]
    [InlineData("DATE", "less_than", "2026-12-09", "3,5,6,7,8")]
    [InlineData("DATE", "greater_than", "2026-12-09", "4,10")]
    [InlineData("DATE", "equals", "2026-12-09", "2")]
    [InlineData("DATE", "is_not_blank", "", "2,3,4,5,6,7,8,10")]
    [InlineData("DATE", "is_blank", "", "1,9")]
    public void EvaluateConditionOperator_QuickbaseFilterMatrix_PassesSameRecords(string field, string op, string right, string expected)
    {
        var (values, category) = field switch
        {
            "TEXT" => (QbText, "TEXT"),
            "NUMBER" => (QbNum, "NUMBER"),
            "BOOLEAN" => (QbCheck, "BOOLEAN"),
            "CHOICE" => (QbChoice, "TEXT"),
            "MULTI" => (QbMulti, "TEXT"),
            _ => (QbDate, "DATE")
        };
        var passed = Enumerable.Range(0, values.Length)
            .Where(i => PipelineFilterEvaluator.EvaluateConditionOperator(values[i], op, right, category))
            .Select(i => (i + 1).ToString());
        string.Join(",", passed).Should().Be(expected);
    }

    [Theory]
    [InlineData("7", "greater_than", "5", true)]
    [InlineData("10", "greater_than", "5", true)]
    [InlineData("5", "greater_than", "5", false)]
    [InlineData("5", "greater_than_or_equals", "5", true)]
    [InlineData("test 7", "greater_than", "5", false)]
    [InlineData("test 7", "less_than", "5", false)]
    [InlineData("test 7", "greater_than_or_equals", "5", false)]
    [InlineData("test 7", "less_than_or_equals", "5", false)]
    [InlineData("", "greater_than", "5", false)]
    [InlineData("3", "less_than", "5", true)]
    [InlineData(" 7.5 ", "greater_than", "5", false)]
    [InlineData("7.5", "greater_than", "5", true)]
    [InlineData("b", "greater_than", "a", true)]
    [InlineData("a", "greater_than", "b", false)]
    public void EvaluateConditionOperator_TextField_NumericRule_ComparesAsQuickbase(string left, string op, string right, bool expected)
    {
        PipelineFilterEvaluator.EvaluateConditionOperator(left, op, right, "TEXT").Should().Be(expected);
    }

    [Theory]
    [InlineData("7", "gt", "5", true)]
    [InlineData("10", "gt", "5", true)]
    [InlineData("test 7", "gt", "5", false)]
    [InlineData("test 7", "lte", "5", false)]
    [InlineData("b", "gt", "a", true)]
    public void EvaluateFilterGroup_TextField_NumericRule_ComparesAsQuickbase(string value, string op, string right, bool expected)
    {
        var group = new FilterGroup { Logic = "and", Nodes = new List<FilterNode> { new() { Condition = new FilterCondition { FieldId = 1, Operator = op, Value = right } } } };
        PipelineFilterEvaluator.EvaluateFilterGroup(group, new Dictionary<long, object?> { [1] = value }, _fields).Should().Be(expected);
    }

    [Fact]
    public void EvaluateGroup_SingleGroup_AND_TruthTable()
    {
        // Case 1: T AND T -> T
        var groupTT = new TriggerFilterGroup
        {
            LogicalOp = "OR", // default UI value
            Rules = new List<TriggerFilterRule>
            {
                new() { Field = "Name", Operator = "contains", Value = "Ronak" },
                new() { Field = "Price", Operator = "greater_than", Value = "5" }
            }
        };
        var sourceTT = new Dictionary<long, object?> { [1] = "Ronak", [2] = 10 };
        PipelineFilterEvaluator.EvaluateGroup(groupTT, sourceTT, _fields).Should().BeTrue();

        // Case 2: T AND F -> F
        var sourceTF = new Dictionary<long, object?> { [1] = "Ronak", [2] = 3 };
        PipelineFilterEvaluator.EvaluateGroup(groupTT, sourceTF, _fields).Should().BeFalse();

        // Case 3: F AND T -> F
        var sourceFT = new Dictionary<long, object?> { [1] = "Ashish", [2] = 10 };
        PipelineFilterEvaluator.EvaluateGroup(groupTT, sourceFT, _fields).Should().BeFalse();

        // Case 4: F AND F -> F
        var sourceFF = new Dictionary<long, object?> { [1] = "Ashish", [2] = 3 };
        PipelineFilterEvaluator.EvaluateGroup(groupTT, sourceFF, _fields).Should().BeFalse();
    }

    [Fact]
    public void EvaluateGroup_MultipleGroups_OR_TruthTable()
    {
        // Group 1: Name contains "Ronak"
        var g1 = new TriggerFilterGroup
        {
            LogicalOp = "OR",
            Rules = new List<TriggerFilterRule> { new() { Field = "Name", Operator = "contains", Value = "Ronak" } }
        };

        // Group 2: Price > 5
        var g2 = new TriggerFilterGroup
        {
            LogicalOp = "OR",
            Rules = new List<TriggerFilterRule> { new() { Field = "Price", Operator = "greater_than", Value = "5" } }
        };

        var groups = new List<TriggerFilterGroup> { g1, g2 };

        // T OR T -> T
        var sourceTT = new Dictionary<long, object?> { [1] = "Ronak", [2] = 10 };
        groups.Any(g => PipelineFilterEvaluator.EvaluateGroup(g, sourceTT, _fields)).Should().BeTrue();

        // T OR F -> T
        var sourceTF = new Dictionary<long, object?> { [1] = "Ronak", [2] = 3 };
        groups.Any(g => PipelineFilterEvaluator.EvaluateGroup(g, sourceTF, _fields)).Should().BeTrue();

        // F OR T -> T
        var sourceFT = new Dictionary<long, object?> { [1] = "Ashish", [2] = 10 };
        groups.Any(g => PipelineFilterEvaluator.EvaluateGroup(g, sourceFT, _fields)).Should().BeTrue();

        // F OR F -> F
        var sourceFF = new Dictionary<long, object?> { [1] = "Ashish", [2] = 3 };
        groups.Any(g => PipelineFilterEvaluator.EvaluateGroup(g, sourceFF, _fields)).Should().BeFalse();
    }

    [Fact]
    public void EvaluateGroup_ExactRegressionCase()
    {
        // Record: Name = Ronak, Price = 3
        var source = new Dictionary<long, object?> { [1] = "Ronak", [2] = 3 };

        // Filter: Name contains "Ronak" AND Price > 5
        var group = new TriggerFilterGroup
        {
            LogicalOp = "OR", // saved default
            Rules = new List<TriggerFilterRule>
            {
                new() { Field = "Name", Operator = "contains", Value = "Ronak" },
                new() { Field = "Price", Operator = "greater_than", Value = "5" }
            }
        };

        // Evaluation
        bool result = PipelineFilterEvaluator.EvaluateGroup(group, source, _fields);

        // Expect FALSE (no trigger)
        result.Should().BeFalse();
    }

    [Fact]
    public void EvaluateGroup_PositiveCase()
    {
        // Record: Name = Ronak, Price = 10
        var source = new Dictionary<long, object?> { [1] = "Ronak", [2] = 10 };

        // Filter: Name contains "Ronak" AND Price > 5
        var group = new TriggerFilterGroup
        {
            LogicalOp = "OR",
            Rules = new List<TriggerFilterRule>
            {
                new() { Field = "Name", Operator = "contains", Value = "Ronak" },
                new() { Field = "Price", Operator = "greater_than", Value = "5" }
            }
        };

        // Evaluation
        bool result = PipelineFilterEvaluator.EvaluateGroup(group, source, _fields);

        // Expect TRUE
        result.Should().BeTrue();
    }

    [Fact]
    public void IsRuleCompletelyBlank_PlaceholderRows_AreIgnored()
    {
        var blankRule = new TriggerFilterRule { Field = "", Operator = "is", Value = "" };
        PipelineFilterEvaluator.IsRuleCompletelyBlank(blankRule).Should().BeTrue();

        var normalRule = new TriggerFilterRule { Field = "Name", Operator = "contains", Value = "Ronak" };
        PipelineFilterEvaluator.IsRuleCompletelyBlank(normalRule).Should().BeFalse();
    }

    [Fact]
    public void EvaluateGroup_NestedGroups_Logic()
    {
        // Filter: Name contains "Ronak" AND (Price > 5 OR Category = "VIP")
        // Represented as:
        // Group containing:
        //   - Rule A: Name contains "Ronak"
        //   - Rule B: Nested group with:
        //       - Sub-group 1: Price > 5
        //       - Sub-group 2: Category = "VIP"
        var group = new TriggerFilterGroup
        {
            LogicalOp = "OR",
            Rules = new List<TriggerFilterRule>
            {
                new() { Field = "Name", Operator = "contains", Value = "Ronak" },
                new()
                {
                    Type = "nested",
                    Groups = new List<TriggerFilterGroup>
                    {
                        new() { LogicalOp = "OR", Rules = new List<TriggerFilterRule> { new() { Field = "Price", Operator = "greater_than", Value = "5" } } },
                        new() { LogicalOp = "OR", Rules = new List<TriggerFilterRule> { new() { Field = "Category", Operator = "equals", Value = "VIP" } } }
                    }
                }
            }
        };

        // Case 1: Ronak, Price 10, Normal -> TRUE
        var source1 = new Dictionary<long, object?> { [1] = "Ronak", [2] = 10, [3] = "Normal" };
        PipelineFilterEvaluator.EvaluateGroup(group, source1, _fields).Should().BeTrue();

        // Case 2: Ronak, Price 3, VIP -> TRUE
        var source2 = new Dictionary<long, object?> { [1] = "Ronak", [2] = 3, [3] = "VIP" };
        PipelineFilterEvaluator.EvaluateGroup(group, source2, _fields).Should().BeTrue();

        // Case 3: Ronak, Price 3, Normal -> FALSE
        var source3 = new Dictionary<long, object?> { [1] = "Ronak", [2] = 3, [3] = "Normal" };
        PipelineFilterEvaluator.EvaluateGroup(group, source3, _fields).Should().BeFalse();

        // Case 4: Ashish, Price 10, VIP -> FALSE
        var source4 = new Dictionary<long, object?> { [1] = "Ashish", [2] = 10, [3] = "VIP" };
        PipelineFilterEvaluator.EvaluateGroup(group, source4, _fields).Should().BeFalse();
    }

    [Theory]
    [InlineData("not-equals", "Active", "Inactive", true)]
    [InlineData("not_equals", "Active", "Inactive", true)]
    [InlineData("greater-than", "10", "5", true)]
    [InlineData("less-than", "3", "5", true)]
    [InlineData("starts-with", "Hello", "He", true)]
    [InlineData("is-null", "", "", true)]
    [InlineData("is-not-null", "value", "", true)]
    public void EvaluateConditionOperator_HyphenatedConditionUiOperators_EvaluateCorrectly(
        string op, string left, string right, bool expected)
    {
        PipelineFilterEvaluator.EvaluateConditionOperator(left, op, right)
            .Should().Be(expected);
    }

    [Fact]
    public void EvaluateGroup_MultipleTopLevelGroups()
    {
        // Filter: (Name contains "Ronak" AND Price > 5) OR (Category = "VIP" AND Active = true)
        var g1 = new TriggerFilterGroup
        {
            LogicalOp = "OR",
            Rules = new List<TriggerFilterRule>
            {
                new() { Field = "Name", Operator = "contains", Value = "Ronak" },
                new() { Field = "Price", Operator = "greater_than", Value = "5" }
            }
        };

        var g2 = new TriggerFilterGroup
        {
            LogicalOp = "OR",
            Rules = new List<TriggerFilterRule>
            {
                new() { Field = "Category", Operator = "equals", Value = "VIP" },
                new() { Field = "Active", Operator = "is_true", Value = "" }
            }
        };

        var groups = new List<TriggerFilterGroup> { g1, g2 };

        // Group 1 true, Group 2 false -> TRUE
        var source1 = new Dictionary<long, object?> { [1] = "Ronak", [2] = 10, [3] = "Normal", [4] = "false" };
        groups.Any(g => PipelineFilterEvaluator.EvaluateGroup(g, source1, _fields)).Should().BeTrue();

        // Group 1 false, Group 2 true -> TRUE
        var source2 = new Dictionary<long, object?> { [1] = "Ashish", [2] = 3, [3] = "VIP", [4] = "true" };
        groups.Any(g => PipelineFilterEvaluator.EvaluateGroup(g, source2, _fields)).Should().BeTrue();

        // Both false -> FALSE
        var source3 = new Dictionary<long, object?> { [1] = "Ashish", [2] = 3, [3] = "Normal", [4] = "false" };
        groups.Any(g => PipelineFilterEvaluator.EvaluateGroup(g, source3, _fields)).Should().BeFalse();

        // Both true -> TRUE
        var source4 = new Dictionary<long, object?> { [1] = "Ronak", [2] = 10, [3] = "VIP", [4] = "true" };
        groups.Any(g => PipelineFilterEvaluator.EvaluateGroup(g, source4, _fields)).Should().BeTrue();
    }

    [Theory]
    // Configured Right Date: 2026-09-07T00:00:00.000Z
    // 1. Sep 6 23:59
    [InlineData("2026-09-06T23:59:59Z", "is", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-06T23:59:59Z", "is-not", "2026-09-07T00:00:00Z", true)]
    [InlineData("2026-09-06T23:59:59Z", "after", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-06T23:59:59Z", "on-or-after", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-06T23:59:59Z", "before", "2026-09-07T00:00:00Z", true)]
    [InlineData("2026-09-06T23:59:59Z", "on-or-before", "2026-09-07T00:00:00Z", true)]
    // 2. Sep 7 00:00
    [InlineData("2026-09-07T00:00:00Z", "is", "2026-09-07T00:00:00Z", true)]
    [InlineData("2026-09-07T00:00:00Z", "is-not", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-07T00:00:00Z", "after", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-07T00:00:00Z", "on-or-after", "2026-09-07T00:00:00Z", true)]
    [InlineData("2026-09-07T00:00:00Z", "before", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-07T00:00:00Z", "on-or-before", "2026-09-07T00:00:00Z", true)]
    // 3. Sep 7 16:18 (Critical same-day timestamp test!)
    [InlineData("2026-09-07T16:18:00Z", "is", "2026-09-07T00:00:00Z", true)]
    [InlineData("2026-09-07T16:18:00Z", "is-not", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-07T16:18:00Z", "after", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-07T16:18:00Z", "on-or-after", "2026-09-07T00:00:00Z", true)]
    [InlineData("2026-09-07T16:18:00Z", "before", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-07T16:18:00Z", "on-or-before", "2026-09-07T00:00:00Z", true)]
    // 4. Sep 7 23:59
    [InlineData("2026-09-07T23:59:59Z", "is", "2026-09-07T00:00:00Z", true)]
    [InlineData("2026-09-07T23:59:59Z", "is-not", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-07T23:59:59Z", "after", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-07T23:59:59Z", "on-or-after", "2026-09-07T00:00:00Z", true)]
    [InlineData("2026-09-07T23:59:59Z", "before", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-07T23:59:59Z", "on-or-before", "2026-09-07T00:00:00Z", true)]
    // 5. Sep 8 00:00
    [InlineData("2026-09-08T00:00:00Z", "is", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-08T00:00:00Z", "is-not", "2026-09-07T00:00:00Z", true)]
    [InlineData("2026-09-08T00:00:00Z", "after", "2026-09-07T00:00:00Z", true)]
    [InlineData("2026-09-08T00:00:00Z", "on-or-after", "2026-09-07T00:00:00Z", true)]
    [InlineData("2026-09-08T00:00:00Z", "before", "2026-09-07T00:00:00Z", false)]
    [InlineData("2026-09-08T00:00:00Z", "on-or-before", "2026-09-07T00:00:00Z", false)]
    public void EvaluateConditionOperator_DateOnlyOperators_CompleteTruthTable(
        string left, string op, string right, bool expected)
    {
        PipelineFilterEvaluator.EvaluateConditionOperator(left, op, right, typeCategory: "DATE")
            .Should().Be(expected);
    }

    [Fact]
    public void EvaluateConditionOperator_DynamicDateOperands_SameDayDifferentTime_EvaluatesDateOnly()
    {
        // Left: 23:59 on Sept 7, Right: 00:01 on Sept 7
        string left = "2026-09-07T23:59:00Z";
        string right = "2026-09-07T00:01:00Z";

        // AFTER should be false because calendar dates are identical
        PipelineFilterEvaluator.EvaluateConditionOperator(left, "after", right, typeCategory: "DATE")
            .Should().BeFalse();

        // IS should be true because calendar dates are identical
        PipelineFilterEvaluator.EvaluateConditionOperator(left, "is", right, typeCategory: "DATE")
            .Should().BeTrue();
    }

    // ── "On New Event" trigger filter on an encrypted field ─────────────────────────────────
    // PipelineTriggerInterceptor builds valuesSource straight from the plaintext field-id→value
    // dict the write path is about to persist (before SQL-side encryption ever runs), so this
    // evaluator never sees ciphertext — it isn't part of the SQL LIKE/= ciphertext bug that
    // affects Search Records / Copy Records. These confirm that holds even when the matched
    // field is marked IsEncrypted, and that behavior is identical to an unencrypted field.

    [Fact]
    public void EvaluateRule_EncryptedField_Contains_MatchesPlaintextValueFromTriggerPayload()
    {
        var fields = new List<AppField> { new() { Id = 6, Fid = 6, Name = "Name", TypeCode = "TEXT", IsEncrypted = true } };
        var rule = new TriggerFilterRule { Field = "Name", Operator = "contains", Value = "ronak" };

        PipelineFilterEvaluator.EvaluateRule(rule, new Dictionary<long, object?> { [6] = "Ronak Dhamsaniya" }, fields).Should().BeTrue();
        PipelineFilterEvaluator.EvaluateRule(rule, new Dictionary<long, object?> { [6] = "ronak dhamsaniya" }, fields).Should().BeTrue(); // case-insensitive
        PipelineFilterEvaluator.EvaluateRule(rule, new Dictionary<long, object?> { [6] = "Someone Else" }, fields).Should().BeFalse();
    }

    [Fact]
    public void EvaluateGroup_EncryptedAndNormalField_And_BehavesIdenticallyToUnencrypted()
    {
        var encryptedField = new AppField { Id = 6, Fid = 6, Name = "Name", TypeCode = "TEXT", IsEncrypted = true };
        var normalField = new AppField { Id = 7, Fid = 7, Name = "Status", TypeCode = "TEXT", IsEncrypted = false };
        var fields = new List<AppField> { encryptedField, normalField };
        var group = new TriggerFilterGroup
        {
            LogicalOp = "AND",
            Rules = new List<TriggerFilterRule>
            {
                new() { Field = "Name", Operator = "contains", Value = "ronak" },
                new() { Field = "Status", Operator = "equals", Value = "Active" }
            }
        };

        PipelineFilterEvaluator.EvaluateGroup(group, new Dictionary<long, object?> { [6] = "Ronak Dhamsaniya", [7] = "Active" }, fields).Should().BeTrue();
        PipelineFilterEvaluator.EvaluateGroup(group, new Dictionary<long, object?> { [6] = "Ronak Dhamsaniya", [7] = "Inactive" }, fields).Should().BeFalse();
        PipelineFilterEvaluator.EvaluateGroup(group, new Dictionary<long, object?> { [6] = "Someone Else", [7] = "Active" }, fields).Should().BeFalse();
    }

    // ── EvaluateFilterGroup: the Quickbase advanced-query grammar's in-memory evaluator ──────────
    // Same FilterGroup/FilterCondition tree CopyRecordsDefinition.ParseQuery produces for Copy Records
    // and Search Records' SQL filterTree — On New Event evaluates it here instead, against the changed
    // record's in-memory values, since a trigger has no SQL round-trip.

    [Fact]
    public void EvaluateFilterGroup_NullOrEmpty_MatchesEverything()
    {
        PipelineFilterEvaluator.EvaluateFilterGroup(null, new Dictionary<long, object?>(), _fields).Should().BeTrue();
    }

    [Theory]
    [InlineData("{1.EX.'Ronak'}", "Ronak", true)]
    [InlineData("{1.EX.'Ronak'}", "Someone Else", false)]
    [InlineData("{1.XEX.'Ronak'}", "Someone Else", true)]
    [InlineData("{1.CT.'Rona'}", "Ronak", true)]
    [InlineData("{1.XCT.'zzz'}", "Ronak", true)]
    [InlineData("{1.SW.'Ron'}", "Ronak", true)]
    [InlineData("{1.XSW.'zzz'}", "Ronak", true)]
    public void EvaluateFilterGroup_TextOperators_MatchQuickbaseSemantics(string query, string nameValue, bool expected)
    {
        var tree = CopyRecordsDefinition.ParseQuery(query, _fields);
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [1] = nameValue }, _fields).Should().Be(expected);
    }

    [Theory]
    [InlineData("{2.GT.'5'}", 10, true)]
    [InlineData("{2.GT.'5'}", 3, false)]
    [InlineData("{2.GTE.'5'}", 5, true)]
    [InlineData("{2.LT.'5'}", 3, true)]
    [InlineData("{2.LTE.'5'}", 5, true)]
    public void EvaluateFilterGroup_NumberOperators_MatchQuickbaseSemantics(string query, int priceValue, bool expected)
    {
        var tree = CopyRecordsDefinition.ParseQuery(query, _fields);
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [2] = priceValue }, _fields).Should().Be(expected);
    }

    [Fact]
    public void EvaluateFilterGroup_And_RequiresAllConditions()
    {
        var tree = CopyRecordsDefinition.ParseQuery("{3.EX.'Mumbai'}AND{2.GT.'1000'}", _fields);
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [3] = "Mumbai", [2] = 2000 }, _fields).Should().BeTrue();
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [3] = "Mumbai", [2] = 500 }, _fields).Should().BeFalse();
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [3] = "Delhi", [2] = 2000 }, _fields).Should().BeFalse();
    }

    [Fact]
    public void EvaluateFilterGroup_Or_RequiresAnyCondition()
    {
        var tree = CopyRecordsDefinition.ParseQuery("{3.EX.'Mumbai'}OR{3.EX.'Delhi'}", _fields);
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [3] = "Mumbai" }, _fields).Should().BeTrue();
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [3] = "Delhi" }, _fields).Should().BeTrue();
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [3] = "Pune" }, _fields).Should().BeFalse();
    }

    [Fact]
    public void EvaluateFilterGroup_NestedAndOr_EvaluatesInPrecedenceOrder()
    {
        // City is Mumbai AND (Price > 1000 OR Active is true)
        var tree = CopyRecordsDefinition.ParseQuery("{3.EX.'Mumbai'}AND({2.GT.'1000'}OR{4.EX.'true'})", _fields);
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [3] = "Mumbai", [2] = 2000, [4] = false }, _fields).Should().BeTrue();
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [3] = "Mumbai", [2] = 100, [4] = true }, _fields).Should().BeTrue();
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [3] = "Mumbai", [2] = 100, [4] = false }, _fields).Should().BeFalse();
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [3] = "Delhi", [2] = 2000, [4] = true }, _fields).Should().BeFalse();
    }

    [Theory]
    [InlineData("{1.WC.'Ron*'}", "Ronak", true)]
    [InlineData("{1.WC.'Ron*'}", "Someone", false)]
    [InlineData("{1.WC.'R?nak'}", "Ronak", true)]
    [InlineData("{1.XWC.'Ron*'}", "Someone", true)]
    public void EvaluateFilterGroup_Wildcard_MatchesQuickbaseWcSemantics(string query, string nameValue, bool expected)
    {
        var tree = CopyRecordsDefinition.ParseQuery(query, _fields);
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [1] = nameValue }, _fields).Should().Be(expected);
    }

    [Fact]
    public void EvaluateFilterGroup_FieldToFieldComparison_ComparesTwoFieldsOnSameRecord()
    {
        var tree = CopyRecordsDefinition.ParseQuery("{2.EX.'_FID_3'}", _fields); // Price == Category (both numeric-ish text compare)
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [2] = "10", [3] = "10" }, _fields).Should().BeTrue();
        PipelineFilterEvaluator.EvaluateFilterGroup(tree, new Dictionary<long, object?> { [2] = "10", [3] = "20" }, _fields).Should().BeFalse();
    }

    [Fact]
    public void EvaluateGroup_FidRule_WhenAnotherFieldsInternalIdCollides_UsesFieldWithThatFid()
    {
        // "Other" has internal Id 9 but FID 12; "Target" is FID 9. A rule on fid_9 must read Target.
        var fields = new List<AppField>
        {
            new() { Id = 9, Fid = 12, Name = "Other", TypeCode = "TEXT" },
            new() { Id = 50, Fid = 9, Name = "Target", TypeCode = "TEXT" }
        };
        var group = new TriggerFilterGroup
        {
            LogicalOp = "AND",
            Rules = new List<TriggerFilterRule> { new() { Field = "fid_9", Operator = "is", Value = "yes" } }
        };

        PipelineFilterEvaluator.EvaluateGroup(group, new Dictionary<long, object?> { [9] = "yes", [12] = "no" }, fields).Should().BeTrue();
        PipelineFilterEvaluator.EvaluateGroup(group, new Dictionary<long, object?> { [9] = "no", [12] = "yes" }, fields).Should().BeFalse();
    }
}

