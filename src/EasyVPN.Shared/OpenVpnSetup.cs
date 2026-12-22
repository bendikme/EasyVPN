using System.Diagnostics;
using Microsoft.Win32;

namespace EasyVPN;

/// <summary>The OpenVPN installed: its MSI product, version and features; no version for none.</summary>
public sealed record OpenVpnProduct(Version? Version, IReadOnlyList<string> Features)
{
    // The same for every version there has been an MSI of (2.5 and later, 64-bit).
    private const string UpgradeCode = "{461BDF86-D389-4471-BF36-99806B64C127}";
    private const string TapDriver = "Drivers.TAPWindows6";

    /// <summary>What EasyVPN uses of it: the client, and its two drivers. Not its GUI or service, which would start with Windows.</summary>
    private static readonly string[] Needed = ["OpenVPN", "Drivers", TapDriver, "Drivers.OvpnDco"];

    /// <summary>
    /// What else the version EasyVPN installs has, and keeps when an older one it replaces had it.
    /// Its installer takes no feature it does not know, such as 2.5's Wintun driver.
    /// </summary>
    private static readonly string[] Optional =
    [
        "OpenVPN.GUI", "OpenVPN.GUI.OnLogon", "OpenVPN.Service", "OpenVPN.PLAP.Register",
        "OpenVPN.Documentation", "OpenVPN.SampleCfg", "OpenSSL", "EasyRSA",
    ];

    public enum Step
    {
        /// <summary>It is there, with all EasyVPN needs.</summary>
        None,
        Install,
        /// <summary>Installed, with files missing.</summary>
        Repair,
        /// <summary>One from before the MSIs (2.4), which only a person can take away.</summary>
        RemoveOld,
        /// <summary>Newer than the one EasyVPN installs, but without its TAP driver, which only its own installer can add.</summary>
        AddDriver,
    }

    public static OpenVpnProduct Installed() => Msi.FindProduct(UpgradeCode) is { } product
        ? new(Msi.VersionOf(product), Msi.FeaturesOf(product))
        : new(null, []);

    /// <param name="files">openvpn.exe and tapctl.exe are where they should be.</param>
    /// <param name="old">OpenVPN 2.4 or earlier is installed.</param>
    /// <param name="minimum">The oldest that will do.</param>
    /// <param name="ours">The version EasyVPN installs.</param>
    public Step Next(bool files, bool old, Version minimum, Version ours)
    {
        if (Version is null) return old ? Step.RemoveOld : Step.Install;
        var driver = Features.Contains(TapDriver);
        if (Version >= minimum && driver && files) return Step.None;
        if (Version < ours) return Step.Install;
        if (!driver && Version > ours) return Step.AddDriver;
        return driver ? Step.Repair : Step.Install;
    }

    /// <summary>The features to install: those needed, and those there already, which an upgrade must not take away.</summary>
    public string FeaturesToInstall => string.Join(',', Needed.Concat(Optional.Intersect(Features)));
}

/// <summary>
/// Sees to it that OpenVPN is installed on this machine and works: OpenVPN itself, for the gateway's
/// OpenVPN facilities, and its TAP driver with the "EasyVPN L2" adapter, for Layer 2 facilities.
///
/// The service does it, a moment after it starts and then every half hour, rather than the
/// installer: one MSI cannot install another, a silent update has nobody to ask, and another VPN
/// client can break the driver any day (layer2.ps1 says how). It changes nothing while a facility
/// is connected or being connected, or while OpenVPN or a TAP adapter is in use, and leaves an
/// OpenVPN that will do as it is.
///
/// OpenVPN comes from its own site, and is installed only when it matches the hash pinned here. A
/// machine without Internet access can be given the same file in the openvpn folder of its data folder.
/// </summary>
/// <param name="folder">The service's data folder, which only SYSTEM and administrators can write.</param>
/// <param name="minimum">The oldest OpenVPN that will do.</param>
/// <param name="needsAdapter">Whether this machine should have the "EasyVPN L2" adapter.</param>
/// <param name="idle">Nothing is connected or being connected.</param>
/// <param name="enabled">Only the installed service does it by itself.</param>
public sealed class OpenVpnSetup(string folder, Version minimum, bool workstation, Func<bool> needsAdapter, Func<bool> idle, RecentLog log, bool enabled)
{
    // To update it: change the version, the URL and the hash, and see the Tests workflow pass.
    private const string Release = "2.7.10";
    private const string Url = "https://swupdate.openvpn.org/community/releases/OpenVPN-2.7.10-I001-amd64.msi";
    private const string Sha256 = "77B20C83628280422CA04D8979FF61E5871592283231B258EEC63AFD1E8F3BC3";
    /// <summary>As its MSI counts: 2.7.10, build 001.</summary>
    public static readonly Version Ours = new(2, 7, 1001);

