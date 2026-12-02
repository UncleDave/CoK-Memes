using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ChampionsOfKhazad.Bot.Roster;
using ChampionsOfKhazad.Bot.Roster.Blizzard;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace ChampionsOfKhazad.Bot.Tests;

public class BlizzardGuildRosterSourceTests
{
    private const string Roster = """
        {"guild":{"id":42,"name":"Crossroads Mega Chippy"},"members":[
          {"character":{"id":1001,"name":"Borin","surname":"Ironhide","level":19,"playable_class":{"id":1},
            "key":{"href":"https://eu.api.blizzard.com/profile/wow/character/borin-ironhide?namespace=profile-forever-eu"}}}
        ]}
        """;
    private const string Professions = """
        {"character":{"id":1001},"primaries":[{"profession":{"id":164,"name":"Blacksmithing"},
          "tiers":[{"tier":{"id":1},"skill_points":74,"max_skill_points":150}]}],
          "secondaries":[{"profession":{"id":185,"name":"Cooking"},"skill_points":0,"max_skill_points":75}]}
        """;
    private const string Specializations = """
        {"character":{"id":1001},"specialization_groups":[
          {"is_active":true,"specializations":[{"specialization_name":"Fury","spent_points":19}]}]}
        """;
    private const string AvatarUrl = "https://render.worldofwarcraft.com/forever-eu/character/7/1001-avatar.jpg";

    [Fact]
    public async Task ReadsTheReportedSpecializationFromThePrimaryProfessionWithoutAnotherRequest()
    {
        using var fixture = new Fixture
        {
            ProfessionJson = """
                {"character":{"id":1001},"primaries":[{"profession":{"id":202,"name":"Engineering"},
                  "specialization":{"name":"Goblin Engineer"},
                  "tiers":[{"tier":{"id":1},"skill_points":300,"max_skill_points":300}]}],"secondaries":[]}
                """,
        };
        var member = Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);
        var calls = fixture.Requests.Count;

        var skill = Assert.Single((await fixture.Source.GetProfessionsAsync(member, fixture.Token))!.Skills);

