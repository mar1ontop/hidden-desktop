using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Nf10.Desktop.Controls;

namespace Nf10.Desktop.Services;


internal static class CrashReporter
{
    private const int MaxRetainedCrashDumps = 20;
    private const int MaxExceptionMessageLength = 4 * 1024;
    private const int MaxStackTraceLength = 16 * 1024;
    private const int MaxStackFrames = 20;
    private static readonly TimeSpan TerminatingDialogTimeout = TimeSpan.FromSeconds(2);

    private static readonly string CrashDirectory = Path.Combine(
        AppDataPaths.LocalApplicationData,
        "NF10",
        "crashes");

    private static string GetAppVersion()
    {
        try
        {
            var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            var ver = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? asm.GetName().Version?.ToString()
                      ?? "unknown";
            return ver.Split('+')[0];
        }
        catch
        {
            return "unknown";
        }
    }

    public static string WriteCrashDump(string source, Exception ex, bool isTerminating = false)
    {
        try
        {
            Directory.CreateDirectory(CrashDirectory);
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff");
            var guid = Guid.NewGuid().ToString("N");
            var fileName = $"crash_{stamp}_{guid}_{SanitizeFileToken(source)}.txt";
            var path = Path.Combine(CrashDirectory, fileName);
            AtomicFileWriter.WriteTextAtomic(path, BuildDumpText(source, ex, isTerminating), Encoding.UTF8, createBackup: false);
            PruneOldCrashDumps();
            return path;
        }
        catch (Exception writeEx)
        {
            AppLogger.Error("app.crash", "Failed to write crash dump.", writeEx);
            return string.Empty;
        }
    }

    public static void ShowCrashDialog(Window? owner, string title, Exception ex, string? dumpPath, bool isTerminating = false)
    {
        try
        {
            var message = BuildDialogMessage(ex, dumpPath, isTerminating);
            DarkMessageBox.Show(owner, title, message, "OK");
        }
        catch (Exception dialogEx)
        {
            AppLogger.Error("app.crash", "Failed to show crash dialog.", dialogEx);
        }
    }

    public static void TryShowCrashDialogSafe(Window? owner, string title, Exception ex, string? dumpPath, bool isTerminating = false)
    {
        if (!isTerminating)
        {
            ShowCrashDialog(owner, title, ex, dumpPath, isTerminating: false);
            return;
        }

        try
        {
            var app = Application.Current;
            var dispatcher = app?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (dispatcher.CheckAccess())
            {
                ShowCrashDialog(owner, title, ex, dumpPath, isTerminating: true);
                return;
            }

            using var dialogShown = new ManualResetEventSlim(false);
            dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
            {
                try
                {
                    ShowCrashDialog(owner, title, ex, dumpPath, isTerminating: true);
                }
                finally
                {
                    dialogShown.Set();
                }
            });

            dialogShown.Wait(TerminatingDialogTimeout);
        }
        catch
        {

        }
    }

    public static void HandleException(string source, Exception ex, Window? owner = null, bool isTerminating = false)
    {
        AppLogger.Error(source, "Application crash captured.", ex);
        var dumpPath = WriteCrashDump(source, ex, isTerminating);
        var title = isTerminating ? "Fatal Crash" : "Application Error";
        TryShowCrashDialogSafe(owner, title, ex, dumpPath, isTerminating);
    }

    public static string FormatException(Exception ex)
    {
        var sb = new StringBuilder();
        var depth = 0;
        for (var current = ex; current is not null && depth < 8; current = current.InnerException, depth++)
        {
            if (depth > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"--- Inner exception #{depth} ---");
            }

            sb.AppendLine($"Type: {current.GetType().FullName}");
            if (!string.IsNullOrWhiteSpace(current.Message))
            {
                sb.AppendLine($"Message: {TruncateForReport(AppLogger.Redact(current.Message), MaxExceptionMessageLength)}");
            }

            if (!string.IsNullOrWhiteSpace(current.StackTrace))
            {
                sb.AppendLine("Stack trace:");
                sb.AppendLine(TruncateForReport(
                    AppLogger.Redact(AppLogger.TruncateStackTrace(current.StackTrace, MaxStackFrames)),
                    MaxStackTraceLength));
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildDialogMessage(Exception ex, string? dumpPath, bool isTerminating)
    {
        var sb = new StringBuilder();
        sb.AppendLine(isTerminating
            ? "Hidden encountered a fatal error and must close."
            : "An unexpected error occurred.");
        sb.AppendLine();
        sb.AppendLine(FormatException(ex));

        if (!string.IsNullOrWhiteSpace(dumpPath))
        {
            sb.AppendLine();
            sb.AppendLine($"Crash dump saved to:");
            sb.AppendLine(AppLogger.Redact(dumpPath));
        }

        sb.AppendLine();
        sb.AppendLine("Use \"Copy error\" to copy this report.");

        if (!isTerminating)
        {
            sb.AppendLine();
            sb.AppendLine("Recovery suggestions: Restart the app. Check your internet connection and Cloudflare bypass if sources fail. Review recent logs in %LocalAppData%\\NF10\\logs. If persistent, report the dump file contents.");
        }

        return sb.ToString();
    }

    private static string TruncateForReport(string value, int maximumLength)
    {
        if (value.Length <= maximumLength)
        {
            return value;
        }

        return value[..maximumLength] + $"\n[truncated: {value.Length - maximumLength} more characters]";
    }

    private static string BuildDumpText(string source, Exception ex, bool isTerminating)
    {
        var sb = new StringBuilder();
        sb.AppendLine("NF10 Hidden Crash Report");
        sb.AppendLine($"Timestamp (UTC): {DateTime.UtcNow:O}");
        sb.AppendLine($"AppVersion: {GetAppVersion()}");
        sb.AppendLine($"Source: {source}");
        sb.AppendLine($"Terminating: {isTerminating}");
        sb.AppendLine($"Runtime: {Environment.Version}");
        sb.AppendLine($"ProcessId: {Environment.ProcessId}");
        sb.AppendLine($"ThreadId: {Environment.CurrentManagedThreadId}");
        sb.AppendLine();
        sb.AppendLine(FormatException(ex));
        return sb.ToString();
    }

    private static void PruneOldCrashDumps()
    {
        try
        {
            if (!Directory.Exists(CrashDirectory))
            {
                return;
            }

            var stale = Directory.EnumerateFiles(CrashDirectory, "crash_*.txt")
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Skip(MaxRetainedCrashDumps)
                .ToList();

            foreach (var file in stale)
            {
                try
                {
                    file.Delete();
                }
                catch
                {

                }
            }
        }
        catch
        {

        }
    }

    private static string SanitizeFileToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "unknown";
        }

        var token = new string(value
            .Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_')
            .ToArray());
        return string.IsNullOrWhiteSpace(token) ? "unknown" : token[..Math.Min(token.Length, 48)];
    }
}
