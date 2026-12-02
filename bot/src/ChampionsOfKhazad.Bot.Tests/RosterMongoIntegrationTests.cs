using ChampionsOfKhazad.Bot.Roster;
using ChampionsOfKhazad.Bot.Roster.Mongo;
using MongoDB.Driver;

namespace ChampionsOfKhazad.Bot.Tests;

public class RosterMongoIntegrationTests
{
    public static bool HasLocalMongo => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COK_ROSTER_MONGO_TEST_CONNECTION"));

    [Fact(Skip = "Set COK_ROSTER_MONGO_TEST_CONNECTION to a disposable local Mongo instance.", SkipUnless = nameof(HasLocalMongo))]
    public async Task RealMongoPersistsRosterAndUniquePendingSentNoticesAcrossStoreRecreation()
    {
        var client = ConnectToLocalMongo();
        var databaseName = "roster_validation_" + Guid.NewGuid().ToString("N");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var database = client.GetDatabase(databaseName);
            var snapshots = database.GetCollection<RosterState>("rosters");
            var collection = database.GetCollection<RosterNotice>("notices");
            var store = new MongoRosterStore(snapshots);
            var notices = new MongoRosterNoticeStore(collection);
            using var fixture = new RosterFixture();
            var professions = RosterFixture.Professions() with
            {
                Skills =
                [
                    new()
                    {
                        Id = "185",
                        Name = "Cooking",
                        KnownRecipes = [new() { Id = "1902", Name = "Hot Lion Chops" }],
                    },
                ],
            };
            fixture.SetMembers(RosterFixture.Character(professions: professions));
            using var service = new GuildRosterService(fixture.Options, fixture.Source, store, notices, fixture.Clock);
            await service.RefreshAsync(token, force: true);
            var initial = (await store.GetAsync(service.ScopeId, token))!;
            Assert.Equal(19, Assert.Single(initial.Characters).Level);
            Assert.NotNull(initial.Celebrations);
            fixture.Advance();
            fixture.SetMembers(RosterFixture.Character(level: 20, professions: professions));
            await service.RefreshAsync(token, force: true);
            var notice = Assert.Single(await notices.GetPendingAsync(service.ScopeId, token));
            await notices.AddPendingAsync(notice, token);
            Assert.Single(await notices.GetPendingAsync(service.ScopeId, token));
            Assert.False(await store.TrySaveAsync(initial, token));

            var restartedDatabase = ConnectToLocalMongo().GetDatabase(databaseName);
            var restarted = new MongoRosterStore(restartedDatabase.GetCollection<RosterState>("rosters"));
            var restartedNotices = new MongoRosterNoticeStore(restartedDatabase.GetCollection<RosterNotice>("notices"));
            Assert.Equal(20, Assert.Single((await restarted.GetAsync(service.ScopeId, token))!.Characters).Level);
            var queries = new GuildRosterQueries(fixture.Options, service, restarted);
            var crafters = await queries.FindRecipeCraftersAsync(fixture.Options.GuildId, "Hot Lion Chops", cancellationToken: token);
            Assert.Equal("ok", crafters.Status);
            Assert.Equal("Borin Ironhide", Assert.Single(crafters.Crafters).FullName);
            Assert.Single(await restartedNotices.GetPendingAsync(service.ScopeId, token));
            await restartedNotices.MarkSentAsync(notice.Id, DateTime.UtcNow, 123, token);
            Assert.Empty(await restartedNotices.GetPendingAsync(service.ScopeId, token));
            var sent = await collection.Find(item => item.Id == notice.Id).SingleAsync(token);
            Assert.NotNull(sent.SentAtUtc);
            Assert.Equal(123UL, sent.DiscordMessageId);

            await notices.AddPendingAsync(notice with { Id = "pending-departed", CharacterKey = "id:departed" }, token);
            await notices.AddPendingAsync(notice with { Id = "other-guild", ScopeId = "other-scope" }, token);
            await notices.RemoveDepartedPendingAsync(service.ScopeId, [], token);
            Assert.Equal(2, await collection.CountDocumentsAsync(FilterDefinition<RosterNotice>.Empty, cancellationToken: token));
            Assert.Single(await notices.GetPendingAsync("other-scope", token));

            var current = (await restarted.GetAsync(service.ScopeId, token))!;
            Assert.True(
                await restarted.TrySaveAsync(current with { Celebrations = new() { Claimed = ["first:level:60", "count:level:60:5"] } }, token)
            );
            Assert.Equal(["first:level:60", "count:level:60:5"], (await store.GetAsync(service.ScopeId, token))!.Celebrations!.Claimed);
            var guildNotice = notice with
            {
                Id = "guild-celebration",
                CharacterKey = "",
                CharacterName = "",
                Celebration = RosterCelebrationKind.Guild,
                Honours = ["5 guild characters at level 60"],
            };
            await notices.AddPendingAsync(guildNotice, token);
            await restartedNotices.RemoveDepartedPendingAsync(service.ScopeId, [], token);
            var retained = Assert.Single(await restartedNotices.GetPendingAsync(service.ScopeId, token));
            Assert.Equal(RosterCelebrationKind.Guild, retained.Celebration);
            Assert.Equal(guildNotice.Honours, retained.Honours);
        }
        finally
        {
            await client.DropDatabaseAsync(databaseName, CancellationToken.None);
        }
    }

    [Fact(Skip = "Set COK_ROSTER_MONGO_TEST_CONNECTION to a disposable local Mongo instance.", SkipUnless = nameof(HasLocalMongo))]
    public async Task RealMongoNameProjectionKeepsStableAndNameOnlyIdentities()
    {
        var client = ConnectToLocalMongo();
        var databaseName = "roster_validation_" + Guid.NewGuid().ToString("N");
        var token = TestContext.Current.CancellationToken;
        try
        {
            var store = new MongoRosterStore(client.GetDatabase(databaseName).GetCollection<RosterState>("rosters"));
            var snapshot = new RosterState
            {
                Id = "accepted",
                ObservedAtUtc = DateTime.UtcNow,
                LastRefreshFailed = true,
                Characters =
                [
                    RosterFixture.Character(professions: RosterFixture.Professions(300)),
                    RosterFixture.Character(first: "Al", last: "Galon") with
                    {
                        Id = null,
                        IdentityInstance = "name-only-member",
                    },
                ],
            };
            Assert.True(await store.TrySaveAsync(snapshot, token));
            Assert.True(await store.TrySaveAsync(snapshot with { Id = "unaccepted", ObservedAtUtc = null }, token));
            Assert.Equal(
                [new RosterCharacterName("Borin Ironhide", "id:1"), new RosterCharacterName("Al Galon", "name-instance:name-only-member")],
                await store.GetCharacterNamesAsync("accepted", token)
            );
            Assert.Empty(await store.GetCharacterNamesAsync("unaccepted", token));
            Assert.Empty(await store.GetCharacterNamesAsync("missing", token));
        }
        finally
        {
            await client.DropDatabaseAsync(databaseName, CancellationToken.None);
        }
    }

    private static MongoClient ConnectToLocalMongo()
    {
        var connection = Environment.GetEnvironmentVariable("COK_ROSTER_MONGO_TEST_CONNECTION")!;
        var servers = MongoUrl.Create(connection).Servers.ToArray();
        Assert.NotEmpty(servers);
        Assert.All(servers, server => Assert.Contains(server.Host, new[] { "localhost", "127.0.0.1", "::1" }));
        return new MongoClient(connection);
    }
}
