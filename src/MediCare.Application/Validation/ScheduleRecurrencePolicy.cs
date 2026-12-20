using MediCare.DTOs;
using MediCare.Models;

namespace MediCare.Services;

public sealed record NormalizedRecurrence(
    string Frequency,
    int? WeekdaysMask,
    int? IntervalDays,
    DateTime? AnchorDate,
    DateTime? SpecificDate,
    DateTime? StartDate,
    DateTime? EndDate);

public static class ScheduleRecurrencePolicy
{
    private static DateTime? Date(DateTime? value) => value?.Date;

    public static NormalizedRecurrence Normalize(MedicineScheduleDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        var frequency = dto.Frequency?.Trim().ToUpperInvariant();
        var start = Date(dto.StartDate);
        var end = Date(dto.EndDate);
        if (start.HasValue && end.HasValue && end < start)
            throw new ArgumentException("Schedule end date cannot be before its start date.");

        return frequency switch
        {
            "DAILY" => new("Daily", null, 1, start, null, start, end),
            "ALTERNATEDAY" or "ALTERNATE-DAY" => Interval(dto, 2, start, end, "AlternateDay"),
            "INTERVAL" or "CUSTOM" => Interval(dto, dto.IntervalDays, start, end, "Interval"),
            "WEEKLY" => Weekdays(dto, start, end, true),
            "WEEKDAYS" or "SELECTEDWEEKDAYS" => Weekdays(dto, start, end, false),
            "DATESPECIFIC" or "DATE-SPECIFIC" => Specific(dto, start, end),
            _ => throw new ArgumentException(
                "Frequency must be Daily, Weekly, Weekdays, AlternateDay, Interval or DateSpecific.")
        };
    }

    private static NormalizedRecurrence Interval(MedicineScheduleDto dto, int? days,
        DateTime? start, DateTime? end, string frequency)
    {
        if (days is < 1 or > 365)
            throw new ArgumentException("Recurrence interval must be between 1 and 365 days.");
        var anchor = Date(dto.AnchorDate) ?? start;
        if (!anchor.HasValue)
            throw new ArgumentException("An anchor date is required for interval schedules.");
        return new(frequency, null, days, anchor, null, start, end);
    }

    private static NormalizedRecurrence Weekdays(MedicineScheduleDto dto,
        DateTime? start, DateTime? end, bool weekly)
    {
        var days = dto.Weekdays?.Distinct().ToArray() ?? [];
        if (days.Length == 0 || (weekly && days.Length != 1))
            throw new ArgumentException(weekly
                ? "Weekly schedules require exactly one weekday."
                : "Select at least one weekday.");
        var mask = days.Aggregate(0, (value, day) => value | (1 << (int)day));
        return new(weekly ? "Weekly" : "Weekdays", mask, null, null, null, start, end);
    }

    private static NormalizedRecurrence Specific(MedicineScheduleDto dto,
        DateTime? start, DateTime? end)
    {
        var date = Date(dto.SpecificDate);
        if (!date.HasValue)
            throw new ArgumentException("A specific date is required.");
        if ((start.HasValue && date < start) || (end.HasValue && date > end))
            throw new ArgumentException("The specific date must be inside the schedule course.");
        return new("DateSpecific", null, null, date, date, start, end);
    }

    public static bool OccursOn(MedicineSchedule schedule, DateTime localDate)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var date = localDate.Date;
        if (schedule.IsPaused || schedule.IsRetired ||
            (schedule.CourseStartDate.HasValue && date < schedule.CourseStartDate.Value.Date) ||
            (schedule.CourseEndDate.HasValue && date > schedule.CourseEndDate.Value.Date))
            return false;

        return schedule.Frequency?.Trim().ToUpperInvariant() switch
        {
            "DAILY" => true,
            "WEEKLY" or "WEEKDAYS" => schedule.WeekdaysMask.HasValue &&
                (schedule.WeekdaysMask.Value & (1 << (int)date.DayOfWeek)) != 0,
            "ALTERNATEDAY" or "INTERVAL" => schedule.IntervalDays is > 0 &&
                schedule.RecurrenceAnchorDate.HasValue &&
                (date - schedule.RecurrenceAnchorDate.Value.Date).Days >= 0 &&
                (date - schedule.RecurrenceAnchorDate.Value.Date).Days % schedule.IntervalDays.Value == 0,
            "DATESPECIFIC" => schedule.SpecificDate?.Date == date,
            _ => false
        };
    }
}
