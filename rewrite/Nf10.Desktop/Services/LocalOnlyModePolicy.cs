using System;
using System.Threading;

namespace Nf10.Desktop.Services;


public static class LocalOnlyModePolicy
{
    private static readonly object RequestCancellationGate = new();
    private static CancellationTokenSource _remoteRequestCancellation = new();
    private static int _isEnabled;

    public static bool IsEnabled => Volatile.Read(ref _isEnabled) != 0;

    internal static event Action<bool>? Changed;


    internal static void SetEnabled(bool enabled)
    {
        enabled |= App.IsSourceBuildLocalOnly;
        var next = enabled ? 1 : 0;
        if (Interlocked.Exchange(ref _isEnabled, next) == next)
        {
            return;
        }

        if (enabled)
        {
            CancellationTokenSource previous;
            lock (RequestCancellationGate)
            {
                previous = _remoteRequestCancellation;
                _remoteRequestCancellation = new CancellationTokenSource();
            }

            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {


            }
            finally
            {
                previous.Dispose();
            }
        }

        var handlers = Changed;
        if (handlers is null)
        {
            return;
        }

        foreach (Action<bool> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(enabled);
            }
            catch (Exception ex)
            {


                AppLogger.Warn("local-only", $"Local-only mode listener failed: {ex.Message}");
            }
        }
    }


    internal static CancellationTokenSource CreateDatabaseRequestCancellationSource(CancellationToken cancellationToken = default)
    {
        lock (RequestCancellationGate)
        {
            ThrowIfDatabaseAccessDisabled();
            return cancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _remoteRequestCancellation.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(_remoteRequestCancellation.Token);
        }
    }

    internal static void ThrowIfDatabaseAccessDisabled()
    {
        if (IsEnabled)
        {
            throw new LocalOnlyModeException();
        }
    }
}


public sealed class LocalOnlyModeException : InvalidOperationException
{
    public LocalOnlyModeException()
        : base("Local-only mode is enabled, so cloud database access is unavailable.")
    {
    }
}
