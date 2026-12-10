using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines;
using PowerBase.Domain.Entities;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>Execution history of a Make Request, as Quickbase shows it (2026-12-09): a failed request shows the step's own
/// error ("Remote service reported an error: HTTP status code 404 for URL ..."); a request that completed shows its status.</summary>
public class MakeRequestHistoryMessageTests
{
    private static PipelineAuditFormatter Formatter() => new(
        Substitute.For<IPipelineRepository>(), Substitute.For<IAppRepository>(), Substitute.For<IAppTableRepository>(),
        Substitute.For<IAppFieldRepository>(), Substitute.For<IUserRepository>(), Substitute.For<IRecordRepository>());

    private static PipelineStep Step() => new() { Id = 7, RefId = "ref_req", Type = "action", Subtype = "make-request", Label = "Make Request", ConfigJson = "{}" };

    [Theory]
    [InlineData("Remote service reported an error: HTTP status code 404 for URL https://httpbin.org/status/404", 404)]
    [InlineData("Remote service still reports an error after several retries: HTTP status code 500 for URL https://httpbin.org/status/500", 500)]
    [InlineData("PowerBase reported an error: No such database; We can't find it", 404)]
    public void FailedRequest_ShowsTheStepsOwnError(string error, int status)
    {
        var input = $"{{\"Url\":\"https://httpbin.org/status/{status}\",\"Method\":\"POST\",\"HTTPStatus\":{status}}}";
        var output = System.Text.Json.JsonSerializer.Serialize(new { ErrorMessage = error, ExceptionType = "PipelineRequestRejectedException" });
        var (_, outputJson, message) = Formatter().FormatStepRun(Step(), input, output, "Failed", "c", DateTime.UtcNow, DateTime.UtcNow);
        Assert.Equal(error, message);
        Assert.Contains(status.ToString(), outputJson);
    }

    [Fact]
    public void CompletedRequest_WithAnErrorStatus_ShowsTheStatus()
    {
        var input = "{\"Url\":\"https://httpbin.org/status/404\",\"Method\":\"POST\",\"HTTPStatus\":404}";
        var (_, _, message) = Formatter().FormatStepRun(Step(), input, "null", "Success", "c", DateTime.UtcNow, DateTime.UtcNow);
        Assert.Equal("POST request to httpbin.org completed with HTTP 404.", message);
    }

    [Fact]
    public void FailedRequest_WithoutAResponse_KeepsTheGenericMessage()
    {
        var input = "{\"Url\":\"https://unreachable.example/x\",\"Method\":\"GET\"}";
        var output = "{\"ErrorMessage\":\"No such host is known.\",\"ExceptionType\":\"HttpRequestException\"}";
        var (_, _, message) = Formatter().FormatStepRun(Step(), input, output, "Failed", "c", DateTime.UtcNow, DateTime.UtcNow);
        Assert.Equal("GET request to unreachable.example failed without an HTTP response.", message);
    }
}
