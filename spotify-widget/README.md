# Spotify (desktop app) for PhoneBox

A [PhoneBox](https://github.com/ersinkoc/phonebox) widget for the **Spotify desktop app on Windows**: cover, title and
artist, previous / play-pause / next, repeat and shuffle, the song's progress and **Spotify's own volume slider**.
The Windows volume stays as it is.

```
┌──────────────────────────────────────────┐
│ ┌──────┐  Song title                     │
│ │cover │  Artist                         │
│ └──────┘                                 │
│      ⏮     ⏯     ⏭     🔁     🔀         │
│  1:39 ━━━━━━━━━━━━━━━━──────────── 3:12  │
│  🔊 ━━━━━━━━━━━━━━━━━━━──────────  60 %  │
└──────────────────────────────────────────┘
```

**No Spotify account connection, no developer app, no Premium.** It works with Spotify Free and with modified
Spotify installs.

## How it works

`SpotifyBridge.exe` is a small background program (27 KB) on the computer that runs PhoneBox:

- It reads the Spotify app's player bar through **Windows' accessibility interface** (the one screen readers use):
  shuffle, repeat, the volume and the heart. It clicks those controls and moves the volume slider the same way.
- Title, artist, cover, play state and position come from **Windows' media session** (what the media keys and the
  volume flyout use). Play / pause, next and previous go there too.
- Once a second it sends the state to PhoneBox's push API on `127.0.0.1` (only when something changed, or every 20 s).
  The widget on the phone counts the position on by itself.
- The widget's buttons run PhoneBox shortcuts, and each shortcut hands its command to the running bridge.

The controls are found by their place in Spotify's player bar, not by their names, so the Spotify language doesn't
matter.

## Limits

- **Don't minimize Spotify.** A minimized Spotify still reports its state, but ignores clicks: **volume, shuffle,
  repeat and mute** then do nothing (the widget says so and greys them out). Leave the window open; it may lie behind
  other windows or sit on another screen. Play / pause, next and previous always work.
- The volume moves in **steps of 10 %, about half a second each**: Spotify ignores a value set directly and mouse
  clicks follow the real mouse pointer, so the bridge uses arrow keys sent to Spotify's window (without bringing it to
  the front). Spotify drops some of those keys while its window isn't active; the bridge checks every step and repeats
  it until the volume is where you put the slider.
- Windows only, with PhoneBox's agent on the same computer.

## Install

You need Windows 10 or 11 (.NET Framework 4.8 is part of it) and PowerShell 7 (`pwsh`) for the install script.

1. Download `SpotifyBridge.exe` from the [releases](https://github.com/PatrickSantoZZ/Phonebox-Widgets/releases) (or
   build it, see below) and put this folder somewhere only you can change, for example
   `%LOCALAPPDATA%\PhoneBoxWidgets\spotify-widget`. PhoneBox starts the program from its shortcuts, so it should not lie
   where other accounts could replace it. **The program is not code-signed**, so Windows SmartScreen may ask before the
   first start; each release lists the file's SHA-256, which you can compare with `Get-FileHash .\dist\SpotifyBridge.exe`.
