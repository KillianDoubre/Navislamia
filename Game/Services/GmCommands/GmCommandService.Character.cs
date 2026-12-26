using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Jobs;

namespace Navislamia.Game.Services.GmCommands;

/// <summary>
/// <c>/job</c>, <c>/race</c> and <c>/maxskills</c>: the job and the race go through <see cref="IJobChangeService"/>,
/// the same saves and frames as the NPC's job change and race change; the skills through the save of a learnt skill.
/// </summary>
public partial class GmCommandService
{
    private readonly IJobChangeService _jobChange;

    private async Task<bool> RunCharacterAsync(GameClient client, GmCommandDefinition definition, GmCommandLine line)
    {
        switch (definition.Command)
        {
            case GmCommand.Job:
                if (!GmCommandRules.TryParseJob(line.Args, out var job)) { Usage(client, definition); return true; }
                if (_jobChange is null) { Reply(client, "The job change is not available."); return true; }
                Reply(client, await _jobChange.ForceJobAsync(client, job) switch
                {
                    GmJobChange.Done => $"Job {job}, job level 1. Skills and JP are unchanged; /maxskills fills the new tree.",
                    GmJobChange.AlreadyThere => $"Already job {job}.",
                    GmJobChange.NotInRaceTree => $"Job {job} is not in this race's tree; change the race first (/race).",
                    GmJobChange.Busy => "A job change is already running.",
                    _ => "The job change could not be saved."
                });
                return true;

            case GmCommand.Race:
                if (!GmCommandRules.TryParseRace(line.Args, out var race)) { Usage(client, definition); return true; }
                if (_jobChange is null) { Reply(client, "The race change is not available."); return true; }
                Reply(client, await _jobChange.ForceRaceAsync(client, race) switch
                {
                    GmJobChange.Done => "Race changed: base job, skills reset and their JP given back. Reconnect to see the new body.",
                    GmJobChange.AlreadyThere => "The character already has this race.",
                    GmJobChange.Busy => "A job change is already running.",
                    _ => "The race change could not be saved."
                });
                return true;

            case GmCommand.MaxSkills:
                await MaxSkillsAsync(client);
                return true;

            case GmCommand.ResetSkills:
                await ResetPlayerSkillsAsync(client);
                return true;

            case GmCommand.PetLevel:
                RaisePetLevel(client, definition, line);
                return true;

            case GmCommand.PetEvolve:
                EvolvePet(client, definition, line);
                return true;

            case GmCommand.PetResetSkills:
                await ResetPetSkillsAsync(client, definition, line);
                return true;

            case GmCommand.PetRevive:
                RevivePet(client, definition, line);
                return true;

            case GmCommand.ResetCooldowns:
                await ResetCooldownsAsync(client, definition, line);
                return true;

            case GmCommand.Tame:
                await TameAsync(client);
                return true;

            case GmCommand.SkillCard:
                await GiveSkillCardAsync(client, definition, line);
                return true;

            default:
                return false;
        }
    }

    private async Task TameAsync(GameClient client)
    {
        if (_creatures is null) { Reply(client, "Creature service is not available."); return; }

        var result = await _creatures.TameFirstCardAsync(client);
        Reply(client, result.Status switch
        {
            Creatures.CardTamingStatus.Tamed => $"Tamed: {result.Name} ({result.Creature}).",
            Creatures.CardTamingStatus.NoEmptyCard => "The first slot of the bag holds no empty creature card.",
            _ => "The taming could not be saved."
        });
    }

    private void RaisePetLevel(GameClient client, GmCommandDefinition definition, GmCommandLine line)
    {
        if (!GmCommandRules.TryParsePetLevel(line.Args, out var targetLevel, out var slot))
        {
            Usage(client, definition);
            return;
        }

        if (_creatures is null)
        {
            Reply(client, "Creature service is not available.");
            return;
        }

        var card = _creatures.CardInSlot(client.ConnectionInfo, slot);
        if (card is null)
        {
            Reply(client, $"Formation slot {slot} has no creature.");
            return;
        }

        var result = _creatures.RaiseSummonLevel(client, card, targetLevel);
        var label = $"Slot {slot} ({card.SummonName})";
        Reply(client, result.Status switch
        {
            Creatures.SummonLevelStatus.Raised => $"{label}: level {result.Level} (JP: {card.Jp}).",
            Creatures.SummonLevelStatus.AlreadyAtOrAbove => $"{label} is already level {result.Level}.",
            Creatures.SummonLevelStatus.ExceedsFormMax =>
                $"{label} caps at level {result.MaxLevel} in stage {_creatures.FormOf(card)}; evolve it first (/petevolve {slot}).",
            Creatures.SummonLevelStatus.NoExpCurve => "No summon experience table is loaded.",
            _ => $"{label} could not be leveled."
        });
    }

