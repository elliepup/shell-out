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

$program = "$env:ProgramFiles\Shell Out Server"
$server = "$program\ShellOut.Server.exe"
Assert 'the control panel is in the Start menu' (Test-Path "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Shell Out Server.lnk")
Assert 'the icon starts at sign-in' (Test-Path "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\StartUp\Shell Out Server.lnk")

$password = "T3st!$([guid]::NewGuid())"
New-LocalUser shellout-test -Password (ConvertTo-SecureString $password -AsPlainText -Force) | Out-Null
'wrong' | & $server account '.\shellout-test' 2>&1 | Out-Host
Assert 'a wrong password is refused' ($LASTEXITCODE -eq 1 -and (Get-Account) -eq 'LocalSystem' -and (Get-Service $service).Status -eq 'Running')
$password | & $server account '.\shellout-test' | Out-Host
Assert 'the server runs as another account' ($LASTEXITCODE -eq 0 -and (Get-Account) -like '*\shellout-test' -and (Get-Service $service).Status -eq 'Running')

# Who can connect to the server, as Windows writes it.
function Get-PipeAccess([string]$Name = 'ShellOut') {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $Name, 'InOut')
    try {
        $pipe.Connect(20000)
        [IO.Pipes.PipesAclExtensions]::GetAccessControl($pipe).GetSecurityDescriptorSddlForm('Access')
    }
    finally { $pipe.Dispose() }
}
function Test-Remote { -not (Get-PipeAccess).Contains('(D;') }
$before = Test-Remote
& $server remote on --require-signing | Out-Host
Assert 'other PCs can connect right away' ($LASTEXITCODE -eq 0 -and -not $before -and (Test-Remote))
& $server allow 'BUILTIN\Backup Operators' Operator | Out-Host
Assert 'an account is allowed right away' ($LASTEXITCODE -eq 0 -and (Get-PipeAccess).Contains(';BO)'))
& $server remote off | Out-Host
Assert 'other PCs are refused again' ($LASTEXITCODE -eq 0 -and -not (Test-Remote))
& $server restart | Out-Host
Assert 'the server restarts' ($LASTEXITCODE -eq 0 -and (Get-Service $service).Status -eq 'Running')

$icon = Start-Process "$program\ShellOut.Manager.exe" --tray -PassThru
$panel = Start-Process "$program\ShellOut.Manager.exe" -PassThru
Start-Sleep 8
Assert 'the icon runs' (-not $icon.HasExited)
Assert 'the control panel opens' (-not $panel.HasExited -and $panel.MainWindowTitle -eq 'Shell Out Server')

Invoke-Installer /i $newServer
Assert 'updating closes the icon and the control panel' ($icon.HasExited -and $panel.HasExited)
Assert 'the server runs after updating' ((Get-Service $service).Status -eq 'Running')
Assert 'updating keeps the account' ((Get-Account) -like '*\shellout-test')
Assert 'updating keeps who is allowed' ((Get-Content "$data\server.json" -Raw).Contains([Security.Principal.WindowsIdentity]::GetCurrent().User.Value))
$file = (Get-Item $server).VersionInfo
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
Assert 'removing takes the program away' (-not (Test-Path $program))
Assert 'removing takes the shortcuts away' (-not (Get-ChildItem "$env:ProgramData\Microsoft\Windows\Start Menu\Programs" -Recurse -Filter 'Shell Out*'))
Assert 'removing keeps the data' (Test-Path "$data\shellout.db")
