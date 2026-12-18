using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services.Belt;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services;

public class StatService : IStatService
{
    private readonly StatCalculator _calculator;
    private readonly IItemStatCatalog _itemStats;
    private readonly ISkillPassiveCatalog _passives;
    private readonly IStateCatalog _states;
    private readonly Progression.TitleCatalog _titles;
    private readonly IItemMatchCatalog _itemTemplates;

    public StatService(IStatCatalog catalog, IItemStatCatalog itemStats, ISkillPassiveCatalog passives,
        IStateCatalog states, Progression.TitleCatalog titles = null, IItemMatchCatalog itemTemplates = null)
    {
        _itemTemplates = itemTemplates;
        _calculator = new StatCalculator(catalog);
        _itemStats = itemStats;
        _passives = passives;
        _states = states;
        _titles = titles ?? new Progression.TitleCatalog();
    }

    public void RefreshEquipment(ConnectionInfo info, IReadOnlyList<ItemEntity> items)
    {
        var character = new CharacterEntity { Items = items?.ToArray() ?? Array.Empty<ItemEntity>() };
        SeedBelt(info, character.Items);
        info.ItemEffects = ResolveItemEffects(character);
        SeedHands(info, character);
        RefreshPassives(info);
        info.EtherealGear = EtherealWearRules.PlayerCandidates(character.Items, info.BeltItemIds, _itemTemplates);
    }

    public CharacterStatResult Compute(CharacterEntity character)
    {
        var hands = HandsOf(character);
        var skills = SkillsOf(character);
        var wearer = new PassiveWearer(hands.Weapon, hands.Shield, null);
        return _calculator.Compute(new StatCalculatorInput(
            (int)character.CurrentJob,
            BuildJobHistory(PreviousJobsOf(character), (int)character.CurrentJob, character.Jlv),
            character.Lv,
            ResolveItemEffects(character),
            ResolveEffects(skills, wearer),
            TitleEffects: _titles.GetEffects(character.MainTitleId, character.SubTitleIds),
            ParamEffects: ResolveParamBased(skills),
            DualWieldMastery: Combat.DualWield.Mastery(hands.Right, hands.Left?.WeaponType, Combat.DualWield.Levels(skills)),
            LeftHandDelta: ContributionOf(hands.Left?.Effects) - ContributionOf(hands.RightEffects),
            UsesBow: Combat.AttackMechanics.IsRanged(hands.Right)));
    }

    public CharacterStatResult Compute(ConnectionInfo info)
    {
        var belt = BeltRules.Active(info).ToArray();
        var result = _calculator.Compute(new StatCalculatorInput(
            info.CharacterJob,
            BuildJobHistory(info.PreviousJobs, info.CharacterJob, info.CharacterJobLevel),
            info.CharacterLevel,
            belt.Any(card => card.Effects.Count > 0)
                ? info.ItemEffects.Concat(belt.SelectMany(card => card.Effects)).ToArray() : info.ItemEffects,
            info.PassiveEffects,
            info.BuffEffects,
            _titles.GetEffects(info.MainTitleId, info.SubTitleIds),
            BeltRules.Combine(belt.SelectMany(card => card.CreatureEffects)),
            info.ParamEffects,
            MainSummonStats(info),
            Combat.DualWield.Mastery(Combat.DualWield.HandOf(info.EquippedWeapon), info.LeftHand?.WeaponType,
                Combat.DualWield.Levels(info.LearnedSkills)),
            ContributionOf(info.LeftHand?.Effects) - ContributionOf(info.RightWeaponEffects),
            Combat.AttackMechanics.IsRanged(info.EquippedWeapon)));

        // applyItemEffect: the worn weapon's range sets the attack range (50 bare-handed, the calculator's default).
        if (info.WeaponAttackRange > 0f && result.Total is not null)
        {
            result.Total.AttackRange = info.WeaponAttackRange;
        }

        // The GM command /speed replaces the move speed outright (load and mount still apply on top).
        if (info.MoveSpeedOverride is { } speed && result.Total is not null)
        {
            result.Total.MoveSpeed = speed;
        }

        return result;
    }

    public CharacterStatResult ComputeForNewCharacter(int race)
    {
        var job = (int)CharacterDefaults.GetStarterJob(race);
        return _calculator.Compute(new StatCalculatorInput(
            job,
            new[] { (job, 0) },
            1,
            Array.Empty<StatEffect>()));
    }

