
namespace MediCare.Models;

public class MedicineLog
{
    public int Id { get; set; }

    public int MedicineId { get; set; }

    public int PatientId { get; set; }

    public DateTime ScheduledTime { get; set; }

    // UTC instant for new occurrences. Null identifies an unreconciled legacy row.
    public DateTime? ScheduledTimeUtc { get; set; }

    public DateTime? TakenTime { get; set; }

    public DateTime? TakenAtUtc { get; set; }

    // Supported statuses:
    // Pending, Taken, Missed, Snoozed, Cancelled
    public string Status { get; set; } = string.Empty;

    public int SnoozeCount { get; set; } = 0;

    // Immutable identity of the original occurrence
    public DateTime? OriginalScheduledTime { get; set; }

    public DateTime? OriginalScheduledTimeUtc { get; set; }

    public DateTime? NextReminderAtUtc { get; set; }

    // Multi-instance worker lease. A crashed worker's claim becomes eligible
    // again after ProcessingLeaseUntilUtc.
    public string? ProcessingLeaseId { get; set; }

    public DateTime? ProcessingClaimedAtUtc { get; set; }

    public DateTime? ProcessingLeaseUntilUtc { get; set; }

    // Cancellation timestamp stored in UTC.
    // Null for non-cancelled occurrences.
    public DateTime? CancelledAt { get; set; }

    // Server-generated reason for cancellation.
    public string? CancellationReason { get; set; }

    // Historical snapshot fields to preserve medicine
    // identity even if modified or soft-deleted.
    public string? MedicineName { get; set; }

    public string? Dosage { get; set; }

    public string? MealTiming { get; set; }

    // Related schedule ID
    public int? ScheduleId { get; set; }

    public Medicine Medicine { get; set; } = null!;

    public Patient Patient { get; set; } = null!;

    public MedicineSchedule? Schedule { get; set; }
}
