using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Principal;
using EasyVPN;

/// <summary>
/// OpenVPN's setup for real: it installs OpenVPN and changes drivers, so it runs only on a machine to
/// be thrown away - the Tests workflow's. There the workflow has put the TAP driver from 2016 that
/// eCatcher brings, and an adapter on it, named as eCatcher's.
/// </summary>
internal static class OpenVpnChecks
{
    private const string Other = "Talk2m-eCatcher";

    /// <param name="driver">The folder with the driver from 2016 and its tapinstall.exe.</param>
    public static async Task RunAsync(string root, string driver)
    {
        if (Environment.GetEnvironmentVariable("CI") != "true" || !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            throw new Exception("This changes the machine: it runs as an administrator, in the Tests workflow only");

        var log = new RecentLog(line => Console.WriteLine($"  {line}"));
        var setup = new OpenVpnSetup(root, new Version(2, 6), workstation: true, () => true, () => true, log, enabled: false);
        await ShowAsync("At first");
        Require(Works(Other), "The other client's adapter does not start to begin with");

        // Nothing installed yet but the other client's old driver.
        await setup.EnsureAdapterAsync(CancellationToken.None);
        await ShowAsync("Installed");
        var product = OpenVpnProduct.Installed();
        Require(product.Version == OpenVpnSetup.Ours, $"OpenVPN is {product.Version}");
        Require(product.Features.Contains("Drivers.TAPWindows6") && !product.Features.Contains("OpenVPN.GUI"), $"Its features are {string.Join(',', product.Features)}");
        await RequireBothAsync();
        using (var tap = TapAdapter.Open(Defaults.Layer2Adapter)) tap.SetConnected(true);

        // The other client's installer again: it puts its old driver back, for its own adapter.
        await RunAsync(Path.Combine(driver, "tapinstall.exe"), driver, "update", "OemVista.inf", "tap0901");
        await ShowAsync("The old driver put back");
        // Windows names an adapter anew when its driver changes; eCatcher's install.ps1 gives it its name back.
        await RunAsync("powershell.exe", root, "-NoProfile", "-Command",
            $"Get-NetAdapter -IncludeHidden | Where-Object {{ $_.DriverFileName -eq 'tap0901.sys' -and $_.Name -ne '{Defaults.Layer2Adapter}' }} | Rename-NetAdapter -NewName '{Other}'");
        Require(!Works(Defaults.Layer2Adapter), "The old driver did not stop the adapter: is any of this still needed?");
        await setup.EnsureAdapterAsync(CancellationToken.None);
        await ShowAsync("Put right");
        await RequireBothAsync();

        // Someone removes OpenVPN: what becomes of the other client's adapter, on OpenVPN's driver and on its own?
        var ours = Path.Combine(root, "openvpn", "OpenVPN-2.7.10-I001-amd64.msi");
        await RunAsync("msiexec.exe", root, "/x", ours, "/qn", "/norestart");
        Require(OpenVpnProduct.Installed().Version is null, "OpenVPN was not removed");
        await ShowAsync($"Removed, the other on OpenVPN's driver: it works {Works(Other)}");
        await AddOtherAsync(driver);
        await RunAsync("msiexec.exe", root, "/i", ours, "/qn", "/norestart");
        await ShowAsync("OpenVPN by its own installer alone");
        await RunAsync("msiexec.exe", root, "/x", ours, "/qn", "/norestart");
        await ShowAsync($"Removed, the other on its own driver: it works {Works(Other)}");

        // Someone's own OpenVPN 2.5, with its GUI, on a gateway: upgraded, and the GUI kept.
        await AddOtherAsync(driver);
        var old = Path.Combine(root, "OpenVPN-2.5.9-I601-amd64.msi");
        using (var http = new HttpClient())
            await Download.ToFileAsync(http, $"https://swupdate.openvpn.org/community/releases/{Path.GetFileName(old)}", old,
                "3F6EF336878456B4388735BEE146B13F2591B5782D391C689036666A3D5B8EAA", CancellationToken.None);
        await RunAsync("msiexec.exe", root, "/i", old, "/qn", "/norestart");
        await ShowAsync($"OpenVPN {OpenVpnProduct.Installed().Version} of someone's own");
        await setup.EnsureAdapterAsync(CancellationToken.None);
        await ShowAsync("Upgraded");
        product = OpenVpnProduct.Installed();
        Require(product.Version == OpenVpnSetup.Ours, $"OpenVPN is {product.Version}");
        Require(product.Features.Contains("OpenVPN.GUI"), $"Its features are {string.Join(',', product.Features)}");
        await RequireBothAsync();
        Console.WriteLine($"  A restart is {(WindowsRestart.IsNeeded() ? "" : "not ")}needed; status {setup.Status}");
    }

    /// <summary>The other client's adapter as its installer makes it, unless it is there.</summary>
    private static async Task AddOtherAsync(string driver)
    {
        if (Works(Other)) return;
        await RunAsync(Path.Combine(driver, "tapinstall.exe"), driver, "install", "OemVista.inf", "tap0901");
        await Task.Delay(TimeSpan.FromSeconds(3));
        await RunAsync("powershell.exe", driver, "-NoProfile", "-Command",
            $"Get-NetAdapter -IncludeHidden | Where-Object {{ $_.DriverVersion -eq '9.0.0.21' }} | Rename-NetAdapter -NewName '{Other}'");
        Require(Works(Other), "The other client's adapter could not be added");
    }

    private static async Task RequireBothAsync()
    {
        var state = await Layer2Setup.StatusAsync(CancellationToken.None);
        Require(state is { Adapter: true, Tapctl: true, Drivers: true, Problem: 0 }, $"The adapter is not as it should be: {state}");
        Require(Works(Defaults.Layer2Adapter), "The EasyVPN L2 adapter does not start");
        Require(Works(Other), "The other client's adapter no longer starts, or lost its name");
    }

    /// <summary>Windows takes a moment to list an adapter after a change.</summary>
    private static bool Works(string name)
    {
        for (var i = 0; i < 20; i++)
        {
            if (TapAdapter.Works(name)) return true;
            Thread.Sleep(250);
        }
        return false;
    }

    private static async Task ShowAsync(string when)
    {
        Console.WriteLine($"  -- {when}");
        Console.Write(await RunAsync("powershell.exe", ".", "-NoProfile", "-Command",
            "Get-NetAdapter -IncludeHidden | Where-Object DriverFileName -eq 'tap0901.sys' | ForEach-Object { '     {0}: driver {1}, status {2}' -f $_.Name, $_.DriverVersion, $_.Status }"));
    }

    private static async Task<string> RunAsync(string exe, string folder, params string[] args)
    {
        using var process = Process.Start(new ProcessStartInfo(exe, args) { WorkingDirectory = folder, UseShellExecute = false, RedirectStandardOutput = true })!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Console.WriteLine($"     {Path.GetFileName(exe)} {string.Join(' ', args.Take(3))} ended with {process.ExitCode}");
        return output;
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}
