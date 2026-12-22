<#
    The "EasyVPN L2" TAP adapter, which carries Layer 2 facilities, on a workstation and on the
    gateway, and OpenVPN's TAP-Windows6 driver, which it needs. The services install OpenVPN
    (OpenVpnSetup.cs) and run this as SYSTEM.

        layer2.ps1 Status                  prints name=value lines: adapter, tapctl, bridged and drivers,
                                           each True or False, and problem, Windows' code for why the
                                           adapter does not start (0 when it does)
        layer2.ps1 Drivers                 moves every TAP adapter to the newest TAP driver there is
        layer2.ps1 Create [-Workstation]   adds the adapter, unless it is there already

    Drivers and Create print restart=True when Windows wants a restart to finish, and Drivers prints
    busy=True, having done nothing, while a TAP adapter is in use.

    Why Drivers: other VPN clients bring the TAP driver too - eCatcher the one from 2016 - and all of
    their adapters share one file, System32\drivers\tap0901.sys, of whichever version was installed
    last. An adapter set up for another version does not start with it (code 10): they differ in what
    kind of adapter they say it is. So adding ours would stop eCatcher's, and eCatcher's installer
    stops ours, for good, restart or not. On the same version, they all work.
#>
param(
    [ValidateSet('Status', 'Drivers', 'Create')][string]$Action,
    [switch]$Workstation
)
$ErrorActionPreference = 'Stop'
trap { Write-Output $_.Exception.Message; exit 1 }

$name = 'EasyVPN L2'
$openvpn = (Get-ItemProperty 'HKLM:\SOFTWARE\OpenVPN' -ErrorAction SilentlyContinue).exe_path
if (-not $openvpn) { $openvpn = "$env:ProgramFiles\OpenVPN\bin\openvpn.exe" }
$tapctl = Join-Path (Split-Path $openvpn) 'tapctl.exe'
$adapter = Get-NetAdapter -Name $name -ErrorAction SilentlyContinue

# Every adapter on the TAP driver, whoever made it: its driver package, and Windows' problem code.
function Get-Tap {
    Get-PnpDevice -Class Net -PresentOnly -ErrorAction SilentlyContinue |
        Where-Object { $_.HardwareID -contains 'root\tap0901' -or $_.HardwareID -contains 'tap0901' } |
        ForEach-Object {
            [pscustomobject]@{
                Id      = $_.InstanceId
                Inf     = (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName DEVPKEY_Device_DriverInfPath).Data
                Problem = [int]$_.ConfigManagerErrorCode
            }
        }
}

# The newest TAP driver package Windows has, by its published name (oem55.inf).
function Get-NewestDriver {
    Select-String -Path "$env:windir\INF\oem*.inf" -Pattern 'root\\tap0901\b' -List | ForEach-Object {
        $version = Select-String -Path $_.Path -Pattern '^\s*DriverVer\s*=\s*[\d/]+\s*,\s*([\d.]+)' -List
        if ($version) {
            [pscustomobject]@{ Inf = Split-Path $_.Path -Leaf; Version = [version]$version.Matches[0].Groups[1].Value }
        }
    } | Sort-Object Version -Descending | Select-Object -First 1 -ExpandProperty Inf
}

if ($Action -eq 'Status') {
    # A member of a Network Bridge has the MAC Bridge bound; Windows lists that binding only once a bridge exists.
    $bridged = $adapter -and (Get-NetAdapterBinding -Name $name -ComponentID ms_bridge -ErrorAction SilentlyContinue).Enabled -eq $true
    $taps = @(Get-Tap)
    $newest = Get-NewestDriver
    $own = $taps | Where-Object { $adapter -and $_.Id -eq $adapter.PnPDeviceID }
    "adapter=$([bool]$adapter)"
    "tapctl=$(Test-Path $tapctl)"
    "bridged=$([bool]$bridged)"
    "drivers=$(-not ($taps | Where-Object { $_.Inf -ne $newest }))"
    "problem=$(if ($own) { $own.Problem } else { 0 })"
    return
}

if ($Action -eq 'Drivers') {
    $taps = @(Get-Tap)
    $newest = Get-NewestDriver
    if (-not ($taps | Where-Object { $_.Inf -ne $newest })) { return }

    # Changing the driver restarts them all, which would cut off a VPN that is up through one.
    $before = @(Get-NetAdapter -IncludeHidden | Where-Object { $_.PnPDeviceID -in $taps.Id } | Select-Object Name, Status, PnPDeviceID)
    if ($before | Where-Object Status -eq 'Up') { 'busy=True'; return }

    # pnputil installs a package from its files, on every adapter it is newer for.
    $folder = Join-Path $env:TEMP ([guid]::NewGuid())
    New-Item -ItemType Directory $folder | Out-Null
    try {
        pnputil.exe /export-driver $newest $folder | Out-Null
        if ($LASTEXITCODE) { throw "The TAP driver ($newest) could not be read (pnputil's exit code $LASTEXITCODE)." }
        pnputil.exe /add-driver (Get-ChildItem $folder -Filter *.inf).FullName /install | Out-Null
        # 259: no adapter took it. 3010 and 1641: a restart is needed.
        if ($LASTEXITCODE -notin 0, 259, 3010, 1641) { throw "The TAP adapters could not be moved to the newest driver (pnputil's exit code $LASTEXITCODE)." }
        if ($LASTEXITCODE -in 3010, 1641) { 'restart=True' }
    }
    finally {
        Remove-Item $folder -Recurse -Force -ErrorAction SilentlyContinue
    }

    # Windows may rename an adapter whose driver changes, and the VPN clients go by their names.
    foreach ($was in $before) {
        $now = Get-NetAdapter -IncludeHidden | Where-Object PnPDeviceID -eq $was.PnPDeviceID
        if ($now -and $now.Name -ne $was.Name) { Rename-NetAdapter -Name $now.Name -NewName $was.Name }
    }
    return
}

if (-not $adapter) {
    if (-not (Test-Path $tapctl)) { throw "OpenVPN's tapctl is not there ($tapctl)." }
    # What tapctl says goes to its error stream, which must not stop the script.
    $said = & { $ErrorActionPreference = 'Continue'; & $tapctl create --name $name --hwid 'root\tap0901' 2>&1 }
    if ($LASTEXITCODE) { throw "tapctl could not create the `"$name`" adapter (exit code $LASTEXITCODE): $said" }
    Write-Output "Added the `"$name`" adapter"
    if ("$said" -match 'reboot is required') { 'restart=True' }
}
if ($Workstation) {
    # A default gateway from a facility's DHCP must never win over this PC's own.
    Set-NetIPInterface -InterfaceAlias $name -AddressFamily IPv4 -InterfaceMetric 500
}
