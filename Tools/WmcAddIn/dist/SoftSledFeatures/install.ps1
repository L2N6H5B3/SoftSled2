# Installs (or with -Uninstall removes) the SoftSled Features add-in for Media Center.
# SoftSled Host Setup runs this same script.
# Run ON THE WMC HOST from an elevated prompt. PowerShell 2.0 compatible (Win7).
#
#   install.cmd             build against this host's Media Center, GAC-install,
#                           register in Extras (all users, incl. extender users)
#   uninstall.cmd           unregister, remove from GAC, delete files
param([switch]$Uninstall)

$ErrorActionPreference = 'Stop'
# PowerShell 2.0 can exit 0 after an error, so report it and set the code here.
trap { Write-Host "ERROR: $_"; exit 1 }
$here    = Split-Path -Parent $MyInvocation.MyCommand.Path
$dest    = Join-Path $env:ProgramFiles 'SoftSled\WmcAddIn'
$dll     = Join-Path $dest 'SoftSled.WmcAddIn.dll'
$png     = Join-Path $dest 'SoftSledApps.png'
$xmlPath = Join-Path $dest 'SoftSledApps.xml'
$regApp  = Join-Path $env:WINDIR 'ehome\RegisterMCEApp.exe'

$appId   = '{ab2004fc-5530-4132-92ad-814c44917263}'
$entryId = '{882d0e51-c247-4e90-bf83-616460bae16d}'   # Extras tile -> All apps page
$syncId  = '{4f6b2c8e-1d3a-4e5f-8b7a-9c0d1e2f3a4b}'   # background: per-user Start-menu tiles
# The "Extender Apps" Start-menu strip. Win7 lists strips only from HKLM, so
# the (empty) strip is registered here for all users; each extender's tiles
# are written per user by the add-in (SyncAddIn.cs). Keep these in sync.
$stripId    = '{d6a1f6b2-5c1e-4a0f-9a59-3f1c2b7e8d41}'
$appTitle   = 'SoftSled Features'
$stripTitle = 'Extender Apps'
$stripCat   = 'Custom Start Menu\SoftSledApps'
$mcKey      = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Media Center'

$principal = New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this from an elevated (Run as administrator) prompt.'
}
if (-not (Test-Path $regApp)) { throw "$regApp not found - is Windows Media Center installed?" }

[void][Reflection.Assembly]::LoadWithPartialName('System.EnterpriseServices')
$publish = New-Object System.EnterpriseServices.Internal.Publish

function Test-InGac {
    (Test-Path (Join-Path $env:WINDIR 'assembly\GAC_MSIL\SoftSled.WmcAddIn')) -or
    (Test-Path (Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\SoftSled.WmcAddIn'))
}

if ($Uninstall) {
    foreach ($k in "$mcKey\Start Menu\Applications\$stripId", "$mcKey\Extensibility\Applications\$stripId") {
        if (Test-Path $k) { Remove-Item $k -Recurse -Force }
    }
    if (Test-Path $xmlPath) {
        Write-Host 'Unregistering from Media Center...'
        & $regApp /allusers /u $xmlPath | Out-Host
    }
    if (Test-Path $dll) {
        Write-Host 'Removing from the GAC...'
        $publish.GacRemove($dll)
    }
    if (Test-Path $dest) { Remove-Item $dest -Recurse -Force }
    Write-Warning ('Each extender''s Extender Apps tiles are stored for that extender''s own user and are NOT removed here ' +
                   '(the strip itself is gone, so they stay hidden). To clear them fully: before uninstalling, remove all ' +
                   'apps in SoftSled (Settings > Apps) and connect each extender once.')
    if (Test-InGac) { Write-Warning 'SoftSled.WmcAddIn is still in the GAC (remove it manually from C:\Windows\assembly).' }
    Write-Host 'SoftSled Features removed.'
    return
}

Write-Host 'Building against this PC''s Media Center...'
& cmd.exe /c "`"$here\build.cmd`""
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

if (Test-Path $dll) { $publish.GacRemove($dll) }   # so the GAC can't keep an older build of the same version
New-Item -ItemType Directory -Force -Path $dest | Out-Null
Copy-Item (Join-Path $here 'SoftSled.WmcAddIn.dll') $dll -Force
Copy-Item (Join-Path $here 'SoftSledApps.png') $png -Force

Write-Host 'Installing into the GAC...'
$publish.GacInstall($dll)   # silent on failure, so verify:
if (-not (Test-InGac)) { throw 'GAC install failed (see the Application event log, source "COM+ SOAP Services").' }

$name  = [Reflection.AssemblyName]::GetAssemblyName($dll).FullName
$addin = [Security.SecurityElement]::Escape("SoftSled.WmcAddIn.AppsAddIn, $name")
$sync  = [Security.SecurityElement]::Escape("SoftSled.WmcAddIn.SyncAddIn, $name")
$image = [Security.SecurityElement]::Escape($png)
$xml = @"
<application title="$appTitle" id="$appId">
  <entrypoint id="$entryId"
              addin="$addin"
              title="$stripTitle"
              description="Start applications on this SoftSled extender"
              imageUrl="$image"
              context="allapps">
    <category category="More Programs"/>
  </entrypoint>
  <entrypoint id="$syncId"
              addin="$sync"
              title="Extender Apps sync"
              description="Keeps the Extender Apps Start menu row up to date">
    <category category="Background"/>
  </entrypoint>
</application>
"@
[IO.File]::WriteAllText($xmlPath, $xml)

Write-Host 'Registering with Media Center (all users)...'
& $regApp /allusers $xmlPath | Out-Host
if ($LASTEXITCODE -ne 0) { throw "RegisterMCEApp failed (exit $LASTEXITCODE)." }

Write-Host 'Registering the Extender Apps Start menu strip (all users)...'
# Same values/types RegisterMCEApp writes; TimeStamp = seconds since 2000-01-01 UTC.
$ts = [int]((Get-Date).ToUniversalTime() - (New-Object DateTime 2000, 1, 1, 0, 0, 0, ([DateTimeKind]::Utc))).TotalSeconds
$sm = "$mcKey\Start Menu\Applications\$stripId"
if (-not (Test-Path $sm)) { New-Item -Path $sm -Force | Out-Null }
New-ItemProperty -Path $sm -Name Title       -Value $stripTitle -PropertyType String -Force | Out-Null
New-ItemProperty -Path $sm -Name Category    -Value $stripCat   -PropertyType String -Force | Out-Null
New-ItemProperty -Path $sm -Name OnStartMenu -Value 'True'      -PropertyType String -Force | Out-Null
New-ItemProperty -Path $sm -Name TimeStamp   -Value $ts         -PropertyType DWord  -Force | Out-Null
$ea = "$mcKey\Extensibility\Applications\$stripId"
if (-not (Test-Path $ea)) { New-Item -Path $ea -Force | Out-Null }
New-ItemProperty -Path $ea -Name Title       -Value $stripTitle -PropertyType String -Force | Out-Null
New-ItemProperty -Path $ea -Name CompanyName -Value 'SoftSled'  -PropertyType String -Force | Out-Null

Write-Host ''
Write-Host "Installed: $name"
Write-Host 'Reconnect the SoftSled extender: its Extender Apps row is filled in the background'
Write-Host 'and appears on the Start menu from the following connect. Everything is also under Extras.'
Write-Host 'Add-in log (per extender user): %LOCALAPPDATA%\SoftSled\addin.log'
