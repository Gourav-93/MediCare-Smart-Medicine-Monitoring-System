using System.ComponentModel.DataAnnotations;

namespace MediCare.Models;

public class Prescription
{
    public long Id { get; set; }
    public int PatientId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? PrescriberName { get; set; }
    public DateTime PrescriptionDate { get; set; }
    public string? Notes { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public string OriginalFileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public int CreatedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public bool IsDeleted { get; set; }
    public DateTime? DeletedAtUtc { get; set; }
    [ConcurrencyCheck] public long Version { get; set; }
    public Patient Patient { get; set; } = null!;
}
