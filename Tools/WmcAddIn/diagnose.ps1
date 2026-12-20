# Extender Apps (SoftSled) diagnostics. Run ON THE WMC HOST, elevated, WHILE the SoftSled
# extender is connected (so the extender user's registry hive is loaded).
# Writes softsled-apps-diag.txt next to this script. PowerShell 2.0 compatible.
#
# Collects: add-in log + last strip XML of every Mcx user, and every Media
# Center Extensibility registry entry (all-users AND each loaded user) that
# mentions SoftSled or the strip's ids, plus the Start Menu key.

$out = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'softsled-apps-diag.txt'
$lines = New-Object System.Collections.ArrayList
function Add($s) { [void]$lines.Add([string]$s) }

$stripApp = 'd6a1f6b2-5c1e-4a0f-9a59-3f1c2b7e8d41'
$mainApp  = 'ab2004fc-5530-4132-92ad-814c44917263'
$pattern  = "SoftSled|$stripApp|$mainApp|Custom Start Menu"

Add ("Extender Apps (SoftSled) diagnostics  " + (Get-Date))
Add ("OS: " + [Environment]::OSVersion.VersionString)
Add ""

Add "===== Sessions"
try { (& query.exe session 2>&1) | ForEach-Object { Add $_ } } catch { Add "query session failed: $_" }
Add ""

Add "===== Per-user files (C:\Users\*\AppData\Local\SoftSled)"
foreach ($dir in Get-ChildItem (Join-Path $env:SystemDrive 'Users') -ErrorAction SilentlyContinue) {
    $root = Join-Path $dir.FullName 'AppData\Local\SoftSled'
    if (-not (Test-Path $root)) { continue }
    Add "--- $root"
    foreach ($f in 'addin.log', 'strip.state', 'strip.xml') {
        $p = Join-Path $root $f
        if (Test-Path $p) { Add "[$f]"; Get-Content $p | Select-Object -Last 80 | ForEach-Object { Add "  $_" } }
        else { Add "[$f] (missing)" }
    }
    $tiles = Join-Path $root 'Tiles'
    if (Test-Path $tiles) { Add "[Tiles]"; Get-ChildItem $tiles | ForEach-Object { Add ("  {0}  {1} B" -f $_.Name, $_.Length) } }
}
Add ""

function Dump-Key($path, $depth) {
    if ($depth -gt 6) { return }
    $k = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
    if (-not $k) { return }
    $vals = @()
    foreach ($n in $k.GetValueNames()) { $vals += ("    {0} = {1}  [{2}]" -f $(if ($n) { $n } else { '(default)' }), $k.GetValue($n), $k.GetValueKind($n)) }
    Add ("  [" + ($path -replace '^Microsoft.PowerShell.Core\\Registry::', '') + "]")
    $vals | ForEach-Object { Add $_ }
    foreach ($c in Get-ChildItem -LiteralPath $path -ErrorAction SilentlyContinue) { Dump-Key $c.PSPath ($depth + 1) }
}

function Scan-Root($label, $base) {
    Add "===== $label"
    $ext = "$base\SOFTWARE\Microsoft\Windows\CurrentVersion\Media Center\Extensibility"
    if (-not (Test-Path -LiteralPath $ext)) { Add "  (no Extensibility key)"; Add ""; return }
    # Any key under Extensibility whose path or values mention us, dumped with its subtree.
    $hits = @()
    foreach ($k in Get-ChildItem -LiteralPath $ext -Recurse -ErrorAction SilentlyContinue) {
        $text = $k.Name
        foreach ($n in $k.GetValueNames()) { $text += " " + $n + "=" + $k.GetValue($n) }
        if ($text -match $pattern) { $hits += $k.PSPath }
    }
    # Keep only top-most hits (their subtrees get dumped anyway).
    $top = @($hits | Where-Object { $h = $_; -not ($hits | Where-Object { $_ -ne $h -and $h.StartsWith($_ + '\') }) })
    if ($top.Count -eq 0) { Add "  (nothing mentioning SoftSled)" }
    foreach ($h in $top) { Dump-Key $h 0 }
    $sm = "$base\SOFTWARE\Microsoft\Windows\CurrentVersion\Media Center\Start Menu"
    if (Test-Path -LiteralPath $sm) { Add "  --- Start Menu key"; Dump-Key $sm 0 }
    Add ""
}

Scan-Root 'HKLM (all users)' 'Registry::HKEY_LOCAL_MACHINE'
foreach ($u in Get-ChildItem 'Registry::HKEY_USERS' -ErrorAction SilentlyContinue) {
    if ($u.PSChildName -notmatch '^S-1-5-21-[\d-]+$') { continue }   # real user hives only
    $name = $u.PSChildName
    try { $name = (New-Object Security.Principal.SecurityIdentifier($u.PSChildName)).Translate([Security.Principal.NTAccount]).Value } catch { }
    Scan-Root "HKU $name ($($u.PSChildName))" $u.PSPath
}

$lines | Set-Content -Path $out -Encoding UTF8
Write-Host "Wrote $out"
