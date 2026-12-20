namespace MediCare.Services;

public enum TakeTransitionDisposition
{
    Apply,
    AlreadyApplied,
    Rejected
}

public static class DoseTransitionPolicy
{
    public const int MaximumSnoozeCount = 2;

    public static TakeTransitionDisposition ClassifyTake(string? status)
    {
        return status switch
        {
            "Pending" or "Snoozed" or "Missed" => TakeTransitionDisposition.Apply,
            "Taken" => TakeTransitionDisposition.AlreadyApplied,
            _ => TakeTransitionDisposition.Rejected
        };
    }

    public static string? GetSnoozeRejection(string? status, int snoozeCount)
    {
        if (snoozeCount < 0)
            return "Snooze count cannot be negative.";

        return status switch
        {
            "Taken" => "Taken medicine cannot be snoozed.",
            "Missed" => "Missed medicine cannot be snoozed.",
            "Cancelled" => "Cancelled medicine cannot be snoozed.",
            "Pending" or "Snoozed" when snoozeCount >= MaximumSnoozeCount =>
                $"Maximum snooze limit ({MaximumSnoozeCount} times) reached for this dose.",
            "Pending" or "Snoozed" => null,
            _ => "Invalid medicine log status."
        };
    }
}

