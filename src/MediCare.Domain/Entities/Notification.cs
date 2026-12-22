
using MediCare.Data;

namespace MediCare.Models;

public class Notification
{
    public int Id { get; set; }

    public int UserId { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public bool IsRead { get; set; } = false;

    public DateTime CreatedAt { get; set; }

    // Reference to caregiver-patient linking request
    public int? CaregiverPatientId { get; set; }

    public int? PatientId { get; set; }
    public int? MedicineId { get; set; }
    public int? MedicineLogId { get; set; }
    public string? ScheduledOccurrenceId { get; set; }
    public int? SnoozeAttempt { get; set; }
    public string? DeduplicationKey { get; set; }

    public User? User { get; set; }
}
