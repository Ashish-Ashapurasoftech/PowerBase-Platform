using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Formulas;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using PowerBase.Formula;

namespace PowerBase.UnitTests.Formulas;

public class FormulaProjectorTests
{
    private static FormulaProjector NewProjector()
    {
        var qc = Substitute.For<IQueryContext>();
        qc.UserId.Returns(0L);
        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        return new FormulaProjector(
            new FormulaEngine(), qc, runtime,
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IRecordRepository>(),
            Substitute.For<IAppRepository>());
    }

    private static AppField Field(int fid, string name, string typeCode, string? settings = null) => new()
    {
        Id = fid,
        Fid = fid,
        Name = name,
        TypeCode = typeCode,
        Settings = settings,
    };

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows(params Dictionary<string, object?>[] rows) =>
        rows.Cast<IReadOnlyDictionary<string, object?>>().ToList();

    [Fact]
    public void Projects_numeric_formula_over_field_values()
    {
        var fields = new List<AppField>
        {
            Field(1, "Qty", "Number"),
            Field(2, "Total", "Formula", "{\"resultType\":\"Number\",\"expression\":\"[Qty] * 2\"}"),
        };
        var rows = Rows(new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = 10m });

        var result = NewProjector().Project(fields, rows);

        result.Should().HaveCount(1);
        result[0][2].Should().Be(20m);
    }

    [Fact]
    public void A_formula_the_seed_already_holds_keeps_that_stored_value_and_what_reads_it_uses_it()
    {
        var fields = new List<AppField>
        {
            Field(1, "Qty", "Number"),
            Field(2, "Total", "Formula", "{\"resultType\":\"Number\",\"expression\":\"[Qty] * 2\"}"),
            Field(3, "Plus one", "Formula", "{\"resultType\":\"Number\",\"expression\":\"[Total] + 1\"}"),
        };
        var rows = Rows(new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = 10m });
        var seed = new List<IReadOnlyDictionary<long, object?>> { new Dictionary<long, object?> { [2] = 50m } };   // Total's stored value

        var result = NewProjector().Project(fields, rows, seed);

        result[0][2].Should().Be(50m, "the stored value is kept, not worked out again");
        result[0][3].Should().Be(51m, "a formula reading it sees the stored value");
    }

    [Fact]
    public void Text_formula_concatenates_fields()
    {
        var fields = new List<AppField>
        {
            Field(1, "First", "Text"),
            Field(2, "Last", "Text"),
            Field(3, "Full", "Formula", "{\"resultType\":\"Text\",\"expression\":\"[First] & [Last]\"}"),
        };
        var rows = Rows(new Dictionary<string, object?>
        {
            [PhysicalNaming.ColumnName(1)] = "Ada",
            [PhysicalNaming.ColumnName(2)] = "Lovelace",
        });

        NewProjector().Project(fields, rows)[0][3].Should().Be("AdaLovelace");
    }

    [Fact]
    public void UserToName_and_UserToEmail_resolve_a_user_field_from_the_directory_in_one_query()
    {
        var qc = Substitute.For<IQueryContext>();
        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        var users = Substitute.For<IUserRepository>();
        users.GetIdentitiesByIdsAsync(Arg.Any<IEnumerable<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, UserIdentity> { [5] = new("Hasim", "hasim@x.com"), [6] = new("Ada", "ada@x.com") });
        var sut = new FormulaProjector(
            new FormulaEngine(), qc, runtime,
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IRecordRepository>(),
            Substitute.For<IAppRepository>(), userRepo: users);

        var fields = new List<AppField>
        {
            Field(1, "Owner", "User"),
            Field(2, "Who", "Formula", "{\"resultType\":\"Text\",\"expression\":\"UserToName([Owner]) & \\\" <\\\" & UserToEmail([Owner]) & \\\">\\\"\"}"),
        };
        var rows = Rows(
            new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = 5L },
            new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = 6L },
            new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = 5L });

        var result = sut.Project(fields, rows);

        result[0][2].Should().Be("Hasim <hasim@x.com>");
        result[1][2].Should().Be("Ada <ada@x.com>");
        result[2][2].Should().Be("Hasim <hasim@x.com>");
        users.Received(1).GetIdentitiesByIdsAsync(Arg.Any<IEnumerable<long>>(), Arg.Any<CancellationToken>());
    }

    // ── ProjectAsync: what the evaluation would wait for is loaded first, without blocking ───────

    [Fact]
    public async Task ProjectAsync_loads_the_users_without_holding_the_thread_and_asks_the_directory_once()
    {
        var qc = Substitute.For<IQueryContext>();
        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        var directoryAnswer = new TaskCompletionSource<IReadOnlyDictionary<long, UserIdentity>>();
        var users = Substitute.For<IUserRepository>();
        users.GetIdentitiesByIdsAsync(Arg.Any<IEnumerable<long>>(), Arg.Any<CancellationToken>()).Returns(directoryAnswer.Task);
        var sut = new FormulaProjector(
            new FormulaEngine(), qc, runtime,
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IRecordRepository>(),
            Substitute.For<IAppRepository>(), userRepo: users);
        var fields = new List<AppField>
        {
            Field(1, "Owner", "User"),
            Field(2, "Who", "Formula", "{\"resultType\":\"Text\",\"expression\":\"UserToName([Owner])\"}"),
        };
        var rows = Rows(new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = 5L }, new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = 6L });

        var pending = sut.ProjectAsync(fields, rows);

        pending.IsCompleted.Should().BeFalse("the call returned while the directory had not answered: no thread is parked on it");
        directoryAnswer.SetResult(new Dictionary<long, UserIdentity> { [5] = new("Hasim", "h@x.com"), [6] = new("Ada", "a@x.com") });
        var result = await pending;

        result[0][2].Should().Be("Hasim");
        result[1][2].Should().Be("Ada");
        await users.Received(1).GetIdentitiesByIdsAsync(Arg.Any<IEnumerable<long>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProjectAsync_reads_the_app_public_id_once_however_many_batches_follow()
    {
        var qc = Substitute.For<IQueryContext>();
        var runtime = Substitute.For<IFormulaRuntimeContext>();
        runtime.UrlRoot.Returns(string.Empty);
        var appId = Guid.NewGuid();
        var apps = Substitute.For<IAppRepository>();
        apps.GetPublicIdByIdAsync(7, Arg.Any<CancellationToken>()).Returns(appId);
        var sut = new FormulaProjector(
            new FormulaEngine(), qc, runtime,
            Substitute.For<IAppTableRepository>(), Substitute.For<IAppFieldRepository>(), Substitute.For<IRecordRepository>(), apps);
        var table = new AppTable { Id = 3, AppId = 7 };
        var fields = new List<AppField> { Field(2, "App", "Formula", "{\"resultType\":\"Text\",\"expression\":\"AppID()\"}") };
        var rows = Rows(new Dictionary<string, object?>());

        var first = await sut.ProjectAsync(fields, rows, null, table);
        var second = await sut.ProjectAsync(fields, rows, null, table);
        var third = sut.Project(fields, rows, null, table);   // the synchronous entry point reuses it too

        first[0][2].Should().Be(appId.ToString());
        second[0][2].Should().Be(appId.ToString());
        third[0][2].Should().Be(appId.ToString());
        await apps.Received(1).GetPublicIdByIdAsync(7, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProjectAsync_gives_the_same_answer_as_Project()
    {
        var fields = new List<AppField>
        {
            Field(1, "Qty", "Number"),
            Field(2, "Total", "Formula", "{\"resultType\":\"Number\",\"expression\":\"[Qty] * 2\"}"),
        };
        var rows = Rows(new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = 10m }, new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = 4m });

        var sync = NewProjector().Project(fields, rows);
        var async = await NewProjector().ProjectAsync(fields, rows);

        async.Select(m => m[2]).Should().Equal(sync.Select(m => m[2]));
    }

    // ── Structured stored values: how the record grid stores them vs what a formula must see ──────

    [Fact]
    public void Phone_field_reads_as_the_number_not_its_stored_json()
    {
        var fields = new List<AppField>
        {
            Field(1, "Mobile", "Phone"),
            Field(2, "Dial", "Formula", "{\"resultType\":\"Text\",\"expression\":\"[Mobile]\"}"),
        };
        var rows = Rows(new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = "{\"number\":\"+919825012345\",\"ext\":\"12\"}" });

        NewProjector().Project(fields, rows)[0][2].Should().Be("+919825012345");
    }

    [Fact]
    public void MultiSelect_field_reads_as_its_choices_not_the_stored_json_array()
    {
        var fields = new List<AppField>
        {
            Field(1, "Tags", "MultiSelect"),
            Field(2, "Shown", "Formula", "{\"resultType\":\"Text\",\"expression\":\"[Tags]\"}"),
        };
        var rows = Rows(
            new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = "[\"Red\",\"Blue\"]" },
            new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = "Red, Blue" });   // older comma-separated rows

        var result = NewProjector().Project(fields, rows);

        result[0][2].Should().Be("Red, Blue");
        result[1][2].Should().Be("Red, Blue");
    }

    [Fact]
    public void Every_row_of_a_batch_reads_its_Phone_MultiSelect_and_lookup_of_a_Phone_as_text()
    {
        // The structured kinds are worked out once per batch and shared by the rows' contexts (they used to be rebuilt per row, which
        // cost far more than the formulas): a row must still get its own value converted, whichever field kind it is.
        var fields = new List<AppField>
        {
            Field(1, "Mobile", "Phone"),
            Field(2, "Tags", "MultiSelect"),
            Field(3, "Boss Phone", "Lookup", "{\"sourceTypeCode\":\"Phone\",\"resultTypeCode\":\"Phone\"}"),
            Field(4, "Plain", "Text"),
            Field(10, "Mobile Out", "Formula", "{\"resultType\":\"Text\",\"expression\":\"[Mobile]\"}"),
            Field(11, "Tags Out", "Formula", "{\"resultType\":\"Text\",\"expression\":\"[Tags]\"}"),
            Field(12, "Boss Out", "Formula", "{\"resultType\":\"Text\",\"expression\":\"[Boss Phone]\"}"),
            Field(13, "Plain Out", "Formula", "{\"resultType\":\"Text\",\"expression\":\"[Plain]\"}"),
        };
        var rows = Rows(
            Enumerable.Range(1, 4).Select(i => new Dictionary<string, object?>
            {
                [PhysicalNaming.ColumnName(1)] = $"{{\"number\":\"+9198250000{i}\",\"ext\":\"1\"}}",
                [PhysicalNaming.ColumnName(2)] = $"[\"Red{i}\",\"Blue{i}\"]",
                [PhysicalNaming.ColumnName(3)] = $"{{\"number\":\"+9197110000{i}\"}}",
                [PhysicalNaming.ColumnName(4)] = $"{{\"number\":\"kept-as-is-{i}\"}}",          // a plain Text field must NOT be reformatted
            }).ToArray());

        var result = NewProjector().Project(fields, rows);

        for (var i = 1; i <= 4; i++)
        {
            result[i - 1][10].Should().Be($"+9198250000{i}");
            result[i - 1][11].Should().Be($"Red{i}, Blue{i}");
            result[i - 1][12].Should().Be($"+9197110000{i}");
            result[i - 1][13].Should().Be($"{{\"number\":\"kept-as-is-{i}\"}}");
        }
    }

    [Fact]
    public void MultiUser_field_stored_as_a_json_id_array_reads_as_those_users()
    {
        var fields = new List<AppField>
        {
            Field(1, "Team", "MultiUser"),
            Field(2, "Members", "Formula_ListUser", "{\"expression\":\"[Team]\"}"),
            Field(3, "HowMany", "Formula", "{\"resultType\":\"Number\",\"expression\":\"Count([Team])\"}"),
        };
        var rows = Rows(new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = "[11,22]" });

        var result = NewProjector().Project(fields, rows);

        result[0][2].Should().BeAssignableTo<IEnumerable<string>>().Which.Should().Equal("11", "22");
        result[0][3].Should().Be(2m);
    }

    [Fact]
    public void Returns_empty_maps_when_no_formula_fields()
    {
        var fields = new List<AppField> { Field(1, "Qty", "Number") };
        var rows = Rows(new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = 5m });

        NewProjector().Project(fields, rows)[0].Should().BeEmpty();
    }

    [Fact]
    public void Invalid_expression_yields_null_not_exception()
    {
        var fields = new List<AppField>
        {
            Field(1, "Total", "Formula", "{\"resultType\":\"Number\",\"expression\":\"[Missing] + 1\"}"),
        };
        var rows = Rows(new Dictionary<string, object?>());

        NewProjector().Project(fields, rows)[0][1].Should().BeNull();
    }

    [Fact]
    public void Formula_MultiSelect_projects_a_text_list()
    {
        var fields = new List<AppField>
        {
            Field(1, "Tags", "Text"),
            Field(2, "TagList", "Formula_MultiSelect", "{\"expression\":\"Split([Tags], \\\",\\\")\"}"),
        };
        var rows = Rows(new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = "red,green,blue" });

        var result = NewProjector().Project(fields, rows);

        result[0][2].Should().BeAssignableTo<IEnumerable<string>>().Which.Should().Equal("red", "green", "blue");
    }

    [Fact]
    public void Formula_ListUser_projects_a_list_of_user_ids()
    {
        var fields = new List<AppField>
        {
            Field(1, "Team", "Text"),
            Field(2, "Members", "Formula_ListUser", "{\"expression\":\"ToUserList([Team])\"}"),
        };
        var rows = Rows(new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = "11,22" });

        var result = NewProjector().Project(fields, rows);

        result[0][2].Should().BeAssignableTo<IEnumerable<string>>().Which.Should().Equal("11", "22");
    }

    [Fact]
    public void Formula_MultiSelect_with_a_scalar_expression_projects_null_not_a_wrong_type()
    {
        var fields = new List<AppField>
        {
            Field(1, "Name", "Text"),
            Field(2, "Bad", "Formula_MultiSelect", "{\"expression\":\"[Name]\"}"),
        };
        var rows = Rows(new Dictionary<string, object?> { [PhysicalNaming.ColumnName(1)] = "x" });

        var result = NewProjector().Project(fields, rows);

        result[0][2].Should().NotBe("x");
    }
}
