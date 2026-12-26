using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.Services;

/// <summary>Levels, job, skill resets, the return point and the deathmatch.</summary>
public partial class CharacterService
{
    public Task<SkillResetCommit> ApplySkillResetAsync(string characterName, SkillResetWrite write) =>
        RunInventoryAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameWithSkillsAsync(characterName);
            if (character is null)
            {
                return new SkillResetCommit(false);
            }

            ItemEntity stone = null;
            if (write.Race is { } race)
            {
                // A stone id of 0 is the GM command /race, which takes no stone.
                if (race.StoneResourceId != 0)
                {
                    // The same context: the items join the tracked character.
                    await repository.GetCharacterByNameWithItemsAsync(characterName);
                    stone = character.Items?.Where(item => item.ItemResourceId == race.StoneResourceId && item.Amount > 0
                            && item.WearInfo == ItemWearType.None && item.EquippedBySummonId is null)
                        .OrderBy(item => item.Idx).FirstOrDefault();
                    if (stone is null)
                    {
                        return new SkillResetCommit(false);
                    }

                    stone.Amount -= 1;
                    if (stone.Amount == 0)
                    {
                        character.Items.Remove(stone);
                        repository.DeleteItem(stone);
                    }
                }

                // ResetJob(0) then ChangeJob(base job of the race): the base job of the new race, depth 0, no history.
                character.Race = race.Race;
                character.CurrentJob = (Job)race.Job;
                character.PreviousJobs = new Job[3];
                character.JobLvs = new int[3];
                character.JobDepth = (JobDepth)1;
            }

            character.Skills ??= new List<CharacterSkillEntity>();
            var freed = await FreeCardsOfLostSkillsAsync(repository, characterName, write.Skills);
            foreach (var skill in character.Skills.ToArray())
            {
                if (write.Skills.TryGetValue(skill.SkillId, out var level) && level > 0)
                {
                    skill.Level = level;
                }
                else
                {
                    character.Skills.Remove(skill);
                }
            }

            character.Jp = write.Jp;
            character.TalentPoint = write.TalentPoint;
            character.Jlv = write.JobLevel;
            if (write.Gold is { } gold)
            {
                character.Gold = gold;
            }

            if (write.ResetCount is { } count)
            {
                var flags = (character.FlagList ?? Array.Empty<string>())
                    .Where(flag => !flag.StartsWith(Jobs.SkillResetRules.ResetCountFlag + ":", StringComparison.Ordinal))
                    .Append($"{Jobs.SkillResetRules.ResetCountFlag}:{count}");
                character.FlagList = flags.ToArray();
            }

