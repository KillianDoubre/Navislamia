using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Creatures;

/// <summary>The stats of a summon, from its row, its level, its passives, its equipment, its states and its master.</summary>
public sealed partial class CreatureService
{
    /// <summary>
    /// <c>SendAddSummonMessage</c>: 301, then the summon's stats, vitals, level and experience, all on its handle.
    /// </summary>
    private void SendSummonInfo(GameClient client, CreatureCard card)
    {
        if (!_catalog.TryGetSummon(card.SummonCode, out var resource))
        {
            return;
        }

        if (card.SummonHandle == 0)
        {
            card.SummonHandle = WorldObjectHandle.Next();
        }

        var stats = StatsOf(client.ConnectionInfo, card, resource);
        var (hp, mp) = Vitals(card, stats);
        client.Connection.Send(GameSummonPackets.BuildAddSummonInfo(card.Handle, card.SummonHandle, card.SummonName,
            card.SummonCode, card.Level, card.Sp));
        client.Connection.Send(GameStatPackets.BuildStatInfo(card.SummonHandle, stats, StatInfoType.Total));
        client.Connection.Send(GameStatPackets.BuildStatInfo(card.SummonHandle, new StatBlock(), StatInfoType.ByItem));
        client.Connection.Send(GameStatPackets.BuildHpMp(card.SummonHandle, 0, hp, (int)stats.MaxHp, 0, mp,
            (int)stats.MaxMp));
        client.Connection.Send(GameCharacterPackets.BuildLevelUpdate(card.SummonHandle, card.Level, card.Level));
        client.Connection.Send(GameCharacterPackets.BuildExpUpdate(card.SummonHandle, card.Exp, card.Jp));
        SendSp(client, card, stats);
        // StructPlayer::AddSummon: SendSkillMessage after the summon's information.
        client.Connection.Send(GameCharacterPackets.BuildSkillList(card.SummonHandle, SkillEntriesOf(client.ConnectionInfo,
            card)));
        card.InfoSent = true;
    }

    /// <summary>A summon never saved with vitals (a fresh one) starts full.</summary>
    private static (int Hp, int Mp) Vitals(CreatureCard card, StatBlock stats)
    {
        var maxHp = Math.Max(1, (int)stats.MaxHp);
        var maxMp = Math.Max(0, (int)stats.MaxMp);
        // A row never written with vitals starts full; a known 0 HP is a dead summon and stays dead.
        var hp = !card.HpKnown ? maxHp : Math.Clamp(card.Hp, 0, maxHp);
        var mp = !card.HpKnown ? maxMp : Math.Clamp(card.Mp, 0, maxMp);
        return (hp, mp);
    }

    private static int CreatureMastery(ConnectionInfo info) =>
        info.LearnedSkills.TryGetValue(SummonProgression.CreatureMasterySkill, out var level) ? level : 0;

    /// <summary>The master's side of a summon's stats: its level, its Creature Mastery and the card's enhance.</summary>
    private SummonStatContext Context(ConnectionInfo info, CreatureCard card) =>
        new(Math.Max(1, info.CharacterLevel), CreatureMastery(info), _catalog.Enhance(card.Enhance).StatAmplify);

    private StatBlock StatsOf(ConnectionInfo info, CreatureCard card, SummonResourceInfo resource)
    {
        var block = CreatureRules.SummonStats(resource, card.Level, Context(info, card));
        block.MaxSp = 1000;
        var masterSp = _passives is null ? Array.Empty<StatEffect>()
            : info.LearnedSkills.SelectMany(s => _passives.ResolveForSummon(s.Key, s.Value)).ToArray();
        // StructSummon::CalculateStat: bit 23 means MaxSP here. Flat additions precede amplification; the master's
        // m_ParameterForSummon (10031/10032) adds to and amplifies max HP, MP, SP and the HP/MP regeneration.
        var skills = SkillsOf(info, card);
        CreatureItemRatios? itemRatios = null;
        if (_passives is not null)
        {
            foreach (var (skillId, level) in skills)
            {
                if (level > 0 && _passives.ItemExpert(skillId) is { } ratios)
                {
                    itemRatios = ratios;
                    break;
                }
            }
        }

        var worn = ItemEffectsOf(info, card).Select(e =>
        {
            var mapped = e.Target == StatTarget.MaxStamina ? e with { Target = StatTarget.MaxSp } : e;
            if (itemRatios is { } r && !mapped.IsPercent)
            {
                var scale = r.Of(mapped.Target);
                if (scale != 1f) mapped = mapped with { Value = mapped.Value * scale };
            }
            return mapped;
        }).ToArray();
        StatCalculator.ApplyEffects(block, worn, masterSp);

        if (_passives is null)
        {
            return block;
        }

        // The summon's own passives (StructSummon::applyPassiveSkillEffect): armor class is checked for 10010.
        var wornArmor = WornArmorTypeOf(info, card);
        var wearer = new PassiveWearer(null, false, wornArmor);
        var effects = skills.SelectMany(skill => wornArmor is null
                ? _passives.Resolve(skill.Key, skill.Value, null)
                : _passives.Resolve(skill.Key, wearer, skill.Value))
            .ToArray();
        if (effects.Length > 0)
        {
            StatCalculator.ApplyEffects(block, effects);
        }

        // Master's 32302 (master stats -> summon) and 32303 (summon stats -> summon).
        var masterParamEffects = info.LearnedSkills
            .SelectMany(s => (_passives.ResolveParamBased(s.Key, s.Value) ?? Array.Empty<ParamBasedEffect>())
                .Select(e => SkillEnchantCatalog.ApplyParam(s.Key, s.Value, e, info.LearnedSkills)))
            .Where(e => e.Source is ParamSource.Master or ParamSource.Summon)
            .ToArray();
        if (masterParamEffects.Length > 0)
        {
            var masterBlock = _stats?.Compute(info).Total;
            ApplySummonParamEffects(block, masterBlock, masterParamEffects);
        }

        return block;
    }

