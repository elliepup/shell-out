<#
.SYNOPSIS
    Really installs, updates, and removes both installers, and checks what happened.
    Only for a throwaway PC, such as the ones GitHub builds on, because it replaces and removes the real service.
#>
param([Parameter(Mandatory)][string]$Old, [Parameter(Mandatory)][string]$New, [Parameter(Mandatory)][string]$Version)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This changes the PC it runs on, so it only runs on GitHub.' }

$service = 'ShellOutServer'
$data = "$env:ProgramData\ShellOut"

function Invoke-Installer([string]$Action, [string]$Path, [string[]]$Options) {
    $log = Join-Path $env:RUNNER_TEMP 'install.log'
    $process = Start-Process msiexec.exe -Wait -PassThru -ArgumentList (@($Action, "`"$Path`"", '/qn', '/norestart', '/l*v', "`"$log`"") + $Options)
    if ($process.ExitCode -ne 0) {
        Get-Content $log | Select-String 'WixQuietExec|Return value 3|error' | Select-Object -Last 40 | Out-Host
        throw "msiexec $Action $(Split-Path $Path -Leaf) ended with $($process.ExitCode)."
    }
}

function Assert([string]$What, [bool]$IsTrue) {
    if (-not $IsTrue) { throw "Failed: $What" }
    Write-Host "OK: $What"
}

function Get-Account { (Get-CimInstance Win32_Service -Filter "Name='$service'").StartName }

$oldServer, $newServer = $Old, $New | ForEach-Object { (Get-Item "$_\ShellOut-Server-*.msi").FullName }
$oldApp, $newApp = $Old, $New | ForEach-Object { (Get-Item "$_\ShellOut-App-*.msi").FullName }

Invoke-Installer /i $oldServer @("ALLOW=`"$env:USERDOMAIN\$env:USERNAME`"")
Assert 'the server runs after installing' ((Get-Service $service).Status -eq 'Running')
Assert 'the account is allowed' ((Get-Content "$data\server.json" -Raw).Contains([Security.Principal.WindowsIdentity]::GetCurrent().User.Value))
Assert 'ordinary users cannot open its data' (-not ((Get-Acl $data).Access.IdentityReference.Value -match 'Users$'))

& sc.exe config $service obj= 'NT AUTHORITY\NetworkService' | Out-Null
Assert 'the account was changed for the test' ($LASTEXITCODE -eq 0)
Invoke-Installer /i $newServer
Assert 'the server runs after updating' ((Get-Service $service).Status -eq 'Running')
Assert 'updating keeps the account' ((Get-Account) -like '*NetworkService')
Assert 'updating keeps who is allowed' ((Get-Content "$data\server.json" -Raw).Contains([Security.Principal.WindowsIdentity]::GetCurrent().User.Value))
$file = (Get-Item "$env:ProgramFiles\Shell Out Server\ShellOut.Server.exe").VersionInfo
Assert "the program is $Version" ($file.ProductVersion -like "$Version*")
Assert 'only one version is listed' (@(Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' | Where-Object DisplayName -eq 'Shell Out Server').Count -eq 1)

Invoke-Installer /i $oldApp
Invoke-Installer /i $newApp
Assert 'the app is installed' (Test-Path "$env:ProgramFiles\Shell Out\shell-out.exe")
Assert 'the app is in the Start menu' (Test-Path "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Shell Out.lnk")
$app = Start-Process "$env:ProgramFiles\Shell Out\shell-out.exe" -PassThru
Start-Sleep 8
Assert 'the app opens' (-not $app.HasExited)
Stop-Process -Id $app.Id

Invoke-Installer /x $newApp
Invoke-Installer /x $newServer
Assert 'removing takes the service away' (-not (Get-Service $service -ErrorAction SilentlyContinue))
Assert 'removing takes the program away' (-not (Test-Path "$env:ProgramFiles\Shell Out Server\ShellOut.Server.exe"))
Assert 'removing keeps the data' (Test-Path "$data\shellout.db")
