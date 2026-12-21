using System.ComponentModel.DataAnnotations;

namespace MediCare.Models;

public class HealthVital
{
    public long Id { get; set; }
    public int PatientId { get; set; }
    public DateTime MeasuredAtUtc { get; set; }
    public int? Systolic { get; set; }
    public int? Diastolic { get; set; }
    public int? HeartRate { get; set; }
    public decimal? TemperatureCelsius { get; set; }
    public decimal? OxygenSaturation { get; set; }
    public decimal? BloodGlucoseMgDl { get; set; }
    public decimal? WeightKg { get; set; }
    public string? Notes { get; set; }
    public int RecordedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public bool IsDeleted { get; set; }
    [ConcurrencyCheck] public long Version { get; set; }
    public Patient Patient { get; set; } = null!;
}