        Assert.Equal("Engineering", skill.Name);
        Assert.Equal(new ProfessionSpecialization("Goblin Engineer"), skill.Specialization);
        Assert.Equal(calls + 1, fixture.Requests.Count);
    }

    [Fact]
    public async Task UsesTheCompletedArmorsmithQuestWhenBlizzardDoesNotReportTheSpecialization()
    {
        using var fixture = new Fixture
        {
            ProfessionJson = """
                {"character":{"id":1001},"primaries":[{"profession":{"id":164,"name":"Blacksmithing"},
                  "tiers":[{"tier":{"id":1},"skill_points":265,"max_skill_points":300}]}],"secondaries":[]}
                """,
            CompletedQuestsJson = """{"character":{"id":1001},"quests":[{"id":5301,"name":"The Art of the Armorsmith"}]}""",
        };
        fixture.LastModified = fixture.Clock.Now;
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);

        await service.RefreshAsync(fixture.Token, force: true);
        memory.Store.States[service.ScopeId] = BsonSerializer.Deserialize<RosterState>(memory.Store.States[service.ScopeId].ToBson());
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(601);
        await service.RefreshAsync(fixture.Token, force: true);

        var member = Assert.Single(memory.Store.States[service.ScopeId].Characters);
        var skill = Assert.Single(member.Professions!.Skills);
        Assert.Equal(new ProfessionSpecialization("Armorsmith", 5301), skill.Specialization);
        Assert.Equal(265, skill.Skill);
        Assert.False(member.ProfessionRefreshFailed);
        Assert.Single(fixture.CompletedQuestRequests);
    }

    [Fact]
    public async Task RechecksUnchangedProfessionsForNewUnlocksWithoutAcceptingOlderQuestEvidence()
    {
        using var fixture = new Fixture
        {
            ProfessionJson = """
                {"character":{"id":1001},"primaries":[{"profession":{"id":164,"name":"Blacksmithing"},
                  "skill_points":265,"max_skill_points":300}],"secondaries":[]}
                """,
        };
        var originalTime = fixture.Clock.Now;
        fixture.LastModified = originalTime;
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);

        await service.RefreshAsync(fixture.Token, force: true);
        Assert.Null(Track().Specialization);

        fixture.NotModified = true;
        fixture.CompletedQuestsJson = """{"character":{"id":1001},"quests":[{"id":5301}]}""";
        fixture.CompletedQuestsLastModified = originalTime.AddMinutes(5);
        fixture.Clock.Now = originalTime.AddSeconds(601);
        await service.RefreshAsync(fixture.Token, force: true);
        Assert.Single(fixture.CompletedQuestRequests);

        fixture.Clock.Now = originalTime.AddHours(1);
        await service.RefreshAsync(fixture.Token, force: true);
        Assert.Equal(new("Armorsmith", 5301), Track().Specialization);
        Assert.Equal(originalTime.UtcDateTime, Track().ObservedAtUtc);

        fixture.CompletedQuestsJson = """{"character":{"id":1001},"quests":[]}""";
        fixture.CompletedQuestsLastModified = originalTime;
        fixture.Clock.Now = originalTime.AddHours(2);
        await service.RefreshAsync(fixture.Token, force: true);
        Assert.Equal(new("Armorsmith", 5301), Track().Specialization);
        Assert.Equal(3, fixture.CompletedQuestRequests.Count());
        Assert.Empty(memory.Notices.Items);

        ProfessionSkill Track() => Assert.Single(Assert.Single(memory.Store.States[service.ScopeId].Characters).Professions!.Skills);
    }

    [Fact]
    public async Task ANewQuestBranchReplacesThePreviousOneWithoutGuessingFromListOrder()
    {
        const string professionJson = """
            {"character":{"id":1001},"primaries":[{"profession":{"id":164,"name":"Blacksmithing"},
              "skill_points":265,"max_skill_points":300}],"secondaries":[]}
            """;
        using var fixture = new Fixture { ProfessionJson = professionJson };
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);

        await Observe("""[{"id":5301}]""");
        Assert.Equal(new("Armorsmith", 5301), Specialization());

        await Observe("""[{"id":5283},{"id":5301},{"id":5302}]""");
        Assert.Equal(new("Weaponsmith", 5302), Specialization());

        memory.Store.States[service.ScopeId] = BsonSerializer.Deserialize<RosterState>(memory.Store.States[service.ScopeId].ToBson());
        await Observe("""[{"id":5302},{"id":5301},{"id":5283}]""");
        Assert.Equal(new("Weaponsmith", 5302), Specialization());

        fixture.ProfessionJson = professionJson.Replace(
            "\"skill_points\":265",
            "\"specialization\":{\"name\":\"Armorsmith\"},\"skill_points\":265",
            StringComparison.Ordinal
        );
        await Observe("""[{"id":5302}]""");
        Assert.Equal(new("Armorsmith"), Specialization());
        Assert.Equal(3, fixture.CompletedQuestRequests.Count());
        Assert.Empty(memory.Notices.Items);

        async Task Observe(string quests)
        {
            fixture.Clock.Now = fixture.Clock.Now.AddSeconds(601);
            fixture.CompletedQuestsJson = $$"""{"character":{"id":1001},"quests":{{quests}}}""";
            await service.RefreshAsync(fixture.Token, force: true);
        }

        ProfessionSpecialization? Specialization() =>
            Assert.Single(Assert.Single(memory.Store.States[service.ScopeId].Characters).Professions!.Skills).Specialization;
    }

    [Theory]
    [InlineData(164, "[{\"id\":5284}]", "Weaponsmith")]
    [InlineData(202, "[{\"id\":3639}]", "Goblin Engineer")]
    [InlineData(202, "[{\"id\":3641},{\"id\":3643}]", "Gnomish Engineer")]
    [InlineData(164, "[{\"id\":5301},{\"id\":5302}]", null)]
    [InlineData(164, "[{\"id\":5306}]", null)]
    [InlineData(165, "[{\"id\":5145},{\"id\":5146},{\"id\":5148}]", null)]
    public async Task OnlyBranchSpecificUnambiguousUnlockEvidenceNamesASpecialization(int professionId, string quests, string? expected)
    {
        using var fixture = new Fixture
        {
            ProfessionJson = $$"""
                {"character":{"id":1001},"primaries":[{"profession":{"id":{{professionId}},"name":"Profession"},
                  "skill_points":265,"max_skill_points":300}],"secondaries":[]}
                """,
            CompletedQuestsJson = $$"""{"character":{"id":1001},"quests":{{quests}}}""",
        };
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);

        await service.RefreshAsync(fixture.Token, force: true);

        var skill = Assert.Single(Assert.Single(memory.Store.States[service.ScopeId].Characters).Professions!.Skills);
        Assert.Equal(expected, skill.Specialization?.Name);
        if (professionId == 165)
            Assert.Empty(fixture.CompletedQuestRequests);
    }

    [Theory]
    [InlineData(9999, false)]
    [InlineData(1001, true)]
    public async Task AnotherCharactersOrOlderQuestsDoNotSupplyARecordedUnlock(int owner, bool older)
    {
        using var fixture = new Fixture
        {
            ProfessionJson = """
                {"character":{"id":1001},"primaries":[{"profession":{"id":164,"name":"Blacksmithing"},
                  "skill_points":265,"max_skill_points":300}],"secondaries":[]}
                """,
            CompletedQuestsJson = $$"""{"character":{"id":{{owner}}},"quests":[{"id":5301}]}""",
        };
        if (older)
            fixture.CompletedQuestsLastModified = fixture.Clock.Now.AddMinutes(-1);
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);

        await service.RefreshAsync(fixture.Token, force: true);

        var member = Assert.Single(memory.Store.States[service.ScopeId].Characters);
        var skill = Assert.Single(member.Professions!.Skills);
        Assert.Null(skill.Specialization);
        Assert.Equal(265, skill.Skill);
        Assert.False(member.ProfessionRefreshFailed);
        Assert.Single(fixture.CompletedQuestRequests);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task QuestFailureKeepsBothMilestonesAndOnlySharedRateLimitsBlockOrdinaryReads(HttpStatusCode questStatus)
    {
        using var fixture = new Fixture
        {
            ProfessionJson = """
                {"primaries":[{"profession":{"id":164,"name":"Blacksmithing"},"skill_points":224,"max_skill_points":300}],"secondaries":[]}
                """,
        };
        fixture.RosterJson = TwoMemberRoster();
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);

        await service.RefreshAsync(fixture.Token, force: true);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(601);
        fixture.ProfessionJson = fixture.ProfessionJson.Replace("224", "225", StringComparison.Ordinal);
        fixture.CompletedQuestsStatus = questStatus;
        await service.RefreshAsync(fixture.Token, force: true);

        Assert.All(memory.Store.States[service.ScopeId].Characters, character =>
        {
            Assert.Equal(225, Assert.Single(character.Professions!.Skills).Skill);
            Assert.False(character.ProfessionRefreshFailed);
        });
        Assert.Equal(["id:1001", "id:1002"], memory.Notices.Items.Values.Select(notice => notice.CharacterKey).Order().ToArray());
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(61);
        var member = memory.Store.States[service.ScopeId].Characters[0];
        if (questStatus == HttpStatusCode.TooManyRequests)
        {
            await Assert.ThrowsAsync<BlizzardApiException>(() => service.RefreshAsync(fixture.Token, force: true));
            await Assert.ThrowsAsync<BlizzardApiException>(() => fixture.Source.GetCharacterTalentsAsync(member, fixture.Token));
        }
        else
        {
            await service.RefreshAsync(fixture.Token, force: true);
            Assert.NotNull(await fixture.Source.GetCharacterTalentsAsync(member, fixture.Token));
        }
    }

    [Theory]
    [InlineData("invalid JSON")]
    [InlineData("""{"character":{"id":0},"quests":[{"id":5301}]}""")]
    [InlineData("""{"_links":null,"character":{"id":1001},"quests":[{"id":5301}]}""")]
    public async Task InvalidQuestDocumentDoesNotHideAnotherCharactersUnlockOrBlockPortraits(string firstCharacterQuests)
    {
        using var fixture = new Fixture
        {
            RosterJson = TwoMemberRoster(),
            ProfessionJson = """
                {"primaries":[{"profession":{"id":164,"name":"Blacksmithing"},"skill_points":265,"max_skill_points":300}],"secondaries":[]}
                """,
            CompletedQuestsByPath = path =>
                path.Contains("/borin-ironhide/", StringComparison.Ordinal)
                    ? firstCharacterQuests
                    : """{"character":{"id":1002},"quests":[{"id":5301}]}""",
        };
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);

        await service.RefreshAsync(fixture.Token, force: true);

        var members = memory.Store.States[service.ScopeId].Characters;
        Assert.Null(Assert.Single(members[0].Professions!.Skills).Specialization);
        Assert.Equal(new("Armorsmith", 5301), Assert.Single(members[1].Professions!.Skills).Specialization);
        Assert.Equal(AvatarUrl, (await fixture.Source.GetCharacterPortraitAsync(members[0], fixture.Token))?.AbsoluteUri);
    }

    [Fact]
    public async Task CollectsKnownRecipesFromTieredAndUntieredProfessionsWithoutFollowingRecipeLinks()
    {
        using var fixture = new Fixture
        {
            // Recipe entries use the id/name/key shape observed in the live API on 7 November.
            ProfessionJson = """
                {"character":{"id":1001},"primaries":[{"profession":{"id":164,"name":"Blacksmithing"},
                  "tiers":[{"tier":{"id":1},"known_recipes":[{"id":1901,"name":"Test Bracers",
                    "key":{"href":"https://example.test/never-follow"}}]}]}],
                 "secondaries":[{"profession":{"id":185,"name":"Cooking"},
                  "known_recipes":[{"id":1902,"name":"Hot Lion Chops"}]}]}
                """,
        };
        var member = Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);
        var calls = fixture.Requests.Count;
        var professions = (await fixture.Source.GetProfessionsAsync(member, fixture.Token))!;
        Assert.Equal(2, professions.Skills.Length);
        Assert.Equal("1901", Assert.Single(professions.Skills[0].KnownRecipes!).Id);
        Assert.Equal("Hot Lion Chops", Assert.Single(professions.Skills[1].KnownRecipes!).Name);
        Assert.Null(professions.Skills[0].Skill);
        Assert.Equal(calls + 1, fixture.Requests.Count);
        Assert.DoesNotContain(fixture.Requests, request => request.Host == "example.test");
    }

    [Theory]
    [InlineData("{}", null)]
    [InlineData("{\"known_recipes\":[]}", 0)]
    [InlineData("{\"known_recipes\":[{\"id\":1902,\"name\":\"Hot Lion Chops\"}]}", 1)]
    public async Task MissingAndExplicitlyEmptyRecipeListsRemainDistinct(string values, int? count)
    {
        var entry = JsonNode.Parse(values)!;
        entry["profession"] = JsonNode.Parse("""{"id":185,"name":"Cooking"}""");
        using var fixture = new Fixture { ProfessionJson = new JsonObject { ["secondaries"] = new JsonArray(entry) }.ToJsonString() };
        var member = Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);
        var skill = Assert.Single((await fixture.Source.GetProfessionsAsync(member, fixture.Token))!.Skills);
        if (count is null)
            Assert.Null(skill.KnownRecipes);
        else
            Assert.Equal(count, skill.KnownRecipes!.Length);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[{\"id\":0,\"name\":\"Invalid\"}]")]
    [InlineData("[{\"id\":1}]")]
    [InlineData("[{\"id\":1,\"name\":\" \"}]")]
    [InlineData("[{\"id\":1,\"name\":\"One\"},{\"id\":1,\"name\":\"Duplicate\"}]")]
    public async Task MalformedRecipeListsFailOptionalRefreshWithoutLosingPriorRecipesOrLevels(string recipes)
    {
        using var fixture = new Fixture
        {
            ProfessionJson = """
                {"primaries":[{"profession":{"id":164,"name":"Blacksmithing"},"skill_points":74,
                  "known_recipes":[{"id":1,"name":"Test Bracers"}]}],"secondaries":[]}
                """,
        };
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);
        await service.RefreshAsync(fixture.Token, force: true);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(601);
        var root = JsonNode.Parse(fixture.ProfessionJson)!;
        root["primaries"]![0]!["known_recipes"] = JsonNode.Parse(recipes);
        fixture.ProfessionJson = root.ToJsonString();
        fixture.RosterJson = Roster.Replace("\"level\":19", "\"level\":20", StringComparison.Ordinal);
        await service.RefreshAsync(fixture.Token, force: true);
        var retained = Assert.Single(memory.Store.States[service.ScopeId].Characters);
        Assert.True(retained.ProfessionRefreshFailed);
        Assert.Equal("Test Bracers", Assert.Single(Assert.Single(retained.Professions!.Skills).KnownRecipes!).Name);
        Assert.Equal(20, retained.Level);
        Assert.Equal("level", Assert.Single(memory.Notices.Items.Values).TrackKey);
    }

    [Fact]
    public async Task LiveSourceUsesRealmlessRoutesOAuthSurnameAndStaticClassNames()
    {
        using var fixture = new Fixture();
        var roster = await fixture.Source.GetRosterAsync(fixture.Token);
        var character = Assert.Single(roster.Characters);
        Assert.False(fixture.Source.IsMock);
        Assert.True(roster.Complete);
        Assert.Equal("42", roster.GuildId);
        Assert.Equal("Borin Ironhide", character.FullName);
        Assert.Equal("Warrior", character.ClassName);
        Assert.Equal("1001", character.Id);
        Assert.Equal(fixture.Clock.Now.UtcDateTime, roster.ObservedAtUtc);
        var professions = await fixture.Source.GetProfessionsAsync(character, fixture.Token);
        Assert.True(professions!.Complete);
        Assert.Equal(["Blacksmithing", "Cooking"], professions.Skills.Select(skill => skill.Name).ToArray());
        Assert.Equal(0, professions.Skills[1].Skill);
        Assert.Equal("1", professions.Skills[0].Tier);
        Assert.Equal(1, fixture.OAuthCalls);
        Assert.Contains(fixture.Requests, request =>
            request.Path == "/data/wow/guild/crossroads-mega-chippy/roster" && request.Query.Contains("profile-forever-eu")
        );
        Assert.Contains(fixture.Requests, request => request.Path == "/data/wow/playable-class/index" && request.Query.Contains("static-forever-eu"));
        Assert.Contains(fixture.Requests, request => request.Path == "/profile/wow/character/borin-ironhide/professions");
        Assert.All(fixture.Requests.Where(request => request.Path != "/token"), request =>
        {
            Assert.Equal("eu.api.blizzard.com", request.Host);
            Assert.Equal("Bearer", request.Scheme);
            Assert.DoesNotContain("private-token", request.Query);
        });
    }

    [Theory]
    [InlineData(true, "/profile/wow/character/roster-slug/specializations")]
    [InlineData(false, "/profile/wow/character/borin-ironhide/specializations")]
    public async Task ReadsActiveAndAlternateTalentBuildsUsingTheRosterLinkOrFallback(bool hasLink, string expectedPath)
    {
        var roster = JsonNode.Parse(Roster)!;
        var character = roster["members"]![0]!["character"]!.AsObject();
        if (hasLink)
            character["key"]!["href"] = "https://eu.api.blizzard.com/profile/wow/character/roster-slug?ignored=1";
        else
            character.Remove("key");
        using var fixture = new Fixture
        {
            RosterJson = roster.ToJsonString(),
            TalentsJson = """
                {"character":{"id":1001},"specialization_groups":[
                  {"is_active":false,"specializations":[{"specialization_name":"Protection","spent_points":45}]},
                  {"is_active":true,"specializations":[
                    {"specialization_name":"Fury","spent_points":19,"talents":[{"talent_rank":1,"key":{"href":"https://example.test/talent"}}]},
                    {"specialization_name":"Arms","spent_points":0}]}]}
                """,
        };
        IGuildRosterSource source = fixture.Source;
        var member = Assert.Single((await source.GetRosterAsync(fixture.Token)).Characters);
        var calls = fixture.Requests.Count;

        var talents = await source.GetCharacterTalentsAsync(member, fixture.Token);

        Assert.NotNull(talents);
        Assert.Equal([new TalentTreePoints("Fury", 19), new TalentTreePoints("Arms", 0)], talents.Active);
        Assert.Equal(new TalentTreePoints("Protection", 45), Assert.Single(talents.Alternate!));
        Assert.Equal(calls + 1, fixture.Requests.Count);
        Assert.Equal(1, fixture.OAuthCalls);
        var request = Assert.Single(fixture.TalentRequests);
        Assert.Equal("eu.api.blizzard.com", request.Host);
        Assert.Equal(expectedPath, request.Path);
        Assert.Equal("?namespace=profile-forever-eu&locale=en_GB", request.Query);
        Assert.Equal("Bearer", request.Scheme);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("""{}""")]
    [InlineData("""{"id":"1001"}""")]
    [InlineData("""{"id":0}""")]
    [InlineData("""{"id":1002}""")]
    public async Task TalentBuildRequiresTheMatchingStableOwner(string? owner)
    {
        var body = JsonNode.Parse(Specializations)!.AsObject();
        if (owner is null)
            body.Remove("character");
        else
            body["character"] = JsonNode.Parse(owner);
        using var fixture = new Fixture { TalentsJson = body.ToJsonString() };
        var member = Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);

        Assert.Null(await fixture.Source.GetCharacterTalentsAsync(member, fixture.Token));
    }

    [Theory]
    [InlineData("""[{"is_active":true}]""", null, null)]
    [InlineData("""[{"is_active":true,"specializations":[]}]""", 0, null)]
    [InlineData("""[{"is_active":true,"specializations":[]},{"is_active":false}]""", 0, null)]
    [InlineData("""[{"is_active":true,"specializations":[]},{"is_active":false,"specializations":{}}]""", 0, null)]
    [InlineData("""[{"is_active":true,"specializations":[]},{"is_active":false,"specializations":[]}]""", 0, 0)]
    [InlineData("""[{"is_active":true,"specializations":[]},{"is_active":true,"specializations":[]}]""", null, null)]
    [InlineData("""[{"is_active":false,"specializations":[]}]""", null, null)]
    [InlineData("""[{"is_active":"true","specializations":[]}]""", null, null)]
    [InlineData("""[{"is_active":true,"specializations":[]},{"is_active":false},{"is_active":false}]""", null, null)]
    public async Task DistinguishesExplicitEmptyTalentTreesFromMissingOrAmbiguousBuilds(string groups, int? active, int? alternate)
    {
        using var fixture = new Fixture { TalentsJson = $$"""{"character":{"id":1001},"specialization_groups":{{groups}}}""" };
        var member = Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);

        var talents = await fixture.Source.GetCharacterTalentsAsync(member, fixture.Token);

        Assert.Equal(active, talents?.Active.Length);
        Assert.Equal(alternate, talents?.Alternate?.Length);
    }

    [Theory]
    [InlineData("""[{"specialization_name":" ","spent_points":7}]""")]
    [InlineData("""[{"specialization_name":"Arms\n","spent_points":7}]""")]
    [InlineData("""[{"specialization_name":"Arms\u2028","spent_points":7}]""")]
    [InlineData("""[{"specialization_name":"Arms\u2029","spent_points":7}]""")]
    [InlineData("""[{"specialization_name":"Arms\uD800","spent_points":7}]""")]
    [InlineData("""[{"specialization_name":"Arms","spent_points":"7"}]""")]
    [InlineData("""[{"specialization_name":"Arms","spent_points":1.5}]""")]
    [InlineData("""[{"specialization_name":"Arms","spent_points":-1}]""")]
    [InlineData("""[{"specialization_name":"Arms","spent_points":101}]""")]
    [InlineData("""[{"specialization_name":"Arms","spent_points":7},{"specialization_name":" arms ","spent_points":8}]""")]
    [InlineData(
        """
        [{"specialization_name":"One","spent_points":1},{"specialization_name":"Two","spent_points":2},
         {"specialization_name":"Three","spent_points":3},{"specialization_name":"Four","spent_points":4}]
        """
    )]
    public async Task MalformedActiveTalentTreesAreUnavailable(string trees)
    {
        using var fixture = new Fixture
        {
            TalentsJson = $$"""{"character":{"id":1001},"specialization_groups":[{"is_active":true,"specializations":{{trees}}}]}""",
        };
        var member = Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);

        Assert.Null(await fixture.Source.GetCharacterTalentsAsync(member, fixture.Token));
    }

    [Fact]
    public async Task MissingTalentProfileIsUnavailableWithoutStartingBackoff()
    {
        using var fixture = new Fixture { TalentsStatus = HttpStatusCode.NotFound };
        var member = Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);

        Assert.Null(await fixture.Source.GetCharacterTalentsAsync(member, fixture.Token));
        fixture.TalentsStatus = HttpStatusCode.OK;
        Assert.NotNull(await fixture.Source.GetCharacterTalentsAsync(member, fixture.Token));
        Assert.Equal(2, fixture.TalentRequests.Count());
    }

    [Fact]
    public async Task TalentSummariesUseTheStandardConditionalHttpCache()
    {
        using var fixture = new Fixture { CacheSeconds = 120 };
        var member = Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);
        var fetchedAt = fixture.Clock.Now;
        var fetched = await fixture.Source.GetCharacterTalentsAsync(member, fixture.Token);
        Assert.NotNull(fetched);
        Assert.Null(fetched.Alternate);

        fixture.Clock.Now = fetchedAt.AddSeconds(60);
        Assert.Equal(fetched.Active, (await fixture.Source.GetCharacterTalentsAsync(member, fixture.Token))!.Active);
        Assert.Single(fixture.TalentRequests);

        fixture.Clock.Now = fetchedAt.AddSeconds(121);
        fixture.NotModified = true;
        Assert.Equal(fetched.Active, (await fixture.Source.GetCharacterTalentsAsync(member, fixture.Token))!.Active);
        var request = Assert.Single(fixture.TalentRequests.Skip(1));
        Assert.Equal("\"document-v1\"", request.ConditionalETag);
        Assert.Equal(fetchedAt.UtcDateTime, request.IfModifiedSince);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, false, 120)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, 120)]
    [InlineData(HttpStatusCode.OK, true, 60)]
    [InlineData(null, false, 60)]
    public async Task TalentEndpointFailuresBackOffOnlyTalents(HttpStatusCode? status, bool invalidJson, int backoffSeconds)
    {
        using var fixture = new Fixture
        {
            RosterJson = TwoMemberRoster(),
            ProfessionJson = """
                {"character":{"id":1001},"primaries":[{"profession":{"id":164,"name":"Blacksmithing"},
                  "skill_points":265,"max_skill_points":300}],"secondaries":[]}
                """,
            CompletedQuestsJson = """{"character":{"id":1001},"quests":[{"id":5301}]}""",
            TalentsStatus = status ?? HttpStatusCode.OK,
            TalentsJson = invalidJson ? "private-talent-payload" : Specializations,
            BeforeTalentsResponse = status is null ? _ => Task.FromException(new HttpRequestException("private-talent-transport")) : null,
        };
        var members = (await fixture.Source.GetRosterAsync(fixture.Token)).Characters;
        var now = fixture.Clock.Now;

        var failure = await Assert.ThrowsAsync<BlizzardApiException>(() => fixture.Source.GetCharacterTalentsAsync(members[0], fixture.Token));
        fixture.TalentsStatus = HttpStatusCode.OK;
        fixture.TalentsJson = Specializations;
        fixture.BeforeTalentsResponse = null;
        await Assert.ThrowsAsync<BlizzardApiException>(() => fixture.Source.GetCharacterTalentsAsync(members[1], fixture.Token));
        Assert.Single(fixture.TalentRequests);

        Assert.Equal(2, (await fixture.Source.GetRosterAsync(fixture.Token)).Characters.Length);
        var professions = await fixture.Source.GetProfessionsAsync(members[0], fixture.Token);
        var enriched = await fixture.Source.EnrichProfessionSpecializationsAsync(members[0] with { Professions = professions }, fixture.Token);
        Assert.Equal(new ProfessionSpecialization("Armorsmith", 5301), Assert.Single(enriched!.Skills).Specialization);
        Assert.Equal(AvatarUrl, (await fixture.Source.GetCharacterPortraitAsync(members[0], fixture.Token))?.AbsoluteUri);
        Assert.Single(fixture.CompletedQuestRequests);

        var diagnostic = fixture.Logger.Entries.First(entry => Equals(entry.Properties.GetValueOrDefault("ResourceKind"), "character_talents"));
        Assert.Equal(now.AddSeconds(backoffSeconds), diagnostic.Properties["BlockedUntilUtc"]);
        Assert.DoesNotContain("private-talent-", failure.ToString());
        Assert.DoesNotContain("private-talent-", diagnostic.Message);
        fixture.Clock.Now = now.AddSeconds(backoffSeconds);
        Assert.NotNull(await fixture.Source.GetCharacterTalentsAsync(members[0], fixture.Token));
        Assert.Equal(2, fixture.TalentRequests.Count());
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.NotFound, true)]
    public async Task TalentRateAndCredentialFailuresStillBackOffTheSharedClient(HttpStatusCode status, bool oauthFailure)
    {
        using var fixture = new Fixture();
        var member = Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);
        if (oauthFailure)
        {
            fixture.Clock.Now = fixture.Clock.Now.AddHours(1);
            fixture.OAuthStatus = status;
        }
        else
            fixture.TalentsStatus = status;

        var error = await Assert.ThrowsAsync<BlizzardApiException>(() => fixture.Source.GetCharacterTalentsAsync(member, fixture.Token));
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(oauthFailure ? "OAuth" : "resource", error.Resource);
        Assert.Equal(oauthFailure || status == HttpStatusCode.Unauthorized ? 2 : 1, fixture.OAuthCalls);

        var calls = fixture.Requests.Count;
        await Assert.ThrowsAsync<BlizzardApiException>(() => fixture.Source.GetRosterAsync(fixture.Token));
        Assert.Equal(calls, fixture.Requests.Count);

        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(120);
        fixture.OAuthStatus = HttpStatusCode.OK;
        fixture.TalentsStatus = HttpStatusCode.OK;
        Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);
        Assert.NotNull(await fixture.Source.GetCharacterTalentsAsync(member, fixture.Token));
    }

    [Fact]
    public async Task SuccessfulLiveLevelsSeedSilentlyThenQueueRealNoticesAndFailuresKeepTheRoster()
    {
        using var fixture = new Fixture();
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);
        await service.RefreshAsync(fixture.Token, force: true);
        Assert.Empty(memory.Notices.Items);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(601);
        fixture.RosterJson = Roster.Replace("\"level\":19", "\"level\":20", StringComparison.Ordinal);
        fixture.ProfessionJson = Professions.Replace("\"skill_points\":74", "\"skill_points\":75", StringComparison.Ordinal);
        await service.RefreshAsync(fixture.Token, force: true);
        Assert.Equal(2, memory.Notices.Items.Count);
        Assert.All(memory.Notices.Items.Values, notice => Assert.False(notice.IsMock));
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(61);
        fixture.ResourceStatus = HttpStatusCode.NotFound;
        await Assert.ThrowsAsync<RosterSourceUnavailableException>(() => service.RefreshAsync(fixture.Token, force: true));
        var retained = memory.Store.States[service.ScopeId];
        Assert.Equal(20, Assert.Single(retained.Characters).Level);
        Assert.True(retained.LastRefreshFailed);
        Assert.Equal(2, memory.Notices.Items.Count);
    }

    [Theory]
    [InlineData("surname")]
    [InlineData("duplicate")]
    [InlineData("different-guild")]
    [InlineData("pagination")]
    [InlineData("count-mismatch")]
    [InlineData("foreign-link")]
    [InlineData("bad-level")]
    public async Task RejectsPartialOrUnexpectedMembershipInsteadOfPublishingAnEmptyOrMixedRoster(string change)
    {
        using var fixture = new Fixture();
        var root = JsonNode.Parse(Roster)!;
        var character = root["members"]![0]!["character"]!;
        switch (change)
        {
            case "surname":
                character.AsObject().Remove("surname");
                break;
            case "duplicate":
                root["members"]!.AsArray().Add(root["members"]![0]!.DeepClone());
                break;
            case "different-guild":
                root["guild"]!["name"] = "Other Guild";
                break;
            case "pagination":
                root["_links"] = JsonNode.Parse("""{"next":{"href":"https://example.test/next"}}""");
                break;
            case "count-mismatch":
                root["member_count"] = 2;
                break;
            case "foreign-link":
                character["key"]!["href"] = "https://example.test/profile/wow/character/borin-ironhide";
                break;
            case "bad-level":
                character["level"] = 0;
                break;
        }
        fixture.RosterJson = root.ToJsonString();
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Source.GetRosterAsync(fixture.Token));
        Assert.DoesNotContain("private-", error.ToString());
        Assert.DoesNotContain(fixture.Requests, request => request.Host == "example.test");
    }

    [Theory]
    [InlineData("{}", null)]
    [InlineData("{\"primaries\":[]}", false)]
    [InlineData("{\"primaries\":[],\"secondaries\":[]}", true)]
    public async Task MissingPartialAndExplicitlyEmptyProfessionsRemainDistinct(string body, bool? complete)
    {
        using var fixture = new Fixture { ProfessionJson = body };
        var member = Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);
        var observation = await fixture.Source.GetProfessionsAsync(member, fixture.Token);
        if (complete is null)
            Assert.Null(observation);
        else
        {
            Assert.Equal(complete, observation!.Complete);
            Assert.Empty(observation.Skills);
        }
    }

    [Fact]
    public async Task MissingProfessionEndpointIsUnknownAndWrongCharacterCannotSupplySkills()
    {
        using var fixture = new Fixture();
        var member = Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);
        fixture.ProfessionStatus = HttpStatusCode.NotFound;
        Assert.Null(await fixture.Source.GetProfessionsAsync(member, fixture.Token));
        fixture.ProfessionStatus = HttpStatusCode.OK;
        fixture.ProfessionJson = Professions.Replace("1001", "9999", StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Source.GetProfessionsAsync(member, fixture.Token));
    }

    [Fact]
    public async Task HonorsMaxAgeAndConditional304WithoutMakingOldDataLookFresh()
    {
        using var fixture = new Fixture { CacheSeconds = 120 };
        var original = await fixture.Source.GetRosterAsync(fixture.Token);
        var calls = fixture.Requests.Count;
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(60);
        var cached = await fixture.Source.GetRosterAsync(fixture.Token);
        Assert.Equal(calls, fixture.Requests.Count);
        Assert.Equal(original.ObservedAtUtc, cached.ObservedAtUtc);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(61);
        fixture.NotModified = true;
        var revalidated = await fixture.Source.GetRosterAsync(fixture.Token);
        Assert.Equal(original.ObservedAtUtc, revalidated.ObservedAtUtc);
        Assert.Contains(fixture.Requests, request =>
            request.ConditionalETag == "\"document-v1\"" && request.IfModifiedSince == original.ObservedAtUtc
        );
        var diagnostics = fixture.Logger.Entries.Where(entry => Equals(entry.Properties.GetValueOrDefault("ResourceKind"), "roster")).ToArray();
        Assert.Equal(["fetched", "cache_hit", "not_modified"], diagnostics.Select(entry => entry.Properties["CacheOutcome"]).ToArray());
        Assert.All(diagnostics, entry => Assert.Equal(original.ObservedAtUtc, entry.Properties["SourceAtUtc"]));
    }

    [Theory]
    [InlineData(74, 75)]
    [InlineData(299, 300)]
    public async Task ProfessionAnnouncementsDuringThreeHourRosterCacheDoNotConsumeTheLaterFirstSixty(int previousRank, int currentRank)
    {
        using var fixture = new Fixture
        {
            RosterCacheSeconds = 10800,
            RosterJson = Roster.Replace("\"level\":19", "\"level\":59", StringComparison.Ordinal),
            ProfessionJson = Professions
                .Replace("\"skill_points\":74", $"\"skill_points\":{previousRank}", StringComparison.Ordinal)
                .Replace("\"max_skill_points\":150", "\"max_skill_points\":300", StringComparison.Ordinal),
        };
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);
        var queries = new GuildRosterQueries(memory.Options, service, memory.Store);
        var sender = new RecordingSender();
        var initial = fixture.Clock.Now;
        await service.RefreshAsync(fixture.Token, force: true);
        Assert.Empty(memory.Notices.Items);

        fixture.Clock.Now = initial.AddSeconds(601);
        fixture.RosterJson = fixture.RosterJson.Replace("\"level\":59", "\"level\":60", StringComparison.Ordinal);
        fixture.ProfessionJson = fixture.ProfessionJson.Replace(
            $"\"skill_points\":{previousRank}",
            $"\"skill_points\":{currentRank}",
            StringComparison.Ordinal
        );
        await service.RefreshAsync(fixture.Token, force: true);
        await service.DeliverAsync(sender, fixture.Token);
        Assert.Empty(fixture.MediaRequests);
        var profession = Assert.Single(memory.Notices.Items.Values);
        Assert.Equal(currentRank, profession.Threshold);
        Assert.Equal("Blacksmithing", profession.ProfessionName);
        Assert.NotNull(profession.SentAtUtc);
        Assert.Equal(59, Assert.Single((await queries.QueryAsync(50, cancellationToken: fixture.Token)).Rows).Character.Level);
        Assert.DoesNotContain("first:level:60", memory.Store.States[service.ScopeId].Celebrations!.Claimed);

        fixture.Clock.Now = initial.AddSeconds(10799);
        await service.RefreshAsync(fixture.Token, force: true);
        await service.DeliverAsync(sender, fixture.Token);
        Assert.Single(sender.Batches);
        Assert.Equal(59, Assert.Single(memory.Store.States[service.ScopeId].Characters).Level);
        Assert.Single(fixture.Requests, request => request.Path.EndsWith("/roster", StringComparison.Ordinal));

        fixture.Clock.Now = initial.AddSeconds(10801);
        await service.RefreshAsync(fixture.Token, force: true);
        Assert.Empty(fixture.MediaRequests);
        await service.DeliverAsync(sender, fixture.Token);
        var level = Assert.Single(memory.Notices.Items.Values, notice => notice.TrackKey == "level");
        Assert.Equal(60, level.Threshold);
        Assert.Equal(RosterCelebrationKind.First, level.Celebration);
        Assert.Equal(["First recorded level 60 in the guild", "First recorded Warrior at level 60"], level.Honours);
        Assert.NotNull(level.SentAtUtc);
        Assert.Equal(60, Assert.Single((await queries.QueryAsync(50, cancellationToken: fixture.Token)).Rows).Character.Level);
        Assert.Equal(2, sender.Batches.Count);
        Assert.Equal("Guild firsts — Grub's honours ledger", sender.Batches[1].Title);
        Assert.Equal(level.Id, Assert.Single(sender.Batches[1].Notices).Id);
        Assert.Equal(AvatarUrl, DiscordRosterNotificationSender.CreateEmbed(sender.Batches[1])!.Thumbnail?.Url);
        var media = Assert.Single(fixture.MediaRequests);
        Assert.Equal("eu.api.blizzard.com", media.Host);
        Assert.Equal("/profile/wow/character/borin-ironhide/character-media", media.Path);
        Assert.Equal("?namespace=profile-forever-eu&locale=en_GB", media.Query);
        Assert.Equal("Bearer", media.Scheme);

        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(61);
        await service.RefreshAsync(fixture.Token, force: true);
        await service.DeliverAsync(sender, fixture.Token);
        Assert.Equal(2, memory.Notices.Items.Count);
        Assert.Equal(2, sender.Batches.Count);
        Assert.Single(fixture.MediaRequests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, 1001, "avatar", AvatarUrl)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 1001, "avatar", AvatarUrl)]
    [InlineData(HttpStatusCode.OK, 1002, "avatar", AvatarUrl)]
    [InlineData(HttpStatusCode.OK, 1001, "main-raw", AvatarUrl)]
    [InlineData(HttpStatusCode.OK, 1001, "avatar", "https://example.test/forever-eu/character/7/1001-avatar.jpg")]
    [InlineData(HttpStatusCode.OK, 1001, "avatar", "http://render.worldofwarcraft.com/forever-eu/character/7/1001-avatar.jpg")]
    [InlineData(HttpStatusCode.OK, 1001, "avatar", "https://render.worldofwarcraft.com/forever-us/character/7/1001-avatar.jpg")]
    public async Task MissingOrUntrustedPortraitStillSendsTheCelebration(HttpStatusCode status, int owner, string key, string value)
    {
        using var fixture = new Fixture { MediaStatus = status, MediaJson = CharacterMedia(owner, key, value) };
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);
        await QueueSoloLevelSixtyAsync(fixture, service);
        var sender = new RecordingSender();

        await service.DeliverAsync(sender, fixture.Token);

        var embed = DiscordRosterNotificationSender.CreateEmbed(Assert.Single(sender.Batches))!;
        Assert.Contains("**Borin Ironhide** — **level 60**", embed.Description);
        Assert.Null(embed.Thumbnail);
        Assert.NotNull(Assert.Single(memory.Notices.Items.Values).SentAtUtc);
        Assert.Single(fixture.MediaRequests);
        Assert.All(fixture.Requests, request => Assert.Contains(request.Host, new[] { "oauth.battle.net", "eu.api.blizzard.com" }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PortraitTimeoutFallsBackButWorkerCancellationKeepsTheNoticePending(bool cancelWorker)
    {
        using var fixture = new Fixture();
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);
        await QueueSoloLevelSixtyAsync(fixture, service);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(10));
        fixture.BeforeMediaResponse = token =>
        {
            if (cancelWorker)
                lifetime.Cancel();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        var sender = new RecordingSender();

        var delivery = service.DeliverAsync(sender, lifetime.Token);
        var noticeId = Assert.Single(memory.Notices.Items.Keys);
        if (cancelWorker)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery);
            Assert.Empty(sender.Batches);
            Assert.Null(memory.Notices.Items[noticeId].SentAtUtc);
        }
        else
        {
            await delivery;
            Assert.Null(Assert.Single(sender.Batches).PortraitUrl);
            Assert.NotNull(memory.Notices.Items[noticeId].SentAtUtc);
        }
        Assert.Single(fixture.MediaRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JointLevelSixtiesNeverLookUpAPortraitEvenIfOneMemberDepartsBeforeDelivery(bool oneDeparts)
    {
        using var fixture = new Fixture { ProfessionJson = """{"primaries":[],"secondaries":[]}""" };
        using var memory = new RosterFixture();
        using var service = new GuildRosterService(memory.Options, fixture.Source, memory.Store, memory.Notices, fixture.Clock);
        var roster = JsonNode.Parse(Roster.Replace("\"level\":19", "\"level\":59", StringComparison.Ordinal))!;
        var members = roster["members"]!.AsArray();
        var second = members[0]!.DeepClone();
        second["character"]!["id"] = 1002;
        second["character"]!["name"] = "Karg";
        second["character"]!.AsObject().Remove("key");
        members.Add(second);
        fixture.RosterJson = roster.ToJsonString();
        await service.RefreshAsync(fixture.Token, force: true);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(61);
        foreach (var member in members)
            member!["character"]!["level"] = 60;
        fixture.RosterJson = roster.ToJsonString();
        await service.RefreshAsync(fixture.Token, force: true);
        Assert.Equal(2, memory.Notices.Items.Count);

        if (oneDeparts)
        {
            members.RemoveAt(1);
            fixture.Clock.Now = fixture.Clock.Now.AddSeconds(61);
            fixture.RosterJson = roster.ToJsonString();
            await service.RefreshAsync(fixture.Token, force: true);
        }
        var sender = new RecordingSender();
        await service.DeliverAsync(sender, fixture.Token);

        var batch = Assert.Single(sender.Batches);
        Assert.Equal(oneDeparts ? 1 : 2, batch.Notices.Length);
        Assert.Null(batch.PortraitUrl);
        Assert.Empty(fixture.MediaRequests);
    }

    [Fact]
    public async Task CacheDiagnosticsReportActualHeadersAndOldSourceTimestampWithoutLoggingPlayerPathsOrCredentials()
    {
        using var fixture = new Fixture { CacheSeconds = 120, AgeSeconds = 30 };
        fixture.LastModified = fixture.Clock.Now.AddDays(-1);
        var roster = await fixture.Source.GetRosterAsync(fixture.Token);
        var character = Assert.Single(roster.Characters);
        await fixture.Source.GetProfessionsAsync(character, fixture.Token);
        var fetched = Assert.Single(fixture.Logger.Entries, entry => Equals(entry.Properties.GetValueOrDefault("ResourceKind"), "professions"));
        Assert.Equal(120d, fetched.Properties["MaxAgeSeconds"]);
        Assert.Equal(30d, fetched.Properties["AgeSeconds"]);
        Assert.Equal(fixture.Clock.Now.AddSeconds(90), fetched.Properties["CacheExpiresUtc"]);
        Assert.Equal(fixture.LastModified.Value.UtcDateTime, fetched.Properties["SourceAtUtc"]);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(60);
        await fixture.Source.GetProfessionsAsync(character, fixture.Token);
        Assert.Equal("cache_hit", fixture.Logger.Entries.Last().Properties["CacheOutcome"]);
        Assert.All(fixture.Logger.Entries, entry =>
        {
            Assert.Null(entry.Exception);
            Assert.DoesNotContain("private-", entry.Message);
            Assert.DoesNotContain("borin-ironhide", entry.Message);
            Assert.DoesNotContain("https://", entry.Message);
        });
    }

    [Fact]
    public async Task ProfessionFailureDiagnosticsDistinguishHttpFailureFromBackoffWithoutResponseDetails()
    {
        using var fixture = new Fixture { ProfessionStatus = HttpStatusCode.TooManyRequests };
        var character = Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);
        await Assert.ThrowsAsync<BlizzardApiException>(() => fixture.Source.GetProfessionsAsync(character, fixture.Token));
        var failure = fixture.Logger.Entries.Last();
        Assert.Equal("professions", failure.Properties["ResourceKind"]);
        Assert.Equal(429, failure.Properties["StatusCode"]);
        Assert.Equal(fixture.Clock.Now.AddSeconds(120), failure.Properties["BlockedUntilUtc"]);
        var requests = fixture.Requests.Count;
        await Assert.ThrowsAsync<BlizzardApiException>(() => fixture.Source.GetProfessionsAsync(character, fixture.Token));
        Assert.Equal(requests, fixture.Requests.Count);
        Assert.False(fixture.Logger.Entries.Last().Properties.ContainsKey("StatusCode"));
        Assert.Equal(fixture.Clock.Now.AddSeconds(120), fixture.Logger.Entries.Last().Properties["BlockedUntilUtc"]);
        Assert.All(fixture.Logger.Entries, entry =>
        {
            Assert.Null(entry.Exception);
            Assert.DoesNotContain("private-", entry.Message);
        });
    }

    [Fact]
    public async Task NoStoreOnRevalidationEvictsTheCachedDocument()
    {
        using var fixture = new Fixture { CacheSeconds = 120 };
        await fixture.Source.GetRosterAsync(fixture.Token);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(121);
        fixture.NotModified = true;
        fixture.NoStore = true;
        await fixture.Source.GetRosterAsync(fixture.Token);
        var calls = fixture.Requests.Count;
        await fixture.Source.GetRosterAsync(fixture.Token);
        Assert.True(fixture.Requests.Count > calls);
        var lastRoster = fixture.Requests.Last(request => request.Path.EndsWith("/roster", StringComparison.Ordinal));
        Assert.Null(lastRoster.ConditionalETag);
    }

    [Fact]
    public async Task UnauthorizedResourceRenewsTokenOnceAndTokenExpiryIsRespected()
    {
        using var fixture = new Fixture { UnauthorizedOnce = true };
        await fixture.Source.GetRosterAsync(fixture.Token);
        Assert.Equal(2, fixture.OAuthCalls);
        fixture.Clock.Now = fixture.Clock.Now.AddHours(1);
        await fixture.Source.GetRosterAsync(fixture.Token);
        Assert.Equal(3, fixture.OAuthCalls);
    }

    [Fact]
    public async Task RateLimitBacksOffAllRequestsAndDoesNotExposePrivateResponseData()
    {
        using var fixture = new Fixture { ResourceStatus = HttpStatusCode.TooManyRequests };
        var error = await Assert.ThrowsAsync<BlizzardApiException>(() => fixture.Source.GetRosterAsync(fixture.Token));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.DoesNotContain("private-token", error.ToString());
        var calls = fixture.Requests.Count;
        await Assert.ThrowsAsync<BlizzardApiException>(() => fixture.Source.GetRosterAsync(fixture.Token));
        Assert.Equal(calls, fixture.Requests.Count);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(121);
        fixture.ResourceStatus = HttpStatusCode.OK;
        Assert.Single((await fixture.Source.GetRosterAsync(fixture.Token)).Characters);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(403)]
    [InlineData(503)]
    public async Task HttpFailuresAreNeverAcceptedAsAnEmptyRoster(int status)
    {
        using var fixture = new Fixture { ResourceStatus = (HttpStatusCode)status };
        var error = await Assert.ThrowsAsync<BlizzardApiException>(() => fixture.Source.GetRosterAsync(fixture.Token));
        Assert.Equal((HttpStatusCode)status, error.StatusCode);
        Assert.DoesNotContain("private", error.ToString());
    }

    [Fact]
    public async Task MissingGuildRosterIsExpectedUnavailabilityRatherThanAnEmptyRoster()
    {
        using var fixture = new Fixture { ResourceStatus = HttpStatusCode.NotFound };
        var error = await Assert.ThrowsAsync<RosterSourceUnavailableException>(() => fixture.Source.GetRosterAsync(fixture.Token));
        Assert.DoesNotContain("private", error.ToString());
    }

    [Theory]
    [InlineData("OAuth")]
    [InlineData("class-index")]
    public async Task Other404sAreNotMisclassifiedAsAnUnpublishedGuild(string endpoint)
    {
        using var fixture = new Fixture();
        if (endpoint == "OAuth")
            fixture.OAuthStatus = HttpStatusCode.NotFound;
        else
            fixture.ClassStatus = HttpStatusCode.NotFound;
        var error = await Assert.ThrowsAsync<BlizzardApiException>(() => fixture.Source.GetRosterAsync(fixture.Token));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        Assert.Equal(endpoint == "OAuth" ? "OAuth" : "resource", error.Resource);
    }

    [Fact]
    public async Task InvalidAndOversizedJsonResponsesFailWithoutExposingBodyContent()
    {
        using var invalid = new Fixture { RosterJson = "private-token not JSON" };
        var error = await Assert.ThrowsAsync<BlizzardApiException>(() => invalid.Source.GetRosterAsync(invalid.Token));
        Assert.DoesNotContain("private-token", error.ToString());
        using var oversized = new Fixture { RosterJson = new string('x', 2 * 1024 * 1024 + 1) };
        var tooLarge = await Assert.ThrowsAsync<BlizzardApiException>(() => oversized.Source.GetRosterAsync(oversized.Token));
        Assert.Contains("size limit", tooLarge.Message);
        Assert.DoesNotContain(new string('x', 100), tooLarge.ToString());
    }

    [Fact]
    public void ConfigurationRequiresCredentialsAndRejectsUrlOrQueryTemplates()
    {
        var options = new BlizzardRosterOptions();
        Assert.Throws<ArgumentException>(options.Validate);
        options.ClientId = "public-client";
        options.ClientSecret = "private-secret";
        options.Validate();
        options.RosterPathTemplate = "https://example.test/data/wow/guild/{guild}/roster";
        Assert.Throws<ArgumentException>(options.Validate);
        options.RosterPathTemplate = "/data/wow/guild/{guild}/roster?access_token=private-secret";
        var error = Assert.Throws<ArgumentException>(options.Validate);
        Assert.DoesNotContain("private-secret", error.ToString());
    }

    private static string CharacterMedia(int owner = 1001, string key = "avatar", string value = AvatarUrl) =>
        $$"""{"character":{"id":{{owner}}},"assets":[{"key":"{{key}}","value":"{{value}}"}]}""";

    private static string TwoMemberRoster()
    {
        var roster = JsonNode.Parse(Roster)!;
        var members = roster["members"]!.AsArray();
        var second = members[0]!.DeepClone();
        second["character"]!["id"] = 1002;
        second["character"]!["name"] = "Karg";
        second["character"]!.AsObject().Remove("key");
        members.Add(second);
        return roster.ToJsonString();
    }

    private static async Task QueueSoloLevelSixtyAsync(Fixture fixture, GuildRosterService service)
    {
        fixture.RosterJson = Roster.Replace("\"level\":19", "\"level\":59", StringComparison.Ordinal);
        await service.RefreshAsync(fixture.Token, force: true);
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(61);
        fixture.RosterJson = fixture.RosterJson.Replace("\"level\":59", "\"level\":60", StringComparison.Ordinal);
        await service.RefreshAsync(fixture.Token, force: true);
    }

    private sealed class Fixture : IDisposable
    {
        public TestClock Clock { get; } = new();
        public string RosterJson { get; set; } = Roster;
        public string ProfessionJson { get; set; } = Professions;
        public string CompletedQuestsJson { get; set; } = """{"character":{"id":1001},"quests":[]}""";
        public Func<string, string>? CompletedQuestsByPath { get; init; }
        public string TalentsJson { get; set; } = Specializations;
        public Func<CancellationToken, Task>? BeforeTalentsResponse { get; set; }
        public string MediaJson { get; set; } = CharacterMedia();
        public Func<CancellationToken, Task>? BeforeMediaResponse { get; set; }
        public HttpStatusCode ResourceStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode ProfessionStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode CompletedQuestsStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode TalentsStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode MediaStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode OAuthStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode ClassStatus { get; set; } = HttpStatusCode.OK;
        public int CacheSeconds { get; set; }
        public int? RosterCacheSeconds { get; set; }
        public int AgeSeconds { get; set; }
        public DateTimeOffset? LastModified { get; set; }
        public DateTimeOffset? CompletedQuestsLastModified { get; set; }
        public bool NotModified { get; set; }
        public bool NoStore { get; set; }
        public bool UnauthorizedOnce { get; set; }
        public int OAuthCalls { get; private set; }
        public List<Request> Requests { get; } = [];
        public IEnumerable<Request> MediaRequests => Requests.Where(request => request.Path.EndsWith("/character-media", StringComparison.Ordinal));
        public IEnumerable<Request> CompletedQuestRequests =>
            Requests.Where(request => request.Path.EndsWith("/quests/completed", StringComparison.Ordinal));
        public IEnumerable<Request> TalentRequests => Requests.Where(request => request.Path.EndsWith("/specializations", StringComparison.Ordinal));
        public BlizzardGuildRosterSource Source { get; }
        public RosterDiagnosticLogger<BlizzardApiClient> Logger { get; } = new();
        private readonly BlizzardApiClient _api;
        public CancellationToken Token => TestContext.Current.CancellationToken;

        public Fixture()
        {
            var options = new BlizzardRosterOptions { ClientId = "public-client", ClientSecret = "private-secret" };
            options.Validate();
            _api = new BlizzardApiClient(new HttpClient(new Handler(Send)), options, Clock, Logger);
            Source = new BlizzardGuildRosterSource(_api, options, Clock);
        }

        private async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(
                new(
                    request.RequestUri!.Host,
                    request.RequestUri.AbsolutePath,
                    request.RequestUri.Query,
                    request.Headers.Authorization?.Scheme,
                    request.Headers.IfNoneMatch.FirstOrDefault()?.ToString(),
                    request.Headers.IfModifiedSince?.UtcDateTime
                )
            );
            if (request.RequestUri.Host == "oauth.battle.net")
            {
                OAuthCalls++;
                Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
                Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("public-client:private-secret")), request.Headers.Authorization.Parameter);
                return Response(OAuthStatus, """{"access_token":"private-token","expires_in":3600}""");
            }
            Assert.Equal("private-token", request.Headers.Authorization!.Parameter);
            if (UnauthorizedOnce)
            {
                UnauthorizedOnce = false;
                return Response(HttpStatusCode.Unauthorized, "private-token");
            }
            if (ResourceStatus != HttpStatusCode.OK)
                return Response(ResourceStatus, "private-token private-secret");
            if (NotModified && request.Headers.IfNoneMatch.Count > 0)
                return Response(HttpStatusCode.NotModified, "");
            if (request.RequestUri.AbsolutePath.EndsWith("/professions", StringComparison.Ordinal))
                return Response(ProfessionStatus, ProfessionJson);
            if (request.RequestUri.AbsolutePath.EndsWith("/quests/completed", StringComparison.Ordinal))
            {
                var response = Response(CompletedQuestsStatus, CompletedQuestsByPath?.Invoke(request.RequestUri.AbsolutePath) ?? CompletedQuestsJson);
                response.Content.Headers.LastModified = CompletedQuestsLastModified ?? response.Content.Headers.LastModified;
                return response;
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/specializations", StringComparison.Ordinal))
            {
                if (BeforeTalentsResponse is not null)
                    await BeforeTalentsResponse(cancellationToken);
                return Response(TalentsStatus, TalentsJson);
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/character-media", StringComparison.Ordinal))
            {
                if (BeforeMediaResponse is not null)
                    await BeforeMediaResponse(cancellationToken);
                return Response(MediaStatus, MediaJson);
            }
            return request.RequestUri.AbsolutePath.EndsWith("/roster", StringComparison.Ordinal)
                ? Response(HttpStatusCode.OK, RosterJson, RosterCacheSeconds)
                : Response(ClassStatus, """{"classes":[{"id":1,"name":"Warrior"}]}""");
        }

        private HttpResponseMessage Response(HttpStatusCode status, string body, int? cacheSeconds = null)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            response.Headers.CacheControl = new CacheControlHeaderValue
            {
                MaxAge = TimeSpan.FromSeconds(cacheSeconds ?? CacheSeconds),
                NoStore = NoStore,
            };
            response.Headers.ETag = new EntityTagHeaderValue("\"document-v1\"");
            response.Headers.Age = TimeSpan.FromSeconds(AgeSeconds);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            response.Content.Headers.LastModified = LastModified ?? Clock.Now;
            return response;
        }

        public void Dispose() => _api.Dispose();
    }

    private sealed record Request(string Host, string Path, string Query, string? Scheme, string? ConditionalETag, DateTime? IfModifiedSince);

    private sealed class RecordingSender : IRosterNotificationSender
    {
        public List<RosterNoticeBatch> Batches { get; } = [];

        public Task<ulong> SendAsync(ulong guildId, ulong channelId, RosterNoticeBatch batch, CancellationToken cancellationToken)
        {
            Batches.Add(batch);
            return Task.FromResult(123UL);
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 4, 21, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