    public void Seed(ConnectionInfo info, CharacterEntity character)
    {
        info.BeltItemIds = character.BeltItemIds?.ToArray() ?? Array.Empty<long>();
        SeedBelt(info, character.Items);
        info.EtherealGear = EtherealWearRules.PlayerCandidates(character.Items, info.BeltItemIds, _itemTemplates);
        info.PreviousJobs.Clear();
        info.PreviousJobs.AddRange(PreviousJobsOf(character));
        info.ItemEffects = ResolveItemEffects(character);
        info.MainTitleId = character.MainTitleId;
        info.SubTitleIds = SubTitlesOf(character);
        info.TitleEffects = _titles.GetEffects(character.MainTitleId, info.SubTitleIds);
        SeedHands(info, character);
        var effective = SkillsOf(character, BeltRules.ActiveAddedSkills(info));
        ApplyPassives(info, effective);
        RefreshBuffs(info, effective);
    }

    /// <summary>The open slots, and the session's cards slot for slot with the durability their items have now.</summary>
    private void SeedBelt(ConnectionInfo info, IEnumerable<ItemEntity> items)
    {
        info.BeltSlotCount = BeltRules.SlotCount(items, _itemStats, _itemTemplates);
        var known = info.BeltCards;
        if (known.Length == 0)
        {
            return;
        }

        info.BeltCards = info.BeltItemIds.Select(id =>
        {
            if (id == 0 || Array.Find(known, candidate => candidate?.ItemId == id) is not { } card)
            {
                return null;
            }

            return items?.FirstOrDefault(item => item.Id == id) is { } held
                ? card with { Exhausted = EtherealWearRules.Exhausted(held, _itemTemplates) } : card;
        }).ToArray();
    }

    private static int[] SubTitlesOf(CharacterEntity character)
    {
        var subs = new int[Progression.TitleCatalog.SubTitleCount];
        if (character.SubTitleIds is { } stored)
        {
            Array.Copy(stored, subs, Math.Min(stored.Length, subs.Length));
        }

        return subs;
    }

    public void RefreshPassives(ConnectionInfo info)
    {
        var effective = BeltRules.EffectiveSkills(info);
        ApplyPassives(info, effective);
        // The passives bound to states (32292) are resolved with the states.
        RefreshBuffs(info, effective);
    }

    private void ApplyPassives(ConnectionInfo info, IReadOnlyDictionary<int, byte> skills)
    {
        var wearer = new PassiveWearer(info.EquippedWeapon, info.WearsShield, null);
        info.PassiveEffects = ResolveEffects(skills, wearer);
        info.ParamEffects = ResolveParamBased(skills);
        info.RulePassives = ResolveRules(skills, wearer);
    }

    public void RefreshBuffs(ConnectionInfo info) => RefreshBuffs(info, BeltRules.EffectiveSkills(info));

    private void RefreshBuffs(ConnectionInfo info, IReadOnlyDictionary<int, byte> skills)
    {
        ActiveBuff[] active;
        lock (info.BuffLock)
        {
            if (info.ActiveBuffs.Count == 0)
            {
                info.BuffEffects = Array.Empty<StatEffect>();
                return;
            }

            // Snapshot and get out: the expiry tick wants this lock, and resolving is pure work.
            active = info.ActiveBuffs.ToArray();
        }

        List<StatEffect> effects = null;
        foreach (var buff in active)
        {
            if (_states.GetRule(buff.StateId).EffectType == StateCatalog.ShieldParamAmp && !info.WearsShield)
            {
                continue;
            }

            Append(_states.Resolve(buff.StateId, buff.StateLevel), ref effects);
        }

        var activeStates = active.Select(buff => buff.StateId).ToHashSet();
        foreach (var (skillId, level) in skills)
        {
            Append(_passives.ResolveWhile(skillId, level, activeStates) ?? Array.Empty<StatEffect>(), ref effects);
        }

        info.BuffEffects = (IReadOnlyList<StatEffect>)effects ?? Array.Empty<StatEffect>();
    }

