using Discord;

namespace ChampionsOfKhazad.Bot.Tests;

public class SlashCommandRegistrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RaidCommandIsRegisteredForGuildAdministrators(bool hasRaidCommand)
    {
        var created = new List<string>();
        var deleted = new List<string>();
        IApplicationCommand Command(string name, ApplicationCommandType type = ApplicationCommandType.Slash) =>
            DiscordConversationFixture.Stub<IApplicationCommand>(
                (method, _) =>
                {
                    if (method.Name == "DeleteAsync")
                    {
                        deleted.Add(name);
                        return Task.CompletedTask;
                    }
                    return method.Name switch
                    {
                        "get_Name" => name,
                        "get_Type" => type,
                        _ => throw new NotSupportedException(method.Name),
                    };
                }
            );
        var existing = new List<IApplicationCommand> { Command("summarise"), Command("other"), Command("raids", ApplicationCommandType.User) };
        if (hasRaidCommand)
            existing.Add(Command("raids"));
        var guild = DiscordConversationFixture.Stub<IGuild>(
            (method, args) =>
            {
                if (method.Name == "CreateApplicationCommandAsync")
                {
                    var properties = (SlashCommandProperties)args![0]!;
                    var name = properties.Name.Value;
                    if (name == "raids")
                        Assert.Equal(GuildPermission.Administrator, properties.DefaultMemberPermissions.Value);
                    created.Add(name);
                    return Task.FromResult(Command(name));
                }
                return method.Name == "GetApplicationCommandsAsync"
                    ? Task.FromResult<IReadOnlyCollection<IApplicationCommand>>(existing)
                    : throw new NotSupportedException(method.Name);
            }
        );

        await SlashCommands.RegisterGuildCommandsAsync(guild);

        Assert.Equal(["summarise", "raids"], created);
        Assert.Empty(deleted);
        Assert.DoesNotContain(SlashCommands.Raids, SlashCommands.GlobalCommands);
    }
}
