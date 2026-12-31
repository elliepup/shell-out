<#
.SYNOPSIS
    Builds the installers for the app and the server into the artifacts folder.
.PARAMETER Version
    Such as 1.2.3 or 1.2.3-beta.1. Windows Installer only sees the numbers.
.PARAMETER SkipPublish
    Packs the files from the last run again, which is quicker when only the version matters.
#>
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')][string]$Version,
    [string]$Output = (Join-Path $PSScriptRoot '..\artifacts'),
    [switch]$SkipPublish
)
#Requires -Version 7
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$work = Join-Path $Output 'files'

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed." }
}

$installers = 'App', 'Server'
if (-not $SkipPublish) {
    if (Test-Path $work) { Remove-Item $work -Recurse -Force }
    # The control panel goes in the server's folder, where they share .NET's files.
    foreach ($item in ('shell-out', 'App'), ('ShellOut.Manager', 'Server'), ('ShellOut.Server', 'Server')) {
        Invoke-DotNet publish (Join-Path $root $item[0]) -c Release -r win-x64 --self-contained '-p:DebugType=none' "-p:Version=$Version" -o (Join-Path $work $item[1])
    }
}

Remove-Item (Join-Path $Output "ShellOut-*-$Version.msi") -ErrorAction Ignore

# The installers show the license, but only as RTF.
$license = Join-Path $work 'License.rtf'
$text = (Get-Content (Join-Path $root 'LICENSE.txt') -Raw) -replace '([\\{}])', '\$1' -replace '\r?\n\r?\n', '\par\par ' -replace '\r?\n', ' '
Set-Content $license "{\rtf1\ansi{\fonttbl{\f0 Segoe UI;}}\f0\fs18 $text}" -Encoding ascii

# Packing is slow, so do both at once.
$numbers = $Version -replace '-.*'
$installers | ForEach-Object -ThrottleLimit 2 -Parallel {
    # Anything dotnet writes as an error would count as a failure, even a notice, so go by its exit code.
    $ErrorActionPreference = 'Continue'
    $folder = Join-Path $using:PSScriptRoot $_
    $log = & dotnet build (Join-Path $folder "ShellOut.$_.wixproj") -c Release --no-incremental --disable-build-servers "-p:ProductVersion=$using:numbers" `
        "-p:ProductFiles=$(Join-Path $using:work $_)" "-p:LicenseRtf=$using:license" 2>&1
    $log | Write-Host
    if ($LASTEXITCODE -ne 0) { throw "Couldn't build the $_ installer." }
    Copy-Item -ErrorAction Stop (Join-Path $folder "bin\Release\ShellOut-$_.msi") (Join-Path $using:Output "ShellOut-$_-$using:Version.msi") -Force
}
foreach ($name in $installers) {
    if (-not (Test-Path (Join-Path $Output "ShellOut-$name-$Version.msi"))) { throw "The $name installer is missing." }
}
