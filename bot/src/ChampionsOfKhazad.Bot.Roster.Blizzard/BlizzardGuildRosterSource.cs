using System.Globalization;
using System.Net;
using System.Text.Json;

namespace ChampionsOfKhazad.Bot.Roster.Blizzard;

public sealed class BlizzardGuildRosterSource(BlizzardApiClient api, BlizzardRosterOptions options, TimeProvider clock) : IGuildRosterSource
{
    private const string ProfessionSuffix = "/professions";
    private const int MaximumTalentTreePoints = 100;

    // Route changes are explicit source changes; do not carry mock/other-guild progress into live data.
    public string Id { get; } =
        $"blizzard-forever-v1:{options.Region}:{options.GuildSlug}:{options.RosterPathTemplate}:{options.ProfessionPathTemplate}";
    public bool IsMock => false;
    public bool HasSeparateProfessionRequests => true;
    private Dictionary<string, string> _profilePaths = new(StringComparer.Ordinal);

    public async Task<RosterObservation> GetRosterAsync(CancellationToken cancellationToken)
    {
        var path = options.RosterPathTemplate.Replace("{guild}", Uri.EscapeDataString(options.GuildSlug), StringComparison.Ordinal);
        BlizzardDocument document;
        try
        {
            document = await api.GetAsync(path, options.ProfileNamespace, cancellationToken);
        }
        catch (BlizzardApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound && exception.Resource == "resource")
        {
            throw new RosterSourceUnavailableException("The configured Blizzard guild roster endpoint returned HTTP 404.");
        }
        try
        {
            var root = document.Data;
            var guild = root.GetProperty("guild");
            var name = Text(guild.GetProperty("name"));
            if (!string.Equals(name, options.GuildName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Blizzard roster belongs to a different guild.");
            var members = root.GetProperty("members");
            if (
                members.ValueKind != JsonValueKind.Array
                || members.GetArrayLength() > 5000
                || HasNext(root)
                || (root.TryGetProperty("member_count", out var total) && total.GetInt32() != members.GetArrayLength())
            )
                throw new InvalidDataException("A complete, bounded Blizzard guild roster is required.");

            Dictionary<string, string>? classes = null;
            var characters = new List<RosterCharacter>();
            var profilePaths = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var member in members.EnumerateArray())
            {
                var character = member.GetProperty("character");
                var playableClass = character.GetProperty("playable_class");
                string className;
                if (playableClass.TryGetProperty("name", out var classText))
                    className = Text(classText);
                else
                {
                    classes ??= await ClassesAsync(cancellationToken);
                    if (!classes.TryGetValue(IdValue(playableClass.GetProperty("id")), out className!))
                        throw new InvalidDataException("Blizzard roster contains an unknown class ID.");
                }
                var item = new RosterCharacter
                {
                    Id = IdValue(character.GetProperty("id")),
                    FirstName = Text(character.GetProperty("name")),
                    LastName = Text(character.GetProperty("surname")),
                    ClassName = className,
                    Level = character.GetProperty("level").GetInt32(),
                };
                characters.Add(item);
                if (character.TryGetProperty("key", out var key) && key.TryGetProperty("href", out var href))
                    profilePaths[item.Id] = ProfilePath(Text(href));
            }
            var observation = RosterValidator.Validate(
                new RosterObservation
                {
                    GuildId = IdValue(guild.GetProperty("id")),
                    GuildName = name,
                    Complete = true,
                    ObservedAtUtc = document.ObservedAtUtc,
                    Characters = characters.ToArray(),
                },
                clock.GetUtcNow().UtcDateTime
            );
            _profilePaths = profilePaths;
            return observation;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (BlizzardApiException)
        {
            throw;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new InvalidDataException(
                "Blizzard guild roster did not match the expected complete Forever schema; the existing roster was retained."
            );
        }
    }

    public async Task<ProfessionObservation?> GetProfessionsAsync(RosterCharacter character, CancellationToken cancellationToken)
    {
        var path = CharacterProfilePath(character) + ProfessionSuffix;
        BlizzardDocument document;
        try
        {
            document = await api.GetAsync(path, options.ProfileNamespace, cancellationToken);
        }
        catch (BlizzardApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound && exception.Resource == "resource")
        {
            return null;
        }
        try
        {
            var root = document.Data;
            if (HasNext(root))
                throw new InvalidDataException("Paginated profession data is not a complete profession observation.");
            if (root.TryGetProperty("character", out var owner) && IdValue(owner.GetProperty("id")) != character.Id)
                throw new InvalidDataException("Blizzard profession data belongs to another character.");
            var complete = true;
            var sections = 0;
            var skills = new List<ProfessionSkill>();
            foreach (var section in new[] { "primaries", "secondaries" })
            {
                if (!root.TryGetProperty(section, out var entries))
                {
                    complete = false;
                    continue;
                }
                if (entries.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("Invalid Blizzard profession section.");
                sections++;
                foreach (var entry in entries.EnumerateArray())
                {
                    var profession = entry.GetProperty("profession");
                    var id = IdValue(profession.GetProperty("id"));
                    var name = Text(profession.GetProperty("name"));
                    var specialization = ReportedSpecialization(entry);
                    if (entry.TryGetProperty("tiers", out var tiers))
                        foreach (var tier in tiers.EnumerateArray())
                            Add(tier, IdValue(tier.GetProperty("tier").GetProperty("id")));
                    else
                        Add(entry, "");
                    void Add(JsonElement values, string tier) =>
                        skills.Add(
                            new ProfessionSkill
                            {
                                Id = id,
                                Name = name,
                                Tier = tier,
                                Skill = Rank(values, "skill_points"),
                                MaxSkill = Rank(values, "max_skill_points"),
                                ObservedAtUtc = document.ObservedAtUtc,
                                Specialization = specialization,
                                KnownRecipes = Recipes(values),
                            }
                        );
                }
            }
            if (sections == 0)
                return null;
            return RosterValidator.Validate(
                new ProfessionObservation
                {
                    Complete = complete,
                    ObservedAtUtc = document.ObservedAtUtc,
                    Skills = skills.ToArray(),
                },
                document.ObservedAtUtc,
                clock.GetUtcNow().UtcDateTime
            );
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new InvalidDataException("Blizzard professions did not match the expected schema; previous profession data was retained.");
        }
    }

    public async Task<ProfessionObservation?> EnrichProfessionSpecializationsAsync(RosterCharacter character, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (character.Id is null || character.Professions is not { } professions || !professions.Skills.Any(NeedsCheck))
            return null;

        BlizzardDocument document;
        try
        {
            document = await api.GetAsync(CharacterProfilePath(character) + "/quests/completed", options.ProfileNamespace, cancellationToken);
        }
        catch (BlizzardApiException exception)
            when (exception.Resource == BlizzardApiClient.InvalidQuestDocument
                || (exception.Resource == "resource" && exception.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            )
        {
            return null;
        }

        var checkedAt = clock.GetUtcNow().UtcDateTime;
        var root = document.Data;
        if (
            document.ObservedAtUtc < professions.ObservedAtUtc
            || document.ObservedAtUtc > checkedAt.AddMinutes(1)
            || root.ValueKind != JsonValueKind.Object
            || !HasUnpaginatedShape(root)
            || !root.TryGetProperty("character", out var owner)
            || owner.ValueKind != JsonValueKind.Object
            || !owner.TryGetProperty("id", out var id)
            || IdValueOrNull(id) != character.Id
            || !root.TryGetProperty("quests", out var quests)
            || quests.ValueKind != JsonValueKind.Array
        )
            return null;

        var completedUnlocks = new HashSet<int>();
        foreach (var quest in quests.EnumerateArray())
        {
            if (
                quest.ValueKind != JsonValueKind.Object
                || !quest.TryGetProperty("id", out var questId)
                || questId.ValueKind != JsonValueKind.Number
                || !questId.TryGetInt32(out var value)
                || value <= 0
            )
                return null;
            if (ForeverProfessionUnlocks.IsUnlockQuest(value))
                completedUnlocks.Add(value);
        }

        return professions with
        {
            Skills = professions
                .Skills.Select(skill =>
                    NeedsCheck(skill) && (skill.UnlockQuestsObservedAtUtc is not { } previous || document.ObservedAtUtc >= previous)
                        ? ForeverProfessionUnlocks.Apply(skill, completedUnlocks, document.ObservedAtUtc, checkedAt)
                        : skill
                )
                .ToArray(),
        };

        bool NeedsCheck(ProfessionSkill skill) => skill.ObservedAtUtc == professions.ObservedAtUtc && ForeverProfessionUnlocks.NeedsCheck(skill, now);
    }

    public async Task<Uri?> GetCharacterPortraitAsync(RosterCharacter character, CancellationToken cancellationToken)
    {
        if (character.Id is null)
            return null;
        BlizzardDocument document;
        try
        {
            document = await api.GetAsync(CharacterProfilePath(character) + "/character-media", options.ProfileNamespace, cancellationToken);
        }
        catch (BlizzardApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound && exception.Resource == "resource")
        {
            return null;
        }
        var root = document.Data;
        if (
            root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("character", out var owner)
            || owner.ValueKind != JsonValueKind.Object
            || !owner.TryGetProperty("id", out var id)
            || IdValue(id) != character.Id
            || !root.TryGetProperty("assets", out var assets)
            || assets.ValueKind != JsonValueKind.Array
        )
            return null;
        foreach (var asset in assets.EnumerateArray())
            if (
                asset.ValueKind == JsonValueKind.Object
                && asset.TryGetProperty("key", out var key)
                && key.ValueKind == JsonValueKind.String
                && key.ValueEquals("avatar")
                && asset.TryGetProperty("value", out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: <= 2048 } url
                && Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && uri.Host == "render.worldofwarcraft.com"
                && uri.IsDefaultPort
                && uri.UserInfo.Length == 0
                && uri.Query.Length == 0
                && uri.Fragment.Length == 0
                && uri.AbsolutePath.StartsWith($"/forever-{options.Region}/character/", StringComparison.Ordinal)
            )
                return uri;
        return null;
    }

    public async Task<CharacterTalents?> GetCharacterTalentsAsync(RosterCharacter character, CancellationToken cancellationToken)
    {
        if (character.Id is null)
            return null;
        BlizzardDocument document;
        try
        {
            document = await api.GetAsync(CharacterProfilePath(character) + "/specializations", options.ProfileNamespace, cancellationToken);
        }
        catch (BlizzardApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound && exception.Resource == "resource")
        {
            return null;
        }
        var root = document.Data;
        if (
            root.ValueKind != JsonValueKind.Object
            || !HasUnpaginatedShape(root)
            || !root.TryGetProperty("character", out var owner)
            || owner.ValueKind != JsonValueKind.Object
            || !owner.TryGetProperty("id", out var id)
            || IdValueOrNull(id) != character.Id
            || !root.TryGetProperty("specialization_groups", out var groups)
            || groups.ValueKind != JsonValueKind.Array
            || groups.GetArrayLength() is < 1 or > 2
        )
            return null;

        JsonElement? active = null;
        JsonElement? alternate = null;
        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object || !group.TryGetProperty("is_active", out var isActive))
                return null;
            if (isActive.ValueKind == JsonValueKind.True && active is null)
                active = group;
            else if (isActive.ValueKind == JsonValueKind.False && alternate is null)
                alternate = group;
            else
                return null;
        }
        if (active is not { } build || ReadTalentTrees(build) is not { } trees)
            return null;
        return new(trees, alternate is { } other ? ReadTalentTrees(other) : null);
    }

    private string CharacterProfilePath(RosterCharacter character) =>
        character.Id is not null && _profilePaths.TryGetValue(character.Id, out var profile)
            ? profile
            : options
                .ProfessionPathTemplate[..^ProfessionSuffix.Length]
                .Replace("{first}", Uri.EscapeDataString(character.FirstName.ToLowerInvariant()), StringComparison.Ordinal)
                .Replace("{last}", Uri.EscapeDataString(character.LastName.ToLowerInvariant()), StringComparison.Ordinal);

    private async Task<Dictionary<string, string>> ClassesAsync(CancellationToken cancellationToken)
    {
        var document = await api.GetAsync("/data/wow/playable-class/index", options.StaticNamespace, cancellationToken);
        return document
            .Data.GetProperty("classes")
            .EnumerateArray()
            .ToDictionary(item => IdValue(item.GetProperty("id")), item => Text(item.GetProperty("name")), StringComparer.Ordinal);
    }

    private string ProfilePath(string href)
    {
        if (
            !Uri.TryCreate(href, UriKind.Absolute, out var uri)
            || uri.Scheme != "https"
            || uri.Host != options.ApiHost
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !uri.AbsolutePath.StartsWith("/profile/wow/character/", StringComparison.Ordinal)
            || uri.AbsolutePath.EndsWith(ProfessionSuffix, StringComparison.Ordinal)
        )
            throw new InvalidDataException("Blizzard character link points outside the expected regional character resources.");
        // Ignore all returned query parameters; the client applies our own namespace and locale.
        return uri.AbsolutePath;
    }

    private static string IdValue(JsonElement value) =>
        IdValueOrNull(value) ?? throw new InvalidDataException("Expected a positive stable Blizzard ID.");

    private static string? IdValueOrNull(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var id) && id > 0 ? id.ToString(CultureInfo.InvariantCulture) : null;

    private static string Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new InvalidDataException("Expected Blizzard text data.");

    private static int? Rank(JsonElement value, string field) =>
        value.TryGetProperty(field, out var rank) && rank.ValueKind != JsonValueKind.Null ? rank.GetInt32() : null;

    private static ProfessionSpecialization? ReportedSpecialization(JsonElement entry) =>
        entry.TryGetProperty("specialization", out var specialization)
        && specialization.ValueKind == JsonValueKind.Object
        && specialization.TryGetProperty("name", out var name)
        && name.ValueKind == JsonValueKind.String
        && name.GetString()?.Trim() is { Length: > 0 and <= 100 } value
        && !value.Any(char.IsControl)
            ? new(value)
            : null;

    private static TalentTreePoints[]? ReadTalentTrees(JsonElement group)
    {
        if (!group.TryGetProperty("specializations", out var trees) || trees.ValueKind != JsonValueKind.Array || trees.GetArrayLength() > 3)
            return null;
        var result = new TalentTreePoints[trees.GetArrayLength()];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var tree in trees.EnumerateArray())
        {
            if (
                tree.ValueKind != JsonValueKind.Object
                || !tree.TryGetProperty("specialization_name", out var label)
                || ReadTalentTreeName(label) is not { Length: > 0 } name
                || !seen.Add(name)
                || !tree.TryGetProperty("spent_points", out var points)
                || points.ValueKind != JsonValueKind.Number
                || !points.TryGetInt32(out var value)
                || value is < 0 or > MaximumTalentTreePoints
            )
                return null;
            result[index++] = new(name, value);
        }
        return result;
    }

    private static string? ReadTalentTreeName(JsonElement label)
    {
        if (label.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            return label.GetString() is { Length: > 0 and <= 100 } name && !name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')
                ? name.Trim()
                : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static KnownRecipe[]? Recipes(JsonElement values)
    {
        if (!values.TryGetProperty("known_recipes", out var recipes))
            return null;
        if (recipes.ValueKind != JsonValueKind.Array || recipes.GetArrayLength() > 5000)
            throw new InvalidDataException("Invalid bounded known recipe list.");
        return recipes
            .EnumerateArray()
            .Select(recipe => new KnownRecipe { Id = IdValue(recipe.GetProperty("id")), Name = Text(recipe.GetProperty("name")) })
            .ToArray();
    }

    private static bool HasNext(JsonElement root) =>
        root.TryGetProperty("_links", out var links) && links.TryGetProperty("next", out var next) && next.ValueKind != JsonValueKind.Null
        || root.TryGetProperty("page_count", out var pages) && pages.GetInt32() > 1;

    private static bool HasUnpaginatedShape(JsonElement root) =>
        (!root.TryGetProperty("_links", out var links) || links.ValueKind == JsonValueKind.Object)
        && (!root.TryGetProperty("page_count", out var pages) || (pages.ValueKind == JsonValueKind.Number && pages.TryGetInt32(out _)))
        && !HasNext(root);
}
