using System.Text.Json;

namespace Hrbtool.Cli;

/// <summary>Per-user radar settings in <c>data/settings.json</c>: north axis, sound, overlay and update check.</summary>
internal sealed class RadarSettings
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep "+y" readable
    };
    private readonly object _gate = new();
    private string _path = "";

    public string? North { get; set; }
    /// <summary>Auto uses self identity; manual selection works when starting mid-session.</summary>
    public string OwnFaction { get; set; } = "Asmodian";
    public int ArrowVerticalOffset { get; set; } = 80;
    public bool SortOfficerArrowsByDistance { get; set; }
    public bool RotateRadarWithCamera { get; set; }
    public bool ShowEnemies { get; set; } = true;
    public bool ShowPlayerList { get; set; } = true;
    public bool ShowRankPoints { get; set; } = true;
    public bool ShowRankPointsToday { get; set; }
    public bool ShowCombatToday { get; set; }
    public bool ShowRankPointPopups { get; set; }
    public int? CombatPopupX { get; set; }
    public int? CombatPopupY { get; set; }
    public int? OverlayX { get; set; }
    public int? OverlayY { get; set; }
    public bool ShowBuffOverlay { get; set; }
    public bool ShowSpawnGridOverlay { get; set; }
    public bool ShowLudraSafeTile { get; set; }
    public int? SpawnGridOverlayX { get; set; }
    public int? SpawnGridOverlayY { get; set; }
    public int? BuffOverlayX { get; set; }
    public int? BuffOverlayY { get; set; }
    public int? ControlOverlayX { get; set; }
    public int? ControlOverlayY { get; set; }
    public bool OverlayVisible { get; set; } = true;
    public int OverlayRangeM { get; set; } = 120;
    /// <summary>Hide the overlay while the mouse cursor is visible (in-game menus / UI mode).</summary>
    public bool OverlayHideInMenus { get; set; } = true;
    /// <summary>Show the overlay only while AION 2 is the foreground window.</summary>
    public bool OverlayOnlyWhenGameFocused { get; set; } = true;
    /// <summary>Restart the overlay with admin rights, so Alt (cursor in the game) is not taken for a menu (see Elevation).</summary>
    public bool OverlayAdminRights { get; set; } = true;
    public int OverlayScalePct { get; set; } = 100;
    /// <summary>Opacity of the radar itself (header and map), 40–100 %.</summary>
    public int OverlayOpacityPct { get; set; } = 90;
    /// <summary>Opacity of the enemy name list below the radar, 40–100 %; null (settings from before the split) = like the radar.</summary>
    public int? OverlayListOpacityPct { get; set; }
    /// <summary>What the overlay shows: "radar" (the mini radar), "arrow" (a green arrow over the character) or "both".</summary>
    public string OverlayMode { get; set; } = "radar";
    /// <summary>Screen position of the arrow's centre; null = above the character (middle of the game window, 40 % down).</summary>
    public bool AutoRiftFilter { get; set; } = true;
    public bool ShowOnlyOfficers { get; set; } = true;
    public bool ShowCubeArrow { get; set; } = true;
    public bool RequireCubeKeys { get; set; } = true;
    public System.Drawing.Point? CubeArrowCentre { get; set; }
    public bool TargetHpEnabled { get; set; } = true;
    // Keep the existing settings key for the all-maps option.
    public bool ShowEnemyStats { get; set; }
    public System.Drawing.Point? EnemyStatsCentre { get; set; }
    public int? ArrowX { get; set; }
    public int? ArrowY { get; set; }
    public int ArrowScalePct { get; set; } = 100;
    /// <summary>Opacity of the arrow, 40–100 %.</summary>
    public int ArrowOpacityPct { get; set; } = 90;
    /// <summary>
    /// Minimap centre (distance from the right and top edge of the game window) and radius, as fractions of the game
    /// window height; null = AION 2's default layout (see MinimapHeading). Set by "Find minimap".
    /// </summary>
    public double? MinimapRight { get; set; }
    public double? MinimapTop { get; set; }
    public double? MinimapRadius { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool ShowsRadar => OverlayMode != "arrow";

    [System.Text.Json.Serialization.JsonIgnore]
    public bool ShowsArrow => OverlayMode is "arrow" or "both";
    /// <summary>Sound when a new cube appears.</summary>
    public string? CubeSoundFile { get; set; }
    public string? XformSoundFile { get; set; }
    public string? DefenseSoundFile { get; set; }
    public string? ImmortalitySoundFile { get; set; }
    public System.Collections.Concurrent.ConcurrentDictionary<string, string> KillstreakSoundFiles { get; set; } = new();

    public string? GetKillstreakSound(string cue) =>
        KillstreakSoundFiles?.TryGetValue(cue, out var path) == true ? path : null;

    public void SetKillstreakSound(string cue, string? path)
    {
        KillstreakSoundFiles ??= new();
        if (path is null) KillstreakSoundFiles.TryRemove(cue, out _);
        else KillstreakSoundFiles[cue] = path;
    }
    public bool XformSoundEnabled { get; set; } = true;
    public bool DefenseSoundEnabled { get; set; } = true;
    public bool ImmortalitySoundEnabled { get; set; } = true;
    public bool KillstreakSoundsEnabled { get; set; }
    public bool CubeSoundEnabled { get; set; } = true;
    public bool SoundEnabled { get; set; } = true;
    /// <summary>Optional .wav played instead of the beep.</summary>
    public string? SoundFile { get; set; }
    /// <summary>Volume of the sound, 5–100 %.</summary>
    public int SoundVolumePct { get; set; } = 80;
    /// <summary>Look for a newer version on GitHub at start and every 6 hours (single exe only, see Updater).</summary>
    public bool UpdateCheckEnabled { get; set; } = true;

    public static RadarSettings Load(string path)
    {
        RadarSettings s;
        try
        {
            s = File.Exists(path) ? JsonSerializer.Deserialize<RadarSettings>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (JsonException)
        {
            s = new();
        }
        s._path = path;
        return s;
    }

    public void Save()
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(_path, JsonSerializer.Serialize(this, Json));
            }
            catch (IOException)
            {
                // settings are a convenience; never let them stop the radar
            }
        }
    }
}
