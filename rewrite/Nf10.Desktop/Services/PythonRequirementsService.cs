using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Nf10.Desktop.Services;


public static class PythonRequirementsService
{


    internal const int MaxProcessOutputChars = 64 * 1024;


    internal const int MaxRequirementsFileBytes = 64 * 1024;
    private static readonly Regex ImportNameRegex = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    private static readonly Regex RequirementPackageNameRegex = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.Compiled);


    private static readonly Regex VerifiedRequirementLineRegex = new(
        @"^(?<name>[A-Za-z0-9][A-Za-z0-9._-]{0,127})==(?<version>[A-Za-z0-9][A-Za-z0-9._+!.-]{0,127})\s+--hash=sha256:(?<hash>[A-Fa-f0-9]{64})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);


    private static readonly Dictionary<string, string> PackageImportMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["beautifulsoup4"] = "bs4",
        ["pillow"] = "PIL",
        ["scikit-learn"] = "sklearn",
        ["opencv-python"] = "cv2",
        ["pycryptodome"] = "Crypto",
        ["pyyaml"] = "yaml",
    };

    public sealed class CheckResult
    {
        public bool PythonFound { get; init; }
        public bool RequirementsMet { get; init; }
        public string PythonPath { get; init; } = string.Empty;
        public string MissingPackages { get; init; } = string.Empty;
        public string ErrorMessage { get; init; } = string.Empty;
    }

    public static async Task<CheckResult> CheckAsync(string repoRoot, CancellationToken ct = default)
    {
        var pythonPath = ProjectPaths.ResolvePythonExecutable(repoRoot);

        if (string.IsNullOrWhiteSpace(pythonPath) || !IsTrustedPythonExecutable(pythonPath, repoRoot))
        {
            return new CheckResult
            {
                PythonFound = false,
                RequirementsMet = false,
                ErrorMessage = "Python not found",
            };
        }

        if (!TryResolveRequirementsPath(repoRoot, out var reqPath))
        {
            return new CheckResult
            {
                PythonFound = true,
                RequirementsMet = false,
                PythonPath = pythonPath,
                ErrorMessage = "Pinned Python requirements manifest is missing.",
            };
        }


        var missing = await FindMissingPackagesAsync(pythonPath, reqPath, repoRoot, ct);
        return new CheckResult
        {
            PythonFound = true,
            RequirementsMet = missing.Length == 0,
            PythonPath = pythonPath,
            MissingPackages = missing,
        };
    }

    public static async Task<bool> InstallRequirementsAsync(
        string pythonPath, string repoRoot,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        var (success, _) = await InstallRequirementsDetailedAsync(pythonPath, repoRoot, onProgress, ct);
        return success;
    }

    public static async Task<(bool Success, string ErrorDetail)> InstallRequirementsDetailedAsync(
        string pythonPath, string repoRoot,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        if (!TryResolveRequirementsPath(repoRoot, out var reqPath))
        {
            const string error = "Pinned Python requirements manifest is missing.";
            AppLogger.Error("requirements", error);
            return (false, error);
        }

        if (!IsTrustedPythonExecutable(pythonPath, repoRoot))
        {
            var msg = $"Refusing to run untrusted python executable: {pythonPath}";
            AppLogger.Error("requirements", msg);
            return (false, msg);
        }

        var (reqValid, validationError) = ValidateRequirementsLines(reqPath, ct);
        if (!reqValid)
        {
            AppLogger.Error("requirements", validationError);
            return (false, validationError);
        }

        onProgress?.Invoke("Repairing verified Python packages...");
        var (exitCode, output) = await RunProcessAsync(
            pythonPath,
            [
                "-m", "pip", "install",
                "--isolated",
                "--require-hashes",
                "--only-binary=:all:",
                "--no-deps",
                "--no-cache-dir",
                "-r", reqPath,
                "--disable-pip-version-check",
                "--no-input",
            ],
            ct,
            GetVenvRootForPython(pythonPath));

        if (exitCode != 0)
        {
            var detail = SummarizeProcessOutput(output);
            AppLogger.Error("requirements", $"pip install failed: {detail}");
            return (false, detail);
        }

        var stillMissing = await FindMissingPackagesAsync(pythonPath, reqPath, repoRoot, ct);
        if (!string.IsNullOrWhiteSpace(stillMissing))
        {
            var msg = $"Packages still missing after install: {stillMissing}";
            AppLogger.Warn("requirements", msg);


            return (false, msg);
        }

        return (true, string.Empty);
    }

    private static async Task<string> FindMissingPackagesAsync(
        string pythonPath, string reqPath, string repoRoot, CancellationToken ct)
    {
        AppLogger.Info("requirements", $"FindMissing start: python={pythonPath}, repo={repoRoot}");
        if (!IsTrustedPythonExecutable(pythonPath, repoRoot))
        {
            return "invalid python executable";
        }

        var (reqValid, validationError) = ValidateRequirementsLines(reqPath, ct);
        if (!reqValid)
        {
            return validationError;
        }

        if (!TryReadRequirementsText(reqPath, out var requirementsText))
        {
            return "requirements file could not be read safely";
        }

        var packagesToCheck = new List<(string Package, string Import)>();
        foreach (var line in requirementsText.Split(['\r', '\n'], StringSplitOptions.None))
        {
            ct.ThrowIfCancellationRequested();
            var pkg = ParseRequirementPackageName(line);
            if (string.IsNullOrWhiteSpace(pkg))
            {
                continue;
            }

            var importName = ResolveImportModuleName(pkg);
            if (!IsSafeImportName(importName))
            {
                continue;
            }

            packagesToCheck.Add((pkg, importName));
        }

        if (packagesToCheck.Count == 0)
        {
            return string.Empty;
        }


        var checkCode = @"import importlib, sys
pkgs = {" + string.Join(", ", packagesToCheck.Select(p => $"'{p.Import}': '{p.Package}'")) + @"}
missing = []
for imp, pkg in pkgs.items():
    try:
        importlib.import_module(imp)
    except Exception:
        missing.append(pkg)
print(','.join(missing))
";
        string? tempScript = null;
        string? checkWorkingDir = null;
        try
        {
            var scriptsDir = Path.GetDirectoryName(Path.GetFullPath(pythonPath));
            if (!string.IsNullOrEmpty(scriptsDir))
            {
                var vroot = Path.GetDirectoryName(scriptsDir);
                if (!string.IsNullOrEmpty(vroot) && Directory.Exists(vroot))
                    checkWorkingDir = vroot;
            }

            tempScript = Path.Combine(Path.GetTempPath(), $"nf10_pkg_check_{Guid.NewGuid():N}.py");
            File.WriteAllText(tempScript, checkCode);

            var (exitCode, output) = await RunProcessAsync(
                pythonPath,
                new[] { tempScript },
                ct,
                checkWorkingDir);

            if (exitCode != 0)
            {
                AppLogger.Error("requirements", $"Batch package check failed with exit code {exitCode}: {output}");
                return string.Join(", ", packagesToCheck.Select(p => p.Package));
            }

            var result = output?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(result))
            {
                return string.Empty;
            }

            var reportedMissing = result.Split([','], StringSplitOptions.RemoveEmptyEntries)
                                        .Select(p => p.Trim())
                                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var finalMissing = packagesToCheck
                .Select(p => p.Package)
                .Where(reportedMissing.Contains)
                .ToList();

            return string.Join(", ", finalMissing);
        }
        catch (Exception ex)
        {
            AppLogger.Error("requirements", "Package check script failed", ex);
            return string.Join(", ", packagesToCheck.Select(p => p.Package));
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempScript))
            {
                try { File.Delete(tempScript); } catch { }
            }
        }
    }

    private static string? ParseRequirementPackageName(string line)
    {
        var trimmed = line.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#'))
        {
            return null;
        }

        return TryParseVerifiedRequirementLine(trimmed, out var packageName)
            ? packageName
            : null;
    }

    internal static bool IsVerifiedRuntimeRequirementLine(string? line)
    {
        return TryParseVerifiedRequirementLine(line, out _);
    }

    private static bool TryParseVerifiedRequirementLine(string? line, out string packageName)
    {
        packageName = string.Empty;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var match = VerifiedRequirementLineRegex.Match(line.Trim());
        if (!match.Success)
        {
            return false;
        }

        packageName = match.Groups["name"].Value;
        return IsSafeRequirementPackageName(packageName);
    }

    private static string ResolveImportModuleName(string packageName) =>
        PackageImportMap.TryGetValue(packageName, out var mapped)
            ? mapped
            : packageName.Replace('-', '_');

    private static bool TryResolveRequirementsPath(string repoRoot, out string reqPath)
    {
        var backendRoot = Path.GetFullPath(Path.Combine(repoRoot, "backend"));
        reqPath = Path.GetFullPath(Path.Combine(backendRoot, "requirements.txt"));
        if (!reqPath.StartsWith(backendRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            reqPath = string.Empty;
            return false;
        }

        return File.Exists(reqPath);
    }

    internal static bool IsTrustedPythonExecutable(string pythonPath, string repoRoot)
    {
        if (string.IsNullOrWhiteSpace(pythonPath))
        {
            return false;
        }

        if (pythonPath.Equals("python", StringComparison.OrdinalIgnoreCase) ||
            pythonPath.Equals("python3", StringComparison.OrdinalIgnoreCase) ||
            pythonPath.Equals("py", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(pythonPath);
            if (!File.Exists(fullPath))
            {
                return false;
            }

            var fileName = Path.GetFileName(fullPath);
            if (!fileName.Equals("python.exe", StringComparison.OrdinalIgnoreCase) &&
                !fileName.Equals("python3.exe", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var localAppData = AppDataPaths.LocalApplicationData;
            var persistentRoot = Path.GetFullPath(Path.Combine(localAppData, "NF10", "venv"));


            if (fullPath.StartsWith(persistentRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(Path.GetDirectoryName(fullPath), persistentRoot, StringComparison.OrdinalIgnoreCase) ||
                 fullPath.StartsWith(Path.Combine(persistentRoot, "Scripts") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            var resolvedRepoRoot = Path.GetFullPath(repoRoot);
            var bundledVenvScripts = Path.GetFullPath(Path.Combine(resolvedRepoRoot, ".venv", "Scripts"));
            if (fullPath.StartsWith(bundledVenvScripts + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }


            var bundledVenvRoot = Path.GetFullPath(Path.Combine(resolvedRepoRoot, ".venv"));
            return string.Equals(Path.GetDirectoryName(fullPath), bundledVenvRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal static (bool valid, string error) ValidateRequirementsLines(
        string reqPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryReadRequirementsText(reqPath, out var requirementsText))
        {
            return (false, $"Requirements file is missing, unreadable, or exceeds {MaxRequirementsFileBytes} bytes.");
        }

        var seenPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in requirementsText.Split(['\r', '\n'], StringSplitOptions.None))
        {
            ct.ThrowIfCancellationRequested();
            var trimmed = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (!TryParseVerifiedRequirementLine(trimmed, out var packageName))
            {
                return (false, "Invalid requirements line: package name, exact version, and SHA-256 hash are required.");
            }

            if (!seenPackages.Add(packageName))
            {
                return (false, $"Invalid requirements line: duplicate package '{packageName}'.");
            }
        }

        if (seenPackages.Count == 0)
        {
            return (false, "Requirements manifest contains no verified packages.");
        }

        return (true, string.Empty);
    }

    internal static bool IsSafeRequirementPackageName(string? packageName) =>
        !string.IsNullOrWhiteSpace(packageName) && RequirementPackageNameRegex.IsMatch(packageName);

    private static bool TryReadRequirementsText(string reqPath, out string requirementsText)
    {
        return BoundedFileReader.TryReadUtf8Text(reqPath, MaxRequirementsFileBytes, out requirementsText);
    }

    private static bool IsSafeImportName(string importName) =>
        !string.IsNullOrWhiteSpace(importName) && ImportNameRegex.IsMatch(importName);

    private static string? GetVenvRootForPython(string pythonPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(pythonPath));
            if (string.IsNullOrEmpty(dir)) return null;


            if (string.Equals(Path.GetFileName(dir), "Scripts", StringComparison.OrdinalIgnoreCase))
            {
                dir = Path.GetDirectoryName(dir);
            }

            return !string.IsNullOrEmpty(dir) && Directory.Exists(dir) ? dir : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<(int exitCode, string output)> RunProcessAsync(
        string exe, IReadOnlyList<string> args, CancellationToken ct, string? workingDirectory = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        var wd = workingDirectory;
        if (string.IsNullOrWhiteSpace(wd))
        {
            wd = GetVenvRootForPython(exe);
        }
        if (!string.IsNullOrWhiteSpace(wd) && Directory.Exists(wd))
        {
            psi.WorkingDirectory = wd;
        }

        PythonProcessEnvironment.Apply(psi, exe);

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            return (-1, "Failed to start Python process.");
        }

        PythonProcessEnvironment.TrackProcess(process);

        var isInstall = args.Contains("install");
        var timeoutMs = isInstall ? 180_000 : 45_000;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        var effectiveCt = timeoutCts.Token;

        var stdoutTask = ReadProcessOutputLimitedAsync(process.StandardOutput, effectiveCt);
        var stderrTask = ReadProcessOutputLimitedAsync(process.StandardError, effectiveCt);

        try
        {
            await process.WaitForExitAsync(effectiveCt);
        }
        catch (Exception)
        {
            PythonProcessEnvironment.KillProcessTreeBestEffort(process);

            _ = stdoutTask.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            _ = stderrTask.ContinueWith(static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            throw;
        }

        string stdout;
        string stderr;
        try
        {
            using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            stdout = await stdoutTask.WaitAsync(drainCts.Token).ConfigureAwait(false);
            stderr = await stderrTask.WaitAsync(drainCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
            stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
        }
        var output = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            output.Append(stdout);
            if (!stdout.EndsWith('\n'))
            {
                output.AppendLine();
            }
        }

        if (!string.IsNullOrWhiteSpace(stderr))
        {
            output.Append(stderr);
        }

        return (process.ExitCode, output.ToString());
    }

    internal static async Task<string> ReadProcessOutputLimitedAsync(
        TextReader reader,
        CancellationToken ct = default,
        int maxChars = MaxProcessOutputChars)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (maxChars <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChars));
        }

        var captured = new StringBuilder(Math.Min(maxChars, 4096));
        var buffer = new char[4096];
        var truncated = false;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
        {
            var remaining = maxChars - captured.Length;
            if (remaining <= 0)
            {
                truncated = true;
                continue;
            }

            var take = Math.Min(remaining, read);
            captured.Append(buffer, 0, take);
            truncated |= take < read;
        }

        if (truncated)
        {
            captured.AppendLine();
            captured.Append("[Process output truncated]");
        }

        return captured.ToString();
    }

    private static string SummarizeProcessOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return "Unknown error.";
        }

        var lines = output
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var line in lines)
        {
            if (line.Contains("OSError:", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("ModuleNotFoundError:", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("ERROR:", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("error:", StringComparison.OrdinalIgnoreCase))
            {
                return line.Length <= 240 ? line : line[..240] + "...";
            }
        }

        var last = lines[^1];
        return last.Length <= 240 ? last : last[..240] + "...";
    }
}
