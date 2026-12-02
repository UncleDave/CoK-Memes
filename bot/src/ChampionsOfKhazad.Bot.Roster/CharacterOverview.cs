namespace ChampionsOfKhazad.Bot.Roster;

public record CharacterOverview
{
    public string Status { get; init; } = "ok";
    public bool IsMock { get; init; }
    public string GuildName { get; init; } = "";
    public DateTime? CheckedAtUtc { get; init; }
    public bool LastRefreshFailed { get; init; }
    public RosterCharacter? Character { get; init; }
    public Uri? PortraitUrl { get; init; }
    public CharacterTalents? Talents { get; init; }
}
