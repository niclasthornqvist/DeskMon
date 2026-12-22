# DeskMon

**A small system monitor for Windows 11 that sits on your desktop and over your games.** It shows how hard your PC is working, measures how well your games run, and keeps your game notes and screenshots in one place.

<img src="images/widget.png?v=1.85.0" align="right" width="400" alt="The DeskMon widget during a game">

**[Download the latest release](https://github.com/niclasthornqvist/DeskMon/releases/latest)**

Use DeskMon if you want to:

- keep an eye on temperatures and load without opening Task Manager;
- see your FPS and find out why a game stutters;
- look back at how every play session ran;
- keep notes and screenshots for each game.

DeskMon is one file, `DeskMon.exe`, and there's no installer. Your data stays on your PC.

<br clear="right">

## At a glance

| Part | What it does |
|---|---|
| **Widget** | Live CPU, RAM, swap, temperatures, disk and network, each with a bar and its peak. Fold what you don't need, and give games their own layout. |
| **While you play** | FPS, 1% and 0.1% lows, display latency, GPU load, VRAM, ping and playtime, plus an optional large FPS counter over the game. |
| **Sessions** | A log of every session, with a score out of 100, a timeline, what held the frame rate back, and what else was busy during a dip. |
| **Notes** | Notes for each game, with formatting, headings, checklists, links and in-game screenshots. |
| **Pictures** | Browse your screenshots, star favourites, and mark them up with arrows, shapes, a pen and text. |
| **Achievements** | 24 badges with Bronze to Platinum levels and a player level from 1 to 20, worked out from how you play. |
| **Hardware** | Everything in your PC at a glance, with update checks for drivers and BIOS and checks for settings that hold games back. |
| **Alerts** | A notification when something stays too hot or too full. |
| **Themes** | 21 built-in looks that change the whole program, or make your own. |

## Get started

**1. Install .NET 10.** DeskMon needs the .NET 10 Desktop Runtime to start. Open PowerShell and run the command below, or start DeskMon and Windows will offer the download.

```powershell
winget install Microsoft.DotNet.DesktopRuntime.10
```

| DeskMon version | .NET you need | Install command |
|---|---|---|
| 1.76.0 and newer | .NET 10 Desktop Runtime | `winget install Microsoft.DotNet.DesktopRuntime.10` |
| 1.75.1 and older | .NET 8 Desktop Runtime | `winget install Microsoft.DotNet.DesktopRuntime.8` |

**2. Download `DeskMon.exe`** from the [latest release](https://github.com/niclasthornqvist/DeskMon/releases/latest) and put it in a folder of its own.

**3. Start it** and choose **Yes** when Windows asks for administrator rights. The widget appears on your desktop, with an icon in the notification area. If you can't see the icon, look under the `^` arrow on the taskbar.

**4. Choose Install when DeskMon offers its tools.** It only asks about what's missing. If you choose **No thanks**, DeskMon still works and you can install them later from the Versions window.

| Tool | Needed for | Without it |
|---|---|---|
| Intel PresentMon | FPS and lows | Those rows show `n/a`. |
| PawnIO | CPU temperature | That row shows `n/a`. |

**5. Start with Windows (optional).** Open `CFG` on the widget, then **Widget**, and tick **Start with Windows**. DeskMon then starts at logon without asking for administrator rights each time.

**6. Play a game.** DeskMon notices it on its own and starts measuring.

## Using DeskMon

| To do this | Do this |
|---|---|
| Open a window | Click `HW` for hardware, `LOG` for sessions, `NOTES` for notes, `ACH` for achievements or `CFG` for settings |
| See what's new | Click the version number in the top-right corner |
| Hide the widget or exit | Use the buttons in the top-right corner |
| Get all the options | Right-click the widget or the notification area icon |
| Make the widget one line | Click the key with two inward arrows beside hide, or tick *Compact mode* in the right-click menu |
| Move the widget | Drag it |
| Fold a section | Click its heading or its arrow |
| Change the order of the sections | Drag a heading |
| See more of a reading | Click the arrow at the end of a row |
| End a program that uses a lot of memory | Unfold RAM or SWAP and right-click the program |
| Hide or show the widget | Left-click the notification area icon |
| Show or hide the in-game FPS counter | `Ctrl+Shift+F11` |
| Take a screenshot for your notes | `Ctrl+Shift+F12` in a game |

Both keys can be changed in the settings.

## Everything it does

### Widget

- **Sections:**
  - USAGE: CPU, RAM and swap;
  - TEMPERATURE: CPU and GPU;
  - GAME: FPS, GPU load and VRAM, shown while a game runs;
  - DISK: read, write and the fullest drive;
  - NETWORK: down, up and ping.

  You can pick which sections are shown.
- **Bars and peaks:** every row has a bar and the highest value since the last reset. Bars turn amber and red near the top. Peaks turn yellow or red past the row's limits.
- **Unfold a row** to see more:
  - every CPU and GPU temperature sensor;
  - the five programs using the most RAM or swap;
  - every drive and its free space, under FULL;
  - LOW, WORST and LAT under FPS;
  - PING under DOWN.

  Each line in an unfolded list has a small bar. Hot sensors and full drives turn amber or red.
- **CPU temperature** shows a 4-second average, because Ryzen sensors jump 20 °C on every short burst. The peak keeps the real highest reading.
- **A ▼ mark** shows while the CPU is slowing itself down to stay cool.
- **Folding** is animated. Folded sections stop updating until you open them, which saves work.
- **Layouts:** sections stacked or side by side, and a separate layout that's used only while a game runs.
- **Compact mode:** shrinks the widget to one line of small cards: CPU and RAM load, CPU and GPU temperature, and FPS. Each card has a dim label and a bold number with a smaller unit, in the same colours as the full widget. The numbers and units keep their place as values change. Peaks, alerts and session history keep running underneath, and the choice is remembered after a restart.
- **Look:** a glass edge with lit corners, bar style, thickness up to 40 px and colours, gradient bars, the value inside the bar, renamed headings, a background picture, opacity and always on top.
- **Clock:** the time, day, date and ISO week number in the toolbar.
- **Game mode:** the widget fades back while a game runs and stays above borderless games.

### Games and FPS

- **Finding games:** DeskMon notices a game when it starts. You can also mark a program as always or never a game. Browsers and media players never count.
- **FPS:** frame rate, 1% low (LOW), 0.1% low (WORST) and display latency (LAT), all measured with Intel PresentMon. This also works for NW.js and Electron games such as RPG Maker.
- **GPU:** the game's GPU load and video memory (VRAM).
- **Ping:** to the nearest server, a region you pick, or an address you type in. Ping pauses while the PC is locked.
- **Playtime:** total playtime on the GAME heading, taken from Steam, GOG Galaxy, the game's own saves or DeskMon's logs.
- **FPS overlay:** large outlined numbers in a corner of the game screen. The overlay hides when the game isn't in front.
- **Warnings:** a warning when something heavy runs beside a game.
- **After a game:** an *Anything to note?* card appears when the game quits, so you can save a line about the session.

### Sessions (`LOG`)

- **What's saved:** every session, with its length, average FPS, lows, jitter, stutters, temperatures, ping and energy use. Sessions are saved every minute, so a crash doesn't lose them.
- **Score:** a score out of 100 for each session and each game, measured against a target frame rate. You can set a different target for each game.
- **Timeline:** a chart of each session that shows FPS, temperatures, ping and router latency over the evening. Loading screens are shaded.
- **What's left out:** loading screens, shader compiling, uncapped menus and screens locked at 30 or 60 fps don't count towards FPS, stutters or the score.
- **Why it ran badly:**
  - what held the frame rate back: the GPU, the CPU or the frame cap;
  - each session's worst dip, and what else was busy at that moment;
  - whether lag came from your router or from your internet line.
- **Frame cap:** a frame cap below your target is spotted, and you can fix it with one click.
- **Updates:** driver and Windows updates are marked on the chart.
- **All games:** a weekly report, a 12-week play calendar and playtime compared across games.
- **Table and chart:** chart any reading, sort any column, choose the columns, and see the average, highest and lowest.
- **Selecting and deleting:** Ctrl+click to pick several sessions, then delete them. Delete all is there too.
- **Export:** save sessions as CSV, HTML or PDF.

### Notes (`NOTES`)

- **One note per game:** it opens on its own when the game starts. There's also a General note, and you can add notes of your own.
- **List:** every note is listed on the left, with the game you're playing first. The list can be searched, sorted and folded away. Games you haven't played in a year can be hidden.
- **Formatting:** fonts, sizes and colours, plus text styles (Title and Heading 1 to 3), bold, italic, underline, strikethrough and highlighter. There are also code style, tip boxes, dividers, bullet and numbered lists, to-do lists, links and indents.
- **Writing tools:** spell check, a word count and reading time.
- **Screenshots:** pictures from `Ctrl+Shift+F12` land straight in the game's note. Click one to see it full size.
- **Last session:** the game's most recent session is shown under the note.
- **HISTORY:** earlier copies of each note. Click one to restore it, deleted pictures included.
- **Saving:** notes save themselves.

### Pictures

- **Browsing:** every screenshot of a game, with favourites and sorting.
- **NOT IN NOTES:** a badge on pictures that aren't in your notes yet. Add them to your notes, or delete the unused ones to the Recycle Bin.
- **Viewer:** zoom, pan, step between pictures, copy, favourite and delete.
- **Markup:** draw arrows, circles, boxes, a pen line and text on a picture.

### Achievements (`ACH`)

- **Badges:** 24 badges for how you play, such as long sessions, late nights, weekends, different games, notes and screenshots. Each has Bronze, Silver, Gold and Platinum levels.
- **Player level:** a level from 1 to 20 with an emblem and a rank.
- **Progress:** an *Almost there* row, filters, folding groups and progress bars.
- **New levels:** a card appears beside the widget for each new level, after you finish playing, never during a game.
- **RESET ACHIEVEMENTS:** starts the achievements over. Your sessions, notes and pictures stay.

### Hardware (`HW`)

- **Summary card:** a card at the top gives one overall verdict.
- **Parts:** CPU, GPU, memory, drives, screens, network, chipset, BIOS and Windows, with maker logos. Drives and memory have fill bars.
- **Update checks:** says when a newer NVIDIA or AMD graphics driver, AMD chipset driver or BIOS is out. Also shows Windows Update status.
- **Health:** drive health, and crashes and blue screens in the last 30 days.
- **Gaming checks:**
  - Game Mode and GPU scheduling;
  - Secure Boot and TPM;
  - games running in a window;
  - Game Bar recording;
  - mouse acceleration.
- **Ping test:** ping times to the usual game-server regions, coloured by how good they are.

### Alerts and updates

- **Alerts:** a notification when a reading stays red for a minute. Each problem is announced once.
- **Updates:** a daily check for a new DeskMon version. Turn it off in the settings if you don't want it.
- **Versions window:** what changed in each release, grouped by area, with details when you point at a line.

### Themes and settings (`CFG`)

- **Themes:**
  - Dark, Light, Cyberpunk, Neon, Fantasy, Futuristic, Retro terminal, Minimalist, Ocean, Sunset and Forest;
  - Dracula, Nord, Midnight, High contrast, Paper, Ember, Royal, Coffee, Tactical and Sakura.
- **Your own look:** change the accent colour, font, text size, corner roundness or glow. The theme then becomes Custom.
- **Settings:** one group at a time: Theme, Widget, Bars and columns, Widget colours, Sections shown, Section headings, Games, FPS, Notes, Sessions, Alerts and updates, Hardware, Windows and Refresh rate. Most changes apply at once.

## Every window

### The widget

The widget sits on your desktop and over your games. Its toolbar opens the other windows.

![The widget during a game](images/widget.png?v=1.85.0)

### Hardware (`HW`)

Everything in your PC, with a verdict at the top. Each row says whether it's up to date or healthy, and the GAMING group checks the Windows settings that affect games.

![Hardware window](images/hardware.png?v=1.85.0)

### Sessions (`LOG`)

Every session is saved when you quit the game. Pick a session to see its timeline. The score is based on your target frame rate.

![Sessions window](images/sessions.png?v=1.85.0)

### Notes and pictures (`NOTES`)

Notes open on their own when a game starts. Press the screenshot key in a game and the picture lands in that game's notes. The pictures window shows which pictures aren't in your notes, so you can add or delete them.

![Notes and pictures windows](images/notes-and-pictures.png?v=1.85.0)

Click a picture to open the viewer. You can zoom, step between pictures and mark them up.

![Viewer with markup](images/viewer-markup.png?v=1.85.0)

### Achievements (`ACH`)

Badges fill up as you play. The ones you're closest to are shown first.

![Achievements window](images/achievements.png?v=1.85.0)

### Settings (`CFG`)

Settings are listed down the left, one group at a time.

![Settings window](images/settings.png?v=1.85.0)

21 themes change the whole program. These four are Cyberpunk, Fantasy, Light and Retro terminal.

![Four themes: Cyberpunk, Fantasy, Light and Retro terminal](images/themes.png?v=1.85.0)

### Versions

Click the version number on the widget. The cards at the top show whether DeskMon is up to date and whether its tools are installed. Below them is what changed in each release.

![Versions window](images/versions.png?v=1.85.0)

## Good to know

**Why does it need administrator rights?** Reading the CPU temperature and measuring FPS both need low-level access to Windows.

**What does it connect to?** Your notes, sessions and screenshots are never uploaded. DeskMon only goes online to:

- check GitHub for a new DeskMon version once a day;
- check for newer drivers and BIOS versions;
- fetch game art from the Steam store, which sends the game's name;
- ping a server while a game runs. That's the nearest one unless you pick another, and you can turn it off in Settings.

**How do I update?** DeskMon tells you when a new version is out but never installs anything by itself. Exit DeskMon, download the new `DeskMon.exe` and replace the old one. If you're updating from 1.75.1 or older, install .NET 10 first, or the new version won't start. If you don't want the check, turn off **Check for updates** in `CFG`, under **Alerts and updates**.

**Where is my data?** In `%APPDATA%\DeskMon`. Game art is cached in `%LOCALAPPDATA%\DeskMon`.

**How do I remove it?** Untick **Start with Windows**, exit DeskMon and delete `DeskMon.exe`. Delete the two folders above as well if you don't want to keep your notes and sessions.

**Does frame generation change the figures?** With DLSS frame generation at 2x, the FPS matches what the game's own counter says. The 1% lows, jitter and stutters use rendered frames, so the lows can look far below the FPS.

---

<sub>Screenshots use made-up notes, sessions and readings. The Hardware picture shows a real PC.</sub>