    /// <summary>What both hands hold: the main-hand weapon with its own effects, a shield, or the left hand's item.</summary>
    private readonly record struct Hands(ItemType? Right, IReadOnlyList<StatEffect> RightEffects, float Range, bool Shield,
        Combat.LeftHandItem Left)
    {
        /// <summary><c>GetWeaponClass</c>.</summary>
        public ItemType? Weapon => Combat.DualWield.ClassOf(Right, Left?.WeaponType);
    }

    private Hands HandsOf(CharacterEntity character)
    {
        ItemEntity right = null, left = null;
        foreach (var item in character.Items ?? Array.Empty<ItemEntity>())
        {
            if (EtherealWearRules.Exhausted(item, _itemTemplates))
            {
                continue;
            }

            if (ItemWearRules.IsWornByPlayerAt(item, ItemWearType.Weapon))
            {
                right ??= item;
            }
            else if (ItemWearRules.IsWornByPlayerAt(item, ItemWearType.Shield))
            {
                left ??= item;
            }
        }

        var weapon = right is null ? null : _itemStats.GetWeaponType((int)right.ItemResourceId);
        var leftWeapon = left is null ? null : _itemStats.GetWeaponType((int)left.ItemResourceId);
        return new Hands(weapon,
            right is null ? Array.Empty<StatEffect>() : EffectsOf(right),
            right is null ? 0f : _itemStats.GetAttackRange((int)right.ItemResourceId),
            left is not null && _itemStats.IsShield((int)left.ItemResourceId),
            left is not null && (leftWeapon is not null || Combat.AttackMechanics.IsRanged(weapon))
                ? new Combat.LeftHandItem((uint)left.Id, (int)left.ItemResourceId, leftWeapon, left.Amount, EffectsOf(left))
                : null);
    }

    private void SeedHands(ConnectionInfo info, CharacterEntity character)
    {
        var hands = HandsOf(character);
        info.EquippedWeapon = hands.Weapon;
        info.RightWeaponEffects = hands.RightEffects;
        info.WeaponAttackRange = hands.Range;
        info.WearsShield = hands.Shield;
        info.LeftHand = hands.Left;
    }

    private IReadOnlyList<StatEffect> EffectsOf(ItemEntity item) =>
        _itemStats.GetEffects((int)item.ItemResourceId).Concat(ItemStatCatalog.RandomEffects(item)).ToArray();

    /// <summary>The flat attack, accuracy and attack speed a weapon gives its own hand (<c>applyItemEffect</c>).</summary>
    private static WeaponContribution ContributionOf(IReadOnlyList<StatEffect> effects)
    {
        float Sum(StatTarget target) => effects?.Where(e => e.Target == target && !e.IsPercent).Sum(e => e.Value) ?? 0f;
        return new WeaponContribution(Sum(StatTarget.AttackPointRight), Sum(StatTarget.AccuracyRight), Sum(StatTarget.AttackSpeed));
    }

    private static bool OwnHandOnly(StatEffect effect) => !effect.IsPercent
        && effect.Target is StatTarget.AttackPointRight or StatTarget.AccuracyRight or StatTarget.AttackSpeed;

    /// <summary>The stats of the main summon while it is out: what 32304 gives its master a share of.</summary>
    private static StatBlock MainSummonStats(ConnectionInfo info) =>
        info.ParamEffects.Count > 0 && info.MainSummonCardId != 0
        && Array.Find(info.Summons, summon => summon.Entry.CardHandle == (uint)info.MainSummonCardId) is { } main
            ? main.Stats : null;

    private static Dictionary<int, byte> SkillsOf(CharacterEntity character,
        IReadOnlyList<Navislamia.Game.Network.Packets.Game.AddedSkillEntry> addedSkills = null)
    {
        var skills = new Dictionary<int, byte>((character.Skills?.Count ?? 0) + (addedSkills?.Count ?? 0));
        foreach (var skill in character.Skills ?? Array.Empty<CharacterSkillEntity>())
        {
            skills[skill.SkillId] = (byte)skill.Level;
        }

        if (addedSkills is { Count: > 0 })
        {
            foreach (var entry in addedSkills)
            {
                var learned = skills.GetValueOrDefault(entry.SkillId);
                if (entry.RestrictedToType && learned == 0) continue;
                skills[entry.SkillId] = (byte)Math.Min(byte.MaxValue, learned + entry.Level);
            }
        }

        return skills;
    }

