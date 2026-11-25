using System;
using System.Windows.Media;

namespace Nf10.Desktop.Services.Ambient;

internal static class AmbientFrameTicker
{
    private static readonly object _gate = new();
    private static EventHandler? _subscribers;
    private static bool _attached;

    public static void Subscribe(EventHandler handler)
    {
        lock (_gate)
        {
            _subscribers += handler;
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
            if (_subscribers is null && _attached)
            {
                CompositionTarget.Rendering -= OnTick;
                _attached = false;
            }
        }
    }

    private static DateTime _lastTickErrorUtc = DateTime.MinValue;

    private static void OnTick(object? sender, EventArgs e)
    {
        EventHandler? subscribers;
        lock (_gate)
        {
            subscribers = _subscribers;
        }

        if (subscribers is null)
            return;

        foreach (var entry in subscribers.GetInvocationList())
        {
            try
            {
                ((EventHandler)entry).Invoke(sender, e);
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