    private void EvolvePet(GameClient client, GmCommandDefinition definition, GmCommandLine line)
    {
        if (!GmCommandRules.TryParsePetSlot(line.Args, out var slot))
        {
            Usage(client, definition);
            return;
        }

        if (_creatures is null)
        {
            Reply(client, "Creature service is not available.");
            return;
        }

        var card = _creatures.CardInSlot(client.ConnectionInfo, slot);
        if (card is null)
        {
            Reply(client, $"Formation slot {slot} has no creature.");
            return;
        }

        var result = _creatures.EvolveSummon(client, card);
        var label = $"Slot {slot} ({card.SummonName})";
        Reply(client, result.Status switch
        {
            Creatures.SummonEvolveStatus.Evolved => $"{label} evolved to stage {result.NewForm} (level {card.Level}).",
            Creatures.SummonEvolveStatus.LevelTooLow =>
                $"{label} needs at least level {result.RequiredLevel} to evolve (currently level {card.Level}). Use /petlevel {result.RequiredLevel} {slot} first.",
            Creatures.SummonEvolveStatus.FinalForm => $"{label} is already at its final evolution.",
            _ => $"{label} cannot evolve."
        });
    }

    private async Task ResetPlayerSkillsAsync(GameClient client)
    {
        if (_jobChange is null)
        {
            Reply(client, "The skill reset is not available.");
            return;
        }

        Reply(client, await _jobChange.ForceResetSkillsAsync(client) switch
        {
            GmJobChange.Done => $"Skills reset. JP: {client.ConnectionInfo.CharacterJp}, TP: {client.ConnectionInfo.CharacterTalentPoint}.",
            GmJobChange.AlreadyThere => "No learned skills to reset.",
            GmJobChange.Busy => "A job or skill change is already running.",
            _ => "The skill reset could not be saved."
        });
    }

    private async Task ResetPetSkillsAsync(GameClient client, GmCommandDefinition definition, GmCommandLine line)
    {
        if (!GmCommandRules.TryParsePetSlot(line.Args, out var slot))
        {
            Usage(client, definition);
            return;
        }

        if (_creatures is null)
        {
            Reply(client, "Creature service is not available.");
            return;
        }

        var card = _creatures.CardInSlot(client.ConnectionInfo, slot);
        if (card is null)
        {
            Reply(client, $"Formation slot {slot} has no creature.");
            return;
        }

        var result = await _creatures.ResetSummonSkillsAsync(client, card);
        var label = $"Slot {slot} ({card.SummonName})";
        Reply(client, result.Status switch
        {
            Creatures.SummonSkillResetStatus.Reset => $"{label}: {result.RemovedCount} skill(s) reset (JP: {result.RestoredJp}).",
            Creatures.SummonSkillResetStatus.AlreadyEmpty => $"{label} has no learned skills to reset.",
            Creatures.SummonSkillResetStatus.NotSaved => $"{label}: the skill reset could not be saved.",
            _ => $"{label} skills cannot be reset."
        });
    }

    private void RevivePet(GameClient client, GmCommandDefinition definition, GmCommandLine line)
    {
        if (!GmCommandRules.TryParsePetSlot(line.Args, out var slot))
        {
            Usage(client, definition);
            return;
        }

        if (_creatures is null)
        {
            Reply(client, "Creature service is not available.");
            return;
        }

        var card = _creatures.CardInSlot(client.ConnectionInfo, slot);
        if (card is null)
        {
            Reply(client, $"Formation slot {slot} has no creature.");
            return;
        }

        var (hp, maxHp, _, maxMp) = _creatures.VitalsOf(client, card);
        var label = $"Slot {slot} ({card.SummonName})";
        if (hp > 0)
        {
            Reply(client, $"{label} is already alive.");
            return;
        }

        _creatures.SetSummonVitals(client, card, maxHp, maxMp);
        Reply(client, $"{label} revived ({maxHp} HP, {maxMp} MP).");
    }

