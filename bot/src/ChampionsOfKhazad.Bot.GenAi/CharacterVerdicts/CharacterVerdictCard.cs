namespace ChampionsOfKhazad.Bot.GenAi;

public sealed record CharacterVerdictCard(string Name, string LevelAndClass, IReadOnlyDictionary<string, string> Sections);
