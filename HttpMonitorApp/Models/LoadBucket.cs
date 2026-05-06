namespace HttpMonitorApp.Models;

public sealed class LoadBucket
{
    public DateTime BucketStartUtc { get; init; }
    public string Label { get; init; } = string.Empty;
    public int Count { get; init; }
}
