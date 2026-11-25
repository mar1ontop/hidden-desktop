using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;


public sealed class ConnectivityService
{

    private static readonly string[] ProbeUrls =
    [
        "https://www.msftconnecttest.com/connecttest.txt",
        "https://connectivitycheck.gstatic.com/generate_204",
        "https://www.cloudflare.com/cdn-cgi/trace",
    ];

    private static readonly Lazy<ConnectivityService> _instance = new(() => new ConnectivityService());
    private static readonly CancellationTokenSource _backgroundCts = new();
    private static readonly SemaphoreSlim _probeGate = new(1, 1);

    public static ConnectivityService Instance => _instance.Value;

    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
        AllowAutoRedirect = true,
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    private readonly object _stateLock = new();
    private bool _lastKnownState = true;
    private DateTime _lastProbeUtc = DateTime.MinValue;
    private bool _lastProbeResult = true;


    private static readonly TimeSpan OnlineCacheTtl = TimeSpan.FromSeconds(12);


    private static readonly TimeSpan OfflineCacheTtl = TimeSpan.FromSeconds(3);

    public event EventHandler<bool>? ConnectionStatusChanged;

    private ConnectivityService()
    {

        var nicUp = NetworkInterface.GetIsNetworkAvailable();
        _lastKnownState = nicUp;
        _lastProbeResult = nicUp;
        _lastProbeUtc = DateTime.MinValue;

        NetworkChange.NetworkAvailabilityChanged += (_, _) =>
        {
            InvalidateProbeCache();
            _ = CheckAndNotifyAsync().ContinueWith(static t =>
            {
                if (t.IsFaulted)
                {
                    AppLogger.Error("connectivity", "Network change connectivity check faulted.", t.Exception?.GetBaseException());
                }
            }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        };

        _ = CheckAndNotifyAsync().ContinueWith(static t =>
        {
            if (t.IsFaulted)
            {
                AppLogger.Error("connectivity", "Initial connectivity check faulted.", t.Exception?.GetBaseException());
            }
        }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

        _ = Task.Run(async () =>
        {

            var delay = TimeSpan.FromSeconds(12);
            while (!_backgroundCts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(delay, _backgroundCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                await CheckAndNotifyAsync().ConfigureAwait(false);

                lock (_stateLock)
                {
                    delay = _lastKnownState
                        ? TimeSpan.FromSeconds(20)
                        : TimeSpan.FromSeconds(8);
                }
            }
        }, _backgroundCts.Token).ContinueWith(static t =>
        {
            if (t.IsFaulted)
            {
                AppLogger.Error("connectivity", "Background connectivity probe task faulted.", t.Exception?.GetBaseException());
            }
        }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

        AppDomain.CurrentDomain.ProcessExit += static (_, _) => Shutdown();
    }

    public static void Shutdown()
    {
        try
        {
            _backgroundCts.Cancel();
        }
        catch (Exception ex)
        {
            AppLogger.Debug("connectivity", $"Shutdown cancel failed: {ex.GetType().Name}");
        }

        if (_instance.IsValueCreated)
        {
            try
            {
                _instance.Value.DisposeHttpClient();
                _instance.Value.DisposeGate();
            }
            catch (Exception ex)
            {
                AppLogger.Debug("connectivity", $"Shutdown dispose failed: {ex.GetType().Name}");
            }
        }

        try
        {
            _backgroundCts.Dispose();
        }
        catch (Exception ex)
        {
            AppLogger.Debug("connectivity", $"Shutdown token-source dispose failed: {ex.GetType().Name}");
        }
    }

    internal void DisposeHttpClient()
    {
        try
        {
            _client.Dispose();
        }
        catch (Exception ex)
        {
            AppLogger.Debug("connectivity", $"HttpClient dispose failed: {ex.GetType().Name}");
        }
    }

    internal void DisposeGate()
    {
        try
        {
            _probeGate.Dispose();
        }
        catch (Exception ex)
        {
            AppLogger.Debug("connectivity", $"Probe gate dispose failed: {ex.GetType().Name}");
        }
    }

    private async Task CheckAndNotifyAsync()
    {
        try
        {
            if (!await _probeGate.WaitAsync(0, _backgroundCts.Token).ConfigureAwait(false))
            {
                return;
            }

            try
            {

                var isOnline = await ProbeInternetAsync(_backgroundCts.Token).ConfigureAwait(false);
                ApplyProbeResult(isOnline, notifyIfChanged: true);
            }
            finally
            {
                _probeGate.Release();
            }
        }
        catch (OperationCanceledException)
        {

        }
        catch (ObjectDisposedException)
        {

        }
        catch (Exception ex)
        {
            AppLogger.Error("connectivity", "Connectivity check threw an unhandled exception.", ex);
        }
    }

    private static void InvalidateProbeCache()
    {
        if (!_instance.IsValueCreated)
        {
            return;
        }

        lock (_instance.Value._stateLock)
        {
            _instance.Value._lastProbeUtc = DateTime.MinValue;
        }
    }

    public static bool? IsNetworkAvailableOverride { get; set; }

    public bool IsNetworkAvailable => IsNetworkAvailableOverride ?? NetworkInterface.GetIsNetworkAvailable();


    public bool LastKnownIsOnline
    {
        get
        {
            lock (_stateLock)
            {
                return _lastKnownState;
            }
        }
    }

    private bool TryGetCachedProbeResult(out bool isOnline)
    {
        lock (_stateLock)
        {
            var ttl = _lastProbeResult ? OnlineCacheTtl : OfflineCacheTtl;
            if ((DateTime.UtcNow - _lastProbeUtc) < ttl)
            {
                isOnline = _lastProbeResult;
                return true;
            }
        }

        isOnline = false;
        return false;
    }

    public Task<bool> IsInternetAvailableAsync(CancellationToken cancellationToken = default) =>
        IsInternetAvailableAsync(bypassCache: false, cancellationToken);

    public async Task<bool> IsInternetAvailableAsync(bool bypassCache, CancellationToken cancellationToken = default)
    {
        if (!bypassCache && TryGetCachedProbeResult(out var cached))
        {
            return cached;
        }

        var entered = false;
        try
        {
            await _probeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;

            if (!IsNetworkAvailable)
            {
                ApplyProbeResult(false, notifyIfChanged: true);
                return false;
            }


            if (!bypassCache && TryGetCachedProbeResult(out var latestCached))
            {
                return latestCached;
            }

            var result = await ProbeInternetAsync(cancellationToken).ConfigureAwait(false);
            ApplyProbeResult(result, notifyIfChanged: true);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _backgroundCts.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {

            AppLogger.Warn("connectivity", $"Internet probe failed: {ex.Message}");
            ApplyProbeResult(false, notifyIfChanged: true);
            return false;
        }
        finally
        {
            if (entered)
            {
                try { _probeGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }


    private async Task<bool> ProbeInternetAsync(CancellationToken cancellationToken = default)
    {
        if (!IsNetworkAvailable)
        {
            return false;
        }


        var pending = new List<Task<bool>>(ProbeUrls.Length);
        foreach (var url in ProbeUrls)
        {
            pending.Add(TryProbeUrlAsync(url, cancellationToken));
        }

        while (pending.Count > 0)
        {
            var finished = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(finished);

            bool succeeded;
            try
            {
                succeeded = await finished.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _backgroundCts.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                continue;
            }

            if (succeeded)
            {
                ObserveProbeLosers(pending);
                return true;
            }
        }

        return false;
    }

    private static void ObserveProbeLosers(List<Task<bool>> losers)
    {
        foreach (var loser in losers)
        {
            if (loser.IsCompleted)
            {
                _ = loser.Exception;
            }
            else
            {
                _ = loser.ContinueWith(
                    static t => { _ = t.Exception; },
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    private async Task<bool> TryProbeUrlAsync(string url, CancellationToken cancellationToken = default)
    {

        if (await TrySendAsync(HttpMethod.Get, url, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }


        return await TrySendAsync(HttpMethod.Head, url, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TrySendAsync(HttpMethod method, string url, CancellationToken cancellationToken = default)
    {
        using var linkedCts = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _backgroundCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(_backgroundCts.Token);
        var token = linkedCts.Token;

        try
        {
            using var request = new HttpRequestMessage(method, url);

            request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
            request.Headers.TryAddWithoutValidation("Pragma", "no-cache");

            using var response = await _client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                token).ConfigureAwait(false);

            var code = (int)response.StatusCode;


            return code is >= 200 and < 600;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _backgroundCts.IsCancellationRequested)
        {

            throw;
        }
        catch (OperationCanceledException)
        {


            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Debug("connectivity", $"Probe request to {url} failed: {ex.GetType().Name}");
            return false;
        }
    }

    private void ApplyProbeResult(bool isOnline, bool notifyIfChanged)
    {
        bool shouldNotify;
        bool changed;
        lock (_stateLock)
        {
            _lastProbeResult = isOnline;
            _lastProbeUtc = DateTime.UtcNow;
            changed = isOnline != _lastKnownState;
            if (!changed)
            {
                return;
            }

            _lastKnownState = isOnline;
            shouldNotify = notifyIfChanged;
        }

        if (changed)
        {
            AppLogger.Info("connectivity", isOnline ? "Internet reachability: online." : "Internet reachability: offline.");
        }

        if (shouldNotify)
        {
            try
            {
                ConnectionStatusChanged?.Invoke(this, isOnline);
            }
            catch (Exception ex)
            {
                AppLogger.Error("connectivity", "ConnectionStatusChanged listener failed.", ex);
            }
        }
    }
}