    private IReadOnlyList<StatEffect> ResolveEffects(IReadOnlyDictionary<int, byte> skills, PassiveWearer wearer)
    {
        List<StatEffect> effects = null;
        foreach (var (skillId, level) in skills)
        {
            Append(wearer.Armor is null
                ? _passives.Resolve(skillId, level, wearer.Weapon, wearer.Shield)
                : _passives.Resolve(skillId, wearer, level), ref effects);
        }

        return (IReadOnlyList<StatEffect>)effects ?? Array.Empty<StatEffect>();
    }

    private IReadOnlyList<ParamBasedEffect> ResolveParamBased(IReadOnlyDictionary<int, byte> skills) => skills
        .SelectMany(skill => (_passives.ResolveParamBased(skill.Key, skill.Value) ?? Array.Empty<ParamBasedEffect>())
            .Select(effect => SkillEnchantCatalog.ApplyParam(skill.Key, skill.Value, effect, skills)))
        .Where(effect => effect.Source is ParamSource.Self or ParamSource.MainSummon).ToArray();

    private IReadOnlyList<ActivePassive> ResolveRules(IReadOnlyDictionary<int, byte> skills, PassiveWearer wearer) => skills
        .Select(skill => SkillEnchantCatalog.ApplyRule(_passives.ResolveRule(skill.Key, skill.Value, wearer), skills))
        .Where(rule => rule is not null).ToArray();

    private static void Append(IReadOnlyList<StatEffect> resolved, ref List<StatEffect> effects)
    {
        if (resolved.Count == 0)
        {
            return;
        }

        effects ??= new List<StatEffect>();
        effects.AddRange(resolved);
    }

    private static List<(int Job, int JobLevel)> PreviousJobsOf(CharacterEntity character)
    {
        var previous = new List<(int Job, int JobLevel)>();
        if (character.PreviousJobs is null || character.JobLvs is null)
        {
            return previous;
        }

        for (var i = 0; i < character.PreviousJobs.Length && i < character.JobLvs.Length; i++)
        {
            var job = (int)character.PreviousJobs[i];
            if (job == 0 || character.JobLvs[i] == 0)
            {
                break;
            }

            previous.Add((job, character.JobLvs[i]));
        }

        return previous;
    }

    private static IReadOnlyList<(int Job, int JobLevel)> BuildJobHistory(
        IReadOnlyList<(int Job, int JobLevel)> previous, int currentJob, int currentJobLevel)
    {
        var history = new List<(int Job, int JobLevel)>(previous.Count + 1);
        history.AddRange(previous);
        history.Add((currentJob, currentJobLevel));
        return history;
    }

    private IReadOnlyList<StatEffect> ResolveItemEffects(CharacterEntity character)
    {
        if (character.Items is null)
        {
            return Array.Empty<StatEffect>();
        }

        List<StatEffect> effects = null;
        foreach (var item in character.Items)
        {
            // A spare-set item (24..27) is worn but gives nothing until the swap brings it to its main slot
            // (StructPlayer::TranslateWearPosition: "spare items do not apply their performance").
            if (EtherealWearRules.Exhausted(item, _itemTemplates) || !ItemWearRules.IsWornByPlayer(item) || item.WearInfo >= ItemWearType.SpareWeapon
                && item.WearInfo <= ItemWearType.SpareDecoShield)
            {
                continue;
            }

            var chaos = _itemStats.GetChaosCapacity(item);
            if (chaos > 0)
            {
                effects ??= new List<StatEffect>();
                effects.Add(new StatEffect(StatTarget.MaxChaos, chaos, false));
            }

            // applyItemEffect: the weapon of the left hand gives its attack, accuracy and speed to that hand only.
            var leftWeapon = item.WearInfo == ItemWearType.Shield
                             && _itemStats.GetWeaponType((int)item.ItemResourceId) is not null;
            var itemEffects = EffectsOf(item).Where(effect => !leftWeapon || !OwnHandOnly(effect)).ToArray();
            if (itemEffects.Length == 0)
            {
                continue;
            }

            effects ??= new List<StatEffect>();
            effects.AddRange(itemEffects);
        }

        return (IReadOnlyList<StatEffect>)effects ?? Array.Empty<StatEffect>();
    }
}