    private async Task ResetCooldownsAsync(GameClient client, GmCommandDefinition definition, GmCommandLine line)
    {
        if (line.Args.Length != 0)
        {
            Usage(client, definition);
            return;
        }

        var info = client.ConnectionInfo;
        var (playerSkills, petSkills) = _skillCastService?.ResetCooldowns(client) ?? (0, 0);

        var now = ServerClock.Now;
        var itemGroups = 0;
        await info.ItemUseLock.WaitAsync();
        try
        {
            foreach (var readyAt in info.ItemCooldowns.Values)
            {
                if (unchecked((int)(readyAt - now)) > 0) itemGroups++;
            }

            lock (info.ItemCooldowns) info.ItemCooldowns.Clear();
            info.NextInventoryArrangeAt = default;
            client.Connection.Send(GameCharacterPackets.BuildItemCoolTime(info.ItemCooldowns, now));
        }
        finally
        {
            info.ItemUseLock.Release();
        }

        Reply(client, $"Cooldowns reset ({playerSkills} skill(s), {petSkills} pet skill(s), {itemGroups} item group(s)).");
    }

    /// <summary>
    /// Every skill of the character's trees at its tree's maximum, without JP and whatever the level, job level or
    /// prerequisites: one save, then the raised levels in one <c>TS_SC_SKILL_LIST</c> and the stats, as <c>/learn</c>.
    /// </summary>
    private async Task MaxSkillsAsync(GameClient client)
    {
        var info = client.ConnectionInfo;
        var learned = new Dictionary<int, byte>(info.LearnedSkills);
        var jobs = info.PreviousJobs.Select(entry => entry.Job).Append(info.CharacterJob);
        var raised = GmCommandRules.MaxSkillLevels(_skillCatalog, jobs, learned);
        if (raised.Count == 0)
        {
            Reply(client, "Every skill of this job is already at its maximum.");
            return;
        }

        if (!await _characterService.SaveLearnedSkillsAsync(info.CharacterName, raised))
        {
            Reply(client, "The skills could not be saved.");
            return;
        }

        info.LearnedSkills.Merge(raised);

        client.Connection.Send(GameCharacterPackets.BuildSkillList(info.CharacterHandle, raised.ToArray()));
        _statService.RefreshPassives(info);
        SendStats(client);
        Reply(client, $"{raised.Count} skills raised to their maximum level.");
    }

    private async Task GiveSkillCardAsync(GameClient client, GmCommandDefinition definition, GmCommandLine line)
    {
        if (!GmCommandRules.TryParseSkillCard(line.Args, out var codeOrSkillId, out var enhance))
        {
            Usage(client, definition);
            return;
        }

        int cardCode;
        if (_itemMatch is not null)
        {
            if (_itemMatch.TryGetFields(codeOrSkillId, out var fields)
                && fields.Group == DataAccess.Entities.Enums.ItemGroup.Skillcard)
            {
                cardCode = codeOrSkillId;
            }
            else if (_itemMatch.TryGetSkillCardForSkill(codeOrSkillId, out var resolved))
            {
                cardCode = resolved;
            }
            else
            {
                Reply(client, $"Unknown skill card or skill id {codeOrSkillId}.");
                return;
            }
        }
        else if (_itemCatalog.Contains(codeOrSkillId))
        {
            cardCode = codeOrSkillId;
        }
        else
        {
            Reply(client, $"Unknown skill card or skill id {codeOrSkillId}.");
            return;
        }

        var added = await _characterService.AddItemAsync(client.ConnectionInfo.CharacterName, cardCode, 1, null, enhance);
        if (added is null)
        {
            Reply(client, "The skill card could not be added.");
            return;
        }

        foreach (var packet in GameCharacterPackets.BuildInventory(new[] { added }))
        {
            client.Connection.Send(packet);
        }

        Reply(client, $"Skill card {cardCode} +{enhance} added.");
    }
}
