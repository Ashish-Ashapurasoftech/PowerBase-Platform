using System;
using System.Threading;
using System.Threading.Tasks;
using PowerBase.Application.Common.Interfaces;

namespace PowerBase.Application.Pipelines.Queries.GetPipelineSchedule;

public class GetPipelineScheduleQueryHandler
{
    private readonly IPipelineRepository _pipelineRepo;
    private readonly IAppRepository? _appRepo;

    public GetPipelineScheduleQueryHandler(IPipelineRepository pipelineRepo, IAppRepository? appRepo = null)
    {
        _pipelineRepo = pipelineRepo;
        _appRepo = appRepo;
    }

    /// <summary>The time zone a pipeline's schedule starts with: its app's (UTC when it cannot be read).</summary>
    public async Task<string> DefaultTimeZoneAsync(Guid pipelinePublicId, CancellationToken ct)
    {
        if (_appRepo is null) return "UTC";
        var pipeline = await _pipelineRepo.GetByPublicIdAsync(pipelinePublicId, ct);
        return pipeline is null
            ? "UTC"
            : PowerBase.Domain.ValueObjects.AppTimeZone.Normalize(await _appRepo.GetTimeZoneIdByIdAsync(pipeline.AppId, ct)) ?? "UTC";
    }

    public async Task<PipelineScheduleResult?> HandleAsync(GetPipelineScheduleQuery query, CancellationToken ct)
    {
        var pipelineId = await _pipelineRepo.GetIdByPublicIdAsync(query.PipelinePublicId, ct);
        var schedule = await _pipelineRepo.GetScheduleByPipelineIdAsync(pipelineId, ct);
        if (schedule == null) return null;

        return new PipelineScheduleResult
        {
            PublicId = schedule.PublicId,
            PipelinePublicId = query.PipelinePublicId,
            ScheduleType = schedule.ScheduleType,
            Interval = schedule.Interval,
            TimeOfDay = schedule.TimeOfDay,
            Weekdays = schedule.Weekdays,
            MonthDay = schedule.MonthDay,
            MonthOfYear = schedule.MonthOfYear,
            RelativeWeek = schedule.RelativeWeek,
            RelativeDay = schedule.RelativeDay,
            TimeZone = schedule.TimeZone,
            CronExpression = schedule.CronExpression,
            NextRunOn = schedule.NextRunOn,
            LastRunOn = schedule.LastRunOn
        };
    }
}