    // After the service's own installer, which is often still running when the service starts.
    private static readonly TimeSpan FirstLook = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LookEvery = TimeSpan.FromMinutes(30);
    // Something was in the way.
    private static readonly TimeSpan LookAgain = TimeSpan.FromMinutes(5);
    // An installer that failed would most likely fail the same way.
    private static readonly TimeSpan AfterFailure = TimeSpan.FromHours(1);

    // Windows' problem codes for a device: it needs a restart, or someone disabled it.
    private const int NeedsRestart = 14;
    private const int Disabled = 22;

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly SemaphoreSlim _one = new(1, 1);
    private volatile OpenVpnStatus _status = new(OpenVpnState.Unknown);
    private volatile bool _busy;
    private long _changed;

    public OpenVpnStatus Status => _status;

    /// <summary>Installing something: an update of EasyVPN waits.</summary>
    public bool IsBusy => _busy;

    /// <summary>When this last changed anything on the machine (UTC): what was found out before may no longer hold.</summary>
    public DateTime ChangedAt => new(Interlocked.Read(ref _changed), DateTimeKind.Utc);

    /// <summary>Starts looking after it, until <paramref name="stop"/>.</summary>
    public void Start(CancellationToken stop)
    {
        if (enabled) _ = RunAsync(stop);
    }

    /// <summary>
    /// Sees to it now, for a Layer 2 facility about to use the "EasyVPN L2" adapter, waiting for it
    /// if it is being done already.
    /// </summary>
    /// <exception cref="InvalidOperationException">The adapter cannot be used, saying why.</exception>
    public async Task EnsureAdapterAsync(CancellationToken ct)
    {
        if (TapAdapter.Works(Defaults.Layer2Adapter)) return;
        var look = await LookAsync(asked: true, ct);
        if (look.InTheWay is { } why) throw new InvalidOperationException(why);
        // Windows lists a new adapter a moment after it is made.
        for (var i = 0; i < 20; i++)
        {
            if (TapAdapter.Works(Defaults.Layer2Adapter)) return;
            await Task.Delay(250, ct);
        }
        throw new InvalidOperationException(Status.Message ?? $"The \"{Defaults.Layer2Adapter}\" adapter is not there.");
    }

    /// <summary>What came of one look at it.</summary>
    /// <param name="Next">When to look again.</param>
    /// <param name="InTheWay">Why there is more to do, but not now; no fault of the machine's.</param>
    private sealed record Look(OpenVpnStatus Status, TimeSpan Next, string? InTheWay = null);

    private async Task RunAsync(CancellationToken stop)
    {
        try
        {
            await Task.Delay(FirstLook, stop);
            while (true) await Task.Delay((await LookAsync(asked: false, stop)).Next, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The service is stopping.
        }
    }

    /// <param name="asked">Someone is waiting for it, so it is done though a facility is being connected.</param>
    private async Task<Look> LookAsync(bool asked, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var look = await WorkAsync(asked, ct);
            Set(look.Status);
            return look;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Set(new(OpenVpnState.Problem, ex.Message));
            return new(_status, AfterFailure);
        }
        finally
        {
            _busy = false;
            _one.Release();
        }
    }

    private async Task<Look> WorkAsync(bool asked, CancellationToken ct)
    {
        var free = asked || idle();
        Look Later(string why) => new(_status, LookAgain, why);

        var product = OpenVpnProduct.Installed();
        var step = product.Next(HasFiles(), HasOld(), minimum, Ours);
        if (step != OpenVpnProduct.Step.None)
        {
            if (!free) return Later("A facility is connected.");
            if (product.Version is not null && IsRunning()) return Later("OpenVPN must be updated, but it is in use. Disconnect it and try again.");
            await InstallAsync(product, step, ct);
            if (OpenVpnProduct.Installed().Next(HasFiles(), HasOld(), minimum, Ours) != OpenVpnProduct.Step.None)
                throw new InvalidOperationException("OpenVPN was installed, but not all of it is there.");
        }

        var wanted = needsAdapter();
        var tap = await Layer2Setup.StatusAsync(ct);
        if (!tap.Drivers || (wanted && !tap.Adapter))
        {
            if (!free) return Later("A facility is connected.");
            _busy = true;
            // First the driver: an adapter on a newer one than the others' would stop them.
            if (!tap.Drivers)
            {
                var change = await Layer2Setup.UpdateDriversAsync(log.Add, ct);
                if (change.Busy) return Later("Another VPN on this machine is using a TAP adapter. Disconnect it and try again.");
                log.Add("Moved this machine's TAP adapters to one driver: on different ones, some do not start");
                if (change.Restart) WindowsRestart.Need();
            }
            if (wanted && !tap.Adapter && (await Layer2Setup.CreateAsync(workstation, log.Add, ct)).Restart) WindowsRestart.Need();
            Changed();

            tap = await Layer2Setup.StatusAsync(ct);
            // Just put right, and still not started: Windows has the old driver loaded.
            if (tap.Problem is not (0 or Disabled)) WindowsRestart.Need();
        }
        else if (tap.Problem == NeedsRestart)
        {
            WindowsRestart.Need();
        }

        if (WindowsRestart.IsNeeded()) return new(new(OpenVpnState.RestartNeeded, "Restart Windows to finish installing OpenVPN."), LookEvery);
        if (!tap.Drivers) throw new InvalidOperationException("This machine's TAP adapters are on different drivers, so some do not start.");
        if (wanted && tap.Problem == Disabled) throw new InvalidOperationException($"The \"{Defaults.Layer2Adapter}\" adapter is disabled. Enable it in Network Connections.");
        if (wanted && tap.Problem != 0) throw new InvalidOperationException($"The \"{Defaults.Layer2Adapter}\" adapter does not start (Windows' code {tap.Problem}).");
        return new(new(OpenVpnState.Ready), LookEvery);
    }

