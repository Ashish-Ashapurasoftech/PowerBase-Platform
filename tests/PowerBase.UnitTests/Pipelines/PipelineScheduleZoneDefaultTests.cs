using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines.Commands.UpdatePipelineSchedule;
using PowerBase.Application.Pipelines.Queries.GetPipelineSchedule;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

/// <summary>
/// A pipeline schedule that names no time zone starts in its app's zone (docs/timezone-per-app-plan.md, Phase 6); a zone it names is kept.
/// </summary>
public class PipelineScheduleZoneDefaultTests
{
    private readonly IPipelineRepository _pipelines = Substitute.For<IPipelineRepository>();
    private readonly IAppRepository _apps = Substitute.For<IAppRepository>();
    private readonly Guid _publicId = Guid.NewGuid();

    public PipelineScheduleZoneDefaultTests()
    {
        _pipelines.GetByPublicIdAsync(_publicId, Arg.Any<CancellationToken>()).Returns(new Pipeline { Id = 1, AppId = 7, IsActive = true });
        _pipelines.GetIdByPublicIdAsync(_publicId, Arg.Any<CancellationToken>()).Returns(1L);
        _pipelines.GetScheduleByPipelineIdAsync(1L, Arg.Any<CancellationToken>()).Returns((PipelineSchedule?)null);
        _pipelines.GetStepsByPipelineIdAsync(1L, Arg.Any<CancellationToken>()).Returns(new List<PipelineStep>
        {
            new() { Type = "query", Subtype = "search-records", DisplayOrder = 1, IsValidated = true },
        });
        _apps.GetTimeZoneIdByIdAsync(7, Arg.Any<CancellationToken>()).Returns("America/New_York");
    }

    private UpdatePipelineScheduleCommand Daily(string timeZone) =>
        new(_publicId, "daily", null, new TimeSpan(9, 0, 0), null, null, null, null, null, timeZone, "");

    [Fact]
    public async Task ASchedule_WithNoZone_RunsInTheAppZone()
    {
        var handler = new UpdatePipelineScheduleCommandHandler(_pipelines, Substitute.For<IQueryContext>(), _apps);

        await handler.HandleAsync(Daily(""), CancellationToken.None);

        await _pipelines.Received(1).CreateScheduleAsync(Arg.Is<PipelineSchedule>(s => s.TimeZone == "America/New_York"), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ASchedule_ThatNamesAZone_KeepsIt()
    {
        var handler = new UpdatePipelineScheduleCommandHandler(_pipelines, Substitute.For<IQueryContext>(), _apps);

        await handler.HandleAsync(Daily("Asia/Kolkata"), CancellationToken.None);

        await _pipelines.Received(1).CreateScheduleAsync(Arg.Is<PipelineSchedule>(s => s.TimeZone == "Asia/Kolkata"), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheDefaultZone_OfAPipelineWithNoSchedule_IsItsAppZone()
    {
        var handler = new GetPipelineScheduleQueryHandler(_pipelines, _apps);

        (await handler.DefaultTimeZoneAsync(_publicId, CancellationToken.None)).Should().Be("America/New_York");
    }

    [Fact]
    public async Task TheDefaultZone_OfAnAppWithNoneChosen_IsUtc()
    {
        _apps.GetTimeZoneIdByIdAsync(7, Arg.Any<CancellationToken>()).Returns((string?)null);
        var handler = new GetPipelineScheduleQueryHandler(_pipelines, _apps);

        (await handler.DefaultTimeZoneAsync(_publicId, CancellationToken.None)).Should().Be("UTC");
    }
}
