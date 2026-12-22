using System.Diagnostics;
using Microsoft.Win32;

namespace EasyVPN;

/// <summary>
/// A restart Windows needs before a driver works. EasyVPN never restarts a machine by itself - an
/// engineering PC may be in the middle of commissioning, and a gateway serves everyone - so the
/// need is kept until someone does.
///
/// It is kept in a volatile registry key, which lasts exactly as long as Windows runs: a service or
/// an update that restarts leaves it, and so does shutting down with Fast Startup, which puts the
/// drivers to sleep rather than starting them anew.
/// </summary>
public static class WindowsRestart
{
    private const string Key = @"SOFTWARE\EasyVPN\RestartNeeded";

    /// <param name="root">For the tests; HKEY_LOCAL_MACHINE otherwise.</param>
    public static bool IsNeeded(RegistryKey? root = null)
    {
        using var key = (root ?? Registry.LocalMachine).OpenSubKey(Key);
        return key is not null;
    }

    /// <summary>Takes SYSTEM or an administrator.</summary>
    public static void Need(RegistryKey? root = null)
    {
        using var _ = (root ?? Registry.LocalMachine).CreateSubKey(Key, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
    }

    /// <summary>
    /// Restarts Windows, as the person at it: with their rights, and without closing by force a
    /// program that has something unsaved.
    /// </summary>
    /// <returns>False when Windows would not, for this person.</returns>
    public static async Task<bool> NowAsync()
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"))
        {
            ArgumentList = { "/r", "/t", "0" },
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        if (process is null) return false;
        await process.WaitForExitAsync();
        return process.ExitCode == 0;
    }
}