2. Add the shortcuts, and if you like the widget too:
   ```powershell
   pwsh .\install.ps1                                            # shortcuts only
   pwsh .\install.ps1 -Page home -X 6 -Y 0 -W 6 -H 4              # ...and the widget at a free place on the page "home"
   pwsh .\install.ps1 -Page home -ReplaceWidget media             # ...or in place of an existing widget
   pwsh .\install.ps1 -Page home -ReplaceWidget media -WithNowPlaying
   ```
   `-WithNowPlaying` puts a Smart Stack there instead: this widget while Spotify is open, PhoneBox's own **Now playing**
   the rest of the time (with its slider on the playing app's own volume, not Windows' master volume). The widget asks
   the stack for attention while Spotify runs, so the switch happens by itself.
   The script saves a copy of `config.json` first (see [what it changes](#what-the-installer-changes)). PhoneBox picks
   the change up by itself. Use `-Config <path>` when your agent runs with `--config`.
3. Start `SpotifyBridge.exe` (it runs in the background, without a window). To start it with Windows, put a link to
   it into `shell:startup`. A tap on the widget starts it too, but the widget shows nothing before it runs.

**By hand instead of the script:** add the seven entries of [`shortcuts.json`](shortcuts.json) to `"shortcuts"` in
PhoneBox's `config.json`, with `cmd` set to where `SpotifyBridge.exe` is, then add a **Custom HTML** widget in the
layout editor and paste [`widget.html`](widget.html) into it.

## What the installer changes

`install.ps1` edits PhoneBox's `config.json` directly and changes nothing else on the computer:

- **A copy of `config.json`** next to it, named `config.json.backup-<date>-<time>`, one per run. **It can hold your
  PhoneBox keys and tokens** (integration keys, the Wi-Fi key), so delete it once you no longer need it.
- **Seven shortcuts** under `"shortcuts"`: `spotify-playpause`, `spotify-next`, `spotify-prev`, `spotify-shuffle`,
  `spotify-repeat`, `spotify-mute` and `spotify-volume` (0–100 in steps of 10), each running `SpotifyBridge.exe` with
  its command. Shortcuts with these ids are replaced, others are left alone.
- **Seven key icons**, uploaded to PhoneBox (`POST /api/settings/shortcut-icon` on `127.0.0.1`) for those shortcuts.
- **Only with `-Page`:** one widget with the id `spotify-app` on that page: a Custom HTML widget holding
  [`widget.html`](widget.html), or with `-WithNowPlaying` a Smart Stack holding it and a **Now playing** widget (with
  its volume slider on, no rotation, no dots). With `-ReplaceWidget` the widget it replaces is removed from the page.

The installer adds no startup link and starts nothing. `SpotifyBridge.exe` itself writes no files and changes no
settings: it only pushes the player's state to PhoneBox (a pushed value that expires after a minute) and takes the
shortcuts' commands.

## Remove it

1. Stop the bridge: `SpotifyBridge.exe stop`.
2. If you put a link to it into `shell:startup`, delete that link.
3. In PhoneBox, **Settings › Shortcuts**: delete the seven `spotify-*` shortcuts. PhoneBox deletes their uploaded
   icons by itself.
4. In **Settings › Pages**: remove the Spotify widget (or the Smart Stack) from its page, and put back a widget there if
   it replaced one, for example **Now playing**.
5. Delete the `config.json.backup-*` copies the installer left next to `config.json`, and this folder.

## Settings

- Colour: uncomment the `--accent` line at the top of the widget's script.
- `SpotifyBridge.exe --port 8766` when PhoneBox's local port isn't 8765, `--key <name>` for another push key (then
  also change `KEY` in the widget).

## Commands

The shortcuts run these; you can use them from scripts or keyboard tools too:

| Command | |
|---|---|
| `SpotifyBridge.exe` | run in the background (once; a second start does nothing) |
| `SpotifyBridge.exe play-pause` / `next` / `prev` | playback |
| `SpotifyBridge.exe shuffle` / `repeat` / `like` / `mute` | Spotify's buttons |
| `SpotifyBridge.exe volume 40` / `volume-up` / `volume-down` | Spotify's volume |
| `SpotifyBridge.exe stop` | end the background program |
| `SpotifyBridge.exe diag > diag.txt` | what the bridge sees, for troubleshooting |

## Privacy

Nothing leaves the computer except to PhoneBox on `127.0.0.1`. The cover travels as a small picture inside the
pushed value, so the phone needs no internet for it. Commands reach the bridge through a named pipe only your Windows
account may open.

## Build it yourself

With any .NET SDK (8 or later) installed:

```powershell
pwsh .\build.ps1      # -> dist\SpotifyBridge.exe
```

The NuGet packages go to a temporary folder that is deleted afterwards.
