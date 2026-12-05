using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using TileWall.Core.Configuration;
using TileWall.Core.Shell;
using TileWall.Core.Storage;
using TileWall.Core.Wall;

namespace TileWall.ApplicationModel;

internal sealed record WeatherDisplay(WeatherSnapshot? Snapshot, bool IsStale = false, bool IsLoading = false);

/// <summary>Owns weather demand and results on the UI thread; network and cache IO run on workers.</summary>
internal sealed class WeatherRefreshCoordinator
{
    private const int MaximumConcurrentRequests = 4;
    private static readonly TimeSpan MaximumAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan ForecastRetention = TimeSpan.FromDays(5);
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private readonly WeatherProviders _providers = new();
    private readonly WeatherDiskCache _cache;
    private readonly Dictionary<WeatherKey, LocationState> _states = [];
    private readonly Dictionary<WeatherKey, Request> _requests = [];
    private WeatherKey? _detailKey;
    private bool _wallVisible;
    private bool _stopping;

    internal WeatherRefreshCoordinator(DispatcherQueue dispatcher, string root)
    {
        _dispatcher = dispatcher;
        _cache = new WeatherDiskCache(root);
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMinutes(1);
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) =>
        {
            Pump();
            Changed?.Invoke();
        };
    }

    internal event Action? Changed;

    internal WeatherDisplay? DisplayFor(WeatherMember member)
    {
        if (member.LocationKey is not { Length: > 0 } location) return null;
        var key = WeatherKey.For(member.Provider, location);
        if (!_states.TryGetValue(key, out var state)) return null;

        var now = DateTimeOffset.UtcNow;
        var cached = state.Cached;
        var snapshot = cached?.Snapshot;
        var interval = RefreshInterval(member.Provider);
        if (cached is not null && now - cached.FetchedAt > MaximumAge)
            snapshot = snapshot is not null && snapshot.Days.Any(day => day.Date >= snapshot.LocalDateAt(now))
                ? snapshot with { Current = null, ModelHours = null } : null;
        if (snapshot is not null && cached?.HourlyFetchedAt is { } hourlyFetchedAt && now - hourlyFetchedAt > MaximumAge)
            snapshot = snapshot with { ForecastHours = null };
        return new WeatherDisplay(snapshot,
            IsStale: cached is not null && (state.Failed || now - cached.FetchedAt >= interval),
            IsLoading: (_wallVisible || _detailKey == key) && (state.Request is not null || state.NextRefresh == default ||
                !state.Failed && _detailKey == key && HourlyDue(cached, now, interval)));
    }

    internal void Synchronize(WallDocument? document, bool visible, WeatherMember? detailMember = null)
    {
        if (_stopping) return;
        var locations = document?.Lanes.SelectMany(lane => lane.Groups).SelectMany(group => group.Members)
            .OfType<WeatherMember>().Where(member => member.LocationKey is { Length: > 0 });
        var desired = new Dictionary<WeatherKey, string>();
        _detailKey = null;
        foreach (var member in locations ?? [])
        {
            var key = WeatherKey.For(member.Provider, member.LocationKey!);
            desired.TryAdd(key, member.LocationKey!);
            if (detailMember is not null && member.Id == detailMember.Id && member.Provider == detailMember.Provider &&
                string.Equals(member.LocationKey, detailMember.LocationKey, StringComparison.OrdinalIgnoreCase))
                _detailKey = key;
        }
        foreach (var key in _states.Keys.Where(key => !desired.ContainsKey(key)).ToArray())
        {
            Cancel(_states[key]);
            _states.Remove(key);
        }

        foreach (var (key, location) in desired)
            _states.TryAdd(key, new LocationState(location));
        SetVisible(visible);
    }

    internal void SetVisible(bool visible)
    {
        if (_stopping) return;
        var visibilityChanged = _wallVisible != visible;
        _wallVisible = visible;
        if (!visible)
            foreach (var (key, state) in _states)
                if (_detailKey != key) Cancel(state);

        if ((visible || _detailKey.HasValue) && _states.Count != 0)
        {
            if (!_timer.IsRunning) _timer.Start();
            Pump();
            if (visibilityChanged) Changed?.Invoke();
        }
        else
            _timer.Stop();
    }

    internal async Task ShutdownAsync()
    {
        if (_stopping) return;
        _stopping = true;
        _timer.Stop();
        foreach (var location in _states.Values) Cancel(location);
        var requests = _requests.ToArray();
        await Task.WhenAll(requests.Select(entry => entry.Value.Work));
        foreach (var (key, request) in requests)
            if (_requests.Remove(key)) request.Cancellation.Dispose();
        _providers.Dispose();
    }

    private void Pump()
    {
        if (_stopping) return;
        var now = DateTimeOffset.UtcNow;
        if (_detailKey is { } detail && _states.TryGetValue(detail, out var selected))
            TryStartRequest(detail, selected, now, includeHourly: true);
        if (!_wallVisible) return;
        foreach (var (key, state) in _states)
        {
            if (_requests.Count >= MaximumConcurrentRequests) break;
            if (_detailKey != key) TryStartRequest(key, state, now, includeHourly: false);
        }
    }

    private void TryStartRequest(WeatherKey key, LocationState state, DateTimeOffset now, bool includeHourly)
    {
        if (_requests.Count >= MaximumConcurrentRequests || _requests.ContainsKey(key) ||
            state.NextRefresh > now && (state.Failed || !includeHourly || !HourlyDue(state.Cached, now, RefreshInterval(key.Provider))))
            return;
        var request = new Request(includeHourly);
        state.Request = request;
        _requests.Add(key, request);
        var cached = state.Cached;
        var readCache = !state.CacheRead;
        request.Work = Task.Run(() => FetchAsync(key, state, request, cached, readCache));
    }

    private async Task FetchAsync(WeatherKey key, LocationState state, Request request, CacheEntry? cached, bool readCache)
    {
        var token = request.Cancellation.Token;
        var interval = RefreshInterval(key.Provider);
        var failed = false;
        var wait = interval;
        try
        {
            token.ThrowIfCancellationRequested();
            if (readCache && _cache.Read(key) is { } saved && DateTimeOffset.UtcNow - saved.FetchedAt < ForecastRetention)
            {
                cached = saved;
                _dispatcher.TryEnqueue(() =>
                {
                    if (!IsCurrent(state, request)) return;
                    state.Cached = saved;
                    Changed?.Invoke();
                });
            }
            var now = DateTimeOffset.UtcNow;
            var refreshBasic = cached is null || now - cached.FetchedAt >= interval;
            var refreshHourly = request.IncludeHourly && HourlyDue(cached, now, interval);
            if (refreshBasic || refreshHourly)
            {
                cached = await FetchSnapshotAsync(key.Provider, state.Location, cached, refreshBasic, refreshHourly, token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                _cache.Write(key, cached, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            failed = true;
            // Endpoint exceptions may include the requested place. Keep locations out of diagnostics.
            AppLog.Info("Weather", $"Provider={key.Provider} failed ({error.GetType().Name}).");
            wait = key.Provider == WeatherProvider.UApiPro ||
                error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } ? interval : TimeSpan.FromMinutes(10);
        }
        var nextRefresh = failed || cached is null ? DateTimeOffset.UtcNow + wait : cached.FetchedAt + interval;
        _dispatcher.TryEnqueue(() => Finish(key, state, request, cached, failed, nextRefresh));
    }

    private async Task<CacheEntry> FetchSnapshotAsync(WeatherProvider provider, string location, CacheEntry? cached,
        bool refreshBasic, bool refreshHourly, CancellationToken token)
    {
        try
        {
            var snapshot = await _providers.FetchAsync(provider, location, refreshHourly, token).ConfigureAwait(false);
            return WithFetchedSnapshot(cached, snapshot, DateTimeOffset.UtcNow);
        }
        catch (HttpRequestException error) when (refreshHourly && provider != WeatherProvider.Dwd &&
            error.StatusCode is HttpStatusCode.PaymentRequired or HttpStatusCode.Forbidden)
        {
            // A provider can deny the optional hourly module while still serving basic weather.
            var snapshot = refreshBasic
                ? await _providers.FetchAsync(provider, location, includeHourly: false, token).ConfigureAwait(false)
                : cached!.Snapshot;
            var attemptedAt = DateTimeOffset.UtcNow;
            return new CacheEntry(refreshBasic ? attemptedAt : cached!.FetchedAt, snapshot with { ForecastHours = [] }, attemptedAt);
        }
    }

    private static bool HourlyDue(CacheEntry? cached, DateTimeOffset now, TimeSpan interval) =>
        cached?.HourlyFetchedAt is not { } hourlyFetchedAt || now - hourlyFetchedAt >= interval;

    private static CacheEntry WithFetchedSnapshot(CacheEntry? cached, WeatherSnapshot snapshot, DateTimeOffset fetchedAt)
    {
        if (snapshot.ForecastHours is not null) return new CacheEntry(fetchedAt, snapshot, fetchedAt);
        if (cached?.HourlyFetchedAt is { } hourlyFetchedAt && fetchedAt - hourlyFetchedAt <= MaximumAge)
            return new CacheEntry(fetchedAt, snapshot with { ForecastHours = cached.Snapshot.ForecastHours }, hourlyFetchedAt);
        return new CacheEntry(fetchedAt, snapshot);
    }

    private void Finish(WeatherKey key, LocationState state, Request request, CacheEntry? cached, bool failed, DateTimeOffset nextRefresh)
    {
        if (_requests.Remove(key)) request.Cancellation.Dispose();
        if (IsCurrent(state, request))
        {
            state.Request = null;
            state.CacheRead = true;
            state.Cached = cached;
            state.Failed = failed;
            state.NextRefresh = nextRefresh;
            Changed?.Invoke();
        }
        Pump();
    }

    private bool IsCurrent(LocationState state, Request request) => !_stopping && state.Request == request;

    private static void Cancel(LocationState state)
    {
        var request = state.Request;
        state.Request = null;
        request?.Cancellation.Cancel();
    }

    private static TimeSpan RefreshInterval(WeatherProvider provider) => provider switch
    {
        WeatherProvider.UApiPro => TimeSpan.FromHours(6),
        WeatherProvider.Dwd => TimeSpan.FromHours(3),
        _ => TimeSpan.FromMinutes(30),
    };

    private sealed class LocationState(string location)
    {
        internal string Location { get; } = location;
        internal bool CacheRead { get; set; }
        internal CacheEntry? Cached { get; set; }
        internal bool Failed { get; set; }
        internal DateTimeOffset NextRefresh { get; set; }
        internal Request? Request { get; set; }
    }

    private sealed class Request(bool includeHourly)
    {
        internal bool IncludeHourly { get; } = includeHourly;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task Work { get; set; } = Task.CompletedTask;
    }

    private readonly record struct WeatherKey(WeatherProvider Provider, string Location)
    {
        internal static WeatherKey For(WeatherProvider provider, string location) => new(provider, location.ToUpperInvariant());
    }

    private sealed record CacheEntry(DateTimeOffset FetchedAt, WeatherSnapshot Snapshot, DateTimeOffset? HourlyFetchedAt = null);

    private sealed class WeatherDiskCache(string root)
    {
        private const int MaximumEntries = 128;
        private const int MaximumBytes = 32 * 1024;
        private readonly Lock _gate = new();
        private readonly LocalFileStore _local = new();
        private readonly WallStoragePaths _paths = new(new LocalFileStore(), root);
        private string DirectoryPath => _paths.Under("Cache", "Weather");
        private GuardedWallFiles Files => new(_local, _paths);

        internal CacheEntry? Read(WeatherKey key)
        {
            lock (_gate)
            {
                try
                {
                    using var stream = Files.OpenReadProtected(EntryPath(key));
                    if (stream.Length is < 2 or > MaximumBytes) return null;
                    var cached = JsonSerializer.Deserialize<CacheEntry>(stream);
                    var now = DateTimeOffset.UtcNow;
                    if (cached is not { Snapshot.Days.Count: <= 15, Snapshot.TimeZoneId.Length: <= 128 } ||
                        cached.FetchedAt > now || now - cached.FetchedAt > ForecastRetention ||
                        cached.Snapshot.Days.Any(day => day is null) ||
                        cached.Snapshot.ModelHours is { } hours &&
                            (hours.Count > 28 || hours.Any(hour => hour is null || hour.Conditions is null)) ||
                        cached.Snapshot.ForecastHours is { } forecastHours &&
                            (forecastHours.Count > WeatherSnapshot.MaximumForecastHours || forecastHours.Any(hour => hour is null)) ||
                        (cached.Snapshot.ForecastHours is not null) != cached.HourlyFetchedAt.HasValue ||
                        cached.HourlyFetchedAt > now ||
                        cached.Snapshot.ReportedLocalTime is { } local &&
                            (local < now.UtcDateTime.AddDays(-7) || local > now.UtcDateTime.AddDays(1)))
                        return null;
                    return cached;
                }
                catch (Exception error) when (IsCacheError(error)) { return null; }
            }
        }

        internal void Write(WeatherKey key, CacheEntry cached, CancellationToken token)
        {
            lock (_gate)
            {
                if (token.IsCancellationRequested) return;
                var temp = _paths.Under("Cache", "Weather", $"{Guid.NewGuid():N}.tmp");
                try
                {
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(cached);
                    if (bytes.Length > MaximumBytes) return;
                    Files.CreateDirectory(DirectoryPath);
                    _paths.Guard(temp);
                    using (var stream = _local.CreateNewStream(temp)) stream.Write(bytes);
                    if (!token.IsCancellationRequested) Files.Move(temp, EntryPath(key), overwrite: true);
                    Prune();
                }
                catch (Exception error) when (IsCacheError(error)) { }
                finally
                {
                    try { Files.Delete(temp); }
                    catch (Exception error) when (IsCacheError(error)) { }
                }
            }
        }

        private string EntryPath(WeatherKey key) => _paths.Under("Cache", "Weather",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{key.Provider}\n{key.Location}"))) + ".json");

        private void Prune()
        {
            var now = DateTimeOffset.UtcNow;
            var entries = Files.ListFiles(DirectoryPath)
                .Where(path => Path.GetFileNameWithoutExtension(path).Length is 32 or 64 &&
                    Path.GetFileNameWithoutExtension(path).All(Uri.IsHexDigit) &&
                    Path.GetExtension(path) is ".json" or ".tmp")
                .Select(path =>
                {
                    _paths.Guard(path);
                    return (Path: path, Written: File.GetLastWriteTimeUtc(path));
                })
                .OrderByDescending(entry => entry.Written).ToArray();
            for (var i = 0; i < entries.Length; i++)
                if (i >= MaximumEntries || now - entries[i].Written > ForecastRetention)
                    Files.Delete(entries[i].Path);
        }

        private static bool IsCacheError(Exception error) => error is IOException or UnauthorizedAccessException or JsonException;
    }
}
