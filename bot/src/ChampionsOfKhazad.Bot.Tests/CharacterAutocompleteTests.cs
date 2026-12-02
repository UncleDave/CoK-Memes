using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static ChampionsOfKhazad.Bot.Tests.DiscordConversationFixture;
using static ChampionsOfKhazad.Bot.Tests.RosterFixture;

namespace ChampionsOfKhazad.Bot.Tests;

public class CharacterAutocompleteTests
{
    [Fact]
    public async Task SuggestionsUseOnlyCharacterNamesAndFitDiscordsLimitsWithoutReadingTheFullRoster()
    {
        using var fixture = new RosterFixture();
        var longName = new string('B', 98) + "😀";
        fixture.SetMembers([
            Character("exact", first: "Borin", last: "Ironhide"),
            Character("prefix", first: "Borin", last: "Ironhide Junior"),
            Character("contains", first: "A Borin", last: "Ironhide"),
            Character("long", first: "Borin Ironhide", last: longName),
            .. Enumerable.Range(0, 25).Select(index => Character($"extra{index}", first: "Z Borin", last: $"Ironhide {index:D2}")),
        ]);
        await fixture.Refresh();
        fixture.Store.FailReads = true;

        var choices = await CharacterSlashCommand.CompleteNameAsync(fixture.Queries, 50, " borin ironhide ", fixture.Token);
        Assert.Equal(25, choices.Length);
        Assert.Equal("Borin Ironhide", choices[0].Name);
        Assert.Equal("Borin Ironhide Junior", choices[2].Name);
        Assert.Equal("A Borin Ironhide", choices[3].Name);
        Assert.All(choices, result =>
        {
            Assert.InRange(result.Name.Length, 1, 100);
            Assert.InRange(Assert.IsType<string>(result.Value).Length, 1, 100);
        });
        Assert.Equal(1, fixture.Store.CharacterNameReads);
        Assert.Equal(1, fixture.Source.RosterReads);
        Assert.Equal(0, fixture.Source.ProfessionReads);
        Assert.Equal(0, fixture.Source.PortraitReads);
        Assert.Empty(fixture.Source.TalentLookups);
    }

    [Theory]
    [InlineData(false, true, 50UL, "name", "bor", false, 0)]
    [InlineData(true, false, 50UL, "name", "bor", false, 0)]
    [InlineData(true, true, 51UL, "name", "bor", false, 0)]
    [InlineData(true, true, null, "name", "bor", false, 0)]
    [InlineData(true, true, 50UL, "unrelated", "bor", false, 0)]
    [InlineData(true, true, 50UL, "name", "bo\nrin", false, 0)]
    [InlineData(true, true, 50UL, "name", "no match", false, 0)]
    [InlineData(true, true, 50UL, "name", "Warrior", false, 0)]
    [InlineData(true, true, 50UL, "name", "bor", true, 0)]
    [InlineData(true, true, 50UL, "name", "bor", false, 1)]
    public async Task BotRespondsOnceWithOnlyAvailableInScopeSuggestions(
        bool enabled,
        bool ready,
        ulong? guildId,
        string option,
        string input,
        bool storeFails,
        int expectedChoices
    )
    {
        using var fixture = new RosterFixture();
        await fixture.Refresh();
        fixture.Options.Enabled = enabled;
        fixture.Store.FailCharacterNameReads = storeFails;
        await using var client = new DiscordSocketClient();
        var guild = Stub<IGuild>((method, _) => method.Name == "get_Id" ? 50UL : throw new NotSupportedException(method.Name));
        var context = new BotContextProvider { IsReady = ready, BotContext = new BotContext(42, guild, client) };
        var bot = new BotService(
            client,
            NullLogger<BotService>.Instance,
            Options.Create(new BotOptions { Token = "unused", GuildId = 50 }),
            new NotificationQueue(Options.Create(new NotificationQueueOptions()), NullLogger<NotificationQueue>.Instance),
            context,
            fixture.Options,
            fixture.Queries
        );

        var replies = new List<AutocompleteResult[]>();
        var interaction = Stub<IAutocompleteInteraction>(
            (method, args) =>
            {
                if (method.Name == "get_GuildId")
                    return guildId;
                Assert.Equal("RespondAsync", method.Name);
                replies.Add(Assert.IsAssignableFrom<IEnumerable<AutocompleteResult>>(args![0]).ToArray());
                return Task.CompletedTask;
            }
        );

        await bot.RespondToCharacterAutocompleteAsync(interaction, option, input);
        var results = Assert.Single(replies);
        Assert.Equal(expectedChoices, results.Length);
        if (expectedChoices > 0)
            Assert.Equal("Borin Ironhide", results[0].Name);
    }
}
