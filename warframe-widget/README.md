# Warframe for PhoneBox

Four [PhoneBox](https://github.com/ersinkoc/phonebox) widgets with Warframe's live world state:

| Widget | Shows |
|---|---|
| **Void fissures** (`fissures.html`) | Every active fissure: relic tier, mission, node, faction and a live countdown. Tabs for All / Normal / Steel Path / Void Storm / Omnia. |
| **Cycles** (`cycles.html`) | Plains of Eidolon, Earth, Orb Vallis, Cambion Drift, Zariman and Duviri: the state now, the countdown and what comes next. Below them the daily (00:00 UTC) and weekly (Monday 00:00 UTC) reset. |
| **Overview** (`overview.html`) | Baro Ki'Teer (arrival, or his offers while he is there), Prime Resurgence (its Warframes, weapons and sentinels), Teshin's Steel Path reward, the arbitration now and next, events, the sortie, the archon hunt, the Circuit, and alerts / invasions with the rewards you care about. |
| **Fissure alerts** (`alerts.html`) | Rules picked on the phone (relic, mission, location, mode); a new fissure that fits one brings a notification. Next to them the fissures that match right now. |

```
┌─ CYCLES ──────────┬─ VOID FISSURES ─────── [All 32|Normal 9|Steel Path 11|Void Storm 12] ─┐
│ ☀ Plains   19m 05s │ Lith  Skirmish 🚀       Ogal Cluster · Earth — Grineer        26m 08s │
│ ☀ Earth    3h 36m  │ Lith  Mobile Defense SP Aphrodite · Venus — Corpus          26m 10s │
│ ❄ Vallis   16m 13s │ Meso  Spy               Shklovsky · Phobos — Corpus          10m 14s │
│ ...                │ ...                                                                  │
└────────────────────┴──────────────────────────────────────────────────────────────────────┘
```

The fissures and void storms come from the game's own world state (`api.warframe.com/cdn/worldState.php`, the file the
game itself reads), with the names of nodes, missions and relic tiers from
[WFCD's lists](https://github.com/WFCD/warframe-worldstate-data) (`solNodes`, `missionTypes`, `fissureModifiers`, fetched
once a day). The cycles, Baro, the sortie and the rest come from [api.warframestat.us](https://docs.warframestat.us), the
arbitration schedule from [browse.wf](https://browse.wf/arbys.txt) (once a day). None of them needs a key or an account.
`WarframeFeed.exe` fetches it on the computer every 3 minutes, sooner when a fissure or cycle ends or a new fissure
starts, and pushes it to PhoneBox, so **the phone needs no internet**. The widgets count the timers down by themselves
every second.

## Install

You need Windows 10 or 11 (.NET Framework 4.8 is part of it) and PowerShell 7 (`pwsh`) for the install script.

1. Download `WarframeFeed.exe` from the [releases](https://github.com/PatrickSantoZZ/Phonebox-Widgets/releases) (or
   build it, see below), put this folder somewhere only you can change, for example
   `%LOCALAPPDATA%\PhoneBoxWidgets\warframe-widget`, and start it. It runs in the background, without a window; to start
   it with Windows, put a link to it into `shell:startup`. **The program is not code-signed**, so Windows SmartScreen may
   ask before the first start; each release lists the file's SHA-256, which you can compare with
   `Get-FileHash .\dist\WarframeFeed.exe`.
2. Add a page in PhoneBox's layout editor (for example with the id `warframe`), then:
   ```powershell
   pwsh .\install.ps1 -Page warframe                          # cycles (4 wide) and fissures (8 wide) side by side
   pwsh .\install.ps1 -Page warframe-info -Only overview      # the overview on a page of its own (12 x 6)
   pwsh .\install.ps1 -Page home -Only cycles -X 0 -Y 4 -W 6 -H 2
   ```
   The script saves a copy of `config.json` first (see [what it changes](#what-the-installer-changes)) and PhoneBox
   picks the change up by itself. Use `-Config <path>` when your agent runs with `--config`.

**By hand instead of the script:** add a **Custom HTML** widget in the layout editor and paste one of the `.html` files.

## What the installer changes

`install.ps1` edits PhoneBox's `config.json` directly and changes nothing else on the computer:

- **A copy of `config.json`** next to it, named `config.json.backup-<date>-<time>`, one per run. **It can hold your
  PhoneBox keys and tokens** (integration keys, the Wi-Fi key), so delete it once you no longer need it.
- **Custom HTML widgets** on the page you name (the page itself must exist): `warframe-cycles` and `warframe-fissures`
  by default, or with `-Only` one of `warframe-cycles`, `warframe-fissures`, `warframe-overview` or `warframe-alerts`.
  A widget with the same id on that page is replaced.
- **Only with `-Only alerts`:** the shortcut `warframe-alerts` under `"shortcuts"` (it runs `WarframeFeed.exe rule
  <number>`, values 0 to 499999999) and its bell icon, uploaded to PhoneBox (`POST /api/settings/shortcut-icon` on
  `127.0.0.1`).

The installer adds no startup link and starts nothing. `WarframeFeed.exe` writes `watch.txt`, `names.txt` and
`rules.json` next to itself, pushes the world state (`warframe`, which expires after 30 minutes) and the alert rules (`warframe-alerts`,
which stays) to PhoneBox, and sends PhoneBox notifications for the fissures you watch. It changes no PhoneBox settings.

## Remove it

1. Stop the feed: `WarframeFeed.exe stop`.
2. If you put a link to it into `shell:startup`, delete that link.
3. In PhoneBox, **Settings › Pages**: remove the Warframe widgets, and the page if you added it only for them.
4. If you installed the fissure alerts, delete the `warframe-alerts` shortcut in **Settings › Shortcuts** (PhoneBox
   deletes its icon by itself) and the rules' pushed value:
   `Invoke-RestMethod -Method Delete http://127.0.0.1:8765/api/push/warframe-alerts`
5. Delete the `config.json.backup-*` copies the installer left next to `config.json`, and this folder (with
   `rules.json`, `watch.txt` and `names.txt`).

## Fissure alerts

**On the phone:** put the **Fissure alerts** widget on a page (`pwsh .\install.ps1 -Page <page> -Only alerts`; it also adds
the shortcut `warframe-alerts` it needs). Pick relic, mission, location and mode, tap **Add rule**; ✕ removes one, the
first switch turns the notifications off and on, the second their sound (on: the phone chimes with the tone picked
under **Settings › Display › Sound when a notification arrives**, even while that option is off; off: only the toast
and the vibration). "Lith" to "Axi" also catch Omnia fissures (they take any relic but Requiem);
the mode **Omnia only** catches only those. The Tau system's own modes count as the mission they play like: Harvest as
Defense, Sandstorm Survival as Survival, Engineer Defense as Mobile Defense; the location **Tau** takes all of its
nodes (Fornax, Perita). The rules are kept in `rules.json` next to `WarframeFeed.exe`.

How it travels: a Custom HTML widget can send the computer nothing but numbers, so each change is one number
(`1RRMMLLOO` adds a rule, `2000000NN` removes rule NN, `30000000X` switches the notifications, `40000000X` their sound) that the shortcut hands
to `WarframeFeed.exe rule <number>`. The feed saves it, sends the new list back to the phone and checks the fissures at
once. A widget from before the sound switch needs `install.ps1 -Only alerts` once more, since the shortcut's highest
number grew to `499999999`.

**As text:** looking for a Void Cascade, or Axi Capture to crack a relic? Put it into `watch.txt` next to
`WarframeFeed.exe` (the feed creates it with examples on its first start), one search per line:

```
Void Cascade
Axi Capture
Steel Path Omnia
Neo Survival Grineer
```

A fissure matches a line when it fits **every word** of it: a relic tier (`lith`, `meso`, `neo`, `axi`, `requiem`),
`omnia`, the mission, the node, the planet (and `tau` for the Tau system), the faction, and `steel`, `storm` or `normal`. For each matching fissure
PhoneBox shows a **notification on the phone** (toast and vibration, once per fissure; more than three at once come as
one), and the fissure widget marks it with a 🔔. Changes to the file count from the next fetch, within 3 minutes. After
the feed restarts it reminds you once more of the matching fissures that are still open.

## Settings

At the top of each widget's script:

- `LANG`: `'en'` (as in the game) or `'de'`.
- `WANTED` (overview): the rewards that let an alert or invasion through, for example `['Orokin Reactor', 'Forma']`;
  `[]` shows all of them.

`WarframeFeed.exe` options: `--port 8766` when PhoneBox's local port isn't 8765, `--key <name>` for another push key
(then also change `KEY` in the widgets), `--platform ps4|xb1|swi` (since cross-save, `pc` is the shared world state),
`--watch <file>` for a reminder list somewhere else.

| Command | |
|---|---|
| `WarframeFeed.exe` | run in the background (once; a second start does nothing) |
| `WarframeFeed.exe once > data.txt` | fetch once and write what it would push |
| `WarframeFeed.exe stop` | end the background program |

## Limits

- Arbitrations come from browse.wf's schedule, as api.warframestat.us reports only a placeholder for them.
- A node WFCD has no name for yet (new ones, such as on Tau) shows as "Node 157 · Tau". Give it its name in `names.txt`
  next to `WarframeFeed.exe` (the feed creates it on its first start), one per line, `TauNode157 = Name (Perita)`; the
  feed reads it at every fetch. Fornax's nodes have no names in the game either and show as "Fornax · Survival".
- When a node has a Steel Path fissure, the game shows no normal fissure on it, and neither does the widget.
- Void storms are the same for normal and Steel Path (that is picked in the Railjack), so they have no SP mark.
- If the game's world state doesn't answer, the fissures come from api.warframestat.us, which can lag behind it by an
  hour or more (then fissures that ended are left out, and the list is short).
- A Custom HTML widget may not store anything, so the fissure tab goes back to "All" when PhoneBox rebuilds the layout
  (for example when the phone turns).

## Build it yourself

With any .NET SDK (8 or later) installed:

```powershell
pwsh .\build.ps1      # -> dist\WarframeFeed.exe
```
