<#
    Installs both of EasyVPN's installers silently, as an update or a deployment does, and waits for
    their services to have OpenVPN in order. For the Tests workflow, on a machine to be thrown away.
#>
param([string]$Artifacts)
$ErrorActionPreference = 'Stop'

function Install-Msi([string]$name) {
    $msi = (Get-ChildItem $Artifacts -Filter "EasyVPN-$name-*-x64.msi").FullName
    $code = (Start-Process msiexec.exe -ArgumentList '/i', "`"$msi`"", '/qn', '/norestart' -Wait -PassThru).ExitCode
    if ($code) { throw "The $name installer ended with $code." }
    "Installed $name"
}

# Asks until the answer is the one wanted, for five minutes: a download and an installation.
function Wait-Answer([string]$what, [scriptblock]$ask, [string]$wanted) {
    $until = (Get-Date).AddMinutes(5)
    $last = $null
    while ((Get-Date) -lt $until) {
        $answer = try { & $ask } catch { "no answer: $($_.Exception.Message)" }
        if ("$answer" -ne $last) { $last = "$answer"; "  $(Get-Date -Format HH:mm:ss) ${what}: $last" }
        if ($last.StartsWith($wanted)) { return }
        Start-Sleep -Seconds 2
    }
    throw "$what is '$last' after five minutes, not '$wanted'."
}

function Assert-True([bool]$value, [string]$message) { if (-not $value) { throw $message } }

Assert-True (-not (Test-Path "$env:ProgramFiles\OpenVPN\bin\openvpn.exe")) 'OpenVPN is on this machine already.'

Install-Msi Client
Wait-Answer 'Agent' { $s = (Invoke-RestMethod http://127.0.0.1:8429/api/status -TimeoutSec 10).openVpn; "$($s.state) $($s.message)" } 'Ready'
(Invoke-RestMethod http://127.0.0.1:8429/api/status).log | ForEach-Object { "    $($_.text)" }
$adapter = Get-NetAdapter -Name 'EasyVPN L2'
Assert-True ($adapter.Status -eq 'Disconnected') "The adapter's status is '$($adapter.Status)'."
Assert-True ((Get-NetIPInterface -InterfaceAlias 'EasyVPN L2' -AddressFamily IPv4).InterfaceMetric -eq 500) 'The adapter has another metric.'

Install-Msi Gateway
Wait-Answer 'Gateway' {
    $c = (Invoke-RestMethod http://127.0.0.1:8428/local/checks -TimeoutSec 10).results | Where-Object subject -eq 'OpenVPN'
    "$($c.level) $($c.text)"
} 'Ok'

Get-NetAdapter | Format-Table Name, InterfaceDescription, DriverVersion, Status -AutoSize | Out-String -Width 200
