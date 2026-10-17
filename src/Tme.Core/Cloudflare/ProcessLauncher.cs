using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Tme.Core.Cloudflare;

public sealed record ProcessLaunchSpec(
    string FileName,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>Başlatılmış süreç. Exited, çıkış koduyla tamamlanır.</summary>
public interface ILaunchedProcess : IDisposable
{
    Task<int> Exited { get; }

    /// <summary>Süreci ve alt süreçlerini sonlandırır; zaten bittiyse sessizce döner.</summary>
    void Kill();
}

public interface IProcessLauncher
{
    /// <summary>Süreci gizli başlatır; stdout ve stderr satırları onOutputLine'a gelir (herhangi bir iş parçacığından).</summary>
    ILaunchedProcess Start(ProcessLaunchSpec spec, Action<string> onOutputLine);
}

/// <summary>
/// Gerçek süreç başlatıcı. Süreçler KILL_ON_JOB_CLOSE işaretli bir Job Object'e atanır:
/// uygulama nasıl kapanırsa kapansın (çökme dahil) cloudflared yetim kalmaz.
/// </summary>
public sealed class SystemProcessLauncher : IProcessLauncher
{
    private static readonly Lazy<SafeFileHandle?> Job = new(CreateKillOnCloseJob);

    public ILaunchedProcess Start(ProcessLaunchSpec spec, Action<string> onOutputLine)
    {
        var psi = new ProcessStartInfo(spec.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in spec.Arguments) psi.ArgumentList.Add(a);
        if (spec.Environment != null)
            foreach (var kv in spec.Environment) psi.Environment[kv.Key] = kv.Value;

        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) onOutputLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) onOutputLine(e.Data); };
        if (!p.Start()) { p.Dispose(); throw new InvalidOperationException("Süreç başlatılamadı."); }

        var job = Job.Value;
        if (job != null)
        {
            // Atanamazsa Stop'taki süreç ağacı sonlandırması yine çalışır.
            try { AssignProcessToJobObject(job, p.Handle); } catch { }
        }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return new SystemProcess(p);
    }

    private sealed class SystemProcess : ILaunchedProcess
    {
        private readonly Process _p;
        public Task<int> Exited { get; }

        public SystemProcess(Process p)
        {
            _p = p;
            Exited = WaitAsync();
        }

        private async Task<int> WaitAsync()
        {
            await _p.WaitForExitAsync().ConfigureAwait(false);
            try { return _p.ExitCode; } catch { return -1; }
        }

        public void Kill()
        {
            try { if (!_p.HasExited) _p.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

        public void Dispose() => _p.Dispose();
    }

    // ---- Job Object ----

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    private static SafeFileHandle? CreateKillOnCloseJob()
    {
        try
        {
            var h = CreateJobObject(IntPtr.Zero, null);
            if (h.IsInvalid) return null;
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            if (!SetInformationJobObject(h, JobObjectExtendedLimitInformation, ref info,
                    Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                h.Dispose();
                return null;
            }
            // Bilerek kapatılmaz: uygulama süreci bitince handle kapanır ve job içindeki süreçler ölür.
            return h;
        }
        catch { return null; }
    }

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
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle hJob, int infoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int cbInfo);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle hJob, IntPtr hProcess);
}
