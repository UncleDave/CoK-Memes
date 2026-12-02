using Discord;

namespace ChampionsOfKhazad.Bot;

public static class SlashCommands
{
    private static readonly string[] RaidAcknowledgements = ["More work?", "Right-o.", "Yes, milord.", "All right.", "Off I go, then!"];

    public static readonly SlashCommand Raids = new(
        new SlashCommandBuilder()
            .WithName("raids")
            .WithDescription("Clear the configured raid sign-up channels and create new raid sign-ups")
            .WithDefaultMemberPermissions(GuildPermission.Administrator)
            .Build(),
        command => new RaidsSlashCommandExecuted(command),
        command => command.RespondAsync(RandomUtils.PickRandom(RaidAcknowledgements), ephemeral: true)
    );

    public static readonly SlashCommand Suggest = new(
        new SlashCommandBuilder()
            .WithName("suggest")
            .WithDescription("Suggest a feature")
            .AddOption("suggestion", ApplicationCommandOptionType.String, "Your suggestion", true)
            .Build(),
        command => new SuggestSlashCommandExecuted(command),
        command => command.RespondAsync("Thanks for your suggestion!", ephemeral: true)
    );

    public static readonly SlashCommand Summarise = new(
        new SlashCommandBuilder().WithName("summarise").WithDescription("Summarise the last 50 messages in this channel").Build(),
        command => new SummariseSlashCommandExecuted(command),
        command => command.DeferAsync()
    );

    public static readonly SlashCommand[] GuildCommands = [Summarise, Raids];

    public static readonly SlashCommand Leaderboard = new(
        new SlashCommandBuilder()
            .WithName("leaderboard")
            .WithDescription("Show guild character or profession ranks")
            .AddOption("profession", ApplicationCommandOptionType.String, "Profession, specialisation, or skill-line ID")
            .AddOption(
                new SlashCommandOptionBuilder()
                    .WithName("page")
                    .WithDescription("Page number")
                    .WithType(ApplicationCommandOptionType.Integer)
                    .WithMinValue(1)
            )
            .Build(),
        command => new LeaderboardSlashCommandExecuted(command),
        command => command.DeferAsync()
    );

    public static readonly SlashCommand Character = new(
        new SlashCommandBuilder()
            .WithName("character")
            .WithDescription("Show a WoW: Forever guild character sheet")
            .AddOption(
                CharacterSlashCommand.NameOption,
                ApplicationCommandOptionType.String,
                "Character name",
                isRequired: true,
                isAutocomplete: true
            )
            .Build(),
        command => new CharacterSlashCommandExecuted(command),
        command => command.DeferAsync()
    );

    private static readonly SlashCommand[] RosterCommands = [Leaderboard, Character];

    public static readonly SlashCommand[] GlobalCommands = [Suggest];

    public static readonly SlashCommand[] All = GuildCommands.Concat(GlobalCommands).Concat(RosterCommands).ToArray();

    internal static async Task RegisterGuildCommandsAsync(IGuild guild, bool rosterEnabled = false)
    {
        foreach (var command in rosterEnabled ? GuildCommands.Concat(RosterCommands) : GuildCommands)
            await guild.CreateApplicationCommandAsync(command.Properties);

        if (!rosterEnabled)
        {
            foreach (var command in await guild.GetApplicationCommandsAsync())
            {
                if (
                    command.Type == ApplicationCommandType.Slash
                    && RosterCommands.Any(rosterCommand => rosterCommand.Properties.Name.Value == command.Name)
                )
                    await command.DeleteAsync();
            }
        }
    }
}
