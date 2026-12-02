using System.Drawing;
using Hrbtool.Core.Radar;

namespace Hrbtool.Cli;

internal static class PlayerColors
{
    // Rank codes 1 through 9, from Supreme Commander down to 1-Star Officer.
    private static readonly Color[] OfficerColors =
    [
        Color.FromArgb(255, 51, 58), Color.FromArgb(255, 70, 50), Color.FromArgb(255, 89, 42),
        Color.FromArgb(255, 108, 35), Color.FromArgb(255, 128, 28), Color.FromArgb(255, 149, 25),
        Color.FromArgb(255, 171, 26), Color.FromArgb(255, 196, 31), Color.FromArgb(255, 225, 49)
    ];

    public static float Pulse(long timeMs) => (float)(0.5 - 0.5 * Math.Cos(timeMs % 1050 * (2 * Math.PI / 1050)));

    public static Color For(PlayerView player, float pulse, Color fallback) =>
        player.IsXform ? Color.FromArgb(255, (int)(42 + 122 * pulse), (int)(30 + 10 * pulse)) :
        player.RankCode is >= 1 and <= 9 ? OfficerColors[(int)player.RankCode.Value - 1] : fallback;
}
