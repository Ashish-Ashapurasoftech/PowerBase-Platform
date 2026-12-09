using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using PowerBase.API.QuickbaseApi.Common;
using PowerBase.Application.Common;
using PowerBase.Infrastructure.Persistence;
using Xunit;

namespace PowerBase.UnitTests.QuickbaseApi;

/// <summary>2026-12-08: Quickbase-compatible calls run with no SQL command timeout, so a slow call still answers.</summary>
public class QbNoTimeoutTests
{
    private const string CONN = "Server=localhost;Database=x;Trusted_Connection=true;Encrypt=false";

    private static ControlConnectionFactory Control() =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = CONN }).Build());

    [Fact]
    public void Scope_SetsNoLimit_AndRestoresAfter()
    {
        SqlTimeoutScope.CommandTimeoutSeconds.Should().BeNull();
        using (SqlTimeoutScope.NoLimit())
        {
            SqlTimeoutScope.CommandTimeoutSeconds.Should().Be(0);
            using (SqlTimeoutScope.Begin(120)) SqlTimeoutScope.CommandTimeoutSeconds.Should().Be(120);
            SqlTimeoutScope.CommandTimeoutSeconds.Should().Be(0);
        }
        SqlTimeoutScope.CommandTimeoutSeconds.Should().BeNull();
    }

    [Fact]
    public void ControlConnection_InsideScope_HasNoCommandTimeout()
    {
        using (SqlTimeoutScope.NoLimit())
            new SqlConnectionStringBuilder(Control().Create().ConnectionString).CommandTimeout.Should().Be(0);
    }

    [Fact]
    public void ControlConnection_OutsideScope_KeepsTheDefault()
    {
        new SqlConnectionStringBuilder(Control().Create().ConnectionString).CommandTimeout.Should().Be(30);
    }

    [Theory]
    [InlineData("/db/bwi95mhkb", true)]
    [InlineData("/db/main", true)]
    [InlineData("/v1/records/query", true)]
    [InlineData("/V1/fields", true)]
    [InlineData("/tables/abc/records", false)]
    [InlineData("/dbx/abc", false)]
    [InlineData("/auth/login", false)]
    public void OnlyQuickbaseRoutes_AreCovered(string path, bool expected) =>
        QbNoTimeoutMiddleware.IsQuickbaseApi(new PathString(path)).Should().Be(expected);

    [Fact]
    public async Task Middleware_RunsQuickbaseRequestWithNoLimit_AndOthersUnchanged()
    {
        int? seen = -1;
        var mw = new QbNoTimeoutMiddleware(_ => { seen = SqlTimeoutScope.CommandTimeoutSeconds; return Task.CompletedTask; });

        await mw.InvokeAsync(new DefaultHttpContext { Request = { Path = "/db/abc" } });
        seen.Should().Be(0);

        await mw.InvokeAsync(new DefaultHttpContext { Request = { Path = "/tables/abc/records" } });
        seen.Should().BeNull();
        SqlTimeoutScope.CommandTimeoutSeconds.Should().BeNull();
    }
}
