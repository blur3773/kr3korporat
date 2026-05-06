namespace HttpMonitorApp.Models;

public sealed class RequestLogEntry
{
    public DateTime Timestamp { get; init; }
    public string Source { get; init; } = string.Empty;
    public string Direction { get; init; } = string.Empty;
    public string Method { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public int StatusCode { get; init; }
    public string Headers { get; init; } = string.Empty;
    public string RequestBody { get; init; } = string.Empty;
    public string ResponseBody { get; init; } = string.Empty;
    public double ProcessingMs { get; init; }

    public string StatusClass => StatusCode switch
    {
        >= 200 and < 300 => "2xx",
        >= 400 and < 500 => "4xx",
        >= 500 => "5xx",
        _ => "Other"
    };

    public string CompactLine =>
        $"[{Timestamp:HH:mm:ss}] {Source}/{Direction} {Method} {Url} -> {StatusCode} ({ProcessingMs:F1} ms)";
}
