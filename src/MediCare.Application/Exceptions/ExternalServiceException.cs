namespace MediCare.Infrastructure;

public class ExternalServiceUnavailableException : Exception
{
    public ExternalServiceUnavailableException(string message)
        : base(message)
    {
    }

    public ExternalServiceUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed class ExternalServiceTimeoutException : TimeoutException
{
    public ExternalServiceTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
