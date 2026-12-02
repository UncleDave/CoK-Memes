using MongoDB.Driver;

namespace ChampionsOfKhazad.Bot.Roster.Mongo;

internal class MongoRosterStore(IMongoCollection<RosterState> collection) : IRosterStore
{
    private const string CharacterFieldPrefix = $"{nameof(RosterState.Characters)}.";
    private static readonly ProjectionDefinition<RosterState> CharacterNameFields = Builders<RosterState>
        .Projection.Include(CharacterFieldPrefix + nameof(RosterCharacter.Id))
        .Include(CharacterFieldPrefix + nameof(RosterCharacter.IdentityInstance))
        .Include(CharacterFieldPrefix + nameof(RosterCharacter.FirstName))
        .Include(CharacterFieldPrefix + nameof(RosterCharacter.LastName));

    public Task<RosterState?> GetAsync(string id, CancellationToken cancellationToken) =>
        collection.Find(state => state.Id == id).FirstOrDefaultAsync(cancellationToken)!;

    public async Task<RosterCharacterName[]> GetCharacterNamesAsync(string id, CancellationToken cancellationToken)
    {
        var projected = await collection
            .Find(state => state.Id == id && state.ObservedAtUtc != null)
            .Project<RosterState>(CharacterNameFields)
            .FirstOrDefaultAsync(cancellationToken);
        return projected?.Characters.Select(character => new RosterCharacterName(character.FullName, character.Key)).ToArray() ?? [];
    }

    public async Task<bool> TrySaveAsync(RosterState state, CancellationToken cancellationToken)
    {
        try
        {
            var result = await collection.ReplaceOneAsync(
                current => current.Id == state.Id && current.Revision == state.Revision,
                state with
                {
                    Revision = state.Revision + 1,
                },
                new ReplaceOptions { IsUpsert = state.Revision == 0 },
                cancellationToken
            );
            return result.ModifiedCount == 1 || result.UpsertedId is not null;
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }
}
