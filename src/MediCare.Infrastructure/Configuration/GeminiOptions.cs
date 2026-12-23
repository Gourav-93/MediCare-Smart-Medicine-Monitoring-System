using System.ComponentModel.DataAnnotations;

namespace MediCare.Configuration;

public sealed class GeminiOptions : IValidatableObject
{
    public const string SectionName = "Gemini";

    public bool Enabled { get; init; }
    public string ApiKey { get; init; } = string.Empty;
    public string Model { get; init; } = "gemini-3.5-flash-lite";

    [Range(1, 120)]
    public int TimeoutSeconds { get; init; } = 20;

    public bool PreferIPv4 { get; init; } = true;

    [Range(1, 10)]
    public int IPv6FallbackSeconds { get; init; } = 2;

    [Range(100, 20000)]
    public int MaximumInputCharacters { get; init; } = 4000;

    [Range(0, 30)]
    public int MaximumHistoryMessages { get; init; } = 10;

    [Range(64, 4096)]
    public int MaximumOutputTokens { get; init; } = 768;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
            yield break;

        if (string.IsNullOrWhiteSpace(ApiKey))
            yield return new ValidationResult("Gemini:ApiKey is required when Gemini is enabled.");
        if (string.IsNullOrWhiteSpace(Model))
            yield return new ValidationResult("Gemini:Model is required when Gemini is enabled.");
    }
}
