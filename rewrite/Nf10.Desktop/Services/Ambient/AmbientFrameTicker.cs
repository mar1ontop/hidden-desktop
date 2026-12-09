using System;
using System.Threading;
using System.Windows.Media;

namespace Nf10.Desktop.Services.Ambient;

internal static class AmbientFrameTicker
{
    private static readonly object _gate = new();
    private static EventHandler? _subscribers;
    private static EventHandler[] _snapshot = [];
    private static bool _attached;

    public static void Subscribe(EventHandler handler)
    {
        lock (_gate)
        {
            _subscribers += handler;
            _snapshot = ToSnapshot(_subscribers);
            if (!_attached)
            {
                CompositionTarget.Rendering += OnTick;
                _attached = true;
            }
        }
    }

    public static void Unsubscribe(EventHandler handler)
    {
        lock (_gate)
        {
            _subscribers -= handler;
            _snapshot = ToSnapshot(_subscribers);
            if (_subscribers is null && _attached)
            {
                CompositionTarget.Rendering -= OnTick;
                _attached = false;
            }
        }
    }

    private static EventHandler[] ToSnapshot(EventHandler? subscribers)
    {
        if (subscribers is null)
            return [];
        var entries = subscribers.GetInvocationList();
        var snapshot = new EventHandler[entries.Length];
        for (var i = 0; i < entries.Length; i++)
            snapshot[i] = (EventHandler)entries[i];
        return snapshot;
    }

    private static DateTime _lastTickErrorUtc = DateTime.MinValue;

    private static void OnTick(object? sender, EventArgs e)
    {
        // The snapshot is rebuilt only on (un)subscribe, so the per-frame tick
        // allocates nothing and takes no lock. A stale entry races exactly as
        // the previous locked delegate copy did.
        var snapshot = Volatile.Read(ref _snapshot);
        if (snapshot.Length == 0)
            return;

        foreach (var entry in snapshot)
        {
            try
            {
                entry.Invoke(sender, e);
            }
            catch (Exception ex)
            {
                LogTickError(ex);
            }
        }
    }

    private static void LogTickError(Exception ex)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastTickErrorUtc).TotalSeconds < 10.0)
            return;
        _lastTickErrorUtc = now;
        try
        {
            AppLogger.Error("ambient.ticker", "AmbientFrameTicker subscriber threw; continuing with remaining subscribers.", ex);
        }
        catch
        {
        }
    }
}
