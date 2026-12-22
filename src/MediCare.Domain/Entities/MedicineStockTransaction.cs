namespace MediCare.Models;

public class MedicineStockTransaction
{
    public long Id { get; set; }
    public int MedicineId { get; set; }
    public int PatientId { get; set; }
    public int ActorUserId { get; set; }
    public int QuantityDelta { get; set; }
    public int BalanceAfter { get; set; }
    public string Type { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public int? MedicineLogId { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public DateTime OccurredAtUtc { get; set; }
    public Medicine Medicine { get; set; } = null!;
}
