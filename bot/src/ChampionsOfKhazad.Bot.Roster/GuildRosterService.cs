using Microsoft.Extensions.Logging;

namespace ChampionsOfKhazad.Bot.Roster;

public sealed class GuildRosterService(
    GuildRosterOptions options,
    IGuildRosterSource source,
    IRosterStore store,
    IRosterNoticeStore notices,
    TimeProvider clock,
    ILogger<GuildRosterService>? logger = null
) : IDisposable
{
    private static readonly TimeSpan CharacterProfileBudget = TimeSpan.FromSeconds(2);
    private readonly SemaphoreSlim _gate = new(1, 1);
    public string ScopeId => $"{options.GuildId}:{source.Id}";
    public bool Enabled => options.Enabled;
    public bool IsMock => source.IsMock;
    public bool NotificationsEnabled => options.Enabled && options.MilestoneChannelId is > 0;

    public async Task RefreshAsync(CancellationToken cancellationToken, bool force = false)
    {
        if (!options.Enabled)
            return;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var previous = await store.GetAsync(ScopeId, cancellationToken) ?? new RosterState { Id = ScopeId };
            var now = clock.GetUtcNow().UtcDateTime;
            if (!force && previous.CheckedAtUtc is { } last && now - last < TimeSpan.FromSeconds(options.RefreshSeconds))
                return;
            RosterState current;
            try
            {
                var observation = RosterValidator.Validate(await source.GetRosterAsync(cancellationToken), now);
                if (previous.SourceGuildId is not null && observation.GuildId is not null && previous.SourceGuildId != observation.GuildId)
                    throw new InvalidDataException("The roster response belongs to a different source guild.");
                if (previous.ObservedAtUtc is { } observed && observation.ObservedAtUtc < observed)
                    throw new InvalidDataException("The roster response is older than the accepted observation.");
                var members = new List<RosterCharacter>();
                var specializationCandidates = new List<int>();
                var professionAttempts = 0;
                var professionUnavailable = 0;
                var professionFailures = 0;
                var professionPartial = 0;
                var professionOlder = 0;
                var oldMembers = previous.Characters.ToDictionary(member => member.LookupKey, StringComparer.Ordinal);
                foreach (var incoming in observation.Characters)
                {
                    var old = oldMembers.GetValueOrDefault(incoming.LookupKey);
                    var member = incoming with
                    {
                        IdentityInstance = incoming.Id is null ? old?.IdentityInstance ?? Guid.NewGuid().ToString("N") : null,
                        Professions = old?.Professions,
                        ProfessionsCheckedAtUtc = old?.ProfessionsCheckedAtUtc,
                        ProfessionRefreshFailed = old?.ProfessionRefreshFailed ?? false,
                    };
                    if (!source.HasSeparateProfessionRequests && incoming.Professions is { } combined)
                        member = member with
                        {
                            Professions = Merge(old?.Professions, RosterValidator.Validate(combined, observation.ObservedAtUtc, now)),
                            ProfessionsCheckedAtUtc = now,
                            ProfessionRefreshFailed = false,
                        };
                    else if (
                        source.HasSeparateProfessionRequests
                        && (
                            member.ProfessionsCheckedAtUtc is not { } checkedAt
                            || now - checkedAt >= TimeSpan.FromSeconds(options.ProfessionRefreshSeconds)
                        )
                    )
                    {
                        professionAttempts++;
                        try
                        {
                            var separate = await source.GetProfessionsAsync(incoming, cancellationToken);
                            var checkedAtUtc = clock.GetUtcNow().UtcDateTime;
                            var validated = separate is null ? null : RosterValidator.Validate(separate, checkedAtUtc, checkedAtUtc);
                            if (validated is null)
                                professionUnavailable++;
                            else
                            {
                                if (!validated.Complete)
                                    professionPartial++;
                                if (member.Professions is { } known && validated.ObservedAtUtc < known.ObservedAtUtc)
                                    professionOlder++;
                                else
                                    specializationCandidates.Add(members.Count);
                            }
                            member = member with
                            {
                                Professions = validated is null ? member.Professions : Merge(member.Professions, validated),
                                ProfessionsCheckedAtUtc = checkedAtUtc,
                                ProfessionRefreshFailed = separate is null,
                            };
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception exception)
                        {
                            professionFailures++;
                            logger?.LogDebug(
                                "Profession refresh failed for character {CharacterId}; category {FailureCategory}",
                                incoming.Id,
                                exception is InvalidDataException ? "invalid_data" : "source_failure"
                            );
                            member = member with { ProfessionsCheckedAtUtc = clock.GetUtcNow().UtcDateTime, ProfessionRefreshFailed = true };
                        }
                    }
                    members.Add(member);
                }
                await EnrichProfessionSpecializationsAsync(members, specializationCandidates, cancellationToken);
                if (!previous.ProgressTimesBackfilled)
                    previous = await TryBackfillProgressTimesAsync(previous, cancellationToken);
                current = previous with
                {
                    SourceId = source.Id,
                    IsMock = source.IsMock,
                    GuildName = observation.GuildName,
                    SourceGuildId = observation.GuildId ?? previous.SourceGuildId,
                    ObservedAtUtc = observation.ObservedAtUtc,
                    CheckedAtUtc = clock.GetUtcNow().UtcDateTime,
                    LastSucceededAtUtc = clock.GetUtcNow().UtcDateTime,
                    LastRefreshFailed = false,
                    Characters = members.ToArray(),
                };
                if (professionAttempts > 0)
                    logger?.LogInformation(
                        "Profession scan: {Attempts} attempted, {Unavailable} unavailable, {Failures} failed, {Partial} partial, {Older} older responses retained newer data; duration {DurationMs} ms; source timestamps {OldestSourceAtUtc} to {NewestSourceAtUtc}",
                        professionAttempts,
                        professionUnavailable,
                        professionFailures,
                        professionPartial,
                        professionOlder,
                        (current.CheckedAtUtc!.Value - now).TotalMilliseconds,
                        members.SelectMany(member => member.Professions?.Skills ?? []).Select(skill => (DateTime?)skill.ObservedAtUtc).Min(),
                        members.SelectMany(member => member.Professions?.Skills ?? []).Select(skill => (DateTime?)skill.ObservedAtUtc).Max()
                    );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                await store.TrySaveAsync(previous with { CheckedAtUtc = clock.GetUtcNow().UtcDateTime, LastRefreshFailed = true }, cancellationToken);
                throw;
            }
            var changes = RosterMilestones.Compare(previous, current, options, now, NotificationsEnabled);
            current = current with { Progress = changes.Progress, Celebrations = changes.Celebrations };
            if (!await store.TrySaveAsync(current, cancellationToken))
                return;
            // Best effort by design: no transaction spans snapshot/progress and notice writes.
            await notices.RemoveDepartedPendingAsync(ScopeId, current.Characters.Select(member => member.Key).ToArray(), cancellationToken);
            foreach (var notice in changes.Notices)
                await notices.AddPendingAsync(notice, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeliverAsync(IRosterNotificationSender sender, CancellationToken cancellationToken)
    {
        if (!NotificationsEnabled)
            return;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await store.GetAsync(ScopeId, cancellationToken);
            if (state?.ObservedAtUtc is null)
                return;
            var members = state.Characters.ToDictionary(member => member.Key, StringComparer.Ordinal);
            await notices.RemoveDepartedPendingAsync(ScopeId, members.Keys.ToArray(), cancellationToken);
            var pending = await notices.GetPendingAsync(ScopeId, cancellationToken);
            foreach (
                var batch in RosterText.NoticeBatches(
                    pending.Where(item => item.Celebration == RosterCelebrationKind.Guild || members.ContainsKey(item.CharacterKey))
                )
            )
            {
                var message = batch;
                if (
                    batch.Notices.Where(notice => notice.IncludePortrait).Take(2).ToArray() is [var portraitNotice]
                    && members.TryGetValue(portraitNotice.CharacterKey, out var member)
                )
                    message = batch with { PortraitUrl = await TryGetPortraitAsync(member, cancellationToken) };
                var messageId = await sender.SendAsync(options.GuildId, options.MilestoneChannelId!.Value, message, cancellationToken);
                foreach (var notice in batch.Notices)
                    await notices.MarkSentAsync(notice.Id, clock.GetUtcNow().UtcDateTime, messageId, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<(Uri? Portrait, CharacterTalents? Talents)> TryGetCharacterProfileAsync(
        RosterCharacter member,
        CancellationToken cancellationToken
    )
    {
        using var deadline = new CancellationTokenSource(CharacterProfileBudget, clock);
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var portrait = await TryReadProfilePartAsync("portrait", source.GetCharacterPortraitAsync, member, lookup.Token, cancellationToken);
        var talents = await TryReadProfilePartAsync("talents", source.GetCharacterTalentsAsync, member, lookup.Token, cancellationToken);
        return (portrait, talents);
    }

    private async Task<Uri?> TryGetPortraitAsync(RosterCharacter member, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(CharacterProfileBudget, clock);
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        return await TryReadProfilePartAsync("portrait", source.GetCharacterPortraitAsync, member, lookup.Token, cancellationToken);
    }

    private async Task<T?> TryReadProfilePartAsync<T>(
        string part,
        Func<RosterCharacter, CancellationToken, Task<T?>> read,
        RosterCharacter member,
        CancellationToken lookupToken,
        CancellationToken cancellationToken
    )
        where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (lookupToken.IsCancellationRequested)
            return null;
        try
        {
            var result = await read(member, lookupToken).WaitAsync(lookupToken);
            lookupToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger?.LogDebug("Skipping unavailable guild character {ProfilePart}", part);
            return null;
        }
    }

    private async Task EnrichProfessionSpecializationsAsync(List<RosterCharacter> members, List<int> candidates, CancellationToken cancellationToken)
    {
        if (candidates.Count == 0)
            return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        foreach (var index in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested)
                return;
            var member = members[index];
            try
            {
                if (await source.EnrichProfessionSpecializationsAsync(member, lookup.Token) is { } enriched)
                    members[index] = member with { Professions = enriched };
            }
            catch (Exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                logger?.LogDebug("Stopping optional profession unlock lookups for this scan; keeping the collected profession data");
                return;
            }
        }
    }

    private async Task<RosterState> TryBackfillProgressTimesAsync(RosterState state, CancellationToken cancellationToken)
    {
        if (state.Progress.All(item => item.RecordedAtUtc.HasValue))
            return state with { ProgressTimesBackfilled = true };

        IReadOnlyList<RosterNotice> legacyNotices;
        try
        {
            legacyNotices = await notices.GetProgressNoticesAsync(state.Id, cancellationToken);
        }
        catch (Exception exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger?.LogWarning(
                "Legacy milestone notice lookup failed; continuing without backfill. Failure category: {FailureCategory}",
                exception.GetType().Name
            );
            return state;
        }

        var noticeTimes = legacyNotices
            .Where(notice => notice.CreatedAtUtc != default)
            .GroupBy(notice => (notice.CharacterKey, notice.TrackKey, notice.Threshold))
            .ToDictionary(group => group.Key, group => group.Min(notice => notice.CreatedAtUtc));
        var progress = state
            .Progress.Select(item =>
                item.RecordedAtUtc is null && noticeTimes.TryGetValue((item.CharacterKey, item.TrackKey, item.HighWater), out var recordedAt)
                    ? item with
                    {
                        RecordedAtUtc = recordedAt,
                    }
                    : item
            )
            .ToArray();
        return state with { Progress = progress, ProgressTimesBackfilled = true };
    }

    private static ProfessionObservation Merge(ProfessionObservation? old, ProfessionObservation incoming)
    {
        if (old is null)
            return incoming;
        if (incoming.ObservedAtUtc < old.ObservedAtUtc)
            return old;
        var skills = incoming.Complete
            ? new Dictionary<string, ProfessionSkill>(StringComparer.Ordinal)
            : old.Skills.ToDictionary(skill => skill.TrackKey, StringComparer.Ordinal);
        foreach (var skill in incoming.Skills)
        {
            var previous = old.Skills.FirstOrDefault(item => item.TrackKey == skill.TrackKey);
            skills[skill.TrackKey] =
                previous is not null && previous.ObservedAtUtc > skill.ObservedAtUtc ? previous
                : skill.Specialization is null && previous?.UnlockQuestsObservedAtUtc is { } questsAt
                    ? skill with
                    {
                        Specialization =
                            skill.Skill is >= ProfessionSpecialization.MinimumQuestSkill
                            && previous.Specialization is { UnlockQuestId: not null } recorded
                                ? recorded
                                : null,
                        CompletedUnlockQuestIds = previous.CompletedUnlockQuestIds,
                        UnlockQuestsObservedAtUtc = questsAt,
                        UnlockQuestsCheckedAtUtc = previous.UnlockQuestsCheckedAtUtc,
                    }
                : skill;
        }
        return incoming with { Skills = skills.Values.ToArray() };
    }

    public void Dispose() => _gate.Dispose();
}
