namespace ChampionsOfKhazad.Bot.GenAi;

public interface ICharacterVerdictWriter
{
    Task<string?> WriteAsync(CharacterVerdictCard card, bool praise, CancellationToken cancellationToken);
}
