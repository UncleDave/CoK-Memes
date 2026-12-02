namespace ChampionsOfKhazad.Bot.Roster.Blizzard;

internal static class ForeverProfessionUnlocks
{
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromHours(1);

    private static readonly UnlockBranch[] Branches =
    [
        new("164", "Armorsmith", [5283, 5301]),
        new("164", "Weaponsmith", [5284, 5302]),
        new("202", "Goblin Engineer", [3639]),
        new("202", "Gnomish Engineer", [3641, 3643]),
    ];

    private static readonly HashSet<int> QuestIds = Branches.SelectMany(branch => branch.QuestIds).ToHashSet();

    public static bool NeedsCheck(ProfessionSkill skill, DateTime now) =>
        skill is { Skill: >= ProfessionSpecialization.MinimumQuestSkill, Specialization: null or { UnlockQuestId: not null } }
        && (
            skill.UnlockQuestsObservedAtUtc is not { } observed
            || observed < skill.ObservedAtUtc
            || skill.UnlockQuestsCheckedAtUtc is not { } lastCheck
            || now - lastCheck >= RecheckInterval
        )
        && Branches.Any(branch => branch.ProfessionId == skill.Id);

    public static bool IsUnlockQuest(int id) => QuestIds.Contains(id);

    public static ProfessionSkill Apply(ProfessionSkill skill, HashSet<int> completedQuests, DateTime observedAtUtc, DateTime checkedAtUtc)
    {
        var matches = Branches.Where(branch => branch.ProfessionId == skill.Id && branch.QuestIds.Any(completedQuests.Contains)).ToArray();
        var selected = SelectBranch(skill, matches);
        return skill with
        {
            Specialization = selected is null ? null : new(selected.Name, selected.QuestIds.First(completedQuests.Contains)),
            CompletedUnlockQuestIds = matches.SelectMany(branch => branch.QuestIds).Where(completedQuests.Contains).ToArray(),
            UnlockQuestsObservedAtUtc = observedAtUtc,
            UnlockQuestsCheckedAtUtc = checkedAtUtc,
        };
    }

    private static UnlockBranch? SelectBranch(ProfessionSkill skill, UnlockBranch[] matches)
    {
        if (matches is [var only])
            return only;
        if (matches.Length == 0 || skill.CompletedUnlockQuestIds is not { } previous)
            return null;

        var added = matches.Where(branch => !branch.QuestIds.Any(previous.Contains)).ToArray();
        if (added is [var newBranch])
            return newBranch;
        return added.Length == 0 && skill.Specialization?.UnlockQuestId is { } selectedQuest
            ? matches.FirstOrDefault(branch => branch.QuestIds.Contains(selectedQuest))
            : null;
    }

    private sealed record UnlockBranch(string ProfessionId, string Name, int[] QuestIds);
}
