
using System.ComponentModel.DataAnnotations;

namespace MediCare.Models;

public class Medicine
{
    public int Id { get; set; }

    public int PatientId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Dosage { get; set; } = string.Empty;

    public int Dose { get; set; }

    public int Stock { get; set; }

    public int RefillThreshold { get; set; } = 5;

    public DateTime? ExpiryDate { get; set; }

    // Application-managed optimistic concurrency token
    [ConcurrencyCheck]
    public long Version { get; set; } = 0;

    public DateTime StartDate { get; set; }

    public DateTime EndDate { get; set; }

    public Patient Patient { get; set; } = null!;

    public string MealTimeing { get; set; } = "AfterMeal";

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string MealTiming
    {
        get => MealTimeing;
        set => MealTimeing = value;
    }

    public bool IsDeleted { get; set; } = false;

    public DateTime? DeletedAt { get; set; }

    public ICollection<MedicineSchedule> MedicineSchedules { get; set; }
        = new List<MedicineSchedule>();

    public ICollection<MedicineLog> MedicineLogs { get; set; }
        = new List<MedicineLog>();

    public ICollection<MedicineStockTransaction> StockTransactions { get; set; }
        = new List<MedicineStockTransaction>();
}
