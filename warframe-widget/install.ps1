# Puts the Warframe widgets on a PhoneBox page (the grid is 12 x 6).
#
#   .\install.ps1 -Page warframe                       cycles on the left (4 wide), fissures on the right (8 wide)
#   .\install.ps1 -Page warframe-info -Only overview         the overview (Baro, sortie, archon hunt…) on a page of its own
#   .\install.ps1 -Page home -Only cycles -X 0 -Y 4 -W 6 -H 2
#   .\install.ps1 -Page warframe -Config D:\PhoneBox\config.json
#
# Needs PowerShell 7 (pwsh). A copy of the config is saved next to it first; PhoneBox picks the change up by itself.
# The page must exist (add it in PhoneBox's layout editor first).
param(
    [Parameter(Mandatory)][string]$Page,
    [string]$Config = (Join-Path $env:APPDATA 'PhoneBox\config.json'),
    [ValidateSet('both', 'fissures', 'cycles', 'overview', 'alerts')][string]$Only = 'both',
    [int]$X = -1, [int]$Y = 0, [int]$W = -1, [int]$H = 6,
    [string]$Feed = (Join-Path $PSScriptRoot 'dist\WarframeFeed.exe'),
    [int]$Port = 8765
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Please run this with PowerShell 7 (pwsh).' }
if (-not (Test-Path $Config)) { throw "No PhoneBox config at $Config" }

$backup = "$Config.backup-$(Get-Date -Format yyyyMMdd-HHmmss)"
Copy-Item $Config $backup
Write-Host "Backup: $backup"

$root = [System.Text.Json.Nodes.JsonNode]::Parse((Get-Content $Config -Raw))
$target = $root['pages'].AsArray() | Where-Object { $_['id'].GetValue[string]() -eq $Page } | Select-Object -First 1
if (-not $target) { throw "No page with id '$Page'" }
$widgets = $target['widgets'].AsArray()

function Add-Widget($id, $file, $x, $y, $w, $h) {
    for ($i = $widgets.Count - 1; $i -ge 0; $i--) { if ($widgets[$i]['id'].GetValue[string]() -eq $id) { $widgets.RemoveAt($i) } }
    $node = [System.Text.Json.Nodes.JsonObject]::new()
    $node['id'] = $id; $node['type'] = 'html'
    $node['x'] = $x; $node['y'] = $y; $node['w'] = $w; $node['h'] = $h
    $options = [System.Text.Json.Nodes.JsonObject]::new()
    $options['html'] = Get-Content (Join-Path $PSScriptRoot $file) -Raw
    $node['options'] = $options
    $widgets.Add($node)
    Write-Host "Widget '$id' placed on page '$Page' at $x,$y ($w x $h)"
}

switch ($Only) {
    'both' {
        Add-Widget 'warframe-cycles' 'cycles.html' 0 0 4 6
        Add-Widget 'warframe-fissures' 'fissures.html' 4 0 8 6
    }
    'cycles'   { Add-Widget 'warframe-cycles' 'cycles.html' ([Math]::Max(0, $X)) $Y ($(if ($W -gt 0) { $W } else { 4 })) $H }
    'fissures' { Add-Widget 'warframe-fissures' 'fissures.html' ([Math]::Max(0, $X)) $Y ($(if ($W -gt 0) { $W } else { 8 })) $H }
    'overview' { Add-Widget 'warframe-overview' 'overview.html' ([Math]::Max(0, $X)) $Y ($(if ($W -gt 0) { $W } else { 12 })) $H }
    'alerts' {
        Add-Widget 'warframe-alerts' 'alerts.html' ([Math]::Max(0, $X)) $Y ($(if ($W -gt 0) { $W } else { 12 })) $H
        # the alert form hands each change to WarframeFeed.exe as one number, through this shortcut
        if (-not (Test-Path $Feed)) { throw "WarframeFeed.exe not found at $Feed (run build.ps1 or download it first)" }
        $list = $root['shortcuts']
        if ($null -eq $list) { $list = [System.Text.Json.Nodes.JsonArray]::new(); $root['shortcuts'] = $list }
        for ($i = $list.Count - 1; $i -ge 0; $i--) { if ($list[$i]['id'].GetValue[string]() -eq 'warframe-alerts') { $list.RemoveAt($i) } }
        $list.Add([System.Text.Json.Nodes.JsonNode]::Parse((@{
            id = 'warframe-alerts'; label = 'Warframe alerts'; icon = '🔔'; cmd = (Resolve-Path $Feed).Path; args = 'rule {value}'
            value = @{ min = 0; max = 399999999; step = 1 }
        } | ConvertTo-Json -Depth 3)))
        Write-Host "Shortcut 'warframe-alerts' added"
        $script:uploadIcon = $true
    }
}

$opts = [System.Text.Json.JsonSerializerOptions]::new()
$opts.WriteIndented = $true
$opts.Encoder = [System.Text.Encodings.Web.JavaScriptEncoder]::UnsafeRelaxedJsonEscaping
[System.IO.File]::WriteAllText($Config, $root.ToJsonString($opts), [System.Text.UTF8Encoding]::new($false))

# PhoneBox shows a program's own icon on its shortcuts; the bell replaces it
if ($script:uploadIcon) {
    Start-Sleep -Seconds 3   # PhoneBox reads the new shortcut first
    try {
        Invoke-WebRequest -Method Post -Uri "http://127.0.0.1:$Port/api/settings/shortcut-icon?id=warframe-alerts" `
            -InFile (Join-Path $PSScriptRoot 'icons\warframe-alerts.png') -ContentType 'image/png' -UseBasicParsing | Out-Null
    } catch { Write-Warning "Icon not uploaded (is PhoneBox running on port $Port?)" }
}
Write-Host 'Done. PhoneBox reads the change within a few seconds.' -ForegroundColor Green
