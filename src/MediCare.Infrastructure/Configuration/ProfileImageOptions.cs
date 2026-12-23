using System.ComponentModel.DataAnnotations;

namespace MediCare.Configuration;

public sealed class ProfileImageOptions
{
    public const string SectionName = "ProfileImages";

    [Required]
    public string StoragePath { get; init; } = "App_Data/profile-images";

    [Range(1024, 10 * 1024 * 1024)]
    public long MaximumUploadBytes { get; init; } = 5 * 1024 * 1024;

    [Range(256, 8192)]
    public int MaximumSourceDimension { get; init; } = 4096;

    [Range(65_536, 40_000_000)]
    public long MaximumSourcePixels { get; init; } = 16_000_000;

    [Range(128, 2048)]
    public int OutputDimension { get; init; } = 1024;

    [Range(1, 100)]
    public int WebpQuality { get; init; } = 85;
}
