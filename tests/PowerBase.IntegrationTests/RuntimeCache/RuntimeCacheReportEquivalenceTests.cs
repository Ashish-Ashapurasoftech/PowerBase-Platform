using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PowerBase.IntegrationTests.Infrastructure;
using Xunit.Abstractions;

namespace PowerBase.IntegrationTests.RuntimeCache;

/// <summary>
/// Phase 1 of the runtime field cache (rows whose three value columns are all empty are no longer stored): the answer of a report must not
/// change. Each test runs Table / Summary / Chart reports through the real API on a real database, on a host with the runtime cache on (the
/// report waits for the build, then reads the filtered or grouped runtime field from <c>rt.RuntimeFieldValue</c>):
/// <list type="number">
/// <item>with the cache as it is built now (a record whose value is empty has no row), then</item>
/// <item>after the missing rows are added as rows of NULLs, which is what the cache held before Phase 1.</item>
/// </list>
/// The two answers must be identical, byte for byte. The answers of a host with the cache off are listed too, as notes: a cached answer and a
/// dynamic one can differ for reasons that have nothing to do with the empty rows (an empty text read as NULL, rounding of an average, …),
/// and those differences are the same before and after Phase 1. The data is chosen so that most of the cached text values are empty.
/// </summary>
[Collection("PowerBase")]
public class RuntimeCacheReportEquivalenceTests : IntegrationTestBase
{
    private const int RecordCount = 60;

    private readonly PowerBaseWebApplicationFactory _factory;
    private readonly HttpClient _cacheOn;

    private readonly ITestOutputHelper _output;

