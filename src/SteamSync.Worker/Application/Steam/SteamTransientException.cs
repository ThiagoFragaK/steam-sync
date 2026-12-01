namespace SteamSync.Worker.Application.Steam;

/// <summary>Transient Steam HTTP/transport failure — job should retry, not treat as empty success.</summary>
public sealed class SteamTransientException : Exception
{
    public SteamTransientException(string message) : base(message)
    {
    }

    public SteamTransientException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