    public CreatureExpertise ExpertiseOf(ConnectionInfo info, CreatureCard card)
    {
        if (_passives is null || card is null) return CreatureExpertise.None;
        var expertise = CreatureExpertise.From(SkillsOf(info, card)
            .Select(skill => (_passives.HuntingTraining(skill.Key), (int)skill.Value)));
        return expertise.IsEmpty ? CreatureExpertise.None : expertise;
    }

    private ItemType? WornArmorTypeOf(ConnectionInfo info, CreatureCard card)
    {
        if (_itemMatch is null) return null;
        lock (info.SummonLock)
        {
            foreach (var item in card.Equipment)
            {
                if (item.Exhausted) continue;
                if (_itemMatch.TryGetFields(item.ResourceId, out var fields)
                    && fields.Group == ItemGroup.Armor)
                {
                    return fields.Class;
                }
            }
        }

        return null;
    }

    private static void ApplySummonParamEffects(StatBlock summon, StatBlock master,
        IReadOnlyList<ParamBasedEffect> effects)
    {
        var additions = new List<StatEffect>();
        foreach (var effect in effects)
        {
            var source = effect.Source == ParamSource.Master ? master : summon;
            if (source is null) continue;
            var paramSum = effect.Sum(source, parametersOnly: true);
            var attrSum = effect.Sum(source, parametersOnly: false);
            if (effect.TargetA != 0 && effect.RatioA != 0f)
            {
                foreach (var target in ParameterBitset.Decode(effect.TargetA))
                {
                    var basis = ParameterBitset.IsParameter(target) ? paramSum : attrSum;
                    if (basis != 0f) additions.Add(new StatEffect(target, basis * effect.RatioA, false));
                }
            }

            if (effect.TargetB != 0 && effect.RatioB != 0f)
            {
                foreach (var target in ParameterBitset.DecodeSecond(effect.TargetB))
                {
                    if (attrSum != 0f) additions.Add(new StatEffect(target, attrSum * effect.RatioB, false));
                }
            }
        }

        if (additions.Count > 0)
        {
            StatCalculator.ApplyEffects(summon, additions);
        }
    }

    /// <summary>The states of what the summon wears, its sets included, as <c>ConnectionInfo.GearStates</c> holds the player's.</summary>
    private IReadOnlyList<ActiveStateRule> GearStatesOf(ConnectionInfo info, CreatureCard card)
    {
        if (_growth is null) return Array.Empty<ActiveStateRule>();
        lock (info.SummonLock)
        {
            var worn = WornAndCounting(card);
            return worn.Length == 0 ? Array.Empty<ActiveStateRule>()
                : worn.SelectMany(item => _growth.Of(item.Worn, card.Level).States)
                    .Concat(_growth.OfSets(worn.Select(item => item.Worn), card.Level).States).ToArray();
        }
    }

    private SummonWornItem[] WornAndCounting(CreatureCard card) =>
        card.Equipment.Where(item => !item.Exhausted && _growth?.Counts(item.ResourceId, card.Level) != false).ToArray();

    private StatEffect[] ItemEffectsOf(ConnectionInfo info, CreatureCard card)
    {
        if (_itemStats is null)
        {
            return Array.Empty<StatEffect>();
        }

        lock (info.SummonLock)
        {
            var worn = WornAndCounting(card);
            var effects = worn.SelectMany(item => _itemStats.GetEffects(item.ResourceId).Concat(item.Random ?? Array.Empty<StatEffect>()));
            if (_growth is not null)
            {
                effects = effects.Concat(worn.SelectMany(item => _growth.Of(item.Worn, card.Level).Effects))
                    .Concat(_growth.OfSets(worn.Select(item => item.Worn), card.Level).Effects);
            }

            return effects.ToArray();
        }
    }

    public void OnEquipmentDurabilityChanged(GameClient client, IReadOnlyList<ItemEntity> items)
    {
        var info = client.ConnectionInfo;
        var affected = new List<CreatureCard>();
        lock (info.SummonLock)
            foreach (var card in info.CreatureCards.Values)
                for (var index = 0; index < card.Equipment.Count; index++)
                {
                    var worn = card.Equipment[index];
                    var item = items.FirstOrDefault(i => i.Id == worn.ItemId);
                    if (item is null) continue;
                    card.Equipment[index] = SummonWornItem.From(item, EtherealWearRules.Exhausted(item, _itemMatch));
                    if (!affected.Contains(card)) affected.Add(card);
                }
        foreach (var card in affected) RefreshEquippedSummon(client, card);
    }

    /// <summary>
    /// Creature card staging (mix 104/105) succeeded or changed enhancement: updates the session's card while
    /// keeping the creature's current level/form/skills (QoL), restores full vitals on success, and republishes
    /// <c>301</c> + refreshed stage stats/skills so the client immediately reflects the new stage without relogging.
    /// </summary>
    public void OnCreatureCardEnhanced(GameClient client, uint cardHandle, int enhance, bool succeeded)
    {
        var info = client.ConnectionInfo;
        CreatureCard card;
        lock (info.SummonLock)
        {
            if (!info.CreatureCards.TryGetValue(cardHandle, out card))
            {
                return;
            }

            card.Enhance = enhance;
            if (succeeded)
            {
                card.HpKnown = false;
            }
        }

        if (card.HasSummon)
        {
            SendSummonInfo(client, card);
        }
    }
}
