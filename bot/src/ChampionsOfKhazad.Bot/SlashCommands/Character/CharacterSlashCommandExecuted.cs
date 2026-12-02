using Discord.WebSocket;

namespace ChampionsOfKhazad.Bot;

public record CharacterSlashCommandExecuted(SocketSlashCommand Command) : SlashCommandExecuted(Command);
