namespace ChampionsOfKhazad.Bot.Roster;

public sealed record ProfessionSpecialization(string Name, int? UnlockQuestId = null)
{
    public const int MinimumQuestSkill = 200;

    public string DisplayName => NormalizeName(Name);

    internal static string NormalizeName(string name) =>
        name.ToUpperInvariant() switch
        {
            "ARMORSMITH" or "ARMORSMITHING" or "ARMOURSMITH" or "ARMOURSMITHING" => "Armorsmithing",
            "WEAPONSMITH" or "WEAPONSMITHING" => "Weaponsmithing",
            "GNOMISH ENGINEER" or "GNOMISH ENGINEERING" => "Gnomish Engineering",
            "GOBLIN ENGINEER" or "GOBLIN ENGINEERING" => "Goblin Engineering",
            _ => name,
        };
}
