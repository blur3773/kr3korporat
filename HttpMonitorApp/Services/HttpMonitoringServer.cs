using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using HttpMonitorApp.Models;

namespace HttpMonitorApp.Services;

public sealed class HttpMonitoringServer : IAsyncDisposable
{
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly ConcurrentDictionary<Guid, string> _messages = new();
    private readonly Dictionary<DateTime, int> _minuteBuckets = new();
    private readonly Dictionary<DateTime, int> _hourBuckets = new();
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly object _statsLock = new();
    private readonly object _bucketsLock = new();

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _listenerTask;
    private DateTime _startedAtUtc;
    private long _totalRequests;
    private long _getRequests;
    private long _postRequests;
    private long _totalProcessingMicroseconds;

    public event Action<RequestLogEntry>? LogCreated;
    public event Action<ServerMetricsSnapshot>? MetricsUpdated;
    public event Action<IReadOnlyList<LoadBucket>, IReadOnlyList<LoadBucket>>? LoadUpdated;

    public HttpMonitoringServer(string logFilePath)
    {
        LogFilePath = logFilePath;
    }

    public string LogFilePath { get; }
    public bool IsRunning => _listener?.IsListening == true;
    public int Port { get; private set; }

    public Task StartAsync(int port, CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            throw new InvalidOperationException("Сервер уже запущен.");
        }

        Port = port;
        _startedAtUtc = DateTime.UtcNow;

        lock (_statsLock)
        {
            _totalRequests = 0;
            _getRequests = 0;
            _postRequests = 0;
            _totalProcessingMicroseconds = 0;
        }

        _messages.Clear();

        lock (_bucketsLock)
        {
            _minuteBuckets.Clear();
            _hourBuckets.Clear();
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://*:{port}/");
        _listener.Start();

        _listenerTask = Task.Run(() => ListenLoopAsync(_listener, _cts.Token), _cts.Token);

        PublishMetrics();
        PublishLoad();

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        if (_listener is null)
        {
            return;
        }

        _cts?.Cancel();

        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch
        {
            // Ignore stop exceptions during shutdown.
        }

        if (_listenerTask is not null)
        {
            try
            {
                await _listenerTask.ConfigureAwait(false);
            }
            catch
            {
                // Listener can throw when cancelled.
            }
        }

        _listener = null;
        _listenerTask = null;

        if (_cts is not null)
        {
            _cts.Dispose();
            _cts = null;
        }

        PublishMetrics();
    }

