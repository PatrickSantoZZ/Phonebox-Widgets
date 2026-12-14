# Adds the Spotify widget's shortcuts to PhoneBox's config.json, and optionally the widget itself.
#
#   .\install.ps1                                                 shortcuts only (default config: %APPDATA%\PhoneBox\config.json)
#   .\install.ps1 -Page home -ReplaceWidget spotify-library        ...and put the widget where that widget is now
#   .\install.ps1 -Page home -X 6 -Y 0 -W 6 -H 4                   ...or add it at a place of its own (12 x 6 grid)
#   .\install.ps1 -Page home -ReplaceWidget media -WithNowPlaying  ...as a Smart Stack: Spotify while it is open, else "Now playing"
#   .\install.ps1 -Config D:\PhoneBox\config.json                  a config somewhere else (agent started with --config)
#
# Needs PowerShell 7 (pwsh). A copy of the config is saved next to it first; PhoneBox picks the change up by itself.
param(
    [string]$Config = (Join-Path $env:APPDATA 'PhoneBox\config.json'),
    [string]$Bridge = (Join-Path $PSScriptRoot 'dist\SpotifyBridge.exe'),
    [string]$Page,
    [string]$ReplaceWidget,
    [int]$X = -1, [int]$Y = -1, [int]$W = 6, [int]$H = 4,
    [int]$Port = 8765,
    [switch]$WithNowPlaying
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Please run this with PowerShell 7 (pwsh).' }
if (-not (Test-Path $Config)) { throw "No PhoneBox config at $Config" }
if (-not (Test-Path $Bridge)) { throw "SpotifyBridge.exe not found at $Bridge (run build.ps1 or download it first)" }
$Bridge = (Resolve-Path $Bridge).Path

$backup = "$Config.backup-$(Get-Date -Format yyyyMMdd-HHmmss)"
Copy-Item $Config $backup
Write-Host "Backup: $backup"

$root = [System.Text.Json.Nodes.JsonNode]::Parse((Get-Content $Config -Raw))

# ---- shortcuts: ours replace any older spotify-* ones
$ours = [System.Text.Json.Nodes.JsonNode]::Parse((Get-Content (Join-Path $PSScriptRoot 'shortcuts.json') -Raw)).AsArray()
$list = $root['shortcuts']
if ($null -eq $list) { $list = [System.Text.Json.Nodes.JsonArray]::new(); $root['shortcuts'] = $list }
$ids = @($ours | ForEach-Object { $_['id'].GetValue[string]() })
for ($i = $list.Count - 1; $i -ge 0; $i--) { if ($ids -contains $list[$i]['id'].GetValue[string]()) { $list.RemoveAt($i) } }
foreach ($s in $ours) {
    $copy = $s.DeepClone()
    $copy['cmd'] = $Bridge
    $list.Add($copy)
}
Write-Host "Shortcuts added: $($ids -join ', ')"

# ---- the widget
if ($Page) {
    $target = $root['pages'].AsArray() | Where-Object { $_['id'].GetValue[string]() -eq $Page } | Select-Object -First 1
    if (-not $target) { throw "No page with id '$Page'" }
    $widgets = $target['widgets'].AsArray()
    $html = Get-Content (Join-Path $PSScriptRoot 'widget.html') -Raw
    $widget = [System.Text.Json.Nodes.JsonObject]::new()
    $widget['id'] = 'spotify-app'; $widget['type'] = 'html'
    $old = $null
    if ($ReplaceWidget) {
        $old = $widgets | Where-Object { $_['id'].GetValue[string]() -eq $ReplaceWidget } | Select-Object -First 1
        if (-not $old) { throw "No widget '$ReplaceWidget' on page '$Page'" }
        foreach ($k in 'x', 'y', 'w', 'h') { $widget[$k] = $old[$k].GetValue[int]() }
    } else {
        if ($X -lt 0 -or $Y -lt 0) { throw 'Give -ReplaceWidget, or -X and -Y (and -W, -H) for the widget' }
        $widget['x'] = $X; $widget['y'] = $Y; $widget['w'] = $W; $widget['h'] = $H
    }
    $options = [System.Text.Json.Nodes.JsonObject]::new()
    if ($WithNowPlaying) {
        # a Smart Stack: the Spotify card only while it asks (Spotify is open), PhoneBox's "Now playing" the rest of the
        # time, its slider on the playing app's own volume ("volume": true) instead of Windows' master volume; no
        # rotation and no dots, so it looks like one widget
        $widget['type'] = 'stack'
        $cards = [System.Text.Json.Nodes.JsonArray]::new()
        $spotify = [System.Text.Json.Nodes.JsonNode]::Parse('{"id":"spotify","type":"html","enabled":true,"attentionOnly":true,"options":{}}')
        $spotify['options']['html'] = $html
        $cards.Add($spotify)
        $cards.Add([System.Text.Json.Nodes.JsonNode]::Parse('{"id":"now-playing","type":"media","enabled":true,"options":{"volume":true}}'))
        $options['widgets'] = $cards
        $options['interval'] = 0
        $options['showDots'] = $false
    } else {
        $options['html'] = $html
    }
    $widget['options'] = $options
    for ($i = $widgets.Count - 1; $i -ge 0; $i--) {
        $id = $widgets[$i]['id'].GetValue[string]()
        if ($id -eq 'spotify-app' -or ($old -and $id -eq $ReplaceWidget)) { $widgets.RemoveAt($i) }
    }
    $widgets.Add($widget)
    Write-Host "Widget placed on page '$Page'"
}

$opts = [System.Text.Json.JsonSerializerOptions]::new()
$opts.WriteIndented = $true
$opts.Encoder = [System.Text.Encodings.Web.JavaScriptEncoder]::UnsafeRelaxedJsonEscaping
[System.IO.File]::WriteAllText($Config, $root.ToJsonString($opts), [System.Text.UTF8Encoding]::new($false))

# ---- key icons: PhoneBox shows a program's own icon on its shortcuts, so each key gets its symbol as an upload
Start-Sleep -Seconds 3   # PhoneBox reads the new shortcuts first
foreach ($icon in Get-ChildItem (Join-Path $PSScriptRoot 'icons') -Filter *.png) {
    try {
        Invoke-WebRequest -Method Post -Uri "http://127.0.0.1:$Port/api/settings/shortcut-icon?id=$($icon.BaseName)" `
            -InFile $icon.FullName -ContentType 'image/png' -UseBasicParsing | Out-Null
    } catch { Write-Warning "Icon for $($icon.BaseName) not uploaded (is PhoneBox running on port $Port?)"; break }
}
Write-Host 'Done. PhoneBox reads the change within a few seconds.' -ForegroundColor Green
