using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;

internal static class AppLogger
{
    private readonly record struct LogEntry(string Path, string Line);

    private static readonly string LogDirectory = Path.Combine(
        AppDataPaths.LocalApplicationData,
        "NF10",
        "logs");
    private const int MaxQueueEntries = 4096;
    private const long MaxLogFileBytes = 5 * 1024 * 1024;
    private const int MaxStackFrames = 20;
    private const int MaxMessageLength = 8 * 1024;
    private const int MaxStackTraceLength = 16 * 1024;
    private static readonly Channel<LogEntry> Queue = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(MaxQueueEntries)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
    });
    private static readonly Task PumpTask;
    private static bool _logDirectoryEnsured;
    private static readonly object LogDirectoryGate = new();
    private static readonly object FileWriteGate = new();
    private static readonly Regex EmailRegex = new(
        @"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b",
        RegexOptions.Compiled);
    private static readonly Regex BearerRegex = new(
        @"(?i)(bearer\s+)[^\s""']+",
        RegexOptions.Compiled);
    private static readonly Regex JwtRegex = new(
        @"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b",
        RegexOptions.Compiled);
    private static readonly Regex GuidRegex = new(
        @"\b[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\b",
        RegexOptions.Compiled);
    private static readonly Regex UrlUserInfoRegex = new(
        @"(?i)(https?://)(?:[^/\s:@]+)(?::[^@/\s]*)?@",
        RegexOptions.Compiled);
    private static readonly Regex LongTokenRegex = new(
        @"\b[A-Za-z0-9_-]{32,}\b",
        RegexOptions.Compiled);
    private static readonly Regex ApiKeyLikeRegex = new(
        @"(?i)([""']?(?:api[_-]?key|secret|token|password|auth|cookie|refresh[_-]?token|remember[_-]?token)[""']?\s*[=:]\s*)(?:""[^""]*""|'[^']*'|[^\s,""'}]+)",
        RegexOptions.Compiled);
    private static readonly Regex SensitiveArgumentRegex = new(
        @"(?i)((?:--?|/)(?:access[_-]?token|refresh[_-]?token|remember[_-]?token|api[_-]?key|secret|password|auth(?:orization)?|cookie)\b(?:\s+|[=:]))(?:""[^""]*""|'[^']*'|[^\s""']+)",
        RegexOptions.Compiled);
    private static readonly Regex CookieHeaderRegex = new(
        @"(?im)(?<![-/])\b(set-cookie|cookie)\s*:\s*[^\r\n]*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SensitiveUrlParameterRegex = new(
        @"([?&](?:access[_-]?token|refresh[_-]?token|remember[_-]?token|token|api[_-]?key|key|auth(?:orization)?|session|cf_clearance|__cf_bm|sig(?:nature)?|expires?|policy|hdnts|x-amz-[^=&\s]+|x-goog-[^=&\s]+)=)[^&\s]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WindowsUserProfilePathRegex = new(
        @"\b[A-Za-z]:\\Users\\[^\\\r\n]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string AppVersion = GetAppVersion();

    private static string GetAppVersion()
    {
        try
        {
            var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            var ver = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? asm.GetName().Version?.ToString()
                      ?? "0.0.0";
            return ver.Split('+')[0];
        }
        catch { return "0.0.0"; }
    }

    static AppLogger()
    {
        PumpTask = Task.Run(ProcessQueueAsync);
        AppDomain.CurrentDomain.ProcessExit += static (_, _) => FlushOnExit();
    }

    internal static void Info(string source, string message)
    {
        Write("INFO", source, message, null);
    }

    internal static void Warn(string source, string message)
    {
        Write("WARN", source, message, null);
    }

    internal static void Error(string source, string message, Exception? ex = null)
    {
        Write("ERROR", source, message, ex);
    }


    internal static void Debug(string source, string message)
    {
        Write("INFO", source, "[debug] " + message, null);
    }

    internal static string Redact(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return message ?? string.Empty;
        }

        var redacted = message;


        if (redacted.Contains("cookie", StringComparison.OrdinalIgnoreCase))
        {
            redacted = CookieHeaderRegex.Replace(redacted, "$1: [redacted]");
        }

        if (redacted.Contains(@"\Users\", StringComparison.OrdinalIgnoreCase))
        {
            redacted = WindowsUserProfilePathRegex.Replace(redacted, "[user profile]");
        }

        if (redacted.Contains('@') && (redacted.Contains("http://", StringComparison.OrdinalIgnoreCase) || redacted.Contains("https://", StringComparison.OrdinalIgnoreCase)))
        {
            redacted = UrlUserInfoRegex.Replace(redacted, "$1[credentials redacted]@");
        }

        if (redacted.Contains('@'))
        {
            redacted = EmailRegex.Replace(redacted, "[email redacted]");
        }

        if (redacted.Contains("bearer", StringComparison.OrdinalIgnoreCase))
        {
            redacted = BearerRegex.Replace(redacted, "$1[redacted]");
        }

        if (redacted.Contains("eyJ", StringComparison.Ordinal))
        {
            redacted = JwtRegex.Replace(redacted, "[token redacted]");
        }

        if (redacted.Contains('-'))
        {
            redacted = GuidRegex.Replace(redacted, "[identifier redacted]");
        }

        if (redacted.Length >= 32)
        {
            redacted = LongTokenRegex.Replace(redacted, "[token redacted]");
        }

        if (redacted.IndexOfAny(['=', ':']) >= 0)
        {
            redacted = ApiKeyLikeRegex.Replace(redacted, "$1[redacted]");
        }

        if (redacted.Contains('-') || redacted.Contains('/'))
        {
            redacted = SensitiveArgumentRegex.Replace(redacted, "$1[redacted]");
        }

        if (redacted.Contains('?') || redacted.Contains('&'))
        {
            redacted = SensitiveUrlParameterRegex.Replace(redacted, "$1[redacted]");
        }


        if (redacted.Contains("cookie", StringComparison.OrdinalIgnoreCase))
        {
            redacted = CookieHeaderRegex.Replace(redacted, "$1: [redacted]");
        }

        return redacted;
    }

    private static void Write(string level, string source, string message, Exception? ex)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var dateStamp = now.ToString("yyyyMMdd");
            var timeStamp = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var safeSource = string.IsNullOrWhiteSpace(source) ? "app" : source.Trim();
            var safeMessage = Redact(Truncate(string.IsNullOrWhiteSpace(message) ? "(no message)" : message.Trim(), MaxMessageLength));

            EnsureLogDirectory();
            var logPath = Path.Combine(LogDirectory, $"hidden_{dateStamp}.log");

            var sb = new StringBuilder();
            sb.Append('[').Append(timeStamp).Append("] ")
              .Append('[').Append(level).Append("] ")
              .Append("[v").Append(AppVersion).Append("] ")
              .Append('[').Append(safeSource).Append("] ")
              .Append(safeMessage);

            if (ex is not null)
            {
                WriteException(sb, ex);
            }

            if (!Queue.Writer.TryWrite(new LogEntry(logPath, sb.ToString())))
            {
                WriteDirect(logPath, sb.ToString());
            }
        }
        catch
        {

        }
    }

    private static void WriteException(StringBuilder sb, Exception ex)
    {
        sb.Append(" | ").Append(ex.GetType().Name);
        if (!string.IsNullOrWhiteSpace(ex.Message))
        {
            sb.Append(": ").Append(Redact(Truncate(ex.Message, MaxMessageLength)));
        }

        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            sb.AppendLine();
            sb.Append(Redact(Truncate(TruncateStackTrace(ex.StackTrace, MaxStackFrames), MaxStackTraceLength)));
        }
    }

    internal static string TruncateStackTrace(string stackTrace, int maxFrames)
    {
        var lines = stackTrace.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length <= maxFrames)
        {
            return stackTrace;
        }

        var truncated = new StringBuilder();
        for (var i = 0; i < maxFrames; i++)
        {
            truncated.AppendLine(lines[i]);
        }

        truncated.Append($"[stack trace truncated: {lines.Length - maxFrames} more frames]");
        return truncated.ToString();
    }

    private static string Truncate(string text, int maximumLength)
    {
        return text.Length <= maximumLength
            ? text
            : text[..maximumLength] + $" [truncated: {text.Length - maximumLength} more characters]";
    }

    private static void EnsureLogDirectory()
    {
        if (_logDirectoryEnsured)
        {
            return;
        }

        lock (LogDirectoryGate)
        {
            if (_logDirectoryEnsured)
            {
                return;
            }

            Directory.CreateDirectory(LogDirectory);
            _logDirectoryEnsured = true;
        }
    }

    private static async Task ProcessQueueAsync()
    {
        var batch = new List<LogEntry>(128);
        try
        {
            while (await Queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                while (Queue.Reader.TryRead(out var entry))
                {
                    batch.Add(entry);
                    if (batch.Count >= 256)
                    {
                        break;
                    }
                }

                if (batch.Count > 0)
                {
                    FlushBatch(batch);
                }
            }
        }
        catch
        {

        }
    }

    private static void FlushBatch(List<LogEntry> batch)
    {
        try
        {
            EnsureLogDirectory();

            var grouped = new Dictionary<string, StringBuilder>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in batch)
            {
                if (!grouped.TryGetValue(entry.Path, out var builder))
                {
                    builder = new StringBuilder();
                    grouped[entry.Path] = builder;
                }

                builder.Append(entry.Line).AppendLine();
            }

            foreach (var pair in grouped)
            {
                AppendWithRotation(pair.Key, pair.Value.ToString());
            }
        }
        catch
        {

        }
    }

    private static void WriteDirect(string logPath, string line)
    {
        try
        {
            EnsureLogDirectory();
            AppendWithRotation(logPath, line + Environment.NewLine);
        }
        catch
        {

        }
    }

    private static void AppendWithRotation(string logPath, string text)
    {
        lock (FileWriteGate)
        {
            try
            {
                if (File.Exists(logPath) && new FileInfo(logPath).Length + Encoding.UTF8.GetByteCount(text) > MaxLogFileBytes)
                {
                    var rotatedPath = logPath + ".1";
                    if (File.Exists(rotatedPath))
                    {
                        File.Delete(rotatedPath);
                    }

                    File.Move(logPath, rotatedPath, overwrite: true);
                }
            }
            catch
            {

            }

            try
            {
                File.AppendAllText(logPath, text, Encoding.UTF8);
            }
            catch
            {

            }
        }
    }

    private static void FlushOnExit()
    {
        try
        {
            Queue.Writer.TryComplete();
            PumpTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {

        }
    }
}