    private async Task ListenLoopAsync(HttpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext? context = null;

            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }
            }

            if (context is null)
            {
                continue;
            }

            _ = Task.Run(() => HandleContextAsync(context, token), token);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext context, CancellationToken token)
    {
        var stopwatch = Stopwatch.StartNew();
        var request = context.Request;
        var response = context.Response;

        var method = request.HttpMethod.ToUpperInvariant();
        var url = request.Url?.ToString() ?? "/";
        var headersText = FormatHeaders(request.Headers);
        var requestBody = await ReadBodyAsync(request, token).ConfigureAwait(false);

        var statusCode = 200;
        var responseBody = string.Empty;

        try
        {
            if (method == HttpMethod.Get.Method)
            {
                Interlocked.Increment(ref _getRequests);
                responseBody = JsonSerializer.Serialize(CreateStatusResponse(), _jsonOptions);
            }
            else if (method == HttpMethod.Post.Method)
            {
                Interlocked.Increment(ref _postRequests);

                var message = ExtractMessage(requestBody);
                var id = Guid.NewGuid();
                _messages[id] = message;

                responseBody = JsonSerializer.Serialize(new
                {
                    messageId = id,
                    storedAtUtc = DateTime.UtcNow,
                    totalStoredMessages = _messages.Count
                }, _jsonOptions);
            }
            else
            {
                statusCode = 405;
                responseBody = JsonSerializer.Serialize(new
                {
                    error = "Поддерживаются только GET и POST"
                }, _jsonOptions);
            }
        }
        catch (JsonException ex)
        {
            statusCode = 400;
            responseBody = JsonSerializer.Serialize(new
            {
                error = "Некорректный JSON",
                details = ex.Message
            }, _jsonOptions);
        }
        catch (Exception ex)
        {
            statusCode = 500;
            responseBody = JsonSerializer.Serialize(new
            {
                error = "Внутренняя ошибка сервера",
                details = ex.Message
            }, _jsonOptions);
        }

        response.StatusCode = statusCode;
        response.ContentType = "application/json; charset=utf-8";

        var payload = Encoding.UTF8.GetBytes(responseBody);
        response.ContentLength64 = payload.Length;
        await response.OutputStream.WriteAsync(payload, token).ConfigureAwait(false);
        response.OutputStream.Close();

        stopwatch.Stop();

        Interlocked.Increment(ref _totalRequests);
        Interlocked.Add(ref _totalProcessingMicroseconds, (long)(stopwatch.Elapsed.TotalMilliseconds * 1000));

        RegisterLoadBucket(DateTime.UtcNow);

        var log = new RequestLogEntry
        {
            Timestamp = DateTime.Now,
            Source = "Server",
            Direction = "In",
            Method = method,
            Url = url,
            StatusCode = statusCode,
            Headers = headersText,
            RequestBody = requestBody,
            ResponseBody = responseBody,
            ProcessingMs = stopwatch.Elapsed.TotalMilliseconds
        };

        await WriteLogToFileAsync(log, token).ConfigureAwait(false);
        LogCreated?.Invoke(log);

        PublishMetrics();
        PublishLoad();
    }

    private object CreateStatusResponse()
    {
        ServerMetricsSnapshot snapshot;
        lock (_statsLock)
        {
            var total = _totalRequests;
            var avg = total == 0
                ? 0
                : _totalProcessingMicroseconds / 1000.0 / total;

            snapshot = new ServerMetricsSnapshot
            {
                IsRunning = IsRunning,
                Port = Port,
                TotalRequests = total,
                GetRequests = _getRequests,
                PostRequests = _postRequests,
                AverageProcessingMs = avg,
                Uptime = DateTime.UtcNow - _startedAtUtc
            };
        }

        return new
        {
            status = "ok",
            snapshot.IsRunning,
            snapshot.Port,
            snapshot.TotalRequests,
            snapshot.GetRequests,
            snapshot.PostRequests,
            snapshot.AverageProcessingMs,
            uptime = snapshot.Uptime.ToString("c"),
            messagesStored = _messages.Count
        };
    }

    private void RegisterLoadBucket(DateTime utcNow)
    {
        var minuteBucket = new DateTime(utcNow.Year, utcNow.Month, utcNow.Day, utcNow.Hour, utcNow.Minute, 0, DateTimeKind.Utc);
        var hourBucket = new DateTime(utcNow.Year, utcNow.Month, utcNow.Day, utcNow.Hour, 0, 0, DateTimeKind.Utc);

        lock (_bucketsLock)
        {
            _minuteBuckets[minuteBucket] = _minuteBuckets.TryGetValue(minuteBucket, out var minuteCount)
                ? minuteCount + 1
                : 1;

            _hourBuckets[hourBucket] = _hourBuckets.TryGetValue(hourBucket, out var hourCount)
                ? hourCount + 1
                : 1;

            TrimBuckets(_minuteBuckets, utcNow.AddHours(-2));
            TrimBuckets(_hourBuckets, utcNow.AddDays(-2));
        }
    }

    private static void TrimBuckets(Dictionary<DateTime, int> buckets, DateTime threshold)
    {
        var staleKeys = buckets.Keys.Where(x => x < threshold).ToArray();
        foreach (var staleKey in staleKeys)
        {
            buckets.Remove(staleKey);
        }
    }

    private static string ExtractMessage(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return string.Empty;
        }

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("message", out var messageProperty)
            ? messageProperty.GetString() ?? string.Empty
            : string.Empty;
    }

    private void PublishMetrics()
    {
        long total;
        long get;
        long post;
        long micros;

        lock (_statsLock)
        {
            total = _totalRequests;
            get = _getRequests;
            post = _postRequests;
            micros = _totalProcessingMicroseconds;
        }

        var avg = total == 0 ? 0 : micros / 1000.0 / total;

        MetricsUpdated?.Invoke(new ServerMetricsSnapshot
        {
            IsRunning = IsRunning,
            Port = Port,
            TotalRequests = total,
            GetRequests = get,
            PostRequests = post,
            AverageProcessingMs = avg,
            Uptime = IsRunning ? DateTime.UtcNow - _startedAtUtc : TimeSpan.Zero
        });
    }

    private void PublishLoad()
    {
        List<LoadBucket> minute;
        List<LoadBucket> hour;

        lock (_bucketsLock)
        {
            minute = _minuteBuckets
                .OrderBy(kv => kv.Key)
                .TakeLast(30)
                .Select(kv => new LoadBucket
                {
                    BucketStartUtc = kv.Key,
                    Label = kv.Key.ToLocalTime().ToString("HH:mm"),
                    Count = kv.Value
                })
                .ToList();

            hour = _hourBuckets
                .OrderBy(kv => kv.Key)
                .TakeLast(24)
                .Select(kv => new LoadBucket
                {
                    BucketStartUtc = kv.Key,
                    Label = kv.Key.ToLocalTime().ToString("dd.MM HH:00"),
                    Count = kv.Value
                })
                .ToList();
        }

        LoadUpdated?.Invoke(minute, hour);
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest request, CancellationToken token)
    {
        if (!request.HasEntityBody)
        {
            return string.Empty;
        }

        using var streamReader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
        return await streamReader.ReadToEndAsync(token).ConfigureAwait(false);
    }

    private static string FormatHeaders(NameValueCollection headers)
    {
        var lines = headers.AllKeys
            .Where(key => key is not null)
            .Select(key => $"{key}: {headers[key!]}" );

        return string.Join(Environment.NewLine, lines);
    }

    private async Task WriteLogToFileAsync(RequestLogEntry entry, CancellationToken token)
    {
        var block =
            $"{entry.CompactLine}{Environment.NewLine}" +
            $"Headers:{Environment.NewLine}{entry.Headers}{Environment.NewLine}" +
            $"Request:{Environment.NewLine}{entry.RequestBody}{Environment.NewLine}" +
            $"Response:{Environment.NewLine}{entry.ResponseBody}{Environment.NewLine}" +
            new string('-', 80) + Environment.NewLine;

        await _fileLock.WaitAsync(token).ConfigureAwait(false);

        try
        {
            var directory = Path.GetDirectoryName(LogFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.AppendAllTextAsync(LogFilePath, block, Encoding.UTF8, token).ConfigureAwait(false);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _fileLock.Dispose();
    }
}
