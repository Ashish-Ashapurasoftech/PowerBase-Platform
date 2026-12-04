using System;

namespace PowerBase.API.Models.Pipelines;

public class UpdatePipelineScheduleRequest
{
    public string ScheduleType { get; set; } = string.Empty;
    public int? Interval { get; set; }
    public TimeSpan? TimeOfDay { get; set; }
    public string? Weekdays { get; set; }
    public string? MonthDay { get; set; }
    public int? MonthOfYear { get; set; }
    public int? RelativeWeek { get; set; }
    public int? RelativeDay { get; set; }
    /// <summary>The zone the schedule's times are in; the pipeline's app zone when omitted.</summary>
    public string? TimeZone { get; set; }
    public string CronExpression { get; set; } = string.Empty;
}
