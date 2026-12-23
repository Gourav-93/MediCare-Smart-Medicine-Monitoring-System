using System.ComponentModel.DataAnnotations;

namespace MediCare.Configuration;

public sealed class PrescriptionDocumentOptions
{
    public const string SectionName = "PrescriptionDocuments";
    [Required] public string StoragePath { get; init; } = "App_Data/prescriptions";
    [Range(1024, 20 * 1024 * 1024)]
    public long MaximumUploadBytes { get; init; } = 10 * 1024 * 1024;
}
