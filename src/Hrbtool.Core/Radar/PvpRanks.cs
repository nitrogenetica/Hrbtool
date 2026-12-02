namespace Hrbtool.Core.Radar;

public static class PvpRanks
{
    private static readonly string[] Soldiers = ["First", "Second", "Third", "Fourth", "Fifth", "Sixth", "Seventh", "Eighth", "Ninth"];

    private static readonly string[] HighRanks = ["Supreme Commander", "Commander", "Marshal", "General", "5-Star Officer", "4-Star Officer", "3-Star Officer", "2-Star Officer", "1-Star Officer"];

    public static bool IsGeneralOrHigher(uint? code) => code is >= 1 and <= 4;

    public static bool IsOfficer(uint? code) => code is >= 1 and <= 9;

    public static bool IsVerified(uint? code) => code is 19 or 17 or 16 or 15 or 14 or 7;

    /// <summary>Single-character map badge: soldier class, not the wire rank code. Unknown/officer codes never masquerade
    /// as soldier classes. The full label and its verification state remain in the contact list.</summary>
    public static string Symbol(uint? code) => code switch
    {
        19 => "T",
        >= 1 and <= 9 => "★",
        >= 10 and <= 18 => (code.Value - 9).ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => "?",
    };

    public static string? Name(uint? code) => code switch
    {
        19 => "Trainee",
        >= 10 and <= 18 => Soldiers[(int)code.Value - 10] + "-Class Soldier",
        >= 1 and <= 9 => HighRanks[(int)code.Value - 1],
        _ => null,
    };
}
