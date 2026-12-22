
namespace MediCare.Models;

public class MedicineSchedule
{
    public int Id { get; set; }

    public int MedicineId { get; set; }

    public TimeSpan Time { get; set; }

    public string Frequency { get; set; } = string.Empty;

    // Recurrence metadata. Legacy rows with Frequency=Daily and null metadata
    // retain their original daily behavior.
    public int? WeekdaysMask { get; set; }

    public int? IntervalDays { get; set; }

    // Patient-local calendar dates stored at midnight with an unspecified kind.
    public DateTime? RecurrenceAnchorDate { get; set; }

    public DateTime? SpecificDate { get; set; }

    public DateTime? CourseStartDate { get; set; }

    public DateTime? CourseEndDate { get; set; }

    public bool IsPaused { get; set; }

    public DateTime? PausedAtUtc { get; set; }

    // Actual schedule creation timestamp in UTC.
    // Nullable to preserve unknown legacy creation dates.
    public DateTime? CreatedAt { get; set; }

    // Beginning of the schedule's effective period.
    // Inclusive boundary.
    public DateTime? EffectiveFrom { get; set; }

    // End of the schedule's effective period.
    // Exclusive boundary. Null means no retirement boundary.
    public DateTime? EffectiveUntil { get; set; }

    // Indicates that the schedule has been retired.
    public bool IsRetired { get; set; } = false;

    // Actual retirement timestamp in UTC.
    public DateTime? RetiredAt { get; set; }

    public Medicine Medicine { get; set; } = null!;
}
