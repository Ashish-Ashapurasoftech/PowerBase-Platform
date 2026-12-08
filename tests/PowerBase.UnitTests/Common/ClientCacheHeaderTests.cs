using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using PowerBase.API.Middleware;
using Xunit;

namespace PowerBase.UnitTests.Common;

/// <summary>The web app's metadata cache lifetime is an app setting (<c>ClientCache__MetadataTtlSeconds</c>) the API puts on every response.</summary>
public class ClientCacheHeaderTests
{
    private static async Task<(string? Header, bool NextRan)> Send(ClientCacheOptions options)
    {
        var nextRan = false;
        var middleware = new ClientCacheHeaderMiddleware(_ => { nextRan = true; return Task.CompletedTask; }, Options.Create(options));
        var context = new DefaultHttpContext();
        await middleware.InvokeAsync(context);
        return (context.Response.Headers.TryGetValue(ClientCacheOptions.TtlHeader, out var value) ? value.ToString() : null, nextRan);
    }

    [Fact]
    public async Task Without_a_setting_the_default_is_five_minutes()
    {
        var (header, nextRan) = await Send(new ClientCacheOptions());
        header.Should().Be("300");
        nextRan.Should().BeTrue("the request goes on to the rest of the pipeline");
    }

    [Theory]
    [InlineData(900, "900")]
    [InlineData(0, "0")]
    [InlineData(-5, "0")]
    [InlineData(86_400, "86400")]
    [InlineData(1_000_000, "86400")]
    public async Task The_setting_is_sent_as_it_is_kept_between_zero_and_a_day(int seconds, string expected)
    {
        (await Send(new ClientCacheOptions { MetadataTtlSeconds = seconds })).Header.Should().Be(expected);
    }

    [Fact]
    public void The_header_name_is_the_one_the_web_app_and_the_cors_policy_use()
    {
        ClientCacheOptions.TtlHeader.Should().Be("X-Client-Cache-Ttl");
    }
}
