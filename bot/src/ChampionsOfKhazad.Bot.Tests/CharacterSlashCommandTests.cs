using ChampionsOfKhazad.Bot.GenAi;
using ChampionsOfKhazad.Bot.Roster;
using Discord;
using Microsoft.Extensions.Logging.Abstractions;
using static ChampionsOfKhazad.Bot.Tests.DiscordConversationFixture;
using static ChampionsOfKhazad.Bot.Tests.RosterFixture;

namespace ChampionsOfKhazad.Bot.Tests;

public class CharacterSlashCommandTests
{
    [Fact]
    public async Task OverviewShowsTheExactCharacterAndUsesOnlyTheVisibleStatsForGrubsVerdict()
    {
        using var fixture = new RosterFixture();
        fixture.Source.Portrait = new("https://render.worldofwarcraft.com/forever-eu/character/7/1001-avatar.jpg");
        fixture.Source.TalentResponse = Task.FromResult<CharacterTalents?>(
            new([new("Enhancement", 31), new("Restoration", 20)], [new("Elemental", 31), new("Restoration", 20)])
        );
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
        var writer = new RecordingVerdictWriter(_ => Task.FromResult<string?>("That **Ironhide** deserves a toast, @everyone."));

        var (text, overview) = await RunCommandAsync(fixture, "  borin IRONHIDE  ", verdictWriter: writer);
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
            },
            talents =>
            {
                Assert.Equal("Talents", talents.Name);
                Assert.Equal("**Active:** `31` Enhancement · `20` Restoration\n**Alternate:** `31` Elemental · `20` Restoration", talents.Value);
            },
            verdict =>
            {
                Assert.Equal("Grub’s verdict", verdict.Name);
                Assert.Equal("*That \\*\\*Ironhide\\*\\* deserves a toast, @\u200beveryone.*", verdict.Value);
            }
        );
        var card = Assert.Single(writer.Cards);
        Assert.Equal("Borin Ironhide", card.Name);
        Assert.Equal("Level 60 Shaman", card.LevelAndClass);
        Assert.Equal(["Primary professions", "Secondary professions", "Talents"], card.Sections.Keys);
        Assert.All(embed.Fields.Take(3), field => Assert.Equal(field.Value, card.Sections[field.Name]));
        Assert.Equal(2, fixture.Source.RosterReads);
        Assert.Equal(0, fixture.Source.ProfessionReads);
        Assert.Equal(1, fixture.Source.PortraitReads);
        Assert.Equal(member.Key, Assert.Single(fixture.Source.TalentLookups));
    }

    [Fact]
    public async Task PriestSheetUsesNearWhiteInsteadOfDiscordsThemeDefault()
    {
        using var fixture = new RosterFixture();
        fixture.SetMembers(Character() with { ClassName = "Priest" });
        await fixture.Refresh();

        var (text, overview) = await RunCommandAsync(fixture);
        Assert.Null(text);
        Assert.Equal(new Color(0xFEFEFEu), Assert.IsType<Embed>(overview, exactMatch: false).Color);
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
        var writer = new RecordingVerdictWriter(_ => Task.FromResult<string?>("The armour's doing its share of the work."));

        var (text, overview) = await RunCommandAsync(fixture, "ironhide", verdictWriter: writer);
        Assert.Null(text);
        var embed = Assert.IsType<Embed>(overview, exactMatch: false);
        Assert.Equal("Borin Ironhide", embed.Title);
        Assert.Null(embed.Thumbnail);
        Assert.Equal(expected, embed.Fields[0].Value);
        Assert.Equal("Grub’s verdict", embed.Fields[1].Name);
        Assert.Equal(fixture.Clock.Now, embed.Timestamp);
        var card = Assert.Single(writer.Cards);
        if (complete is true)
            Assert.Equal(expected, card.Sections["Professions"]);
        else
            Assert.Empty(card.Sections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReportedSingleBuildDoesNotNeedAPortrait(bool empty)
    {
        using var fixture = new RosterFixture();
        fixture.Source.PortraitFailure = new IOException("Media unavailable");
        fixture.Source.TalentResponse = Task.FromResult<CharacterTalents?>(new(empty ? [] : [new("@everyone *Arms*", 10)]));
        await fixture.Refresh();

        var (text, overview) = await RunCommandAsync(fixture);
        Assert.Null(text);
        var embed = Assert.IsType<Embed>(overview, exactMatch: false);
        Assert.Null(embed.Thumbnail);
        var field = Assert.Single(embed.Fields, field => field.Name == "Talents");
        Assert.Equal(empty ? "No points recorded." : "`10` @\u200beveryone \\*Arms\\*", field.Value);
    }

    [Fact]
    public async Task AnExpiredPortraitBudgetDoesNotStartAnotherProfileRequest()
    {
        using var fixture = new RosterFixture();
        fixture.Source.TalentResponse = Task.FromResult<CharacterTalents?>(new([new("Arms", 10)]));
        var portrait = new TaskCompletionSource<Uri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Source.ReadPortrait = _ => portrait.Task;
        await fixture.Refresh();

        var (text, overview) = await RunCommandAsync(fixture).WaitAsync(TimeSpan.FromSeconds(10), fixture.Token);
        Assert.Null(text);
        var embed = Assert.IsType<Embed>(overview, exactMatch: false);
        Assert.Null(embed.Thumbnail);
        Assert.Equal("Professions", Assert.Single(embed.Fields).Name);
        Assert.Empty(fixture.Source.TalentLookups);
        portrait.SetResult(null);
    }

    [Fact]
    public async Task AFailedTalentReadLeavesThePortraitAndStatsIntact()
    {
        using var fixture = new RosterFixture();
        fixture.Source.Portrait = new("https://render.worldofwarcraft.com/forever-eu/character/7/1001-avatar.jpg");
        fixture.Source.TalentResponse = Task.FromException<CharacterTalents?>(new IOException("Talent profile unavailable"));
        fixture.SetMembers(Character(professions: Professions(150)));
        await fixture.Refresh();

        var (text, overview) = await RunCommandAsync(fixture);
        Assert.Null(text);
        var embed = Assert.IsType<Embed>(overview, exactMatch: false);
        Assert.Equal(fixture.Source.Portrait.AbsoluteUri, embed.Thumbnail?.Url);
        Assert.Equal("`150/300` 🧪 **Alchemy**", Assert.Single(embed.Fields).Value);
        Assert.Equal(fixture.Clock.Now, embed.Timestamp);
        Assert.Single(fixture.Source.TalentLookups);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedOrMissingVerdictLeavesTheSheetIntact(bool writerFailed)
    {
        using var fixture = new RosterFixture();
        fixture.SetMembers(Character(professions: Professions(150)));
        await fixture.Refresh();
        var writer = new RecordingVerdictWriter(_ =>
            writerFailed ? Task.FromException<string?>(new IOException("Private provider detail")) : Task.FromResult<string?>(null)
        );

        var (text, overview) = await RunCommandAsync(fixture, verdictWriter: writer);
        Assert.Null(text);
        var embed = Assert.IsType<Embed>(overview, exactMatch: false);
        Assert.Equal("`150/300` 🧪 **Alchemy**", Assert.Single(embed.Fields).Value);
        Assert.Equal("Last checked", embed.Footer?.Text);
        Assert.Equal(fixture.Clock.Now, embed.Timestamp);
        Assert.Single(writer.Cards);
    }

    [Fact]
    public async Task ASlowVerdictDoesNotHoldUpTheSheetEvenIfTheWriterIgnoresCancellation()
    {
        using var fixture = new RosterFixture();
        await fixture.Refresh();
        var unfinished = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new RecordingVerdictWriter(_ => unfinished.Task);

        var (text, overview) = await RunCommandAsync(fixture, verdictWriter: writer).WaitAsync(TimeSpan.FromSeconds(10), fixture.Token);
        Assert.Null(text);
        Assert.Equal("Not available.", Assert.Single(Assert.IsType<Embed>(overview, exactMatch: false).Fields).Value);
        Assert.Single(writer.Cards);
        Assert.True(writer.Token.IsCancellationRequested);
        unfinished.SetResult(null);
    }

    [Fact]
    public async Task CancellingTheCommandCancelsTheVerdictAndDoesNotSendASheet()
    {
        using var fixture = new RosterFixture();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        await fixture.Refresh();
        var writer = new RecordingVerdictWriter(token =>
        {
            lifetime.Cancel();
            return Task.FromCanceled<string?>(token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunCommandAsync(fixture, verdictWriter: writer, cancellationToken: lifetime.Token)
        );
        Assert.Single(writer.Cards);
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
        var writer = new RecordingVerdictWriter(_ => throw new InvalidOperationException("No character card was shown."));
        Assert.Equal(("Character sheets are not available here.", null), await RunCommandAsync(fixture, guildId: 51, verdictWriter: writer));
        Assert.Equal(0, fixture.Store.Reads);
        Assert.Equal(("No guild roster has been collected yet.", null), await RunCommandAsync(fixture, verdictWriter: writer));

        fixture.Source.Failure = new IOException("Roster unavailable");
        await Assert.ThrowsAsync<IOException>(fixture.Refresh);
        Assert.Equal(
            ("The roster refresh failed; no collected roster is available yet.", null),
            await RunCommandAsync(fixture, verdictWriter: writer)
        );

        fixture.Source.Failure = null;
        fixture.SetMembers();
        await fixture.Refresh();
        Assert.Equal(("The collected guild roster is empty.", null), await RunCommandAsync(fixture, verdictWriter: writer));

        fixture.Store.FailReads = true;
        Assert.Equal(("The character lookup failed. Try again later.", null), await RunCommandAsync(fixture, verdictWriter: writer));
        Assert.Equal(0, fixture.Source.PortraitReads);
        Assert.Empty(writer.Cards);
        Assert.Empty(fixture.Source.TalentLookups);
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

    private static async Task<(string? Text, Embed? Embed)> RunCommandAsync(
        RosterFixture fixture,
        string name = "Borin Ironhide",
        ulong guildId = 50,
        ICharacterVerdictWriter? verdictWriter = null,
        CancellationToken? cancellationToken = null
    )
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
        await new CharacterSlashCommand(NullLogger<CharacterSlashCommand>.Instance, fixture.Queries, verdictWriter).HandleAsync(
            command,
            cancellationToken ?? fixture.Token
        );
        return Assert.Single(replies);
    }

    private sealed class RecordingVerdictWriter(Func<CancellationToken, Task<string?>> write) : ICharacterVerdictWriter
    {
        public List<CharacterVerdictCard> Cards { get; } = [];
        public CancellationToken Token { get; private set; }

        public Task<string?> WriteAsync(CharacterVerdictCard card, bool praise, CancellationToken cancellationToken)
        {
            Cards.Add(card);
            Token = cancellationToken;
            return write(cancellationToken);
        }
    }
}
