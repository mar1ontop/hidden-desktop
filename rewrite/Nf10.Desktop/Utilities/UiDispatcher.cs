using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Nf10.Desktop.Services;

namespace Nf10.Desktop.Utilities;


internal static class UiDispatcher
{
    public static bool CanDispatch(Dispatcher dispatcher) =>
        !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished;

    public static void TryBeginInvoke(Dispatcher dispatcher, Action action, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        if (!CanDispatch(dispatcher))
        {
            return;
        }

        try
        {
            if (dispatcher.CheckAccess())
            {
                action();
                return;
            }

            dispatcher.BeginInvoke(action, priority);
        }
        catch (InvalidOperationException)
        {

        }
        catch (TaskCanceledException)
        {

        }
    }

    public static Task TryInvokeAsync(Dispatcher dispatcher, Action action, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        if (!CanDispatch(dispatcher))
        {
            return Task.CompletedTask;
        }

        try
        {
            return dispatcher.InvokeAsync(action, priority).Task;
        }
        catch (InvalidOperationException)
        {
            return Task.CompletedTask;
        }
        catch (TaskCanceledException)
        {
            return Task.CompletedTask;
        }
    }


    public static void FireAndForget(Task? task, string source)
    {
        if (task is null)
        {
            return;
        }

        _ = task.ContinueWith(
            t =>
            {
                var ex = t.Exception?.GetBaseException();
                if (ex is not null && ex is not OperationCanceledException)
                {
                    AppLogger.Error("task", $"Fire-and-forget fault source={source}: {ex.Message}", ex);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
