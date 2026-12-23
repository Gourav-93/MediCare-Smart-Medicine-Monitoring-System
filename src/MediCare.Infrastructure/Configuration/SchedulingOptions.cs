using System.ComponentModel.DataAnnotations;

namespace MediCare.Configuration;

public sealed class SchedulingOptions
{
    public const string SectionName = "Scheduling";

    [Required]
    public string LegacyTimeZoneId { get; init; } = "Asia/Kolkata";

    [Range(5, 300)]
    public int PollingSeconds { get; init; } = 15;

    [Range(1, 180)]
    public int MissedDoseGraceMinutes { get; init; } = 15;

    [Range(0, 30)]
    public int RecoveryDays { get; init; } = 7;

    [Range(30, 900)]
    public int ProcessingLeaseSeconds { get; init; } = 300;
}