    private async Task InstallAsync(OpenVpnProduct product, OpenVpnProduct.Step step, CancellationToken ct)
    {
        switch (step)
        {
            case OpenVpnProduct.Step.RemoveOld:
                throw new InvalidOperationException("OpenVPN 2.4 or older is installed. Uninstall it in Apps & Features: EasyVPN then installs a newer one.");
            case OpenVpnProduct.Step.AddDriver:
                throw new InvalidOperationException("OpenVPN is installed without its TAP-Windows6 driver. Run its installer again, choose Customize, and add it.");
        }

        _busy = true;
        Set(new(OpenVpnState.Installing, $"Installing OpenVPN {Release}"));
        var data = Directory.CreateDirectory(Path.Combine(folder, "openvpn")).FullName;
        var msi = Path.Combine(data, Path.GetFileName(Url));
        if (!await Download.MatchesAsync(msi, Sha256, ct))
        {
            log.Add($"Downloading OpenVPN {Release}");
            try
            {
                await Download.ToFileAsync(Http, Url, msi, Sha256, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                throw new InvalidOperationException($"OpenVPN could not be downloaded: {ex.Message}", ex);
            }
        }

        log.Add($"Installing OpenVPN {Release}");
        var logFile = Path.Combine(data, "install.log");
        var code = await Msi.RunAsync(
            ["/i", msi, "/qn", "/norestart", step == OpenVpnProduct.Step.Repair ? "REINSTALL=ALL" : $"ADDLOCAL={product.FeaturesToInstall}", "/l*v", logFile], ct);
        if (code is not (0 or Msi.RestartRequired or Msi.RestartInitiated))
            throw new InvalidOperationException($"OpenVPN could not be installed (exit code {code}): {logFile} says why.");
        if (code != 0) WindowsRestart.Need();
        log.Add($"Installed OpenVPN {Release}");
        Changed();
    }

    private void Changed() => Interlocked.Exchange(ref _changed, DateTime.UtcNow.Ticks);

    /// <summary>Said in the activity when it is news, and not all is well.</summary>
    private void Set(OpenVpnStatus status)
    {
        var before = _status;
        _status = status;
        if (status != before && status.State is OpenVpnState.RestartNeeded or OpenVpnState.Problem) log.Add(status.Message!);
    }

    /// <summary>Where OpenVPN's programs are: as it says itself, or else where it installs them.</summary>
    private static string Programs()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\OpenVPN");
        return Path.GetDirectoryName(key?.GetValue("exe_path") as string)
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OpenVPN", "bin");
    }

    private static bool HasFiles()
    {
        var programs = Programs();
        return File.Exists(Path.Combine(programs, "openvpn.exe")) && File.Exists(Path.Combine(programs, "tapctl.exe"));
    }

    /// <summary>OpenVPN 2.4 and earlier, which its MSI refuses to install over.</summary>
    private static bool HasOld()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OpenVPN");
        return key?.GetValue("UninstallString") is string;
    }

    /// <summary>A VPN is up through this OpenVPN - not through another client's own copy - and updating it would cut it off.</summary>
    private static bool IsRunning()
    {
        var exe = Path.Combine(Programs(), "openvpn.exe");
        var running = false;
        foreach (var process in Process.GetProcessesByName("openvpn"))
        {
            using (process)
            {
                try
                {
                    running |= string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception)
                {
                    // Gone already, or not ours to look at.
                }
            }
        }
        return running;
    }
}
