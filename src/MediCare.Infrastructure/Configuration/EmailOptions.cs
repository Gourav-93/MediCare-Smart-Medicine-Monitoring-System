using System.ComponentModel.DataAnnotations;

namespace MediCare.Configuration;

public sealed class EmailOptions : IValidatableObject
{
    public const string SectionName = "Email";

    public bool Enabled { get; init; }
    public string SmtpHost { get; init; } = string.Empty;
    public int SmtpPort { get; init; } = 587;
    public string SenderEmail { get; init; } = string.Empty;
    public string SenderName { get; init; } = "MediCare";
    public string Password { get; init; } = string.Empty;
    public bool UseStartTls { get; init; } = true;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
            yield break;

        if (string.IsNullOrWhiteSpace(SmtpHost))
            yield return new ValidationResult("Email:SmtpHost is required when email is enabled.");
        if (SmtpPort is < 1 or > 65535)
            yield return new ValidationResult("Email:SmtpPort must be between 1 and 65535.");
        if (!new EmailAddressAttribute().IsValid(SenderEmail))
            yield return new ValidationResult("Email:SenderEmail must be a valid address.");
        if (string.IsNullOrWhiteSpace(Password))
            yield return new ValidationResult("Email:Password is required when email is enabled.");
    }
}
