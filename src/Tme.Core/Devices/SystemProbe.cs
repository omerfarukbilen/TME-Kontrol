using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

namespace Tme.Core.Devices;

/// <summary>Sürücü durum tespiti için sistem sorguları (testte sahtesiyle değiştirilir). Yalnız okur.</summary>
public interface ISystemProbe
{
    /// <summary>HKLM\SYSTEM\CurrentControlSet\Services\{name} var mı.</summary>
    bool ServiceExists(string name);
    /// <summary>HKLM altındaki bir string değer (yoksa null).</summary>
    string? RegistryString(string hklmSubKey, string valueName);
    bool FileExists(string path);
    string? FileVersion(string path);
    bool IsElevated { get; }
}

/// <summary>Harici araç çalıştırıcı (setupc.exe, usbip.exe, usbipd.exe). Testte sahtesiyle değiştirilir.</summary>
public interface IProcessRunner
{
    Task<(int ExitCode, string Output)> RunAsync(string exe, string args, string? workDir, CancellationToken ct);
}

public sealed class WindowsSystemProbe : ISystemProbe
{
    public static readonly WindowsSystemProbe Instance = new();

    public bool ServiceExists(string name)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
            return k is not null;
        }
        catch { return false; }
    }

    public string? RegistryString(string hklmSubKey, string valueName)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(hklmSubKey);
            return k?.GetValue(valueName)?.ToString();
        }
        catch { return null; }
    }

    public bool FileExists(string path) => File.Exists(path);

    public string? FileVersion(string path)
    {
        try { return File.Exists(path) ? FileVersionInfo.GetVersionInfo(path).FileVersion : null; }
        catch { return null; }
    }

    public bool IsElevated
    {
        get
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }
    }
}

public sealed class ProcessRunner : IProcessRunner
{
    public static readonly ProcessRunner Instance = new();

    public async Task<(int ExitCode, string Output)> RunAsync(string exe, string args, string? workDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = workDir ?? Path.GetDirectoryName(exe) ?? "",
        };
        using var p = Process.Start(psi) ?? throw new IOException($"{Path.GetFileName(exe)} başlatılamadı.");
        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try { await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        return (p.ExitCode, await outTask.ConfigureAwait(false) + await errTask.ConfigureAwait(false));
    }
}

internal static class ProgramFiles
{
    public static IEnumerable<string> Candidates(string relative)
    {
        foreach (var root in new[]
                 {
                     Environment.GetEnvironmentVariable("ProgramW6432"),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 }.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return Path.Combine(root!, relative);
    }
}
