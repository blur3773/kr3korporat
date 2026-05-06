using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HttpMonitorApp.Models;
using HttpMonitorApp.Services;

namespace HttpMonitorApp.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly HttpMonitoringServer _server;
    private readonly HttpClient _httpClient = new();
    private readonly SemaphoreSlim _clientLogFileLock = new(1, 1);
    private readonly List<RequestLogEntry> _allLogs = [];

    public MainWindowViewModel()
    {
        LogFilePath = Path.Combine(AppContext.BaseDirectory, "logs.txt");

        _server = new HttpMonitoringServer(LogFilePath);
        _server.LogCreated += OnServerLogCreated;
        _server.MetricsUpdated += OnMetricsUpdated;
        _server.LoadUpdated += OnLoadUpdated;

        MethodFilters = new ObservableCollection<string> { "ALL", "GET", "POST" };
        StatusFilters = new ObservableCollection<string> { "ALL", "2xx", "4xx", "5xx", "Other" };

        SelectedMethodFilter = "ALL";
        SelectedStatusFilter = "ALL";

        ClientMethodOptions = new ObservableCollection<string> { "GET", "POST" };
        SelectedClientMethod = "GET";

        MinutePoints = [];
        HourPoints = [];

        ClientUrl = "https://jsonplaceholder.typicode.com/posts";
        ClientRequestBody = "{\n  \"message\": \"Привет от Avalonia\"\n}";
        ClientResponse = "Ответ будет отображен здесь.";

        ServerStatusText = "Сервер остановлен.";
    }

    public ObservableCollection<RequestLogEntry> FilteredLogs { get; } = [];
    public ObservableCollection<string> MethodFilters { get; }
    public ObservableCollection<string> StatusFilters { get; }
    public ObservableCollection<string> ClientMethodOptions { get; }

    [ObservableProperty]
    private int _serverPort = 8080;

    [ObservableProperty]
    private bool _isServerRunning;

    [ObservableProperty]
    private string _serverStatusText = string.Empty;

    [ObservableProperty]
    private string _logText = string.Empty;

    [ObservableProperty]
    private string _selectedMethodFilter = "ALL";

    [ObservableProperty]
    private string _selectedStatusFilter = "ALL";

    [ObservableProperty]
    private long _totalRequests;

    [ObservableProperty]
    private long _getRequests;

    [ObservableProperty]
    private long _postRequests;

    [ObservableProperty]
    private double _averageProcessingMs;

    [ObservableProperty]
    private string _uptimeText = "00:00:00";

    [ObservableProperty]
    private string _clientUrl = string.Empty;

    [ObservableProperty]
    private string _selectedClientMethod = "GET";

    [ObservableProperty]
    private string _clientRequestBody = string.Empty;

    [ObservableProperty]
    private string _clientResponse = string.Empty;

    [ObservableProperty]
    private IList<Point> _minutePoints;

    [ObservableProperty]
    private IList<Point> _hourPoints;

    [ObservableProperty]
    private string _logFilePath = string.Empty;

    partial void OnSelectedMethodFilterChanged(string value) => ApplyFilters();
    partial void OnSelectedStatusFilterChanged(string value) => ApplyFilters();

    [RelayCommand]
    private async Task StartServerAsync()
    {
        if (IsServerRunning)
        {
            return;
        }

        if (ServerPort is < 1 or > 65535)
        {
            ServerStatusText = "Порт должен быть в диапазоне 1..65535.";
            return;
        }

        try
        {
            await _server.StartAsync(ServerPort);
            IsServerRunning = true;
            ServerStatusText = $"Сервер запущен на http://localhost:{ServerPort}/";

            AddLog(new RequestLogEntry
            {
                Timestamp = DateTime.Now,
                Source = "System",
                Direction = "Info",
                Method = "-",
                Url = $"http://localhost:{ServerPort}/",
                StatusCode = 200,
                Headers = string.Empty,
                RequestBody = string.Empty,
                ResponseBody = "Сервер запущен.",
                ProcessingMs = 0
            }, writeToFile: true);
        }
        catch (Exception ex)
        {
            ServerStatusText = $"Ошибка запуска: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task StopServerAsync()
    {
        if (!IsServerRunning)
        {
            return;
        }

        await _server.StopAsync();
        IsServerRunning = false;
        ServerStatusText = "Сервер остановлен.";

        AddLog(new RequestLogEntry
        {
            Timestamp = DateTime.Now,
            Source = "System",
            Direction = "Info",
            Method = "-",
            Url = "-",
            StatusCode = 200,
            Headers = string.Empty,
            RequestBody = string.Empty,
            ResponseBody = "Сервер остановлен.",
            ProcessingMs = 0
        }, writeToFile: true);
    }

    [RelayCommand]
    private async Task SendRequestAsync()
    {
        if (string.IsNullOrWhiteSpace(ClientUrl))
        {
            ClientResponse = "Укажите URL запроса.";
            return;
        }

        var method = SelectedClientMethod?.ToUpperInvariant() == "POST"
            ? HttpMethod.Post
            : HttpMethod.Get;

        var request = new HttpRequestMessage(method, ClientUrl);
        if (method == HttpMethod.Post)
        {
            request.Content = new StringContent(ClientRequestBody ?? string.Empty, Encoding.UTF8, "application/json");
        }

        var startedAt = DateTime.Now;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            using var response = await _httpClient.SendAsync(request);
            var responseBody = await response.Content.ReadAsStringAsync();
            sw.Stop();

            ClientResponse =
                $"Status: {(int)response.StatusCode} {response.StatusCode}{Environment.NewLine}" +
                $"Elapsed: {sw.Elapsed.TotalMilliseconds:F1} ms{Environment.NewLine}{Environment.NewLine}" +
                responseBody;

            var log = new RequestLogEntry
            {
                Timestamp = startedAt,
                Source = "Client",
                Direction = "Out",
                Method = method.Method,
                Url = ClientUrl,
                StatusCode = (int)response.StatusCode,
                Headers = string.Join(Environment.NewLine, request.Headers.Select(h => $"{h.Key}: {string.Join(",", h.Value)}")),
                RequestBody = method == HttpMethod.Post ? ClientRequestBody ?? string.Empty : string.Empty,
                ResponseBody = responseBody,
                ProcessingMs = sw.Elapsed.TotalMilliseconds
            };

            AddLog(log, writeToFile: true);
        }
        catch (Exception ex)
        {
            sw.Stop();
            ClientResponse = $"Ошибка запроса: {ex.Message}";

            var errorLog = new RequestLogEntry
            {
                Timestamp = startedAt,
                Source = "Client",
                Direction = "Out",
                Method = method.Method,
                Url = ClientUrl,
                StatusCode = 500,
                Headers = string.Join(Environment.NewLine, request.Headers.Select(h => $"{h.Key}: {string.Join(",", h.Value)}")),
                RequestBody = method == HttpMethod.Post ? ClientRequestBody ?? string.Empty : string.Empty,
                ResponseBody = ex.ToString(),
                ProcessingMs = sw.Elapsed.TotalMilliseconds
            };

            AddLog(errorLog, writeToFile: true);
        }
    }

    private void OnServerLogCreated(RequestLogEntry entry)
    {
        Dispatcher.UIThread.Post(() => AddLog(entry));
    }

    private void OnMetricsUpdated(ServerMetricsSnapshot snapshot)
    {
        Dispatcher.UIThread.Post(() =>
        {
            TotalRequests = snapshot.TotalRequests;
            GetRequests = snapshot.GetRequests;
            PostRequests = snapshot.PostRequests;
            AverageProcessingMs = Math.Round(snapshot.AverageProcessingMs, 2);
            UptimeText = snapshot.Uptime.ToString("hh\\:mm\\:ss");

            if (snapshot.IsRunning)
            {
                IsServerRunning = true;
                ServerStatusText = $"Сервер работает на порту {snapshot.Port}.";
            }
        });
    }

    private void OnLoadUpdated(IReadOnlyList<LoadBucket> minuteBuckets, IReadOnlyList<LoadBucket> hourBuckets)
    {
        Dispatcher.UIThread.Post(() =>
        {
            MinutePoints = BuildPolyline(minuteBuckets, width: 360, height: 140);
            HourPoints = BuildPolyline(hourBuckets, width: 360, height: 140);
        });
    }

    private static IList<Point> BuildPolyline(IReadOnlyList<LoadBucket> buckets, double width, double height)
    {
        if (buckets.Count == 0)
        {
            return [];
        }

        var max = Math.Max(1, buckets.Max(x => x.Count));
        var stepX = buckets.Count == 1 ? width : width / (buckets.Count - 1);

        var points = new List<Point>(buckets.Count);
        for (var i = 0; i < buckets.Count; i++)
        {
            var x = i * stepX;
            var normalized = buckets[i].Count / (double)max;
            var y = height - (normalized * (height - 10));
            points.Add(new Point(x, y));
        }

        return points;
    }

    private void AddLog(RequestLogEntry entry, bool writeToFile = false)
    {
        _allLogs.Add(entry);
        _allLogs.Sort((a, b) => b.Timestamp.CompareTo(a.Timestamp));

        LogText = string.Join(Environment.NewLine, _allLogs.Take(300).Select(x => x.CompactLine));
        ApplyFilters();

        if (writeToFile)
        {
            _ = AppendClientLogToFileAsync(entry);
        }
    }

    private void ApplyFilters()
    {
        IEnumerable<RequestLogEntry> query = _allLogs;

        if (!string.Equals(SelectedMethodFilter, "ALL", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(x => string.Equals(x.Method, SelectedMethodFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.Equals(SelectedStatusFilter, "ALL", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(x => string.Equals(x.StatusClass, SelectedStatusFilter, StringComparison.OrdinalIgnoreCase));
        }

        var filtered = query.Take(500).ToList();

        FilteredLogs.Clear();
        foreach (var item in filtered)
        {
            FilteredLogs.Add(item);
        }
    }

    private async Task AppendClientLogToFileAsync(RequestLogEntry entry)
    {
        var block =
            $"{entry.CompactLine}{Environment.NewLine}" +
            $"Headers:{Environment.NewLine}{entry.Headers}{Environment.NewLine}" +
            $"Request:{Environment.NewLine}{entry.RequestBody}{Environment.NewLine}" +
            $"Response:{Environment.NewLine}{entry.ResponseBody}{Environment.NewLine}" +
            new string('-', 80) + Environment.NewLine;

        await _clientLogFileLock.WaitAsync();
        try
        {
            var directory = Path.GetDirectoryName(LogFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.AppendAllTextAsync(LogFilePath, block, Encoding.UTF8);
        }
        finally
        {
            _clientLogFileLock.Release();
        }
    }

    public async Task ShutdownAsync()
    {
        await _server.StopAsync();
        await _server.DisposeAsync();
        _httpClient.Dispose();
        _clientLogFileLock.Dispose();
    }
}
