using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using Hrbtool.Core.Audio;
using Hrbtool.Core.Capture;
using Hrbtool.Core.Dump;
using Hrbtool.Core.Protocol;
using Hrbtool.Core.Radar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace Hrbtool.Cli;

/// <summary>
/// <c>hrbtool radar</c>: live capture (or a replay) → <see cref="RadarEngine"/> → local web UI on 127.0.0.1 with a
/// WebSocket push. Strictly passive like everything else here.
/// </summary>
internal static class RadarCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int AbyssMapId = 20;
    internal const int LudraMapId = 600082;
    private const long ResumeWindowMs = 30 * 60_000;
    private const long RankPointResumeWindowMs = 120_000;
    private const long ZoneCheckpointIntervalMs = 30_000;
    private sealed record ZoneResume(string Flow, long LastFrameMs, int MapId, int? OwnServer, PlayerFaction Faction,
        long? RankPointsTotal = null, string? RankPointsCharacter = null)
    {
        public bool Matches(GameFlow flow) => !flow.Aligned &&
            flow.TimeMs - LastFrameMs is >= 0 and <= ResumeWindowMs &&
            Flow == flow.Key.ToString();
    }

    private static bool IsRiftMap(int mapId) => mapId is 1010 or 1110; // Verteron and Altgard

    internal static bool IsRadarMap(int mapId) => mapId is AbyssMapId or RadarEngine.CapturedArenaMapId || IsRiftMap(mapId);

    internal static OverlayMapState OverlayMapFor(int mapId, bool replay) => mapId switch
    {
        LudraMapId or 600083 => OverlayMapState.Ludra,
        _ when replay || IsRadarMap(mapId) => OverlayMapState.Allowed,
        0 => OverlayMapState.Unknown,
        _ => OverlayMapState.Blocked,
    };

    /// <summary>Named event the live radar waits on; setting it closes the radar (see Program, "--quit").</summary>
    public const string QuitSignalName = @"Local\Aion2PvPRadar.Quit";

    /// <summary>Held by the live radar while it runs: one at a time, and the update installer waits for it.</summary>
    public const string InstanceLockName = @"Local\Aion2PvPRadar.LiveRadar";

    /// <param name="afterUpdate">Started by the updater: the old radar is still shutting down, wait for it.</param>
    public static int Run(string[] a, OpcodeBook book, bool afterUpdate = false)
    {
        string? Opt(string name) => Array.IndexOf(a, name) is var i and >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        var port = Opt("--port") is { } p ? int.Parse(p, CultureInfo.InvariantCulture) : 5314;
        var replay = Opt("--replay");
        bool MapAllowsRadar(int mapId) => replay is not null || IsRadarMap(mapId);
        var speed = Opt("--speed") is { } sp ? double.Parse(sp, CultureInfo.InvariantCulture) : 1.0;
        var stopAt = Opt("--stop-at") is { } sa ? double.Parse(sa, CultureInfo.InvariantCulture) : double.MaxValue;
        var beep = !a.Contains("--no-beep");
        var overlayOnly = a.Contains("--overlay-only");
        if (overlayOnly && a.Contains("--no-overlay"))
        {
            Console.Error.WriteLine("--overlay-only and --no-overlay exclude each other.");
            return 2;
        }
        if (replay is not null && !File.Exists(replay))
        {
            Console.Error.WriteLine($"not found: {replay}");
            return 2;
        }
        void Tell(string message)
        {
            Console.Error.WriteLine(message);
            if (overlayOnly || !NativeConsole.HasConsole)
                System.Windows.Forms.MessageBox.Show(message, "Hrbtool", System.Windows.Forms.MessageBoxButtons.OK,
                    System.Windows.Forms.MessageBoxIcon.Information);
        }
        if (replay is null && !LiveSniffer.IsNpcapInstalled())
        {
            Tell("Npcap is not installed.\n\nDownload Npcap from https://npcap.com and install it with the default options. " +
                 "Then restart Hrbtool.");
            return 2;
        }

        // One live radar at a time: a second one would fight over hotkeys, the web port and the capture.
        // A radar that is just closing gets a moment (a quick restart); after an update the installer already waited.
        // Shared between radars with and without admin rights, so either one sees the other.
        using var instance = Elevation.SharedMutex(initiallyOwned: true, InstanceLockName, out var firstInstance);
        if (replay is null && !firstInstance) firstInstance = WaitFor(instance, TimeSpan.FromSeconds(afterUpdate ? 60 : 3));
        int AlreadyRunning()
        {
            Tell("Hrbtool is already running.\n\nQuit: Right-click the Hrbtool tray icon and select Quit " +
                 "(or select Quit Hrbtool in the overlay settings).");
            return 3;
        }
        if (replay is null && !firstInstance) return AlreadyRunning();

        var settings = RadarSettings.Load(Path.Combine(AppPaths.DataDir, "settings.json"));
        // Admin rights let the overlay see Alt in the elevated game (see Elevation). Declined: go on without them.
        if (replay is null && overlayOnly && settings.OverlayHideInMenus && settings.OverlayAdminRights && !Elevation.IsElevated)
        {
            instance.ReleaseMutex(); // the elevated copy takes over the lock
            if (Elevation.TryRestartElevated(Environment.GetCommandLineArgs().Skip(1))) return 0;
            if (!WaitFor(instance, TimeSpan.FromSeconds(3))) return AlreadyRunning();
        }

        var cfg = RadarConfig.Load(AppPaths.Config("radar.json"), AppPaths.Config("cubes.json"), AppPaths.DataRoot);
        var spots = SpotIndex.TryLoad(cfg.SpotsCsv);
        var overlayPng = Opt("--overlay-png");
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        using var store = new SqliteRadarStore(
            replay is null ? Path.Combine(AppPaths.DataDir, "radar.db") : Path.Combine(Path.GetTempPath(), $"hrbtool_replay_{stamp}.db"),
            (replay is null ? "live_" : "replay_") + stamp);
        var engine = new RadarEngine(cfg, store, spots);
        try { engine.SetOwnFaction(Opt("--faction") ?? settings.OwnFaction); }
        catch (FormatException ex) { Tell(ex.Message); return 2; }
        if (Opt("--faction") is not null)
        {
            settings.OwnFaction = engine.Snapshot().FactionSetting;
            settings.Save();
        }
        if (settings.North is { } savedNorth)
        {
            try { engine.SetNorth(savedNorth); }
            catch (FormatException) { settings.North = null; }
        }

        string? dir = null;
        if (replay is null)
        {
            dir = Path.Combine(AppPaths.Captures, "radar_" + stamp);
            Directory.CreateDirectory(dir);
        }
        var record = false;
        using var session = new DumpSession(book, new DumpOptions(), jsonlPath: null,
            pcapngPath: record ? Path.Combine(dir!, "raw.pcapng") : null,
            markerLogPath: dir is null ? null : Path.Combine(dir, "markers.jsonl"));
        var currentMapId = 0;
        var zoneResumePath = Path.Combine(AppPaths.DataDir, "zone-resume.json");
        ZoneResume? zoneResume = null;
        if (replay is null)
        {
            try
            {
                if (File.Exists(zoneResumePath))
                    zoneResume = JsonSerializer.Deserialize<ZoneResume>(File.ReadAllText(zoneResumePath), Json);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                Log($"Could not read saved zone context: {ex.Message}");
            }
        }
        GameFlow? mapFlow = null;
        GameFlow? lastFlow = null;
        long lastLiveFrameMs = 0;
        long lastZoneCheckpointMs = 0;
        var cubeAlertPending = 0;
        // Tap and recording changes share the session lock.
        JsonlWriter? networkDebug = null;
        LiveSniffer? sniffer = null;
        ProcessPacketCapture? networkPackets = null;
        uint? debugSelfId = null;
        void SaveZoneContext()
        {
            if (replay is not null || mapFlow is null || !ReferenceEquals(mapFlow, lastFlow) ||
                engine.ReadZoneContext() is not { } zone) return;
            try
            {
                var context = new ZoneResume(mapFlow.Key.ToString(), lastLiveFrameMs, zone.MapId, zone.OwnServer,
                    zone.Faction, zone.RankPointsTotal, zone.RankPointsCharacter);
                var pending = zoneResumePath + ".tmp";
                File.WriteAllText(pending, JsonSerializer.Serialize(context, Json));
                File.Move(pending, zoneResumePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log($"Could not save zone context: {ex.Message}");
            }
        }
        void LogDebugSelf(JsonlWriter writer, long time, uint? selfId)
        {
            debugSelfId = selfId;
            writer.Marker(new Marker(time, "self-entity", selfId?.ToString() ?? "unknown", "radar"));
        }
        void StopNetworkDebug()
        {
            var writer = networkDebug;
            var packets = networkPackets;
            networkDebug = null;
            networkPackets = null;
            try { packets?.Dispose(); }
            finally { writer?.Dispose(); }
        }
        bool SetNetworkDebug(bool enabled, bool unfiltered = false) => session.Read(_ =>
        {
            try
            {
                if (!enabled) StopNetworkDebug();
                else if (dir is not null && networkDebug is null)
                {
                    var adapter = unfiltered ? sniffer?.ActiveDeviceName : null;
                    if (unfiltered && adapter is null)
                    {
                        Log("Network debug: no active adapter. Connect to the game first.");
                        return false;
                    }
                    var name = $"network-debug_{DateTime.Now:yyyyMMdd_HHmmss_fffffff}";
                    var path = Path.Combine(dir, name + ".jsonl");
                    networkDebug = new JsonlWriter(path, book) { WriteHeartbeats = false };
                    networkDebug.Session("live-debug", "game stream", DumpSession.Version);
                    LogDebugSelf(networkDebug, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), engine.Snapshot().SelfId);
                    Log($"Network debug recording: {path}");
                    var packetPath = Path.Combine(dir, name + ".pcapng");
                    networkPackets = new ProcessPacketCapture(packetPath, DumpSession.Version, Log, adapter);
                    var scope = adapter is null ? "AION 2 sockets" : $"all traffic on {adapter}";
                    Log($"Network packet recording: {packetPath} ({scope})");
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { StopNetworkDebug(); }
                catch (IOException) { }
                Log($"Network debug: {ex.Message}");
                return false;
            }
        });
        session.Tap = (GameFlow f, in FrameMeta m, ReadOnlySpan<byte> body) =>
        {
            if (lastFlow is null && zoneResume is { } saved && saved.Matches(f))
            {
                var rankPoints = f.TimeMs - saved.LastFrameMs <= RankPointResumeWindowMs ? saved.RankPointsTotal : null;
                engine.RestoreZoneContext(saved.MapId, saved.OwnServer, saved.Faction, f.TimeMs,
                    rankPoints, saved.RankPointsCharacter);
                mapFlow = f;
                Log($"Resumed map {saved.MapId} on the existing game stream");
            }
            if (lastFlow is not null && lastFlow != f)
            {
                engine.ClearCubeKeyInventory();
                engine.ResetStreamMapEvidence();
                mapFlow = null;
                Interlocked.Exchange(ref cubeAlertPending, 0);
            }
            lastFlow = f;
            lastLiveFrameMs = f.TimeMs;
            var previousObservation = engine.MapObservation;
            engine.OnFrame(f.TimeMs, m.Opcode, body);
            if (engine.MapObservation != previousObservation) mapFlow = f;
            var mapId = mapFlow == f ? engine.MapId.GetValueOrDefault() : 0;
            var mapChanged = currentMapId != mapId;
            if (mapChanged)
            {
                Interlocked.Exchange(ref cubeAlertPending, 0);
                Volatile.Write(ref currentMapId, mapId);
                Log($"Map ID {mapId}: overlay {OverlayMapFor(mapId, replay is not null) switch
                {
                    OverlayMapState.Allowed => "allowed",
                    OverlayMapState.Ludra => "allowed (Ludra)",
                    _ => "hidden by zone filter",
                }}");
            }
            if (replay is null && mapId > 0 && (mapChanged || f.TimeMs - lastZoneCheckpointMs >= ZoneCheckpointIntervalMs))
            {
                lastZoneCheckpointMs = f.TimeMs;
                SaveZoneContext();
            }
            try
            {
                if (networkDebug is { } writer)
                {
                    if (debugSelfId != engine.SelfId) LogDebugSelf(writer, f.TimeMs, engine.SelfId);
                    writer.Frame(f, in m, body);
                }
            }
            catch (IOException ex)
            {
                Log($"Network debug stopped: {ex.Message}");
                SetNetworkDebug(false);
            }
        };
        session.FlowLocked += f => Log($"game stream {f.Id}: {f.Key}");

        using var stop = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Set();
        };
        // "hrbtool --quit" asks the live radar to close, like "Quit" in the tray.
        using var quitSignal = replay is null ? Elevation.SharedEvent(QuitSignalName) : null;
        if (quitSignal is not null)
            ThreadPool.RegisterWaitForSingleObject(quitSignal, (_, _) => stop.Set(), null, Timeout.Infinite, executeOnlyOnce: true);

        var replayState = "";
        object CaptureView() => new
        {
            mode = replay is null ? "live" : "replay",
            status = sniffer?.Status ?? replayState,
            device = sniffer?.DeviceDescription,
            packets = session.Read(s => s.Packets),
            streams = session.Read(s => s.Tracker.GameFlows.Count),
            npcapDropped = sniffer?.Health()?.Dropped,
            recording = record ? Path.Combine(dir!, "raw.pcapng") : null,
        };
        object State() => new { radar = engine.Snapshot(), capture = CaptureView(), wallMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };

        using var hub = new SnapshotHub(() => JsonSerializer.SerializeToUtf8Bytes(State(), Json));
        // Cancelled when the radar closes: an open web view would otherwise hold the web server for its full 30 s
        // shutdown timeout (the browser never closes its WebSocket by itself).
        using var closing = new CancellationTokenSource();

        void PlayAlert()
        {
            if (CubeSound.Play(settings.SoundFile, settings.SoundVolumePct) is { } note) Log(note);
        }
        void PlayCubeChime()
        {
            if (CubeSound.Play(settings.CubeSoundFile, settings.SoundVolumePct, Hrbtool.Core.Audio.WavVolume.CubeChime) is { } note) Log(note);
        }
        void PlayXformWarning()
        {
            if (CubeSound.Play(settings.XformSoundFile, settings.SoundVolumePct, Hrbtool.Core.Audio.WavVolume.XformWarning) is { } note) Log(note);
        }
        void PlayDefenseWarning()
        {
            if (CubeSound.Play(settings.DefenseSoundFile, settings.SoundVolumePct, Hrbtool.Core.Audio.WavVolume.DefenseParry) is { } note) Log(note);
        }

        var killstreak = new KillstreakAnnouncer();
        if (beep && replay is null)
            engine.PlayerKillConfirmed += (time, rank) =>
            {
                var cue = killstreak.RecordKill(time, rank);
                if (cue is null || !settings.KillstreakSoundsEnabled) return;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    if (!stop.IsSet && settings.KillstreakSoundsEnabled &&
                        KillstreakAnnouncer.Play(cue, settings.SoundVolumePct, settings.GetKillstreakSound(cue)) is { } note)
                        Log(note);
                });
            };

        var lastDetection = new Dictionary<(PlayerFaction, string), long>();
        var lastXformWarning = new Dictionary<(PlayerFaction, string), long>();
        var xformPlayed = false;
        const long defenseCooldownMs = 1500;
        long nextDefenseWarning = long.MinValue;
        long nextAlertCleanup = 0;
        engine.PlayerAlert += (player, kind, mapId) =>
        {
            if (!beep || !MapAllowsRadar(mapId.GetValueOrDefault())) return;
            var riftActive = settings.AutoRiftFilter && mapId is { } map && IsRiftMap(map);
            if (riftActive && !player.RiftPvpCandidate) return;

            const long cooldownMs = 30_000;
            var now = Environment.TickCount64;
            if (now >= nextAlertCleanup)
            {
                foreach (var pair in lastDetection.Where(pair => now - pair.Value >= cooldownMs).ToArray())
                    lastDetection.Remove(pair.Key);
                foreach (var pair in lastXformWarning.Where(pair => now - pair.Value >= cooldownMs).ToArray())
                    lastXformWarning.Remove(pair.Key);
                nextAlertCleanup = now + cooldownMs;
            }
            var name = player.Name.ToUpperInvariant();
            var xform = kind is PlayerAlertKind.Xform or PlayerAlertKind.DetectedXform;
            var detection = kind is PlayerAlertKind.Detected or PlayerAlertKind.DetectedXform;
            var startsEncounter = detection && !engine.HasOtherRecentEnemy(player.EntityId, riftActive);
            var detectionKey = (player.Faction, name);
            if (detection)
            {
                if (startsEncounter) xformPlayed = false;
                var repeated = lastDetection.TryGetValue(detectionKey, out var previous) && now - previous < cooldownMs;
                lastDetection[detectionKey] = now;
                if (repeated) return;
            }

            Action play;
            if (kind == PlayerAlertKind.Defense)
            {
                if (!settings.DefenseSoundEnabled || now < nextDefenseWarning) return;
                nextDefenseWarning = now + defenseCooldownMs;
                play = PlayDefenseWarning;
            }
            else if (xform && settings.XformSoundEnabled && !xformPlayed)
            {
                if (lastXformWarning.TryGetValue(detectionKey, out var previous) && now - previous < cooldownMs) return;
                lastXformWarning[detectionKey] = now;
                xformPlayed = true;
                play = PlayXformWarning;
            }
            else if (startsEncounter && settings.SoundEnabled && settings.ShowEnemies) play = PlayAlert;
            else return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (!stop.IsSet && MapAllowsRadar(Volatile.Read(ref currentMapId))) play();
            });
        };

        engine.CubeAppeared += cube =>
        {
            var required = engine.CubeKeysRequired(cube.Template);
            if (cube.Status == CubeStatus.Visible && beep && settings.CubeSoundEnabled &&
                MapAllowsRadar(engine.MapId.GetValueOrDefault()) &&
                (!settings.RequireCubeKeys || engine.HasCubeKeys(required)))
                Interlocked.Or(ref cubeAlertPending, required == 5 ? 2 : 1);
        };
        if (beep) CubeSound.Prepare(); // listed in the Windows volume mixer before the first cube

        void SetNorth(string north)
        {
            engine.SetNorth(north); // throws FormatException for anything but -y, +y, +x, -x
            settings.North = engine.North;
            settings.Save();
            Log($"north = {engine.North}");
            hub.Kick();
        }
        void SetFaction(string faction)
        {
            engine.SetOwnFaction(faction);
            settings.OwnFaction = engine.Snapshot().FactionSetting;
            settings.Save();
            hub.Kick();
        }
        // ---------------------------------------------------------------- web
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var app = builder.Build();
        app.UseWebSockets();
        var files = new PhysicalFileProvider(AppPaths.WebRoot);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            OnPrepareResponse = context =>
            {
                var extension = Path.GetExtension(context.File.Name);
                if (extension is ".html" or ".js" or ".css")
                    context.Context.Response.Headers.CacheControl = "no-cache";
            },
        });
        app.MapGet("/api/state", () => Results.Json(State(), Json));
        app.MapGet("/api/spawn-grid", () => Results.Json(new { grid = engine.ReadSpawnGrid() }, Json));
        app.MapGet("/api/spots", (string? zone) =>
            Results.Json(spots is null || zone is null ? [] : spots.InZone(zone).Select(s => new[] { s.X, s.Y, s.Z }).ToList(), Json));
        app.MapGet("/api/history", (string? zone) => Results.Json(store.History(zone), Json));
        app.MapGet("/api/combat/days", () => Results.Json(store.CombatBuckets(), Json));
        app.MapGet("/api/combat/history", () => Results.Json(store.CombatHistory(), Json));
        app.MapGet("/api/combat/day", (long fromMs, long untilMs) => untilMs <= fromMs || fromMs < 0 || untilMs - fromMs > 90_000_000
            ? Results.BadRequest("Select one day.") : Results.Json(store.CombatDay(fromMs, untilMs), Json));
        app.MapGet("/api/combat/opponent", (string name, int? serverId) => Results.Json(store.CombatOpponent(name, serverId), Json));
        app.MapGet("/api/combat/opponent-stats", () => Results.Json(store.CombatOpponentStats(), Json));
        app.MapGet("/api/combat/heatmap", () => Results.Json(store.CombatHeatmap(), Json));
        app.MapGet("/api/ranks", () => Results.Json(Enumerable.Range(1, 19).Select(code => new
        {
            rank = PvpRanks.Name((uint)code), symbol = PvpRanks.Symbol((uint)code), verified = PvpRanks.IsVerified((uint)code),
        }), Json));
        app.MapPost("/api/north", async (HttpContext ctx) =>
        {
            var body = await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(ctx.Request.Body);
            try
            {
                SetNorth(body?.GetValueOrDefault("north") ?? "");
            }
            catch (FormatException ex)
            {
                return Results.BadRequest(ex.Message);
            }
            return Results.Ok();
        });
        app.MapGet("/api/export/sightings.csv", () => Results.Text(store.Export(json: false), "text/csv"));
        app.MapPost("/api/faction", async (HttpContext ctx) =>
        {
            var body = await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(ctx.Request.Body);
            try { SetFaction(body?.GetValueOrDefault("faction") ?? ""); }
            catch (FormatException ex) { return Results.BadRequest(ex.Message); }
            return Results.Ok();
        });
        app.MapGet("/api/export/sightings.json", () => Results.Text(store.Export(json: true), "application/json"));
        app.Map("/ws", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            using var closingOrAborted = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, closing.Token);
            var id = hub.Add(ws);
            var buffer = new byte[256];
            try
            {
                while (ws.State == WebSocketState.Open)
                {
                    var r = await ws.ReceiveAsync(buffer, closingOrAborted.Token);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
            }
            finally
            {
                hub.Remove(id);
            }
        });
        app.StartAsync().GetAwaiter().GetResult();
        var url = $"http://127.0.0.1:{port}/";
        if (overlayOnly) HideConsole(dir is null ? Path.Combine(Path.GetTempPath(), $"hrbtool_{stamp}.log") : Path.Combine(dir, "radar.log"));
        Console.WriteLine($"radar: {url}");
        if (dir is not null) Console.WriteLine($"session: {dir}");
        Console.WriteLine($"admin rights: {(Elevation.IsElevated ? "yes (the overlay sees Alt)" : "no")}");
        Console.WriteLine($"overlay switch: {(settings.OverlayVisible ? "on" : "off")}");
        Console.WriteLine($"cube templates: {string.Join(", ", engine.Templates.Select(t => $"{t.Template} {t.Zone} ({t.Status})"))}");
        Console.WriteLine(spots is null ? "spot list: none (optional, see config/radar.json spots_csv)" : $"spot list: {spots.All.Count} spots");
        if (!a.Contains("--no-browser") && !overlayOnly) TryOpen(url);

        // ---------------------------------------------------------------- capture
        var bindings = replay is not null || a.Contains("--no-hotkeys") ? [] : GlobalHotkeys.Parse(Opt("--hotkeys") ?? GlobalHotkeys.DefaultSpec);
        using var markers = new MarkerInput(session, bindings, beep, stop.Set);
        markers.PrintHelp();

        // Only the single "Hrbtool.exe" updates itself; a build in the repository is updated with git.
        OverlayWindow? overlay = null;
        GlobalHotkeys? overlayKeys = null;
        IReadOnlyList<Spot> knownSpots = [];
        long nextSpotRefresh = 0;
        long nextTimingLog = 0;
        long previousSnapshotTick = 0;
        long maxSnapshotGap = 0;
        double maxSnapshotWork = 0;
        CombatTotals? todayCombat = null;
        DateTime combatDate = default;
        RankPointCharacter? rpCharacter = null;
        long? recentRp = null, todayRp = null;
        long nextRpRefresh = 0;
        DateTime rpDate = default;
        long nextCombatRefresh = 0;
        (uint? Target, TargetProtection? Protection) previousProtection = default;
        RadarSnapshot ReadOverlay()
        {
            var snapshotStarted = Stopwatch.GetTimestamp();
            var snapshotTick = Environment.TickCount64;
            if (previousSnapshotTick != 0)
                maxSnapshotGap = Math.Max(maxSnapshotGap, snapshotTick - previousSnapshotTick);
            previousSnapshotTick = snapshotTick;
            var snapshot = engine.Snapshot(replay is null ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : null);
            var currentProtection = (snapshot.SelectedTargetId, snapshot.SelectedTargetProtection);
            if (currentProtection != previousProtection && currentProtection.SelectedTargetId != snapshot.SelfId &&
                currentProtection.SelectedTargetProtection is not (null or TargetProtection.NezekansShield) &&
                beep && replay is null && settings.ImmortalitySoundEnabled)
            {
                if (CubeSound.Play(settings.ImmortalitySoundFile, settings.SoundVolumePct, WavVolume.ImmortalityWarning) is { } note) Log(note);
            }
            previousProtection = currentProtection;
            // MapLoad replaces the previous map ID, including when entering non-Rift maps.
            var riftActive = settings.AutoRiftFilter && snapshot.MapId is { } mapId && IsRiftMap(mapId);
            if (riftActive)
                snapshot = snapshot with
                {
                    RiftFilterActive = true,
                    Players = snapshot.Players.Where(player => player.IsEnemy == true && player.RiftPvpCandidate).ToList()
                };
            var now = Environment.TickCount64;
            if (settings.ShowCombatToday && snapshot.NowMs > 0)
            {
                var date = DateTimeOffset.FromUnixTimeMilliseconds(snapshot.NowMs).LocalDateTime.Date;
                if (todayCombat is null || date != combatDate || now >= nextCombatRefresh)
                {
                    var from = new DateTimeOffset(date).ToUnixTimeMilliseconds();
                    var until = new DateTimeOffset(date.AddDays(1)).ToUnixTimeMilliseconds();
                    todayCombat = store.CombatTotalsBetween(from, until);
                    combatDate = date;
                    nextCombatRefresh = now + 1000;
                }
                snapshot = snapshot with { TodayCombat = todayCombat };
            }
            if ((settings.ShowRankPoints || settings.ShowRankPointsToday) && snapshot is { NowMs: > 0, Character: { } character })
            {
                var date = DateTimeOffset.FromUnixTimeMilliseconds(snapshot.NowMs).LocalDateTime.Date;
                if (rpCharacter != character || rpDate != date || now >= nextRpRefresh)
                {
                    var from = new DateTimeOffset(date).ToUnixTimeMilliseconds();
                    var until = new DateTimeOffset(date.AddDays(1)).ToUnixTimeMilliseconds();
                    recentRp = store.RankPointsBetween(character, snapshot.NowMs - 20 * 60_000 + 1, snapshot.NowMs + 1);
                    todayRp = store.RankPointsBetween(character, from, until);
                    rpCharacter = character;
                    rpDate = date;
                    nextRpRefresh = now + 1000;
                }
                snapshot = snapshot with { RankPointsLast20Minutes = recentRp, RankPointsToday = todayRp };
            }
            var pendingCubeAlerts = Interlocked.Exchange(ref cubeAlertPending, 0);
            if (pendingCubeAlerts != 0 && settings.CubeSoundEnabled &&
                (!settings.RequireCubeKeys || engine.HasCubeKeys((pendingCubeAlerts & 1) != 0 ? 1 : 5)))
                PlayCubeChime();
            if (now >= nextSpotRefresh)
            {
                knownSpots = (spots?.All ?? []).Concat(store.History(null)
                    .Select(h => new Spot(h.Zone, h.X, h.Y, h.Z))).Distinct().ToArray();
                nextSpotRefresh = now + 5000;
            }
            var elapsedMs = Stopwatch.GetElapsedTime(snapshotStarted).TotalMilliseconds;
            maxSnapshotWork = Math.Max(maxSnapshotWork, elapsedMs);
            if (snapshotTick >= nextTimingLog)
            {
                var positions = snapshot.Players.Where(p => p.PositionAgeMs.HasValue)
                    .Select(p => p.PositionAgeMs!.Value).Order().ToArray();
                var medianAge = positions.Length == 0 ? "unknown" : positions[positions.Length / 2].ToString();
                Log($"Radar timing: max snapshot work {maxSnapshotWork:0.0} ms, max refresh gap {maxSnapshotGap} ms, median target position age {medianAge} ms");
                nextTimingLog = snapshotTick + 30_000;
                maxSnapshotWork = 0;
                maxSnapshotGap = 0;
            }
            return snapshot with { PossibleSpots = knownSpots, RequireCubeKeys = settings.RequireCubeKeys };
        }

        var showOverlay = !a.Contains("--no-overlay");
        using var updater = showOverlay && replay is null && Updater.IsBundled && Environment.ProcessPath is { } exe
            ? new Updater(settings, exe, stop.Set)
            : null;
        if (showOverlay)
        {
            var actions = new OverlayActions(() => TryOpen(url), stop.Set, PlayAlert, () => engine.North, SetNorth, () =>
            {
                Directory.CreateDirectory(AppPaths.Captures);
                TryOpen(AppPaths.Captures);
            }, updater, () => engine.Snapshot().FactionSetting, SetFaction, PlayCubeChime, PlayXformWarning,
                PlayDefenseWarning, dir is null ? null : SetNetworkDebug,
                () => session.Read(_ => networkDebug is not null));
            OverlayMapState ReadOverlayMap() => OverlayMapFor(Volatile.Read(ref currentMapId), replay is not null);
            overlay = OverlayWindow.Start(ReadOverlay, ReadOverlayMap, settings, actions, engine.ReadSpawnGrid);
            engine.RankPointsEarned += overlay.ShowRankGain;
            overlay.ShowTray();
            updater?.Start();
            if (Opt("--settings-png") is { } settingsPng) SettingsForm.SavePng(settingsPng, settings, actions);
            overlayKeys = new GlobalHotkeys(
                GlobalHotkeys.Parse("ctrl+shift+F10=overlay on/off,ctrl+shift+F11=overlay settings,ctrl+shift+F12=overlay range"),
                b =>
                {
                    if (b.Label.EndsWith("on/off")) overlay.ToggleVisible();
                    else if (b.Label.EndsWith("settings")) overlay.ToggleSettings();
                    else overlay.CycleRange();
                });
            foreach (var (b, ok, err) in overlayKeys.Results)
                Console.WriteLine($"  hotkey {b.Display,-16} → {b.Label,-18} {(ok ? "ok" : $"NOT registered (error {err})")}");
        }

        if (replay is null)
        {
            sniffer = new LiveSniffer(new LiveSnifferOptions { DeviceName = Opt("--device") });
            sniffer.PacketArrived += (raw, dev) => session.OnPacket(raw, dev.Name, LiveSniffer.Describe(dev));
            sniffer.StatusChanged += st => Log(st);
            sniffer.Start();
        }
        else
        {
            Task.Run(() =>
            {
                replayState = "replaying";
                var started = Stopwatch.StartNew();
                long? first = null;
                var n = CaptureFileSource.ReadAll(replay, raw =>
                {
                    var t = (long)raw.Timeval.Seconds * 1000 + (long)raw.Timeval.MicroSeconds / 1000;
                    first ??= t;
                    if (t - first.Value > stopAt * 1000) return; // hold the state at this point of the capture
                    if (speed > 0)
                    {
                        var wait = (t - first.Value) / speed - started.ElapsedMilliseconds;
                        if (wait > 0) Thread.Sleep(TimeSpan.FromMilliseconds(Math.Min(wait, 60_000)));
                    }
                    session.OnPacket(raw, "replay");
                });
                replayState = $"replay finished ({n:N0} packets)";
                Log(replayState + " · press q + Enter to quit");
                if (overlayPng is not null)
                {
                    OverlayRenderer.SavePng(overlayPng, engine.Snapshot() with { RequireCubeKeys = settings.RequireCubeKeys },
                        settings.OverlayRangeM);
                    Log($"overlay frame: {overlayPng}");
                }
                hub.Kick();
            });
        }

        while (!stop.Wait(15_000))
        {
            var s = engine.Snapshot();
            var visible = s.Cubes.Count(c => c.Status == nameof(CubeStatus.Visible));
            Log($"{(sniffer?.Status ?? replayState)} · frames {s.Frames:N0} · self {s.SelfId?.ToString() ?? "?"}" +
                $"{(s.Self is { } f ? $" (fix {f.AgeMs / 1000} s old)" : "")} · cubes {visible} visible / {s.Cubes.Count} listed" +
                $" · enemies {s.Players.Count(p => p.IsEnemy == true)} (own faction {s.OwnFaction})" +
                (s.Warnings.Count > 0 ? $" · WARN {string.Join(" | ", s.Warnings)}" : ""));
        }

        var shutdown = Stopwatch.StartNew();
        var steps = new List<string>();
        void Step(string name, Action action)
        {
            var t = shutdown.ElapsedMilliseconds;
            action();
            steps.Add($"{name} {shutdown.ElapsedMilliseconds - t} ms");
        }
        Step("overlay", () =>
        {
            overlayKeys?.Dispose();
            overlay?.Shutdown();
            CubeSound.Close();
        });
        Step("capture", () =>
        {
            sniffer?.Stop();
            sniffer?.Dispose();
            SaveZoneContext();
            engine.FlushCombatJournal();
            SetNetworkDebug(false);
        });
        Step("web", () =>
        {
            closing.Cancel();
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2)); // never the default 30 s
            try
            {
                app.StopAsync(grace.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                // the grace period is over; the process ends anyway
            }
        });
        Step("session", () => session.Finish(dir is null ? null : Path.Combine(dir, "census.json")));
        Log($"shutdown in {shutdown.ElapsedMilliseconds} ms ({string.Join(", ", steps)})");
        if (dir is not null) Console.WriteLine($"session: {dir}");
        return 0;
    }

    private static void Log(string message) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");

    /// <summary>Waits until the other radar releases the single-instance lock (or ends without releasing it).</summary>
    private static bool WaitFor(Mutex instance, TimeSpan timeout)
    {
        try
        {
            return instance.WaitOne(timeout);
        }
        catch (AbandonedMutexException)
        {
            return true; // the old process ended while holding it; the lock is ours now
        }
    }

    /// <summary>Overlay-only mode: no console window; everything that would be printed goes to a log file.</summary>
    private static void HideConsole(string logPath)
    {
        var log = new StreamWriter(logPath, append: true) { AutoFlush = true };
        Console.SetOut(log);
        Console.SetError(log);
        var console = GetConsoleWindow();
        if (console != IntPtr.Zero) ShowWindow(console, 0); // SW_HIDE
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmdShow);

    internal static void TryOpen(string url)
    {
        try
        {
            Elevation.Open(url);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Console.WriteLine($"open {url} in a browser");
        }
    }

    /// <summary>Pushes the radar state to every connected browser: on change, and at least twice a second.</summary>
    private sealed class SnapshotHub : IDisposable
    {
        private readonly ConcurrentDictionary<Guid, WebSocket> _clients = new();
        private readonly SemaphoreSlim _kick = new(0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public SnapshotHub(Func<byte[]> snapshot) => _loop = Task.Run(() => Loop(snapshot));

        public Guid Add(WebSocket ws)
        {
            var id = Guid.NewGuid();
            _clients[id] = ws;
            Kick();
            return id;
        }

        public void Remove(Guid id) => _clients.TryRemove(id, out _);

        public void Kick()
        {
            if (_kick.CurrentCount == 0) _kick.Release();
        }

        private async Task Loop(Func<byte[]> snapshot)
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await Task.WhenAny(_kick.WaitAsync(_cts.Token), Task.Delay(500, _cts.Token));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                if (_clients.IsEmpty) continue;
                var bytes = snapshot();
                foreach (var (id, ws) in _clients)
                {
                    try
                    {
                        if (ws.State == WebSocketState.Open)
                            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, _cts.Token);
                    }
                    catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
                    {
                        _clients.TryRemove(id, out _);
                    }
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _loop.Wait(1_000); } catch (AggregateException) { }
            _cts.Dispose();
        }
    }
}
