using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using System.Runtime.Versioning;

namespace Nf10.Desktop.Services;

[SupportedOSPlatform("windows")]
internal static class StartupRegistrationService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "Nf10.Hidden";
    private const string LegacyRunValueName = "Hidden";

    internal static void ReconcileRegistryOnLoad()
    {
        try
        {
            var exePath = ResolveExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath))
            {
                AppLogger.Info("startup", "Startup registry reconcile skipped: no executable path.");
                return;
            }

            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                AppLogger.Warn("startup", "Startup registry key unavailable.");
                return;
            }

            var expectedPath = Path.GetFullPath(exePath);
            ReconcileRunValue(key, RunValueName, expectedPath, migrateIfValid: false);
            ReconcileRunValue(key, LegacyRunValueName, expectedPath, migrateIfValid: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("startup", $"Startup registry reconciliation failed: {ex.Message}", ex);
        }
    }

    internal static bool IsEnabled()
    {
        try
        {
            var exePath = ResolveExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return false;
            }

            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var value = key?.GetValue(RunValueName) as string;
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            return string.Equals(
                NormalizeRegistryCommand(value),
                Path.GetFullPath(exePath),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal static bool TrySetEnabled(bool enabled, out string? error)
    {
        error = null;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

            if (key is null)
            {
                error = "Unable to open startup registry key.";
                return false;
            }

            if (!enabled)
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
                DeleteLegacyValueIfOwned(key, ResolveExecutablePath());
                return true;
            }

            var exePath = ResolveExecutablePath();
            if (string.IsNullOrWhiteSpace(exePath))
            {
                error = "Unable to resolve executable path for startup registration.";
                return false;
            }

            var fullPath = Path.GetFullPath(exePath);
            key.SetValue(RunValueName, $"\"{fullPath}\"");
            DeleteLegacyValueIfOwned(key, fullPath);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void ReconcileRunValue(
        RegistryKey key,
        string valueName,
        string expectedPath,
        bool migrateIfValid)
    {
        var value = key.GetValue(valueName) as string;
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var normalizedPath = NormalizeRegistryCommand(value);
        if (string.Equals(normalizedPath, expectedPath, StringComparison.OrdinalIgnoreCase))
        {
            if (migrateIfValid && valueName == LegacyRunValueName)
            {
                key.SetValue(RunValueName, $"\"{expectedPath}\"");
                key.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
                AppLogger.Warn("startup", "Migrated legacy startup registry value from 'Hidden' to 'Nf10.Hidden'.");
            }

            return;
        }


        if (string.Equals(valueName, LegacyRunValueName, StringComparison.Ordinal))
        {
            AppLogger.Info("startup", "Left an unrelated legacy-named startup value unchanged.");
            return;
        }

        key.DeleteValue(valueName, throwOnMissingValue: false);
        AppLogger.Warn(
            "startup",
            $"Removed rogue startup registry value '{valueName}' pointing to '{normalizedPath}' (expected '{expectedPath}').");
    }

    private static void DeleteLegacyValueIfOwned(RegistryKey key, string? expectedPath)
    {
        if (string.IsNullOrWhiteSpace(expectedPath)
            || key.GetValue(LegacyRunValueName) is not string value)
        {
            return;
        }

        if (string.Equals(
                NormalizeRegistryCommand(value),
                Path.GetFullPath(expectedPath),
                StringComparison.OrdinalIgnoreCase))
        {
            key.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
        }
    }

    private static string? ResolveExecutablePath()
    {
        return Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
    }

    private static string NormalizeRegistryCommand(string value)
    {
        try
        {
            var trimmed = value.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            {
                trimmed = trimmed[1..^1];
            }

            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return value.Trim();
        }
    }
}
