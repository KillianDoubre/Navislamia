using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Scripting;
using Serilog;

namespace Navislamia.Game.Services.MonsterSkills;

public interface IMonsterSkillService
{
    /// <summary>
    /// At the moment a monster may strike <paramref name="target"/>, rolls its skills and casts the first
    /// one that comes up. True when a skill was cast — it replaces the swing — with the time the monster
    /// spent casting in <paramref name="castTicks"/>.
    /// </summary>
    bool TryCast(GameClient target, long instanceId, uint monsterHandle, uint now, out uint castTicks);
}

/// <summary>
/// Monster skills: the official pick of <see cref="MonsterSkillRules.Pick"/>, then the same
/// <c>TS_SC_SKILL</c> sequence a player cast sends — <c>ST_Casting</c>, <c>ST_Fire</c> with the hit,
/// <c>ST_Complete</c> — with the monster as caster.
/// </summary>
/// <remarks>
/// A damage skill rolls through <see cref="ICombatService.RollMonsterHit(long, GameClient, float, DamageKind, int, int)"/>,
/// so the hit, block, critical and defence rules are the swing's; a harmful state lands on the player through
/// <see cref="ISkillCastService.ApplyState"/> (icon, countdown, expiry and stat refresh of a buff); a self
/// state lands in <see cref="MonsterWorldState"/>, where the combat rule reads it; a heal restores the
/// monster's own HP. Must not inject <c>NetworkService</c>, the DI cycle that only fails at runtime.
/// </remarks>
public partial class MonsterSkillService : IMonsterSkillService
{
    private readonly ILogger _logger = Log.ForContext<MonsterSkillService>();
    private readonly IMonsterSkillCatalog _catalog;
    private readonly MonsterWorldState _world;
    private readonly ICombatService _combat;
    private readonly ISkillCastService _skillCast;
    private readonly ICombatRandom _random;
    private readonly IPlayerVisibilityService _players;
    private readonly IScriptService _scripts;
    private readonly Stats.IStateCatalog _states;
    private readonly SkillEffectScheduler _effects;
    private readonly ICharacterService _characters;
    private readonly IMonsterSpawnService _spawns;
    private readonly IQuestService _quests;
    private readonly System.Threading.Lock _gate = new();
    private readonly HashSet<(long Id, int Life)> _casting = new();

    public MonsterSkillService(IMonsterSkillCatalog catalog, MonsterWorldState world, ICombatService combat,
        ISkillCastService skillCast, ICombatRandom random = null, IPlayerVisibilityService players = null,
        IScriptService scripts = null, SkillEffectScheduler effects = null,
        ICharacterService characters = null, IMonsterSpawnService spawns = null, IQuestService quests = null,
        Stats.IStateCatalog states = null)
    {
        _states = states;
        _players = players;
        _quests = quests;
        _scripts = scripts;
        _effects = effects ?? new SkillEffectScheduler();
        _characters = characters;
        _spawns = spawns ?? new MonsterSpawnService(world);
        _catalog = catalog;
        _world = world;
        _combat = combat;
        _skillCast = skillCast;
        _random = random ?? CombatRandom.Shared;
    }

