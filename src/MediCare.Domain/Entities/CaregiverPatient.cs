
using System;
using MediCare.Data;

namespace MediCare.Models;

public class CaregiverPatient
{
    public int Id { get; set; }

    public int CaregiverId { get; set; }

    public int PatientId { get; set; }

    public string RelationType { get; set; } = string.Empty;

    public string? CaregivingNotes { get; set; }

    public bool IsPrimary { get; set; } = false;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // Patient approval status
    public string Status { get; set; } = "PENDING";

    // Date and time when request was accepted
    public DateTime? ApprovedAt { get; set; }

    // Date and time when request was rejected
    public DateTime? RejectedAt { get; set; }

    public Caregiver Caregiver { get; set; } = null!;

    public Patient Patient { get; set; } = null!;
}
