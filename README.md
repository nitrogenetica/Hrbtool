# Hrbtool

Hrbtool is an audio-visual companion for AION 2. It includes a PvP overlay, Hidden Cube alerts and a local PvP journal.

## Download and updates

Download and extract `Hrbtool.zip` from [Releases](https://github.com/nitrogenetica/Hrbtool/releases). On 64-bit Windows 10 or 11, install [Npcap](https://npcap.com/) with its default options and start `Hrbtool.exe` while the game is running. The standalone EXE includes .NET.

Hrbtool can check GitHub for new versions. When you accept an update, it verifies the downloaded EXE against GitHub's SHA-256 digest and replaces the current copy.

## Publishing

Set the version in `src/Hrbtool.Cli/Hrbtool.Cli.csproj` and push a matching tag such as `v2.0.25`. GitHub Actions builds and verifies the standalone Windows EXE and ZIP, then attaches both to the GitHub release. The ZIP can also be shared through Discord.

See [LICENSE](LICENSE) and [NOTICE](NOTICE.md).
