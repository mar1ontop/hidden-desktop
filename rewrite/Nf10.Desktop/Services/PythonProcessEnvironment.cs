using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Nf10.Desktop.Services;


internal static class PythonProcessEnvironment
{
    private static readonly IntPtr _jobHandle = InitializeJobObject();
    private static readonly string[] StripEnvironmentKeys = ["PYTHONHOME", "PYTHONPATH", "PYTHONSTARTUP", "PYTHONUSERBASE"];

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryLimit;
        public UIntPtr PeakJobMemoryLimit;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int JobObjectInfoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static IntPtr InitializeJobObject()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return IntPtr.Zero;
        }

        try
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = 0x2000
                }
            };

            var length = (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var ptr = Marshal.AllocHGlobal((int)length);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(job, 9, ptr, length))
                {
                    CloseHandle(job);
                    return IntPtr.Zero;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return job;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    internal static void TrackProcess(Process? process)
    {
        if (process is null || _jobHandle == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                AssignProcessToJobObject(_jobHandle, process.Handle);
            }
        }
        catch
        {
        }
    }


    internal static int ResolveBridgeInteractivePoolSize()
    {
        var cpuCores = Math.Max(1, Environment.ProcessorCount);
        double memoryGb;
        try
        {
            memoryGb = Math.Max(2, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024d * 1024d * 1024d));
        }
        catch
        {
            memoryGb = 8;
        }

        if (cpuCores <= 4 || memoryGb < 6)
        {
            return 3;
        }

        if (cpuCores >= 12 && memoryGb >= 16)
        {
            return 8;
        }

        return 5;
    }


    internal static void KillProcessTreeBestEffort(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (process.HasExited)
            {
                return;
            }

            process.Kill(entireProcessTree: true);
        }
        catch
        {
        }


    }

    internal static void Apply(ProcessStartInfo psi, string pythonExe)
    {
        var fullPython = Path.GetFullPath(pythonExe);
        var pythonDirectory = Path.GetDirectoryName(fullPython) ?? string.Empty;


        var venvRoot = string.Equals(Path.GetFileName(pythonDirectory), "Scripts", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(pythonDirectory) ?? string.Empty
            : pythonDirectory;
        var venvScripts = !string.IsNullOrWhiteSpace(venvRoot) && Directory.Exists(Path.Combine(venvRoot, "Scripts"))
            ? Path.Combine(venvRoot, "Scripts")
            : pythonDirectory;


        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = entry.Key?.ToString();
            if (string.IsNullOrEmpty(key))
            {
                continue;
            }

            psi.Environment[key] = entry.Value?.ToString() ?? string.Empty;
        }

        foreach (var key in StripEnvironmentKeys)
        {
            psi.Environment.Remove(key);
        }

        psi.Environment["PYTHONNOUSERSITE"] = "1";
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        psi.Environment["PIP_DISABLE_PIP_VERSION_CHECK"] = "1";

        if (!string.IsNullOrWhiteSpace(venvRoot) && File.Exists(Path.Combine(venvRoot, "pyvenv.cfg")))
        {
            psi.Environment["VIRTUAL_ENV"] = venvRoot;
            psi.Environment["PIP_REQUIRE_VIRTUALENV"] = "1";

            if (psi.Environment.TryGetValue("PATH", out var existingPath) && !string.IsNullOrWhiteSpace(existingPath))
            {
                psi.Environment["PATH"] = $"{venvScripts};{existingPath}";
            }
            else
            {
                psi.Environment["PATH"] = venvScripts;
            }
        }
    }
}
