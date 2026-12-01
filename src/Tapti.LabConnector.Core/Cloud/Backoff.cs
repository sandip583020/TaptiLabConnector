namespace Tapti.LabConnector.Core.Cloud;

/// <summary>Retry delays for 429 / 5xx / network failures (spec §5): 5 s, 30 s, 2 min, then 10 min.</summary>
public static class Backoff
{
    public static TimeSpan Delay(int attempts) => attempts switch
    {
        <= 1 => TimeSpan.FromSeconds(5),
        2 => TimeSpan.FromSeconds(30),
        3 => TimeSpan.FromMinutes(2),
        _ => TimeSpan.FromMinutes(10),
    };
}
