# Hrbtool

Hrbtool is an audio-visual companion for AION 2 with a live overlay, optional sound alerts, and a local dashboard.

## Download and updates

Download and extract `Hrbtool.zip` from [Releases](https://github.com/nitrogenetica/Hrbtool/releases). On 64-bit Windows 10 or 11, install [Npcap](https://npcap.com/) with its default options and start `Hrbtool.exe` while the game is running. The standalone EXE includes .NET.

Hrbtool can check GitHub for new versions. When you accept an update, it verifies the downloaded EXE against GitHub's SHA-256 digest and replaces the current copy.

## Features

### PvP Radar

- See detected enemies with direction, distance, faction, and PvP rank. An optional player list and 3D direction arrows help you find officers and transformed enemies.
- Show the selected target's HP, defensive results such as blocks, parries, resists, and misses, and detected protective effects.
- Choose your faction automatically or manually. Auto Rift mode filters the radar in Altgard and Verteron.
- See your current character name, optional daily kills, deaths, and assists, and Rank Point gains for today or the last 20 minutes. New RP changes are saved by character and server.

### PvE and Hidden Cubes

- Detect regular and Large Hidden Cubes. The optional 3D arrow shows direction, distance, and height difference. Large cubes use a flashing, color-changing arrow.
- Require enough cube keys in your inventory before triggering cube alerts. Saved cube sightings can be exported as CSV or JSON through the local API.
- Follow Ludra Bingo with a movable in-game grid or a full-window grid in the dashboard. The grid highlights the safe tile when the pattern is detected.
- Enable the experimental ground highlight under **PvE → Ludra Bingo**. It draws a green patch on the safe tile when the active arena floor can be matched to the game view.

### Audio and Effects

- Enable sounds for enemy detection, Hidden Cubes, transformations, high defense, and immortality. Preview, replace, or reset each sound individually with custom WAV files.
- Enable optional killstreak announcements, with a separate custom WAV for each of the six cues.
- See active buffs and consumables with icons and timers, alongside a separate display for supported control effects. A movable popup shows Rank Point gains.

### Combat Dashboard

- Review daily and hourly PvP activity, including kills, deaths, assists, Rank Points, attack results, and healing.
- Inspect opponent and skill details, filter by name or server, and open Shugo.GG profiles. All-time opponent statistics are also available.
- Explore the Lower Abyss kill heatmap and copy the coordinates of a selected hotspot.

### Overlay Studio and Controls

- Use the live preview to configure the overlay. Move and scale the radar, adjust its range and opacity, and reposition or reset individual panels.
- Calibrate the minimap heading, set north orientation, rotate the radar with the camera, and choose foreground-only visibility or hiding in game menus.
- Use the system tray or keyboard shortcuts to toggle the overlay, open settings, or change the radar range.

## Publishing

Set the version in `src/Hrbtool.Cli/Hrbtool.Cli.csproj` and push a matching tag. GitHub Actions builds and verifies the standalone Windows EXE and ZIP, then attaches both to the GitHub release. Use an annotated tag to publish custom release notes.

See [LICENSE](LICENSE) and [NOTICE](NOTICE.md).
