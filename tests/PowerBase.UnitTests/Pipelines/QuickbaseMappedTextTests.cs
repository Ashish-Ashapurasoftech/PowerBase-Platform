using PowerBase.Application.Pipelines;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>Create Record output text as Quickbase gives it (live probes, Test app, 2026-12-10).</summary>
public class QuickbaseMappedTextTests
{
    [Theory]
    [InlineData("1234.5", "1234.5")]
    [InlineData(" 42 ", "42")]
    [InlineData("1e3", "1E+3")]
    [InlineData("-0.5", "-0.5")]
    [InlineData("12.", "12")]
    [InlineData("0.25", "0.25")]
    [InlineData("4.0", "4.0")]
    [InlineData("007", "7")]
    [InlineData(".5", "0.5")]
    [InlineData("1e-2", "0.01")]
    [InlineData("0.00", "0.00")]
    [InlineData("1.5e2", "1.5E+2")]
    [InlineData("abc", null)]
    public void DecimalText_IsPythonDecimalText(string text, string? expected)
        => Assert.Equal(expected, QuickbaseMappedText.DecimalText(text));

    [Theory]
    [InlineData("Number", " 42 ", "42")]
    [InlineData("Rating", "3", "3")]
    [InlineData("Percent", "25", "25")]
    [InlineData("Time", "15:45", "15:45")]
    [InlineData("Time", "3pm", "3pm")]
    [InlineData("Duration", "90", "90")]
    [InlineData("Duration", "1.5", "1")]
    [InlineData("Text", "x", null)]
    [InlineData("Date", "12/25/2026", null)]
    public void For_FieldType(string type, string mapped, string? expected)
        => Assert.Equal(expected, QuickbaseMappedText.For(new AppField { TypeCode = type, Name = "F" }, mapped));

    [Theory]
    [InlineData("{{steps.ref_b.fid_11}}", "42")]
    [InlineData("{{b.fid_11}}", "42")]
    [InlineData("{{steps.ref_b.fid_12}}", null)]
    [InlineData("{{steps.ref_c.fid_11}}", null)]
    public void Lookup_ReadsTheKeptText(string token, string? expected)
    {
        const string payload = """{"steps":{"ref_b":{"fid_11":42.0,"_as_mapped":{"fid_11":"42"}},"ref_c":{"fid_11":1}}}""";
        Assert.Equal(expected, QuickbaseMappedText.Lookup(token, payload));
    }

    [Theory]
    [InlineData("Red,Blue", "['Red', 'Blue']")]
    [InlineData("Red, Blue", "['Red', 'Blue']")]
    [InlineData("Red;Blue", "['Red;Blue']")]
    [InlineData("Red", "['Red']")]
    [InlineData("[\"Red\",\"Blue\"]", "['Red;Blue']")]
    [InlineData("Bob's", "[\"Bob's\"]")]
    public void For_MultiChoice_IsThePythonListOfTheCommaSplitInput(string mapped, string expected)
        => Assert.Equal(expected, QuickbaseMappedText.For(new AppField { TypeCode = "MultiSelect", Name = "F" }, mapped));

    [Theory]
    [InlineData("[\"Red\",\"Blue\"]", "Red;Blue")]
    [InlineData("[\"Red\"]", "Red")]
    [InlineData("[]", "")]
    [InlineData("Red", "Red")]
    public void MultiChoice_FromARecord_ReadsAsSemicolonText(string stored, string expected)
        => Assert.Equal(expected, PipelineEngine.QuickbaseText("MultiSelect", stored, null));

    [Fact]
    public void CreateOutput_FieldsTheStepDidNotSet_ReadEmpty_ComputedAndIdStay()
    {
        var fields = new List<AppField>
        {
            new() { Fid = 3, Name = "Record ID#", TypeCode = "Number" },
            new() { Fid = 6, Name = "Text", TypeCode = "Text" },
            new() { Fid = 19, Name = "Flag", TypeCode = "Boolean" },
            new() { Fid = 4, Name = "Record Owner", TypeCode = "User" },
            new() { Fid = 25, Name = "Fx", TypeCode = "Formula_Text" },
        };
        var output = new Dictionary<string, object?> { ["fid_3"] = 7L, ["fid_6"] = "x", ["fid_19"] = false, ["fid_4"] = 40021L, ["fid_25"] = "calc" };

        PipelineEngine.BlankFieldsNotMapped(output, fields, new HashSet<long> { 6 });

        Assert.Equal(7L, output["fid_3"]);
        Assert.Equal("x", output["fid_6"]);
        Assert.Null(output["fid_19"]);
        Assert.Null(output["fid_4"]);
        Assert.Equal("calc", output["fid_25"]);
    }

    [Theory]
    [InlineData("{{steps.ref_b.fid_19}}", true)]
    [InlineData("{{steps.ref_a.fid_19}}", false)]
    public void IsRecordActionOutput_OnlyForCreateOrUpdateOutputs(string token, bool expected)
    {
        const string payload = """{"steps":{"ref_a":{"fid_19":false},"ref_b":{"fid_19":null,"_as_mapped":{}}}}""";
        Assert.Equal(expected, QuickbaseMappedText.IsRecordActionOutput(token, payload));
    }
}