    public RuntimeCacheReportEquivalenceTests(PowerBaseWebApplicationFactory factory, ITestOutputHelper output) : base(factory)
    {
        _factory = factory;
        _output = output;
        // A second host on the same database with the runtime cache on (Where = Api: this process builds it).
        _cacheOn = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["RuntimeCache:Enabled"] = "true" }))).CreateClient();
    }

    private sealed record Scenario(string Token, Guid TableId, long TableInternalId, long Name, long Region, long Salary, long Annual, long Band,
        int HighCount, string TenantConnection);

    private sealed record Created(long Id);

    [Fact]
    public async Task Table_report_filtered_on_runtime_fields_does_not_change_when_empty_values_are_not_stored()
    {
        var s = await SeedAsync();
        var reports = new Dictionary<string, Guid>
        {
            ["band = High"] = await TableReportAsync(s, Condition(s.Band, "eq", "High")),
            ["band <> High"] = await TableReportAsync(s, Condition(s.Band, "ne", "High")),
            ["band is empty"] = await TableReportAsync(s, Condition(s.Band, "isEmpty", null)),
            ["band is not empty"] = await TableReportAsync(s, Condition(s.Band, "isNotEmpty", null)),
            ["annual >= 1200"] = await TableReportAsync(s, Condition(s.Annual, "gte", "1200")),
            ["annual < 1200"] = await TableReportAsync(s, Condition(s.Annual, "lt", "1200")),
            ["annual is empty"] = await TableReportAsync(s, Condition(s.Annual, "isEmpty", null)),
        };

        var answers = await CompareAsync(s, reports);

        // The data really has both kinds of rows, or the comparison proves little (a cached answer read from the rows that are stored).
        Rows(answers.Skipped["band = High"]).Should().Be(s.HighCount);
        Rows(answers.Skipped["band is not empty"]).Should().Be(s.HighCount);
    }

    [Fact]
    public async Task Summary_report_grouped_on_a_runtime_field_does_not_change_when_empty_values_are_not_stored()
    {
        var s = await SeedAsync();
        var reports = new Dictionary<string, Guid>
        {
            ["summary grouped on Band"] = await ReportAsync(s, new
            {
                reportType = "Summary",
                rowGroupLevels = new[] { new { fieldId = s.Band, groupByMode = "EqualValues" } },
                aggregations = new[] { new { fieldId = s.Salary, function = "Sum", displayAs = "Normal" }, new { fieldId = s.Salary, function = "Avg", displayAs = "Normal" } },
            }),
            ["summary grouped on Region, Band <> High"] = await ReportAsync(s, new
            {
                reportType = "Summary",
                rowGroupLevels = new[] { new { fieldId = s.Region, groupByMode = "EqualValues" } },
                aggregations = new[] { new { fieldId = s.Salary, function = "Sum", displayAs = "Normal" } },
                filterTree = Condition(s.Band, "ne", "High"),
            }),
            ["summary grouped on Region, Band is empty"] = await ReportAsync(s, new
            {
                reportType = "Summary",
                rowGroupLevels = new[] { new { fieldId = s.Region, groupByMode = "EqualValues" } },
                aggregations = new[] { new { fieldId = s.Salary, function = "Sum", displayAs = "Normal" } },
                filterTree = Condition(s.Band, "isEmpty", null),
            }),
        };

        var answers = await CompareAsync(s, reports);

        answers.Skipped["summary grouped on Band"].Should().Contain("High", "the report has a High group");
    }

    [Fact]
    public async Task Chart_report_with_a_runtime_field_does_not_change_when_empty_values_are_not_stored()
    {
        var s = await SeedAsync();
        var reports = new Dictionary<string, Guid>
        {
            ["chart by Region, Band as series"] = await ReportAsync(s, new
            {
                reportType = "Chart",
                groupByFieldId = s.Region,
                aggregations = new[] { new { fieldId = s.Salary, function = "Sum", displayAs = "Normal" } },
                chart = new { chartType = "Bar", seriesFieldId = s.Band, seriesMode = "EqualValues" },
            }),
            ["chart by Band"] = await ReportAsync(s, new
            {
                reportType = "Chart",
                groupByFieldId = s.Band,
                aggregations = new[] { new { fieldId = s.Salary, function = "Sum", displayAs = "Normal" } },
                chart = new { chartType = "Bar" },
            }),
            ["chart by Region, Band <> High"] = await ReportAsync(s, new
            {
                reportType = "Chart",
                groupByFieldId = s.Region,
                aggregations = new[] { new { fieldId = s.Salary, function = "Sum", displayAs = "Normal" } },
                chart = new { chartType = "Bar" },
                filterTree = Condition(s.Band, "ne", "High"),
            }),
        };

        await CompareAsync(s, reports);
    }

    [Fact]
    public async Task A_record_with_no_cached_row_reads_as_empty_and_only_the_cached_path_does_that()
    {
        // Proves the cache is what answers the report on the "on" host, and that "no row" means "empty" (what skipping the all-empty rows relies on).
        var s = await SeedAsync();
        var high = await TableReportAsync(s, Condition(s.Band, "eq", "High"));
        var empty = await TableReportAsync(s, Condition(s.Band, "isEmpty", null));

        (await RunAsync(_cacheOn, s.Token, high)).GetProperty("totalCount").GetInt32().Should().Be(s.HighCount);   // builds the cache

        await using var tenant = new SqlConnection(s.TenantConnection);
        await tenant.OpenAsync();
        var removed = await tenant.ExecuteAsync(
            "DELETE TOP (1) FROM rt.RuntimeFieldValue WHERE CacheKey = 0 AND TableId = @t AND Fid = @fid AND ValueText = N'High'",
            new { t = s.TableInternalId, fid = await FidAsync(tenant, s.Band) });
        removed.Should().Be(1);

        (await RunAsync(_cacheOn, s.Token, high)).GetProperty("totalCount").GetInt32().Should().Be(s.HighCount - 1, "the record whose cached row is gone reads as empty");
        (await RunAsync(_cacheOn, s.Token, empty)).GetProperty("totalCount").GetInt32().Should().Be(RecordCount - s.HighCount + 1);
        (await RunAsync(Client, s.Token, high)).GetProperty("totalCount").GetInt32().Should().Be(s.HighCount, "the host without the cache works the value out and is not affected");
    }

    private sealed record Answers(IReadOnlyDictionary<string, string> Off, IReadOnlyDictionary<string, string> Skipped);

    /// <summary>Runs every report on the host without the cache (notes only), on the host with it (empty values not stored), adds the rows
    /// the cache held before Phase 1 (all three value columns NULL) and runs them again: the two cached answers must be the same.</summary>
    private async Task<Answers> CompareAsync(Scenario s, IReadOnlyDictionary<string, Guid> reports)
    {
        var off = new Dictionary<string, string>();
        foreach (var (name, id) in reports) off[name] = (await RunAsync(Client, s.Token, id)).GetRawText();

        var skipped = new Dictionary<string, string>();
        foreach (var (name, id) in reports) skipped[name] = (await RunAsync(_cacheOn, s.Token, id)).GetRawText();   // the first one waits for the build

        await AssertCacheHoldsOnlyValuesAsync(s, s.Band, expectedRows: s.HighCount);
        var added = await AddEmptyRowsAsync(s);
        added.Should().BeGreaterThan(0, "records with an empty value had no row; they now have a row of NULLs, as before Phase 1");

        var filled = new Dictionary<string, string>();
        foreach (var (name, id) in reports) filled[name] = (await RunAsync(_cacheOn, s.Token, id)).GetRawText();

        // What Phase 1 must not change.
        foreach (var name in reports.Keys)
            if (Difference(filled[name], skipped[name], name) is { } changed)
                throw new Xunit.Sdk.XunitException("Not storing the empty values changed the answer. " + changed);

        // Notes: cached or dynamic. Same before and after Phase 1 (the answers above are equal), so not asserted here.
        foreach (var name in reports.Keys)
            if (Difference(off[name], skipped[name], name) is { } note) _output.WriteLine("NOTE (cache on vs off, not caused by Phase 1): " + note);
        return new Answers(off, skipped);
    }

    /// <summary>Adds a row of NULLs for every record that has no cached row, for every field of the table that was built: what the cache held
    /// before Phase 1. Returns how many rows were added.</summary>
    private static async Task<int> AddEmptyRowsAsync(Scenario s)
    {
        await using var tenant = new SqlConnection(s.TenantConnection);
        await tenant.OpenAsync();
        return await tenant.ExecuteAsync($"""
            INSERT INTO rt.RuntimeFieldValue (CacheKey, TableId, Fid, RecordId, ValueText, ValueNum, ValueDate)
            SELECT st.CacheKey, st.TableId, st.Fid, r.Id, NULL, NULL, NULL
            FROM rt.RuntimeFieldCacheState st
            JOIN data.t_{s.TableInternalId} r ON r.IsDeleted = 0
            WHERE st.TableId = @t AND st.Status = 2
              AND NOT EXISTS (SELECT 1 FROM rt.RuntimeFieldValue v WHERE v.CacheKey = st.CacheKey AND v.TableId = st.TableId AND v.Fid = st.Fid AND v.RecordId = r.Id)
            """, new { t = s.TableInternalId });
    }

    // ── Setup ────────────────────────────────────────────────────────────────

    private async Task<Scenario> SeedAsync()
    {
        var (token, _) = await SignupAsync();
        var appId = await CreateAppAsync(token);
        var tableId = await CreateTableAsync(token, appId);

        var name = await AddFieldAsync(token, tableId, "Text", "Name");
        var region = await AddFieldAsync(token, tableId, "Text", "Region");
        var salary = await AddFieldAsync(token, tableId, "Number", "Salary");
        var annual = await AddFieldAsync(token, tableId, "Formula_Number", "Annual", "{\"Expression\":\"[Salary] * 12\"}");
        var band = await AddFieldAsync(token, tableId, "Formula_Text", "Band", "{\"Expression\":\"If([Salary] > 300, \\\"High\\\", \\\"\\\")\"}");

        var regions = new[] { "North", "South", "East" };
        var high = 0;
        for (var i = 1; i <= RecordCount; i++)
        {
            var fields = new Dictionary<string, object?> { [$"{name}"] = $"Emp {i}", [$"{region}"] = regions[i % 3] };
            if (i % 4 != 0)   // every 4th has no salary at all
            {
                fields[$"{salary}"] = i * 10;
                if (i * 10 > 300) high++;
            }
            await CreateRecordAsync(token, tableId, fields);
        }

        var tenantConnection = await TenantConnectionAsync(token);
        await using var tenant = new SqlConnection(tenantConnection);
        await tenant.OpenAsync();
        // Never stored in a column: the two formulas are runtime fields, which is what the cache is for.
        await tenant.ExecuteAsync("UPDATE meta.AppField SET MaterializeMode = 2 WHERE Id IN (@annual, @band)", new { annual, band });
        var tableInternalId = await tenant.ExecuteScalarAsync<long>("SELECT Id FROM meta.AppTable WHERE PublicId = @tableId", new { tableId });

        return new Scenario(token, tableId, tableInternalId, name, region, salary, annual, band, high, tenantConnection);
    }

    private async Task<long> AddFieldAsync(string token, Guid tableId, string typeCode, string label, string? settings = null)
    {
        var response = await PostAsync($"/tables/{tableId}/fields", new { typeCode, label, settings }, token);
        (await response.Content.ReadAsStringAsync()).Should().NotBeNull();
        response.IsSuccessStatusCode.Should().BeTrue($"creating the field {label}: {await response.Content.ReadAsStringAsync()}");
        return (await ReadData<Created>(response)).Id;
    }

    private async Task<string> TenantConnectionAsync(string token)
    {
        var tenantId = long.Parse(ClaimOf(token, "tid"));
        var control = _factory.Services.GetRequiredService<IConfiguration>()["ConnectionStrings:DefaultConnection"]!;
        await using var conn = new SqlConnection(control);
        await conn.OpenAsync();
        var database = await conn.ExecuteScalarAsync<string?>("SELECT DatabaseName FROM meta.Tenant WHERE Id = @tenantId", new { tenantId });
        return string.IsNullOrEmpty(database) ? control : new SqlConnectionStringBuilder(control) { InitialCatalog = database }.ConnectionString;
    }

    private static string ClaimOf(string jwt, string claim)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
        return doc.RootElement.GetProperty(claim).ToString();
    }

    private static object Condition(long fieldId, string op, string? value) => new
    {
        logic = "and",
        nodes = new[] { new { condition = new { fieldId, @operator = op, value } } },
    };

    private Task<Guid> TableReportAsync(Scenario s, object filterTree) => ReportAsync(s, new
    {
        reportType = "Table",
        columns = new[] { s.Name, s.Region, s.Salary, s.Annual, s.Band },
        filterTree,
    });

    private async Task<Guid> ReportAsync(Scenario s, object definition)
    {
        // The anonymous definition carries the per-type parts; name, visibility and the table are the same for every report.
        var merged = JsonSerializer.SerializeToNode(definition)!.AsObject();
        merged["name"] = $"Report {Guid.NewGuid():N}";
        merged["visibility"] = "Personal";
        var response = await PostAsync($"/tables/{s.TableId}/reports", merged, s.Token);
        response.IsSuccessStatusCode.Should().BeTrue($"creating the report: {await response.Content.ReadAsStringAsync()}");
        return (await ReadData<CreatedReport>(response)).Id;
    }

    private sealed record CreatedReport(Guid Id);

    // ── Running and checking ─────────────────────────────────────────────────

    /// <summary>Runs the report and returns <c>data</c>. A host with the cache on answers 202 "preparing" until the build is done: ask again.</summary>
    private static async Task<JsonElement> RunAsync(HttpClient client, string token, Guid reportId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/reports/{reportId}/run")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { page = 1, pageSize = 100 }), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                DateTime.UtcNow.Should().BeBefore(deadline, $"the cache build should have finished: {body}");
                await Task.Delay(500);
                continue;
            }
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
        }
    }

    /// <summary>Null when the two answers are the same JSON, otherwise a short description of how they differ (the answers are far too long to print).</summary>
    private static string? Difference(string first, string second, string label)
    {
        first = WithoutRequestTimes(first);
        second = WithoutRequestTimes(second);
        if (first == second) return null;
        using var a = JsonDocument.Parse(first);
        using var b = JsonDocument.Parse(second);
        var sb = new StringBuilder($"{label}: totalCount {Text(a.RootElement, "totalCount")} vs {Text(b.RootElement, "totalCount")};");
        var aRows = a.RootElement.TryGetProperty("rows", out var ar) ? ar.EnumerateArray().Select(r => r.GetRawText()).ToList() : [];
        var bRows = b.RootElement.TryGetProperty("rows", out var br) ? br.EnumerateArray().Select(r => r.GetRawText()).ToList() : [];
        sb.Append($" rows {aRows.Count} vs {bRows.Count};");
        var i = Enumerable.Range(0, Math.Min(aRows.Count, bRows.Count)).FirstOrDefault(n => aRows[n] != bRows[n], -1);
        if (i >= 0) sb.Append($" first different row #{i}: [{aRows[i]}] vs [{bRows[i]}]");
        else if (aRows.Count != bRows.Count) sb.Append($" first row only in the {(aRows.Count > bRows.Count ? "first" : "second")} answer: [{(aRows.Count > bRows.Count ? aRows[bRows.Count] : bRows[aRows.Count])}]");
        return sb.ToString();

        static string Text(JsonElement e, string n) => e.TryGetProperty(n, out var v) ? v.ToString() : "(none)";
    }

    /// <summary>The rows a Summary or Chart report makes up (all-zero id) carry the time of the request: not part of the answer.</summary>
    private static string WithoutRequestTimes(string dataJson)
    {
        var root = JsonNode.Parse(dataJson)!;
        if (root["rows"] is JsonArray rows)
            foreach (var row in rows.OfType<JsonObject>().Where(r => r["id"]?.ToString() == Guid.Empty.ToString()))
            {
                row.Remove("createdOn");
                row.Remove("modifiedOn");
            }
        return root.ToJsonString();
    }

    private static int Rows(string dataJson)
    {
        using var doc = JsonDocument.Parse(dataJson);
        return doc.RootElement.GetProperty("totalCount").GetInt32();
    }

    private static async Task<int> FidAsync(SqlConnection tenant, long fieldId) =>
        await tenant.ExecuteScalarAsync<int>("SELECT Fid FROM meta.AppField WHERE Id = @fieldId", new { fieldId });

    /// <summary>The cache of the field is Ready and holds exactly the non-empty values: no row with all three value columns empty.</summary>
    private static async Task AssertCacheHoldsOnlyValuesAsync(Scenario s, long fieldId, int expectedRows)
    {
        await using var tenant = new SqlConnection(s.TenantConnection);
        await tenant.OpenAsync();
        var fid = await FidAsync(tenant, fieldId);
        var status = await tenant.ExecuteScalarAsync<int?>(
            "SELECT Status FROM rt.RuntimeFieldCacheState WHERE CacheKey = 0 AND TableId = @t AND Fid = @fid", new { t = s.TableInternalId, fid });
        status.Should().Be(2, "the field was built (Ready)");
        var (total, empty) = await tenant.QuerySingleAsync<(int Total, int Empty)>("""
            SELECT COUNT(*) AS Total, ISNULL(SUM(CASE WHEN ValueText IS NULL AND ValueNum IS NULL AND ValueDate IS NULL THEN 1 ELSE 0 END), 0) AS Empty
            FROM rt.RuntimeFieldValue WHERE CacheKey = 0 AND TableId = @t AND Fid = @fid
            """, new { t = s.TableInternalId, fid });
        empty.Should().Be(0, "an empty value is not stored");
        total.Should().Be(expectedRows);
    }
}
