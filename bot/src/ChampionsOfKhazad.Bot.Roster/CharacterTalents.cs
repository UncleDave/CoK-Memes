namespace ChampionsOfKhazad.Bot.Roster;

public sealed record CharacterTalents(TalentTreePoints[] Active, TalentTreePoints[]? Alternate = null);
