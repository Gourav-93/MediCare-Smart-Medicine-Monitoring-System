namespace MediCare.Models;

public class UserSessionRefreshToken
{
    public long Id { get; set; }
    public Guid UserSessionId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTime RotatedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }

    public UserSession UserSession { get; set; } = null!;
}