            await repository.SaveChangesAsync();
            return new SkillResetCommit(true, stone) { FreedCards = freed };
        });

    /// <summary>A skill taken away frees the card bound to it (<c>StructPlayer::onResetSkill</c>).</summary>
    private async Task<IReadOnlyList<FreedSkillCard>> FreeCardsOfLostSkillsAsync(ICharacterRepository repository,
        string characterName, IReadOnlyDictionary<int, byte> kept)
    {
        if (_itemTemplates is null) return Array.Empty<FreedSkillCard>();
        var character = await repository.GetCharacterByNameWithItemsAsync(characterName);
        var freed = new List<FreedSkillCard>();
        foreach (var card in character?.Items?.Where(SkillCardBindRules.IsBound).ToArray() ?? Array.Empty<ItemEntity>())
        {
            var skillId = SkillOfCard(card);
            if (skillId == 0 || kept.GetValueOrDefault((int)skillId) > 0) continue;
            var joined = FreeSkillCard(repository, character, card);
            freed.Add(new FreedSkillCard(card.Id, card.Amount, joined?.Id ?? 0));
        }

        return freed;
    }

    public Task<int?> ChangeJobAsync(string characterName, int job,
        IReadOnlyList<(int Job, int JobLevel)> previousJobs, int talentPoints)
    {
        if (string.IsNullOrEmpty(characterName) || previousJobs is null || previousJobs.Count > 3)
        {
            return Task.FromResult<int?>(null);
        }

        return RunExclusiveAsync<int?>(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameAsync(characterName);
            if (character is null)
            {
                return null;
            }

            // Three slots of previous jobs, like m_nPrevJobId[MAX_JOB_DEPTH - 1]; the slot is the depth left.
            var jobs = new Job[3];
            var jobLevels = new int[3];
            for (var depth = 0; depth < previousJobs.Count; depth++)
            {
                jobs[depth] = (Job)previousJobs[depth].Job;
                jobLevels[depth] = previousJobs[depth].JobLevel;
            }

            character.PreviousJobs = jobs;
            character.JobLvs = jobLevels;
            character.CurrentJob = (Job)job;
            character.Jlv = 1;
            // Telecaster keeps the depth as a single bit: 1 base, 2 first job, 4 second job, 8 master class.
            character.JobDepth = (JobDepth)(1 << previousJobs.Count);
            character.TalentPoint += Math.Max(0, talentPoints);

            await repository.SaveChangesAsync();
            return character.TalentPoint;
        });
    }

    public Task SaveProgressAsync(string characterName, int level, int jobLevel, long exp, long jp,
        long gold, int chaos, float x, float y, bool pkMode, PvpProgress? pvp = null, int? stamina = null,
        Huntaholic.HuntaholicProgress? huntaholic = null) => SaveProgressAsync(characterName,
        () => new CharacterProgress(level, jobLevel, exp, jp, gold, chaos, x, y, pkMode, pvp, stamina, huntaholic));

    public Task SaveProgressAsync(string characterName, Func<CharacterProgress> read)
    {
        if (string.IsNullOrEmpty(characterName))
        {
            return Task.CompletedTask;
        }

        return RunExclusiveAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameAsync(characterName);
            var (level, jobLevel, exp, jp, gold, chaos, x, y, pkMode, pvp, stamina, huntaholic) = read();
            if (character is null)
            {
                return;
            }

            if (level > 0)
            {
                character.Lv = level;
                character.MaxReachedLv = Math.Max(character.MaxReachedLv, level);
            }

            if (jobLevel > 0)
            {
                character.Jlv = jobLevel;
            }

            character.Exp = exp;
            character.Jp = jp;
            character.Gold = gold;
            character.Chaos = chaos;
            if (stamina.HasValue) character.Stamina = Math.Max(0, stamina.Value);
            character.PkMode = pkMode;
            if (pvp is { } progress)
            {
                character.ImmoralPoint = MoralityRules.Normalize(progress.ImmoralPoint);
                character.PkCount = Math.Max(0, progress.PkCount);
                character.DkCount = Math.Max(0, progress.DkCount);
            }

            // The session's HuntaHolic balance and entries, and when it left: the next login owes a refill
            // only if a 06:00 passed since (HuntaholicEntryRefill.RefillAfterLogout).
            if (huntaholic is { } holic)
            {
                character.HuntaholicPoint = Math.Max(0, holic.Point);
                character.HuntaholicEnterCount = Math.Max(0, holic.EnterCount);
                character.LogoutTime = DateTime.UtcNow;
            }

            // Without this a warp is undone by the next login: the position was never persisted
            // during play, so the character always reloaded where it last logged in.
            if (x > 0 && y > 0)
            {
                character.Position = new[] { (int)x, (int)y, 0 };
            }

            await repository.SaveChangesAsync();
        });
    }

    public Task SaveReturnPointAsync(string characterName, ReturnPoints.ReturnPoint point)
    {
        if (string.IsNullOrEmpty(characterName))
        {
            return Task.CompletedTask;
        }

        return RunExclusiveAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameAsync(characterName);
            if (character is null)
            {
                return;
            }

            character.FlagList = ReturnPoints.ReturnPointRules.Write(character.FlagList, point);
            await repository.SaveChangesAsync();
        });
    }

    public Task SaveDeathmatchScoresAsync(string characterName, int kills, int deaths)
    {
        if (string.IsNullOrEmpty(characterName))
        {
            return Task.CompletedTask;
        }

        return RunExclusiveAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameAsync(characterName);
            if (character is null)
            {
                return;
            }

            character.FlagList = Deathmatch.DeathmatchRules.WriteScores(character.FlagList, kills, deaths);
            await repository.SaveChangesAsync();
        });
    }

    public Task SaveDeathmatchEntryAsync(string characterName, ReturnPoints.ReturnPoint? entry)
    {
        if (string.IsNullOrEmpty(characterName))
        {
            return Task.CompletedTask;
        }

        return RunExclusiveAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameAsync(characterName);
            if (character is null)
            {
                return;
            }

            character.FlagList = Deathmatch.DeathmatchRules.WriteEntry(character.FlagList, entry);
            await repository.SaveChangesAsync();
        });
    }
}
