namespace HttpMonitorApp.Models;

public sealed class ServerMetricsSnapshot
{
    public bool IsRunning { get; init; }
    public int Port { get; init; }
    public long TotalRequests { get; init; }
    public long GetRequests { get; init; }
    public long PostRequests { get; init; }
    public double AverageProcessingMs { get; init; }
    public TimeSpan Uptime { get; init; }
}