    private async Task SaveAutoUsedAsync(string account, string character, bool value)
    {
        try
        {
            if (await _characters.SetAutoUsedAsync(account, character, value)) return;
            _logger.Error("The auto-user flag {Value} of {Character} was not saved: no such character", value, character);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "The auto-user flag {Value} of {Character} was not saved", value, character);
        }
    }

    public bool TryCast(GameClient target, long instanceId, uint monsterHandle, uint now, out uint castTicks)
    {
        castTicks = 0;
        if (!_world.TryGetInstance(instanceId, out var instance) || !_world.IsAlive(instanceId)
            || _world.GetHp(instanceId) <= 0 || target.ConnectionInfo.CharacterHp <= 0
            || target.ConnectionInfo.Layer != instance.Layer)
        {
            return false;
        }

        var skills = _catalog.Get(instance.SkillLinkId);
        lock (_gate)
            if (_casting.Contains((instanceId, _world.LifeVersion(instanceId)))) { castTicks = 5; return true; }

        var triggers = _catalog.GetTriggers(instance.SkillLinkId);
        if (_scripts is not null)
        for (var i = 0; i < triggers.Count; i++)
        {
            if (!_world.CheckTrigger(instanceId, triggers, i, now, _random)) continue;
            var (x, y) = _world.GetPosition(instanceId);
            var attempted = false;
            var casted = false;
            uint wait = 0;
            var ran = _scripts.RunMonsterTrigger(triggers[i].Function, new MonsterScriptContext
            {
                MonsterHandle = monsterHandle, TargetHandle = target.ConnectionInfo.CharacterHandle,
                MonsterId = instance.MonsterId, TriggerIndex = i, X = x, Y = y, Layer = instance.Layer,
                IsDungeonRaidMonster = instance.IsDungeonRaidMonster,
                PlayerContext = _quests?.CreateScriptContext(target),
                RespawnNearMonster = (monsterId, count) => Reinforce(target, instanceId, monsterId, count),
                SetAutoUser = (value, handle) =>
                {
                    var recipient = target;
                    if (handle != target.ConnectionInfo.CharacterHandle
                        && (_players is null || !_players.Registry.TryResolve(handle, out recipient))) return 0;
                    if (_characters is null) throw new InvalidOperationException("Character persistence is required for set_auto_user");
                    var info = recipient.ConnectionInfo;
                    // This is the loop of every monster: the flag counts at once, its save is not waited for.
                    _ = SaveAutoUsedAsync(info.AccountName, info.CharacterName, value);
                    info.AutoUsed = value;
                    if (!value)
                    {
                        if (_players is not null) foreach (var peer in _players.Registry.Clients)
                            if (peer.ConnectionInfo.AccountName == info.AccountName) peer.ConnectionInfo.AutoUsed = false;
                        _skillCast.RemoveState(recipient, 5997);
                    }
                    _logger.Information("Monster Lua set_auto_user: {Character}, account {Account}, flag {Value}",
                        info.CharacterName, info.AccountName, value);
                    return value ? 1 : 0;
                },
                CastSkill = (index, requestedTarget, groundX, groundY) =>
                {
                    attempted = true;
                    if (casted || index < 0 || index >= skills.Count) return false;
                    var candidate = skills[index];
                    if (candidate.Effect == MonsterSkillEffect.Unsupported
                        || !_world.IsSkillReady(instanceId, candidate.Fields.SkillId, now)) return false;
                    var recipient = target;
                    if (!candidate.OnSelf && requestedTarget != target.ConnectionInfo.CharacterHandle
                        && !(groundX.HasValue && groundY.HasValue))
                    {
                        if (_players is null || !_players.Registry.TryResolve(requestedTarget, out recipient)
                            || recipient.ConnectionInfo.GetMonsterHandle(instanceId) == 0) return false;
                    }
                    if (candidate.OnSelf && requestedTarget != 0 && requestedTarget != monsterHandle) return false;
                    if (recipient.ConnectionInfo.CharacterHp <= 0 || recipient.ConnectionInfo.Layer != target.ConnectionInfo.Layer) return false;
                    if (!CanReach(instanceId, instance, recipient, candidate, now, groundX, groundY)) return false;
                    wait = BeginCast(recipient, instanceId, instance,
                        ReferenceEquals(recipient, target) ? monsterHandle : recipient.ConnectionInfo.GetMonsterHandle(instanceId),
                        candidate, now, groundX, groundY);
                    casted = true;
                    return true;
                },
                AddState = (stateId, level, duration, handle) =>
                {
                    if (handle == monsterHandle)
                    {
                        var state = _world.AddState(instanceId, stateId, 0, level, now, unchecked(now + duration),
                            new StatePulse(now, _states?.Periodic(stateId).SnapshotDamage(_combat.GetMonsterStats(instanceId)) ?? 0) { MonsterId = instanceId });
                        void SendState(GameClient recipient)
                        {
                            var h = recipient.ConnectionInfo.GetMonsterHandle(instanceId);
                            if (ReferenceEquals(recipient, target)) h = monsterHandle;
                            if (h != 0) recipient.Connection.Send(GameSkillPackets.BuildState(h, state.StateHandle,
                                (uint)stateId, (ushort)level, state.EndTick, now));
                        }
                        SendState(target);
                        if (_players is not null) foreach (var observer in _players.Observers(target)) SendState(observer);
                    }
                    else if (handle == target.ConnectionInfo.CharacterHandle && !target.ConnectionInfo.IsImmortal)
                        _skillCast.ApplyState(target, stateId, level, duration);
                }
            });
            if (casted || (ran && !attempted)) { castTicks = wait; return true; }
        }
        if (skills.Count == 0)
        {
            return false;
        }

        var blocked = _world.BlockedActions(instanceId);
        var skill = MonsterSkillRules.Pick(skills,
            candidate => (blocked & (candidate.Fields.IsSpellAct ? Combat.ActionBlock.Magic : Combat.ActionBlock.Skill)) == 0
                && _world.IsSkillReady(instanceId, candidate.Fields.SkillId, now)
                && CanReach(instanceId, instance, target, candidate, now), _random);
        if (skill is null)
        {
            return false;
        }

        castTicks = BeginCast(target, instanceId, instance, monsterHandle, skill, now);
        return true;
    }

    private bool CanReach(long id, MonsterInstance instance, GameClient target, MonsterSkill skill, uint now,
        float? groundX = null, float? groundY = null)
    {
        var fields = skill.Fields;
        if (!SkillCastRangeRules.AppliesTo(fields.EffectType) || skill.OnSelf || fields.RequiredTarget == 0) return true;
        var p = _world.GetPosition(id);
        var attackRange = _combat.GetMonsterStats(id)?.AttackRange ?? instance.AttackRange;
        if (groundX.HasValue && groundY.HasValue)
            return float.IsFinite(groundX.Value) && float.IsFinite(groundY.Value)
                && SkillCastRangeRules.GroundInRange(fields.CastRange, attackRange,
                    CombatRange.Distance(p.X, p.Y, groundX.Value, groundY.Value));
        var q = SkillCastRangeRules.PlayerPosition(target.ConnectionInfo, now);
        return SkillCastRangeRules.InRange(fields.CastRange, attackRange,
            CombatRange.Distance(p.X, p.Y, q.X, q.Y), CombatRange.UnitSize(instance.Size, instance.Scale),
            CombatRange.PlayerUnitSize, SkillCastRangeRules.IsPlayerMoving(target.ConnectionInfo, now));
    }

    private uint BeginCast(GameClient target, long instanceId, MonsterInstance instance, uint monsterHandle,
        MonsterSkill skill, uint now, float? groundX = null, float? groundY = null)
    {
        var castTicks = BuffCurve.CastDelayTicks(skill.Fields, skill.Level);
        var cooldown = BuffCurve.CooldownTicks(skill.Fields, skill.Level);
        if (cooldown > 0)
        {
            _world.SetSkillCooldown(instanceId, skill.Fields.SkillId, unchecked(now + cooldown));
        }

        var info = target.ConnectionInfo;
        var position = SkillCastRangeRules.PlayerPosition(info, now);
        Start(new MonsterCast
        {
            Primary = target, Id = instanceId, Life = _world.LifeVersion(instanceId), Instance = instance,
            PrimaryHandle = monsterHandle, Skill = skill, TargetHandle = info.CharacterHandle, Layer = info.Layer,
            Delay = castTicks, Cancellable = castTicks > 0, AtPlace = groundX.HasValue,
            X = groundX ?? position.X, Y = groundY ?? position.Y, Z = info.Z
        }, now);
        _logger.Debug("Monster {instanceId} casts {effect} {skillId} level {level} on {target}", instanceId, skill.Effect,
            skill.Fields.SkillId, skill.Level, skill.OnSelf ? "itself" : target.ClientTag);
        return castTicks;
    }
}
