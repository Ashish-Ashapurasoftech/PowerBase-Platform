using PowerBase.Application.Pipelines;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>The editor's Select tab stores Quickbase's labels; imported steps hold the codes. Both must work.</summary>
public class MakeRequestSelectLabelTests
{
    [Theory]
    [InlineData("HTTP Basic", "http-basic")]
    [InlineData("http digest", "http-digest")]
    [InlineData("OAuth 2.0 Client Credentials", "oauth2-client")]
    [InlineData("oauth2-client", "oauth2-client")]
    [InlineData("HTTP-BASIC", "http-basic")]
    [InlineData("None", "")]
    [InlineData("", "")]
    public void Authentication_LabelOrCode_NormalizesToCode(string input, string expected)
    {
        Assert.Equal(expected, MakeRequestDefinition.NormalizeAuthentication(input));
    }

    [Fact]
    public void Validate_AcceptsQuickbaseLabelsAndPlacementInAnyCase()
    {
        var config = new MakeRequestDefinition { RequestMode = "webhooks", Url = "https://httpbin.org/anything", Method = "POST", Authentication = "OAuth 2.0 Client Credentials", OAuthCredentialsPlacement = "Both" };
        config.Validate();
        Assert.Equal("oauth2-client", config.Authentication);
    }

    [Fact]
    public void Validate_UnknownAuthentication_Throws()
    {
        var config = new MakeRequestDefinition { RequestMode = "webhooks", Url = "https://httpbin.org/anything", Authentication = "Kerberos" };
        Assert.Throws<InvalidOperationException>(config.Validate);
    }
}
