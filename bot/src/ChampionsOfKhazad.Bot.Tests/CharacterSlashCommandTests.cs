using ChampionsOfKhazad.Bot.Roster;
using Discord;
using Microsoft.Extensions.Logging.Abstractions;
using static ChampionsOfKhazad.Bot.Tests.DiscordConversationFixture;
using static ChampionsOfKhazad.Bot.Tests.RosterFixture;

namespace ChampionsOfKhazad.Bot.Tests;

public class CharacterSlashCommandTests
{
    [Fact]
    public async Task OverviewShowsTheExactCharactersPortraitClassAndKnownProfessionRanks()
    {
        using var fixture = new RosterFixture();
        fixture.Source.Portrait = new("https://render.worldofwarcraft.com/forever-eu/character/7/1001-avatar.jpg");
        var professions = Professions(300);
        var member = Character(
            level: 60,
            professions: professions with
            {
                Skills =
                [
                    Professions(null, id: "356", name: "Fishing").Skills.Single(),
                    Professions(225, id: "185", name: "Cooking").Skills.Single() with
                    {
                        MaxSkill = null,
                    },
                    Professions(300, id: "186", name: "Mining").Skills.Single(),
                    Professions(300, id: "129", name: "First Aid").Skills.Single(),
                    .. professions.Skills,
                ],
            }
        ) with
        {
            ClassName = "Shaman",
        };
        var similarName = Character("2", last: "Ironhide Junior");
        fixture.SetMembers(similarName, member);
        await fixture.Refresh();
        var professionCheck = fixture.Clock.Now;
        fixture.Advance();
        fixture.SetMembers(similarName, member with { Professions = null });
        await fixture.Refresh();

        var (text, overview) = await RunCommandAsync(fixture, "  borin IRONHIDE  ");
        Assert.Null(text);
        var embed = Assert.IsType<Embed>(overview, exactMatch: false);
        Assert.Equal("Borin Ironhide", embed.Title);
        Assert.Equal("**Level 60 Shaman**", embed.Description);
        Assert.Equal(new Color(0x0070DEu), embed.Color);
        Assert.Equal(fixture.Source.Portrait.AbsoluteUri, embed.Thumbnail?.Url);
        Assert.Equal("Mock roster", embed.Author?.Name);
        Assert.Equal("Last checked", embed.Footer?.Text);
        Assert.Equal(professionCheck, embed.Timestamp);
        Assert.Collection(
            embed.Fields,
            primary =>
            {
                Assert.Equal("Primary professions", primary.Name);
                Assert.False(primary.Inline);
                Assert.Equal(["`300/300` 🧪 **Alchemy**", "`300/300` ⛏️ **Mining**"], primary.Value.Split('\n'));
            },
            secondary =>
            {
                Assert.Equal("Secondary professions", secondary.Name);
                Assert.False(secondary.Inline);
                Assert.Equal(["`225` 🍳 **Cooking**", "`300/300` 🩹 **First Aid**", "`Unknown` 🎣 **Fishing**"], secondary.Value.Split('\n'));
            }
        );
        Assert.Equal(2, fixture.Source.RosterReads);
        Assert.Equal(0, fixture.Source.ProfessionReads);
        Assert.Equal(1, fixture.Source.PortraitReads);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5301)]
    public async Task CharacterSheetShowsTheSpecializationWithTheBaseProfessionGroupIconAndRank(int? unlockQuestId)
    {
        using var fixture = new RosterFixture();
        var professions = Professions(265, id: "164", name: "Blacksmithing");
        fixture.SetMembers(
            Character(professions: professions with { Skills = [professions.Skills[0] with { Specialization = new("Armorsmith", unlockQuestId) }] })
        );
        await fixture.Refresh();

        var (text, overview) = await RunCommandAsync(fixture);

        Assert.Null(text);
        var embed = Assert.IsType<Embed>(overview, exactMatch: false);
        var field = Assert.Single(embed.Fields);
        Assert.Equal("Primary professions", field.Name);
        Assert.Equal("`265/300` 🔨 **Armorsmithing**", field.Value);
    }

    [Theory]
    [InlineData(true, "No professions recorded.")]
    [InlineData(false, "Not available.")]
    [InlineData(null, "Not available.")]
    public async Task MissingPortraitDoesNotHideAnOverviewAndUnknownProfessionsDoNotLookEmpty(bool? complete, string expected)
    {
        using var fixture = new RosterFixture();
        fixture.Source.PortraitFailure = new IOException("Media unavailable");
        fixture.SetMembers(Character(professions: complete is { } value ? new() { Complete = value } : null));
        await fixture.Refresh();

        var (text, overview) = await RunCommandAsync(fixture, "ironhide");
        Assert.Null(text);
        var embed = Assert.IsType<Embed>(overview, exactMatch: false);
        Assert.Equal("Borin Ironhide", embed.Title);
        Assert.Null(embed.Thumbnail);
        Assert.Equal(expected, Assert.Single(embed.Fields).Value);
        Assert.Equal(fixture.Clock.Now, embed.Timestamp);
    }

    [Fact]
    public async Task FailedChecksKeepTheLastKnownStatsWithOneWarning()
    {
        using var fixture = new RosterFixture();
        fixture.Source.HasSeparateProfessionRequests = true;
        fixture.Source.Professions["id:1"] = Professions(150);
        await fixture.Refresh();
        fixture.Advance(600);
        fixture.Source.ProfessionFailure = new IOException("Profession feed unavailable");
        await fixture.Refresh();
        var professionCheck = fixture.Clock.Now;
        fixture.Advance();
        fixture.Source.Failure = new IOException("Roster feed unavailable");
        await Assert.ThrowsAsync<IOException>(fixture.Refresh);

        var (_, overview) = await RunCommandAsync(fixture);
        var embed = Assert.IsType<Embed>(overview, exactMatch: false);
        Assert.Contains("Roster and profession checks failed. Showing retained data.", embed.Description);
        Assert.Equal("`150/300` 🧪 **Alchemy**", Assert.Single(embed.Fields).Value);
        Assert.Equal(professionCheck, embed.Timestamp);
    }

    [Fact]
    public async Task NameChoicesResolveDuplicateNamesAndCannotSwitchToAReplacementCharacter()
    {
        using var fixture = new RosterFixture();
        var warrior = Character();
        var mage = Character("2", level: 27) with { ClassName = "Mage" };
        fixture.SetMembers(warrior, mage);
        await fixture.Refresh();

        var (ambiguous, noEmbed) = await RunCommandAsync(fixture);
        Assert.Contains("More than one character matches", ambiguous);
        Assert.Null(noEmbed);
        Assert.Equal(0, fixture.Source.PortraitReads);

        var choices = await CharacterSlashCommand.CompleteNameAsync(fixture.Queries, 50, "borin", fixture.Token);
        Assert.Equal(2, choices.Length);
        var choice = Assert.Single(choices, item => item.Name == "Borin Ironhide · 2");
        var selection = Assert.IsType<string>(choice.Value);
        var (_, embed) = await RunCommandAsync(fixture, selection);
        Assert.StartsWith("**Level 27 Mage**", embed?.Description);

        fixture.Advance();
        fixture.SetMembers(warrior);
        await fixture.Refresh();
        var (notFound, departed) = await RunCommandAsync(fixture, selection);
        Assert.Contains("No current guild character matches", notFound);
        Assert.Null(departed);
        Assert.Equal(1, fixture.Source.PortraitReads);
    }

    [Fact]
    public async Task OutOfGuildUncollectedEmptyAndFailedRosterRepliesDoNotInventCharacterData()
    {
        using var fixture = new RosterFixture();
        Assert.Equal(("Character sheets are not available here.", null), await RunCommandAsync(fixture, guildId: 51));
        Assert.Equal(0, fixture.Store.Reads);
        Assert.Equal(("No guild roster has been collected yet.", null), await RunCommandAsync(fixture));

        fixture.Source.Failure = new IOException("Roster unavailable");
        await Assert.ThrowsAsync<IOException>(fixture.Refresh);
        Assert.Equal(("The roster refresh failed; no collected roster is available yet.", null), await RunCommandAsync(fixture));

        fixture.Source.Failure = null;
        fixture.SetMembers();
        await fixture.Refresh();
        Assert.Equal(("The collected guild roster is empty.", null), await RunCommandAsync(fixture));

        fixture.Store.FailReads = true;
        Assert.Equal(("The character lookup failed. Try again later.", null), await RunCommandAsync(fixture));
        Assert.Equal(0, fixture.Source.PortraitReads);
    }

    [Fact]
    public async Task LongRosterTextIsEscapedAndFitsInTheEmbed()
    {
        using var fixture = new RosterFixture();
        var longName = new string('*', 100);
        var skills = Enumerable
            .Range(1, 30)
            .Select(index => Professions(id: index.ToString(), name: $"@everyone {index} {new string('_', 80)}").Skills.Single())
            .ToArray();
        fixture.SetMembers(Character(first: longName, last: longName, professions: new() { Complete = true, Skills = skills }));
        await fixture.Refresh();

        var (_, overview) = await RunCommandAsync(fixture, $"{longName} {longName}");
        var embed = Assert.IsType<Embed>(overview, exactMatch: false);
        Assert.StartsWith(@"\*\*", embed.Title);
        Assert.InRange(embed.Title.Length, 1, EmbedBuilder.MaxTitleLength);
        var field = Assert.Single(embed.Fields);
        Assert.Equal("Other professions", field.Name);
        Assert.StartsWith("`74/300` 🔹 **@\u200beveryone", field.Value);
        Assert.Contains(@"\_\_", field.Value);
        Assert.InRange(field.Value.Length, 1, EmbedFieldBuilder.MaxFieldValueLength);
        Assert.EndsWith("**\n…", field.Value);
    }

    private static async Task<(string? Text, Embed? Embed)> RunCommandAsync(RosterFixture fixture, string name = "Borin Ironhide", ulong guildId = 50)
    {
        var option = Stub<IApplicationCommandInteractionDataOption>(
            (method, _) =>
                method.Name switch
                {
                    "get_Name" => "name",
                    "get_Value" => name,
                    _ => throw new NotSupportedException(method.Name),
                }
        );
        var data = Stub<IApplicationCommandInteractionData>(
            (method, _) => method.Name == "get_Options" ? new[] { option } : throw new NotSupportedException(method.Name)
        );
        var replies = new List<(string?, Embed?)>();
        var command = Stub<ISlashCommandInteraction>(
            (method, args) =>
            {
                if (method.Name == "get_Data")
                    return data;
                if (method.Name == "get_GuildId")
                    return guildId;
                Assert.Equal("FollowupAsync", method.Name);
                var parameters = method.GetParameters();
                object? Argument(string argument) => args![Array.FindIndex(parameters, parameter => parameter.Name == argument)];
                Assert.Same(AllowedMentions.None, Argument("allowedMentions"));
                replies.Add(((string?)Argument("text"), (Embed?)Argument("embed")));
                return Task.FromResult<IUserMessage>(null!);
            }
        );
        await new CharacterSlashCommand(NullLogger<CharacterSlashCommand>.Instance, fixture.Queries).HandleAsync(command, fixture.Token);
        return Assert.Single(replies);
    }
}
