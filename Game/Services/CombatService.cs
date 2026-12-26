using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Rates;
using Navislamia.Game.Services.Party;
using Navislamia.Game.Services.Stats;
using Serilog;

namespace Navislamia.Game.Services;

public partial class CombatService : ICombatService
{
    private const int TickIntervalMs = 100;

    /// <summary>How soon an out-of-reach swing re-checks range while the client walks the player in.</summary>
    private const int RangeRetryMs = 200;
    private const int DeathAnimationSeconds = 6;

    private readonly ILogger _logger = Log.ForContext<CombatService>();
    internal MonsterWorldState World => _worldState;
    private readonly MonsterWorldState _worldState;
    private readonly IMonsterSpawnService _spawnService;
    private readonly ILevelingService _levelingService;
    private readonly IGroundItemService _groundItemService;
    private readonly IRateService _rates;
    private readonly IPartyService _parties;
    private readonly IQuestService _quests;
    private readonly IStatService _stats;

    /// <summary>Where a hit or a death tells the cast in progress (StructSkill::onDamage, CancelSkill).</summary>
    private readonly Casting.ICastInterrupts _casts;

    /// <summary>The PK server's items lost on death (procDecreaseEXPAndDropItem).</summary>
    private readonly Death.IDeathDropService _deathDrops;
    private readonly IStateCatalog _states;

    /// <summary>Where an arrow is spent.</summary>
    private readonly ICharacterService _characters;

    /// <summary>The duel, which makes two players enemies (StructPlayer::IsEnemy).</summary>
    private readonly Compete.ICompeteService _compete;

    /// <summary>The taming window and draw.</summary>
    private readonly Creatures.ICreatureEvents _creatures;
    private readonly Microsoft.Extensions.Options.IOptionsMonitor<Navislamia.Configuration.Options.GameRuleOptions> _rules;
    private readonly ICombatRandom _random;
    private readonly IPlayerVisibilityService _players;
    private readonly IPkFieldService _pkFields;
    private readonly Progression.ITitleService _titles;
    private readonly Guilds.GuildRuntime _guilds;
    private readonly Guilds.GuildCombatEvents _guildEvents;
    private readonly System.Threading.Lock _lock = new();
    private readonly Dictionary<GameClient, AttackSession> _sessions = new();
    internal int Attacking { get { lock (_lock) return _sessions.Count; } }
    private readonly List<PendingLeave> _pendingLeaves = new();
    private readonly Huntaholic.IHuntaholicEvents _huntaholic;
    private readonly Deathmatch.IDeathmatchEvents _deathmatch;
    private readonly Dungeons.DungeonEvents _dungeons;
    private readonly IEtherealWear _ethereal;
    private readonly IBoothTradeService _booths;

    public CombatService(MonsterWorldState worldState, IMonsterSpawnService spawnService,
        ILevelingService levelingService, IGroundItemService groundItemService, IRateService rates,
        IStatService stats, IStateCatalog states, IPartyService parties, IQuestService quests = null,
        ICombatRandom random = null, IPlayerVisibilityService players = null,
        Casting.ICastInterrupts casts = null, Death.IDeathDropService deathDrops = null,
        ICharacterService characters = null, Compete.ICompeteService compete = null,
        Microsoft.Extensions.Options.IOptionsMonitor<Navislamia.Configuration.Options.GameRuleOptions> rules = null,
        bool runTicks = true, IPkFieldService pkFields = null, Progression.ITitleService titles = null,
        Creatures.ICreatureEvents creatures = null, Guilds.GuildRuntime guilds = null, Guilds.GuildCombatEvents guildEvents = null,
        Huntaholic.IHuntaholicEvents huntaholic = null, Dungeons.DungeonEvents dungeons = null, IEtherealWear ethereal = null,
        Combat.EnergyProcs energyProcs = null, Combat.StateProcs stateProcs = null, IItemStatCatalog itemStats = null,
        Combat.CooldownProcs cooldownProcs = null, Deathmatch.IDeathmatchEvents deathmatch = null,
        IBoothTradeService booths = null)
    {
        _booths = booths;
        _deathmatch = deathmatch;
        _stateProcs = stateProcs;
        _cooldownProcs = cooldownProcs;
        _procItemStats = itemStats;
        _energyProcs = energyProcs;
        _ethereal = ethereal;
        _dungeons = dungeons;
        _huntaholic = huntaholic;
        _guilds = guilds; _guildEvents = guildEvents;
        _creatures = creatures;
        _pkFields = pkFields;
        _titles = titles;
        _compete = compete;
        _rules = rules;
        _characters = characters;
        _deathDrops = deathDrops;
        _casts = casts;
        _parties = parties;
        _quests = quests;
        _players = players;
        _rates = rates;
        _stats = stats;
        _states = states;
        _random = random ?? CombatRandom.Shared;
        _worldState = worldState;
        _spawnService = spawnService;
        _levelingService = levelingService;
        _groundItemService = groundItemService;
        if (runTicks) PeriodicLoop.Start("combat", TimeSpan.FromMilliseconds(TickIntervalMs), () => Tick(DateTime.UtcNow));
    }

    private readonly Combat.EnergyProcs _energyProcs;

    public void StartAttack(GameClient client, uint targetHandle)
    {
        var info = client.ConnectionInfo;

        // A character at 0 HP is dead (this version has no death packet, the hp value is the whole state):
        // it must not start swinging, exactly as SkillCastService refuses a cast at 0 HP.
        // onAttackRequest: a dead attacker is ignored, without an answer.
        if (!MonsterAiRules.IsAlive(info.CharacterHp))
        {
            return;
        }

        if (!info.TryResolveMonster(targetHandle, out var targetInstanceId))
        {
            StartPlayerAttack(client, targetHandle);
            return;
        }

        if (!_worldState.IsAlive(targetInstanceId) || _worldState.GetHp(targetInstanceId) <= 0
            || IsUntouchable(new Combat.CombatActor(client, MonsterId: targetInstanceId)))
        {
            CantAttackOrEnd(client, targetHandle, Network.Packets.ResultCode.NotActable);
            return;
        }

        // onAttackRequest's own order (official 0x140110970): the target's refusals come first, so a target the
        // server refuses keeps its own code even with an empty quiver; step 6 only then refuses the bow itself.
        if (RefuseWithoutBullets(client, targetHandle) || RefuseNotAttackable(client, targetHandle))
        {
            return;
        }

        lock (_lock)
        {
            _sessions[client] = new AttackSession
            {
                Client = client,
                TargetInstanceId = targetInstanceId,
                TargetHandle = targetHandle,
                AttackerHandle = info.CharacterHandle,
                NextSwingAt = info.NextSwingFrom(DateTime.UtcNow)
            };
        }
    }

    public void HaltOnDeath(GameClient target)
    {
        StopAttack(target);
        _casts?.Interrupt(target);
        _booths?.CloseBooth(target);
        _casts?.EraseStatesOnDeath(target);
        Movement.PlayerMoves.Stop(target, _players);
    }

    public void StopAttack(GameClient client)
    {
        AttackSession session;

        lock (_lock)
        {
            if (!_sessions.TryGetValue(client, out session))
            {
                return;
            }

            _sessions.Remove(client);
        }

        var endFlag = Combat.AttackMechanics.AttackFlag(false, false, client.ConnectionInfo.EquippedWeapon);
        Broadcast(session, target => GameAttackPackets.BuildEndAttack(session.AttackerHandle, target, endFlag));
    }

    public void DropAggro(GameClient client)
    {
        _worldState.ClearAggroFor(client);
    }

    internal void Tick(DateTime now)
    {
        List<AttackSession> due = null;

        lock (_lock)
        {
            foreach (var session in _sessions.Values)
            {
                if (session.NextSwingAt <= now)
                {
                    (due ??= new List<AttackSession>()).Add(session);
                }
            }
        }

        if (due != null)
        {
            // An attack that fails ends: left in place, it would come back at every turn.
            PeriodicLoop.Each("combat", due, session => ProcessSwing(session, now), session => StopAttack(session.Client));
        }

        PeriodicLoop.Step("combat", () => ProcessPendingLeaves(now));
        PeriodicLoop.Step("combat", () => ProcessRespawns(now));
    }

    /// <summary>
    /// One turn of a player's attack. <c>processAttack</c> knows no difference between a monster and a player: only who may be
    /// struck, how far it stands and where the damage lands depend on the target.
    /// </summary>
    private void ProcessSwing(AttackSession session, DateTime now)
    {
        // An attack asked for while the last blow was being struck was given the pace of the blow before.
        if (session.Client.ConnectionInfo.NextSwingAt is var ready && ready > now)
        {
            session.NextSwingAt = ready;
            return;
        }

        var client = session.Client;
        var info = client.ConnectionInfo;

        // The attack session outlives the player's death, so a swing already scheduled when the killing
        // blow landed would keep hitting from a corpse: dead attackers stop here.
        if (!MonsterAiRules.IsAlive(info.CharacterHp) || Creatures.SummonFall.IsActive(info, ServerClock.Now)
            || Riding.ItemRiding.IsRiding(info) || !MayStillBeStruck(session))
        {
            StopAttack(client);
            return;
        }

        // processAttack: a swing the attacker cannot give now (asleep, stunned, casting, sitting) waits; the attack goes on.
        if (info.IsSitting || !IsAttackable(info))
        {
            session.NextSwingAt = now.AddMilliseconds(RangeRetryMs);
            return;
        }

        // processAttack measures the player's own reach, its weapon's range plus both bodies (×1.2, ×1.5 on a
        // walking target). Out of reach, hold and re-check soon — the client is walking the player in.
        var stats = _stats.Compute(info).Total;
        if (!InReach(session, stats))
        {
            session.NextSwingAt = now.AddMilliseconds(RangeRetryMs);
            return;
        }

        var weapon = info.EquippedWeapon;
        var ranged = Combat.AttackMechanics.IsRanged(weapon);
        var intervalTicks = CombatFormulas.AttackIntervalTicks(stats.AttackSpeed);

        // A bow aims, then shoots, then rests (processAttack, AttackMechanics.BowTurn), one arrow per shot from the
        // shield slot. No arrow, no attack.
        var bow = Combat.AttackMechanics.BowTurn(intervalTicks, info.BowInterval);
        if (ranged && !ReadyToShoot(session, now, bow.Aim)) return;

        var target = session.TargetPlayer;
        var self = new Combat.CombatActor(client);
        var victim = target is null ? new Combat.CombatActor(client, MonsterId: session.TargetInstanceId) : new Combat.CombatActor(target);
        var states = StatesOf(self);
        var dualWield = Combat.AttackMechanics.IsDualWield(weapon, info.LeftHand?.WeaponType);
        var doubleAttack = _random.Next(100) + 1 < Combat.AttackMechanics.DoubleAttackRatio(states, weapon);
        var count = Combat.AttackMechanics.HitCount(dualWield, doubleAttack);
        var hateRatio = Combat.StateCombatModifiers.SwingHate(states, ranged);
        var defender = DefenderOf(session);
        // Asked before the hits: the last one ends the duel.
        var competing = target is not null && (_compete?.AreCompeting(client, target) == true || _deathmatch?.IsInDeathmatch(target) == true);

        var hits = new List<AttackHit>(count);
        var targetHp = 1;
        for (var i = 0; i < count && targetHp > 0; i++)
        {
            // The odd hits of a dual wielder are the left hand's (Unit::Attack: bLeftHandAttack = i % 2).
            var left = dualWield && i % 2 == 1;
            var attacker = Combatant.From(stats, info.CharacterLevel);
            if (left)
            {
                attacker = attacker with { AttackPoint = stats.AttackPointLeft, Accuracy = stats.AccuracyLeft };
            }

            var hit = CombatFormulas.Resolve(attacker, defender, attacker.AttackPoint, DamageKind.Physical, 0, 0,
                _random, modifiers: ModifiersOf(self, victim, HitNature.Swing, ranged));

            // DealPhysicalNormalDamage: every additional damage rolls on a hit that landed, adding to the hit and to
            // its element's share.
            int[] elemental = null;
            var damage = hit.Damage + AdditionalDamageOf(self, victim, hit, HitNature.Swing, 0, ranged, ref elemental);

            // What the target's mana shield took of the hit.
            var mana = 0;
            if (target is null)
            {
                // A miss still lands as an attack: the monster turns on the player either way.
                var hate = (int)(Combat.StateCombatModifiers.Hate(states, damage, Combat.HateAct.Swing, true, weapon) * hateRatio);
                targetHp = ApplyDamage(client, session.TargetInstanceId, session.TargetHandle, damage, hate);
            }
            else
            {
                var before = target.ConnectionInfo.CharacterMp;
                targetHp = DamagePlayerByPlayer(client, target, damage);
                // Read before the procs of the hit, which can drain the target's mana too.
                mana = Math.Clamp(before - target.ConnectionInfo.CharacterMp, 0, Math.Max(0, damage));
            }

            _ethereal?.Hit(client, true, hit.Damage, left ? EtherealHit.LeftHand : EtherealHit.Normal, competing: competing);
            // StructCreature::OnAttack on a hit that landed; the extra double-attack swing skips attack procs, but retains critical/block/avoid procs.
            NotifyHit(self, victim, hit with { Damage = damage }, attackProcs: !doubleAttack || i < count / 2);
            // A proc can have taken the last HP of the target.
            if (targetHp > 0) targetHp = HpOf(victim);
            hits.Add(new AttackHit(damage - mana, (byte)hit.Flags, targetHp,
                target?.ConnectionInfo.CharacterMp ?? _worldState.GetMp(session.TargetInstanceId), elemental, mana));
        }

        // nAttackTime and nAttackInterval: how long the shot lasts, and when the bow may aim again.
        var swingMs = IntervalMs(ranged ? bow.Shot : intervalTicks);
        var intervalMs = IntervalMs(ranged ? bow.Shot + bow.Pause : intervalTicks);

        // Plant the player during the swing, the same rule the monster follows: a unit stands still to
        // attack. Only ever sent in reach, where the client has already stopped the player at the
        // target, so it reinforces rather than fights the client.
        if (target is null)
            client.Connection.Send(GameMovePackets.BuildStopMove(session.AttackerHandle, ServerClock.Now, info.Layer));

        SendSwing(session, swingMs, intervalMs, GameAttackPackets.ActionAttack,
            Combat.AttackMechanics.AttackFlag(doubleAttack, dualWield, weapon), hits);
        session.NextSwingAt = info.NextSwingAt = now.AddMilliseconds(intervalMs);

        if (targetHp <= 0 || (ranged && !Combat.AttackMechanics.HasArrows(info.LeftHand)))
        {
            StopAttack(client);
        }
    }

    /// <summary>Whether the target of an attack is still there, alive, seen by the attacker and its enemy.</summary>
    private bool MayStillBeStruck(AttackSession session)
    {
        var client = session.Client;
        var info = client.ConnectionInfo;
        if (session.TargetPlayer is { } target)
        {
            bool seen;
            lock (info.PlayerVisibilityLock) seen = info.SpawnedPlayers.ContainsKey(session.TargetHandle);
            return seen && (_players?.Registry is null
                            || _players.Registry.TryResolve(session.TargetHandle, out var current) && ReferenceEquals(current, target))
                && MonsterAiRules.IsAlive(target.ConnectionInfo.CharacterHp) && IsEnemy(client, target) && Sees(client, target);
        }

        bool visible;
        lock (info.MonsterVisibilityLock)
        {
            visible = info.SpawnedMonsters.TryGetValue(session.TargetInstanceId, out var handle)
                && handle == session.TargetHandle;
        }

        return visible && _worldState.IsAlive(session.TargetInstanceId) && _worldState.TryGetInstance(session.TargetInstanceId, out _)
            && !IsUntouchable(new Combat.CombatActor(client, MonsterId: session.TargetInstanceId));
    }

    private bool InReach(AttackSession session, StatBlock stats)
    {
        var tick = ServerClock.Now;
        var (x, y) = Buffs.SkillCastRangeRules.PlayerPosition(session.Client.ConnectionInfo, tick);
        if (session.TargetPlayer?.ConnectionInfo is { } target)
        {
            var (tx, ty) = Buffs.SkillCastRangeRules.PlayerPosition(target, tick);
            return Casting.CastRules.InRange(Casting.CastRules.WeaponRange, stats.AttackRange, x, y, CombatRange.PlayerUnitSize,
                tx, ty, CombatRange.PlayerUnitSize, Buffs.SkillCastRangeRules.IsPlayerMoving(target, tick));
        }

        if (!_worldState.TryGetInstance(session.TargetInstanceId, out var monster)) return false;
        var (mx, my) = _worldState.GetPosition(session.TargetInstanceId);
        return Casting.CastRules.InRange(Casting.CastRules.WeaponRange, stats.AttackRange, x, y, CombatRange.PlayerUnitSize,
            mx, my, CombatRange.UnitSize(monster.Size, monster.Scale), _worldState.IsMoving(session.TargetInstanceId));
    }

    private Combatant DefenderOf(AttackSession session)
    {
        if (session.TargetPlayer?.ConnectionInfo is { } target) return PlayerTarget(target, _stats.Compute(target).Total);
        _worldState.TryGetInstance(session.TargetInstanceId, out var monster);
        return MonsterCombatant(session.TargetInstanceId, monster);
    }

    /// <summary>
    /// The aiming half of a bow's turn (<c>processAttack</c>). True when the arrow, already spent, leaves; false when the
    /// turn ends here: the archer has only just aimed, or has nothing left to shoot.
    /// </summary>
    private bool ReadyToShoot(AttackSession session, DateTime now, uint aimTicks)
    {
        var info = session.Client.ConnectionInfo;
        if (info.LeftHand is not { } arrows || !Combat.AttackMechanics.HasArrows(arrows))
        {
            StopAttack(session.Client);
            return false;
        }

        if (session.Aimed)
        {
            session.Aimed = false;
            ConsumeArrow(session.Client, arrows);
            return true;
        }

        session.Aimed = true;
        var aimMs = IntervalMs(aimTicks);
        SendSwing(session, aimMs, aimMs, Combat.AttackMechanics.ActionAiming,
            Combat.AttackMechanics.AttackFlag(false, false, info.EquippedWeapon), Array.Empty<AttackHit>());
        session.NextSwingAt = now.AddMilliseconds(aimMs);
        return false;
    }

    /// <summary>The 101 of a player's turn. The killing hit's <c>target_hp = 0</c> is what plays the death on the screens.</summary>
    private void SendSwing(AttackSession session, ushort swingMs, ushort intervalMs, byte action, byte flag,
        IReadOnlyList<AttackHit> hits)
    {
        var info = session.Client.ConnectionInfo;
        Broadcast(session, target => GameAttackPackets.BuildAttackEvent(session.AttackerHandle, target, swingMs, intervalMs,
            action, flag, hits, info.CharacterHp, info.CharacterMp));
    }

    /// <summary>
    /// A frame of an attack, to the player and to everyone who sees the scene: a player target has one handle for all, a
    /// monster has one per client.
    /// </summary>
    private void Broadcast(AttackSession session, Func<uint, byte[]> frame)
    {
        var client = session.Client;
        if (session.TargetPlayer is null)
        {
            client.Connection.Send(frame(session.TargetHandle));
            ObserverFrames.SendMonsterFrame(_players, client, session.TargetInstanceId, (_, handle) => frame(handle));
        }
        else if (_players is not null)
        {
            _players.SendToObservers(client, frame(session.TargetHandle), includeSelf: true);
        }
        else
        {
            client.Connection.Send(frame(session.TargetHandle));
            session.TargetPlayer.Connection.Send(frame(session.TargetHandle));
        }
    }

    public void SpendArrows(GameClient client, int count)
    {
        if (Combat.AttackMechanics.HasArrows(client.ConnectionInfo.LeftHand))
        {
            ConsumeArrow(client, client.ConnectionInfo.LeftHand, count);
        }
    }

    /// <summary>One arrow per shot (Player::EraseBullet): the stack update follows, the slot empties at the last one.</summary>
    private void ConsumeArrow(GameClient client, Combat.LeftHandItem arrows, int count = 1)
    {
        arrows.Amount = Math.Max(0, arrows.Amount - count);
        if (arrows.Amount == 0)
        {
            client.ConnectionInfo.LeftHand = null;
        }

        if (_characters is null)
        {
            return;
        }

        var info = client.ConnectionInfo;
        _ = Task.Run(async () =>
        {
            try
            {
                var remaining = await _characters.ConsumeItemAsync(info.CharacterName, arrows.Handle, count);
                if (remaining is { } left)
                {
                    client.Connection.Send(left == 0
                        ? GameCharacterPackets.BuildDestroyItem(arrows.Handle)
                        : GameCharacterPackets.BuildUpdateItemCount(arrows.Handle, left));
                }
            }
            catch (Exception exception)
            {
                Serilog.Log.ForContext<CombatService>().Error(exception, "Could not spend an arrow of {clientTag}",
                    client.ClientTag);
            }
        });
    }

    public HitResult RollHit(GameClient client, long instanceId, float baseDamage, DamageKind kind,
        int accuracyBonus, int criticalBonus) => RollHit(client, instanceId, baseDamage, kind, accuracyBonus, criticalBonus, 0);

    public HitResult RollHit(GameClient client, long instanceId, float baseDamage, DamageKind kind,
        int accuracyBonus, int criticalBonus, int element) =>
        RollHit(client, instanceId, baseDamage, kind, accuracyBonus, criticalBonus, element, HitIgnore.None);

    public HitResult RollHit(GameClient client, long instanceId, float baseDamage, DamageKind kind,
        int accuracyBonus, int criticalBonus, int element, HitIgnore ignore)
    {
        if (!_worldState.TryGetInstance(instanceId, out var instance))
        {
            return new HitResult(0, HitFlags.Miss);
        }

        var info = client.ConnectionInfo;
        var stats = _stats.Compute(info).Total;
        var attacker = new Combat.CombatActor(client);
        var target = new Combat.CombatActor(client, MonsterId: instanceId);
        var nature = SkillNature(kind);
        var hit = CombatFormulas.Resolve(Combatant.From(stats, info.CharacterLevel), MonsterCombatant(instanceId, instance),
            baseDamage, kind, accuracyBonus, criticalBonus, _random, element, ModifiersOf(attacker, target, nature), ignore);
        return hit with { Damage = hit.Damage + AdditionalSkillDamage(attacker, target, hit, nature, element) };
    }

    public bool RemoveCorpse(long instanceId)
    {
        var found = false;
        lock (_lock)
        {
            for (var i = 0; i < _pendingLeaves.Count; i++)
            {
                // A corpse already taken is not taken twice while it waits for its LEAVE.
                if (_pendingLeaves[i].InstanceId != instanceId || _pendingLeaves[i].LeaveAt == DateTime.MinValue)
                {
                    continue;
                }

                _pendingLeaves[i].LeaveAt = DateTime.MinValue;
                found = true;
            }
        }

        return found;
    }

    private static HitNature SkillNature(DamageKind kind) =>
        kind == DamageKind.Magical ? HitNature.MagicalSkill : HitNature.PhysicalSkill;

    public HitResult RollMonsterHit(long instanceId, GameClient target, out uint intervalTicks)
    {
        intervalTicks = CombatFormulas.AttackIntervalTicks(100f);
        if (!_worldState.TryGetInstance(instanceId, out var instance))
        {
            return new HitResult(0, HitFlags.Miss);
        }

        var monster = MonsterStats(instanceId, instance);
        intervalTicks = CombatFormulas.AttackIntervalTicks(monster.AttackSpeed);
        return RollMonsterHit(instance, monster, target, monster.AttackPointRight, DamageKind.Physical, 0, 0, nature: HitNature.Swing);
    }

    public HitResult RollMonsterHitOn(long instanceId, StatBlock defender, int defenderLevel, out uint intervalTicks) =>
        RollMonsterHitOn(instanceId, defender, defenderLevel, 1f, out intervalTicks);

    public HitResult RollMonsterHitOn(long instanceId, StatBlock defender, int defenderLevel, float damageTaken,
        out uint intervalTicks, Combat.CombatActor defenderActor = default)
    {
        intervalTicks = CombatFormulas.AttackIntervalTicks(100f);
        if (defender is null || !_worldState.TryGetInstance(instanceId, out var instance))
        {
            return new HitResult(0, HitFlags.Miss);
        }

        var monster = MonsterStats(instanceId, instance);
        intervalTicks = CombatFormulas.AttackIntervalTicks(monster.AttackSpeed);
        return CombatFormulas.Resolve(Combatant.From(monster, instance.Level),
            Combatant.From(defender, Math.Max(1, defenderLevel)), monster.AttackPointRight * damageTaken, DamageKind.Physical,
            0, 0, _random, modifiers: defenderActor.Owner is null ? HitModifiers.None
                : ModifiersOf(defenderActor with { SummonHandle = 0, MonsterId = instanceId }, defenderActor, HitNature.Swing));
    }

    public HitResult RollMonsterHit(long instanceId, GameClient target, float baseDamage, DamageKind kind,
        int accuracyBonus, int criticalBonus) => RollMonsterHit(instanceId, target, baseDamage, kind, accuracyBonus, criticalBonus, 0);

    public HitResult RollMonsterHit(long instanceId, GameClient target, float baseDamage, DamageKind kind,
        int accuracyBonus, int criticalBonus, int element) =>
        RollMonsterHit(instanceId, target, baseDamage, kind, accuracyBonus, criticalBonus, element, HitIgnore.None);

    public HitResult RollMonsterHit(long instanceId, GameClient target, float baseDamage, DamageKind kind,
        int accuracyBonus, int criticalBonus, int element, HitIgnore ignore)
    {
        if (!_worldState.TryGetInstance(instanceId, out var instance))
        {
            return new HitResult(0, HitFlags.Miss);
        }

        return RollMonsterHit(instance, MonsterStats(instanceId, instance), target, baseDamage, kind,
            accuracyBonus, criticalBonus, element, ignore: ignore);
    }

    public int DamagePlayer(GameClient target, int damage)
    {
        Wound(target, damage);
        return target.ConnectionInfo.CharacterHp;
    }

    private Combat.VitalChange Wound(GameClient target, int damage)
    {
        var info = target.ConnectionInfo;
        if (MonsterAiRules.IsAlive(info.CharacterHp)) _ethereal?.Hit(target, false, damage);
        var states = StatesOf(new Combat.CombatActor(target));
        damage = PassToSummon(target, states, damage);
        var minimum = MinimumHp(info, states);
        var change = info.Vitals.Change((hp, mp) => (HpAfterDamage(hp, minimum, damage), mp));
        var wasAlive = change.WasAlive;
        target.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", info.CharacterHp));
        if (wasAlive)
        {
            // A rider hit, or killed, can fall off its summon (StructPlayer::onDamage / onDead).
            _creatures?.PlayerDamaged(target, damage, change.Died);

            // A ride item's rider falls off when killed, or 1 + value_6 times in 100 when hit (StructPlayer::onDead,
            // StructCreature::onDamage); the fall only takes the riding state away (StructPlayer::UnMount).
            if (Riding.ItemRiding.Current(info) is { } ride
                && (change.Died
                    || (damage > 0 && Riding.ItemRiding.FallsOnHit(ride.Values, false, _random.Next))))
            {
                _casts?.RemoveState(target, ride.StateId);
            }
        }

        if (change.Died)
        {
            // A dead character swings no more (the reference's onDead ends the attack), and a monster kill
            // costs experience (StructPlayer::procDecreaseEXPAndDropItem). No death packet exists here.
            HaltOnDeath(target);
            _levelingService.ApplyDeathPenalty(target);
            if (info.ImmoralPoint > 0m) MoralityRules.Set(target, MoralityRules.AfterDeath(info.ImmoralPoint, info.PkCount));
            if (_deathDrops is not null)
            {
                _ = _deathDrops.DropOnDeathAsync(target);
            }
        }
        else if (wasAlive && damage > 0)
        {
            _casts?.Damaged(target, damage);
            _casts?.Struck(new Combat.CombatActor(target));
        }

        return change;
    }

    /// <summary>
    /// The passing on of the damage (14012): the main summon, out in the world, takes its share of what its master takes.
    /// Returns what is left for the master.
    /// </summary>
    private int PassToSummon(GameClient target, IReadOnlyList<Combat.ActiveStateRule> states, int damage)
    {
        var passed = PassedToSummon(target, states, damage, out var handle);
        if (passed > 0)
        {
            _creatures.SummonReflected(target, handle, passed);
        }

        return damage - passed;
    }

    private int PassedToSummon(GameClient target, IReadOnlyList<Combat.ActiveStateRule> states, int damage, out uint handle)
    {
        handle = 0;
        if (damage <= 0 || states.Count == 0 || _creatures is null)
        {
            return 0;
        }

        var info = target.ConnectionInfo;
        uint main;
        lock (info.SummonLock)
        {
            main = info.CreatureCards.GetValueOrDefault(info.MainSummonCardId)?.SummonHandle ?? 0;
        }

        handle = main;
        var summon = main == 0 ? null : Array.Find(info.Summons, s => s.Handle == main);
        return summon is null ? 0 : Combat.StateCombatModifiers.PassedDamage(states, damage, summon.Hp);
    }

    public BlowTaken Foresee(GameClient target, int damage, bool magical)
    {
        var info = target.ConnectionInfo;
        var states = StatesOf(new Combat.CombatActor(target));
        var mana = damage <= 0 ? 0 : Combat.AttackMechanics.ManaShieldAbsorb(damage,
            Combat.AttackMechanics.ManaShieldRatio(states, magical), info.CharacterMp);
        damage -= mana;
        damage -= PassedToSummon(target, states, damage, out _);
        return new BlowTaken(damage, mana, HpAfterDamage(info.CharacterHp, MinimumHp(info, states), damage), info.CharacterMp - mana);
    }

    /// <summary><c>StructCreature::onDamage</c>: a player under <c>EF_IMMORTALIZE</c> keeps its minimum.</summary>
    private static int MinimumHp(ConnectionInfo info, IReadOnlyList<Combat.ActiveStateRule> states) =>
        states.Count == 0 ? 0 : Combat.StateCombatModifiers.MinimumHp(states, info.CharacterMaxHp);

    private static int HpAfterDamage(int hp, int minimum, int damage) => hp <= 0 ? 0
        : Math.Max(MonsterAiRules.PlayerHpAfterDamage(hp, damage), Math.Min(hp, minimum));

    /// <summary>
    /// <c>Unit::DealDamage</c>'s mana shield (the MP take their share of the hit, never more than they hold) and
    /// <c>ReflectDamage</c>'s reflections (each rolls its chance and sends a flat amount or a share of the hit
    /// back to the monster), around the ordinary damage.
    /// </summary>
    public int DamagePlayer(GameClient target, int damage, long attackerInstanceId, bool magical)
    {
        var info = target.ConnectionInfo;
        var states = StatesOf(new Combat.CombatActor(target));

        var shield = Combat.AttackMechanics.ManaShieldRatio(states, magical);
        if (shield > 0f && damage > 0 && MonsterAiRules.IsAlive(info.CharacterHp))
        {
            var hit = damage;
            var absorbed = -info.Vitals.Change((hp, mp) => (hp, mp - Combat.AttackMechanics.ManaShieldAbsorb(hit, shield, mp))).MpGain;
            if (absorbed > 0)
            {
                damage -= absorbed;
                target.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", info.CharacterMp));
            }
        }

        var died = Wound(target, damage).Died;
        var left = info.CharacterHp;
        if (died && attackerInstanceId >= 0)
            NotifyDeath(new Combat.CombatActor(target, MonsterId: attackerInstanceId), new Combat.CombatActor(target));
        if (damage > 0)
        {
            _compete?.OnDamagedByOther(target, null);
        }

        if (left > 0 && attackerInstanceId >= 0)
        {
            Reflect(new Combat.CombatActor(target), new Combat.CombatActor(target, MonsterId: attackerInstanceId), damage, magical);
        }

        return left;
    }

    /// <summary>
    /// <c>StructPlayer::IsEnemy</c> between two players (2012-11 <c>0x1400e3210</c>): the two sides of a started duel
    /// always; otherwise both must be in a PK field, never within a party or a guild. The target must be
    /// PK-on or criminal, or the attacker must be PK-on.
    /// </summary>
    public static bool IsPlayerEnemy(ConnectionInfo attacker, ConnectionInfo target, bool competing, bool pkField)
    {
        if (competing)
        {
            return true;
        }

        if (!pkField)
        {
            return false;
        }

        if (attacker.PartyId is { } party && party == target.PartyId
            || attacker.GuildId is { } guild && guild != 0 && guild == target.GuildId
            || Guilds.GuildRules.SameAlliance(attacker, target))
        {
            return false;
        }

        return IsPkInvolved(attacker, target);
    }

    private static bool IsPkInvolved(ConnectionInfo attacker, ConnectionInfo target) =>
        target.PkMode || attacker.PkMode || target.ImmoralPoint >= MoralityRules.BloodyLimit;

    public bool ArePlayerEnemies(GameClient attacker, GameClient target)
    {
        if (ReferenceEquals(attacker, target)
            || attacker.ConnectionInfo.Layer != target.ConnectionInfo.Layer
            || target.ConnectionInfo.IsImmortal
            || IsUntouchable(new Combat.CombatActor(target)))
        {
            return false;
        }

        if (_deathmatch?.IsInDeathmatch(attacker) == true && _deathmatch.IsInDeathmatch(target))
        {
            return !Deathmatch.DeathmatchRules.HasProtection(attacker.ConnectionInfo)
                && !Deathmatch.DeathmatchRules.HasProtection(target.ConnectionInfo);
        }

        var (from, to) = (attacker.ConnectionInfo, target.ConnectionInfo);
        if (_guilds?.WarEnemy(from, to) == true) return true;
        if (_guilds?.Siege(from) is not null) return false;

        // Where the two stand is a search in the map's polygons: only asked when the answer can make them enemies.
        var competing = _compete?.AreCompeting(attacker, target) == true;
        var pkField = !competing && IsPkInvolved(from, to) && (_pkFields is not null
            ? _pkFields.IsPkField(from) && _pkFields.IsPkField(to)
            : _rules?.CurrentValue?.PkFieldsEverywhere == true);
        return IsPlayerEnemy(from, to, competing, pkField);
    }

    public void OnPkEnabled(GameClient client)
    {
        if (_rules?.CurrentValue?.PkServer != true) MoralityRules.Add(client, 5m);
    }

    private int PvpDamage(int damage) => (int)Math.Min(int.MaxValue,
        Math.Max(0m, damage * Math.Clamp(_rules?.CurrentValue?.PvpDamageRate ?? .05m, 0m, 1m)));

    public HitResult RollPlayerHit(GameClient attacker, GameClient target, float damage, DamageKind kind,
        int accuracy, int critical, int element = 0) =>
        RollPlayerHit(attacker, target, damage, kind, accuracy, critical, element, HitIgnore.None);

    public HitResult RollPlayerHit(GameClient attacker, GameClient target, float damage, DamageKind kind,
        int accuracy, int critical, int element, HitIgnore ignore)
    {
        if (!ArePlayerEnemies(attacker, target) || target.ConnectionInfo.CharacterHp <= 0)
            return new HitResult(0, HitFlags.Miss);
        var info = attacker.ConnectionInfo;
        Combat.CombatActor self = new(attacker), victim = new(target);
        var nature = SkillNature(kind);
        var hit = CombatFormulas.Resolve(Combatant.From(_stats.Compute(info).Total, info.CharacterLevel),
            PlayerTarget(target.ConnectionInfo, _stats.Compute(target.ConnectionInfo).Total),
            damage, kind, accuracy, critical, _random, element, ModifiersOf(self, victim, nature), ignore);
        return hit with { Damage = hit.Damage + AdditionalSkillDamage(self, victim, hit, nature, element) };
    }

    private bool IsEnemy(GameClient attacker, GameClient target) => ArePlayerEnemies(attacker, target);
    public HitResult RollSummonHitOnPlayer(GameClient master, GameClient target, StatBlock stats, int level,
        float damage, DamageKind kind, int accuracy, int critical, int element = 0) =>
        RollSummonHitOnPlayer(master, target, stats, level, damage, kind, accuracy, critical, element, HitIgnore.None);

    public HitResult RollSummonHitOnPlayer(GameClient master, GameClient target, StatBlock stats, int level,
        float damage, DamageKind kind, int accuracy, int critical, int element, HitIgnore ignore)
    {
        if (!ArePlayerEnemies(master, target) || target.ConnectionInfo.CharacterHp <= 0)
            return new HitResult(0, HitFlags.Miss);
        // The caster is the master's: the summon of the hit is the one these stats belong to.
        var self = new Combat.CombatActor(master, Array.Find(master.ConnectionInfo.Summons, s => ReferenceEquals(s.Stats, stats))?.Handle ?? 0);
        var victim = new Combat.CombatActor(target);
        var nature = SkillNature(kind);
        var modifiers = self.SummonHandle == 0 ? new HitModifiers(RuleRatio: PvpRatio) : ModifiersOf(self, victim, nature);
        var hit = CombatFormulas.Resolve(Combatant.From(stats, level),
            PlayerTarget(target.ConnectionInfo, _stats.Compute(target.ConnectionInfo).Total),
            damage, kind, accuracy, critical, _random, element, modifiers, ignore: ignore);
        return self.SummonHandle == 0 ? hit
            : hit with { Damage = hit.Damage + AdditionalSkillDamage(self, victim, hit, nature, element) };
    }

    private void CantAttackOrEnd(GameClient client, uint targetHandle, Network.Packets.ResultCode reason)
    {
        bool active; lock (_lock) active = _sessions.ContainsKey(client);
        if (active) StopAttack(client);
        else client.Connection.Send(GameStateResultPackets.CantAttack(client.ConnectionInfo.CharacterHandle, targetHandle, reason));
    }

    /// <summary>
    /// The arrow refusal of <c>onAttackRequest</c> (step 6, official <c>0x140110c75</c>): a bow or crossbow whose
    /// shield slot holds no arrow, or an empty reserve, is answered with 102 and
    /// <see cref="Network.Packets.ResultCode.NotEnoughBullet"/> (32) and opens no session. Unlike the target
    /// refusals it is sent whatever the session state — the official step has no <c>EndAttack</c>, and 32 is the
    /// only code the 7.3 client turns into its own interface message.
    /// </summary>
    private bool RefuseWithoutBullets(GameClient client, uint targetHandle)
    {
        var info = client.ConnectionInfo;
        if (!Combat.AttackMechanics.IsRanged(info.EquippedWeapon) || Combat.AttackMechanics.HasArrows(info.LeftHand))
        {
            return false;
        }

        client.Connection.Send(GameStateResultPackets.CantAttack(info.CharacterHandle, targetHandle,
            Network.Packets.ResultCode.NotEnoughBullet));
        return true;
    }

    /// <summary>
    /// The last steps of <c>onAttackRequest</c> (official source <c>GameMessage.cpp</c>): a sitting player stands up
    /// first, then <c>IsAttackable</c> — not riding, not casting, no state that forbids attacking (fear included),
    /// no fall from a mount — or the request is answered 102 with
    /// <see cref="Network.Packets.ResultCode.AccessDenied"/> (6), sent whatever the session state like the arrows.
    /// </summary>
    private bool RefuseNotAttackable(GameClient client, uint targetHandle)
    {
        var info = client.ConnectionInfo;
        if (info.IsSitting)
        {
            info.IsSitting = false;
            client.SendActorStatus();
        }

        if (IsAttackable(info))
        {
            return false;
        }

        client.Connection.Send(GameStateResultPackets.CantAttack(info.CharacterHandle, targetHandle,
            Network.Packets.ResultCode.AccessDenied));
        return true;
    }

    /// <summary><c>StructPlayer::IsAttackable</c> → <c>StructCreature::IsAttackable</c>, the player's part.</summary>
    internal bool IsAttackable(ConnectionInfo info)
    {
        var now = ServerClock.Now;
        if (info.RideHandle != 0 || Riding.ItemRiding.IsRiding(info) || Creatures.SummonFall.IsActive(info, now))
        {
            return false;
        }

        if (info.IsUsingSkill)
        {
            return false;
        }

        if (_states is null)
        {
            return true;
        }

        Buffs.ActiveBuff[] buffs;
        lock (info.BuffLock)
        {
            buffs = info.ActiveBuffs.ToArray();
        }

        return (Combat.Restraint.Of(_states, buffs, now) & Combat.ActionBlock.Attack) == 0;
    }

    private void StartPlayerAttack(GameClient client, uint targetHandle)
    {
        var info = client.ConnectionInfo;
        bool seen;
        lock (info.PlayerVisibilityLock)
        {
            seen = info.SpawnedPlayers.ContainsKey(targetHandle);
        }

        if (!seen || _players is null || !_players.Registry.TryResolve(targetHandle, out var target))
        { CantAttackOrEnd(client, targetHandle, Network.Packets.ResultCode.NotExist); return; }
        if (!MonsterAiRules.IsAlive(target.ConnectionInfo.CharacterHp) || !IsEnemy(client, target) || !Sees(client, target))
        { CantAttackOrEnd(client, targetHandle, Network.Packets.ResultCode.NotActable); return; }
        if (RefuseWithoutBullets(client, targetHandle) || RefuseNotAttackable(client, targetHandle))
        {
            return;
        }

        lock (_lock)
        {
            _sessions[client] = new AttackSession
            {
                Client = client,
                TargetInstanceId = -1,
                TargetHandle = targetHandle,
                AttackerHandle = info.CharacterHandle,
                NextSwingAt = info.NextSwingFrom(DateTime.UtcNow),
                TargetPlayer = target
            };
        }
    }

    /// <summary>
    /// Damage a player deals to another: HP (509 to observers), the cast it disturbs, and on the killing blow the end
    /// of the duel (the loser keeps its experience) or, outside a duel, the death penalty of a PK server only — a
    /// player kill costs nothing elsewhere (<c>procDecreaseEXPAndDropItem</c>).
    /// </summary>
    public int DamagePlayerByPlayer(GameClient attacker, GameClient target, int damage, bool magical = false) =>
        LandPlayerDamage(attacker, target, damage, magical, true);
    public int DamagePlayerBySummon(GameClient master, GameClient target, uint summonHandle, int damage, bool magical = false)
    {
        var summon = Array.Find(master.ConnectionInfo.Summons, s => s.Handle == summonHandle);
        return summon is not { Hp: > 0 } ? target.ConnectionInfo.CharacterHp
            : LandPlayerDamage(master, target, damage, magical, true, summonHandle);
    }

    private int LandPlayerDamage(GameClient attacker, GameClient target, int damage, bool magical, bool reflect, uint summonHandle = 0)
    {
        var info = target.ConnectionInfo;
        decimal victimImmorality;
        if (!ArePlayerEnemies(attacker, target)) return info.CharacterHp;
        var states = StatesOf(new Combat.CombatActor(target));
        damage = info.CharacterHp > 0 ? PassToSummon(target, states, damage) : damage;
        var (ratio, minimum, whole) = (Combat.AttackMechanics.ManaShieldRatio(states, magical), MinimumHp(info, states), damage);
        lock (info.ProgressLock) victimImmorality = info.ImmoralPoint;
        var change = info.Vitals.Change((hp, mp) =>
        {
            if (hp <= 0) return (hp, mp);
            var shield = Combat.AttackMechanics.ManaShieldAbsorb(whole, ratio, mp);
            return (HpAfterDamage(hp, minimum, whole - shield), mp - shield);
        });
        if (!change.WasAlive) return change.Hp;
        var killed = change.Died;
        damage += change.MpGain;
        if (change.MpGain != 0) target.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", info.CharacterMp));
        target.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", info.CharacterHp));

        var competing = _compete?.AreCompeting(attacker, target) == true;
        var inDeathmatch = _deathmatch?.IsInDeathmatch(target) == true;
        _ethereal?.Hit(target, false, damage, competing: competing || inDeathmatch);
        if (!competing && damage > 0)
        {
            _compete?.OnDamagedByOther(target, attacker);
        }

        if (killed)
        {
            HaltOnDeath(target);
            NotifyDeath(new Combat.CombatActor(attacker, summonHandle), new Combat.CombatActor(target));
            if (competing)
            {
                _compete.OnKilledBy(target, attacker);
            }
            else if (inDeathmatch)
            {
                _deathmatch.OnPlayerKilled(attacker, target);
            }
            else if (_guilds?.WarEnemy(attacker.ConnectionInfo, target.ConnectionInfo) != true)
            {
                if (_rules?.CurrentValue?.PkServer == true)
                {
                    _levelingService.ApplyDeathPenalty(target);
                    if (_deathDrops is not null) _ = _deathDrops.DropOnDeathAsync(target);
                }
                RecordPlayerKill(attacker, target);
                if (_rules?.CurrentValue?.PkServer == true)
                    MoralityRules.Set(target, MoralityRules.AfterDeath(info.ImmoralPoint, info.PkCount));
            }
            if (!competing && !inDeathmatch && _titles is not null)
                _ = _titles.RecordAsync(attacker, Progression.TitleEvents.PlayerKilled(victimImmorality));
        }

        else if (damage > 0)
        {
            _casts?.Damaged(target, damage);
            _casts?.Struck(new Combat.CombatActor(target));
        }

        if (reflect && info.CharacterHp > 0 && attacker.ConnectionInfo.CharacterHp > 0)
        {
            Reflect(new Combat.CombatActor(target), new Combat.CombatActor(attacker, summonHandle), damage, magical);
        }

        return info.CharacterHp;
    }

    private void RecordPlayerKill(GameClient killer, GameClient victim)
    {
        var k = killer.ConnectionInfo;
        var v = victim.ConnectionInfo;
        if (v.PkMode || v.ImmoralPoint >= MoralityRules.BloodyLimit) return;
        lock (k.ProgressLock)
        {
            var gap = _rules?.CurrentValue?.PkPenaltyLevel ?? 10;
            if (k.CharacterLevel - v.CharacterLevel >= gap && k.DkCount < int.MaxValue) k.DkCount++;
            var amount = MoralityRules.KillIncrease(k.CharacterLevel, v.CharacterLevel, v.PkMode, v.ImmoralPoint,
                k.ImmoralPoint, k.DkCount, gap, _rules?.CurrentValue?.PkServer == true,
                k.PartyId.HasValue ? Math.Max(1, _parties.MemberCount(killer)) : 0);
            if (k.PkCount < int.MaxValue) k.PkCount++;
            MoralityRules.Add(killer, amount);
            killer.Connection.Send(GameStatPackets.BuildProperty(k.CharacterHandle, "pk_count", k.PkCount));
            killer.Connection.Send(GameStatPackets.BuildProperty(k.CharacterHandle, "dk_count", k.DkCount));
        }
        if (_rules?.CurrentValue?.PkServer != true && k.ImmoralPoint >= MoralityRules.BloodyLimit)
        {
            var level = k.ImmoralPoint >= 1000m ? 3 : k.ImmoralPoint >= 500m ? 2 : 1;
            _casts?.ApplyState(killer, MoralityRules.NemesisState, level, (uint)(720000 * (1 << (level - 1))));
        }
    }

    public StatBlock GetPlayerStats(GameClient client) => _stats?.Compute(client.ConnectionInfo).Total;

    public StatBlock GetMonsterStats(long instanceId) =>
        _worldState.TryGetInstance(instanceId, out var instance) ? MonsterStats(instanceId, instance) : null;

    private HitResult RollMonsterHit(MonsterInstance instance, StatBlock monster, GameClient target,
        float baseDamage, DamageKind kind, int accuracyBonus, int criticalBonus, int element = 0, HitNature? nature = null,
        HitIgnore ignore = HitIgnore.None)
    {
        var info = target.ConnectionInfo;
        var player = _stats.Compute(info).Total;
        Combat.CombatActor self = new(target, MonsterId: instance.InstanceId), victim = new(target);
        var hit = CombatFormulas.Resolve(Combatant.From(monster, instance.Level), PlayerTarget(info, player), baseDamage, kind,
            accuracyBonus, criticalBonus, _random, element, ModifiersOf(self, victim, nature ?? SkillNature(kind)), ignore);

        // /immortal: the monster still swings and the dice still roll, but nothing is lost.
        return info.IsImmortal ? hit with { Damage = 0 } : hit;
    }

    /// <summary>The swing interval in milliseconds, what <c>attack_speed</c>/<c>attack_delay</c> carry.</summary>
    internal static ushort IntervalMs(uint intervalTicks) =>
        (ushort)Math.Min(ushort.MaxValue, intervalTicks * (1000 / ServerClock.TicksPerSecond));

    private Combatant MonsterCombatant(long instanceId, MonsterInstance instance) =>
        Combatant.From(MonsterStats(instanceId, instance), instance.Level);

    /// <summary>
    /// The monster's stats with its active states folded in: a debuff now moves what it says it moves.
    /// </summary>
    private StatBlock MonsterStats(long instanceId, MonsterInstance instance)
    {
        if (instance.Combat is null)
        {
            var bare = new StatBlock();
            StatCalculator.SeedFromLevel(Math.Max(1, instance.Level), bare);
            return bare;
        }

        var states = _worldState.GetStates(instanceId);
        if (states.Count == 0)
        {
            return instance.Combat.Plain;
        }

        var effects = new List<StatEffect>();
        foreach (var state in _states.Effective(states))
        {
            effects.AddRange(_states.Resolve(state.StateId, state.StateLevel));
        }

        return instance.Combat.Compute(effects);
    }

    /// <summary>A swing: the monster's hate grows by the damage (<c>StructCreature::Attack</c>).</summary>
    public int ApplyDamage(GameClient client, long instanceId, uint targetHandle, int damage) =>
        ApplyDamage(client, instanceId, targetHandle, damage, damage);

    public int ApplyDamage(GameClient client, long instanceId, uint targetHandle, int damage, int hate)
    {
        if (!_worldState.TryGetInstance(instanceId, out var instance))
        {
            return 0;
        }

        if (_guilds?.CanDamage(client, instanceId) == false) return _worldState.GetHp(instanceId);

        var info = client.ConnectionInfo;
        var targetHp = _worldState.ApplyDamage(instanceId, damage, client, ServerClock.Now);
        _creatures?.MonsterDamaged(client, instanceId);
        if (targetHp > 0)
        {
            // The monster fights back. Every monster retaliates, aggressive or not, toward whoever it hates most;
            // the AI service takes it from here (Kill clears the aggro on death below).
            _worldState.AddHate(instanceId, client, hate);
            if (damage > 0) _casts?.Struck(new Combat.CombatActor(client, MonsterId: instanceId));
            return targetHp;
        }

        var now = DateTime.UtcNow;
        if (!_worldState.TryKill(instanceId, now + _rates.MonsterRespawnDelay)) return 0;
        var contribution = MonsterContribution.Resolve(_worldState.TakeDamageContributions(instanceId), client, ServerClock.Now);

        // InstanceDungeon::onMonsterDelete: a HuntaHolic monster scores for its max-damage dealer.
        _huntaholic?.MonsterKilled(instanceId, contribution.FirstOrDefault()?.Representative ?? client);

        // vulcanus_check_respawn_group_clear, the on_dead_script of an instance's respawn rows.
        _dungeons?.MonsterKilled(instanceId);

        // An area can kill a monster outside the caster's view. Each viewer receives its own handle.
        RunStateProcs(new Combat.CombatActor(client, MonsterId: instanceId), new Combat.CombatActor(client), Combat.StateProcEvent.Dead);
        var removedStates = _worldState.ClearStates(instanceId);
        var recipients = new HashSet<GameClient> { client };
        if (_players is not null)
        {
            foreach (var observer in _players.Observers(client)) recipients.Add(observer);
            if (_players.Registry is not null)
                foreach (var observer in _players.Registry.Clients) recipients.Add(observer);
        }
        var maxHp = Math.Max(1, instance.Hp);
        var mp = _worldState.GetMp(instanceId);
        var maxMp = instance.Combat?.MaxMp ?? 0;
        var leaves = new List<PendingLeave>();
        foreach (var recipient in recipients)
        {
            var handle = ReferenceEquals(recipient, client) ? targetHandle
                : recipient.ConnectionInfo.GetMonsterHandle(instanceId);
            if (handle == 0) continue;
            foreach (var state in removedStates)
                recipient.Connection.Send(GameSkillPackets.BuildStateRemoval(handle, state.StateHandle, (uint)state.StateId));
            recipient.Connection.Send(GameMovePackets.BuildStopMove(handle,
                ServerClock.Now, recipient.ConnectionInfo.Layer));
            recipient.Connection.Send(GameStatPackets.BuildHpMp(handle, 0, 0, maxHp, 0, mp, maxMp));
            recipient.Connection.Send(GameCharacterPackets.BuildStatusChange(handle, ActorStatus.ForMonster(true)));
            leaves.Add(new PendingLeave
            {
                Client = recipient,
                InstanceId = instanceId,
                Handle = handle,
                LeaveAt = now.AddSeconds(DeathAnimationSeconds)
            });
        }
        lock (_lock)
        {
            _pendingLeaves.AddRange(leaves);
        }

        var (dropX, dropY) = _worldState.GetPosition(instanceId);
        var byContribution = contribution.OrderByDescending(group => group.Factor).ToArray();

        // StructMonster::onDead: one level-gap malus for the gold, the chaos and the loot of this kill, judged on the
        // best contributing group alone: a stronger passer-by who hit the monster does not spoil its loot.
        var lootFactor = MonsterRewardRules.LootFactor(instance.Level,
            byContribution.FirstOrDefault()?.Level ?? info.CharacterLevel);

        // ProcTame: a tamed monster leaves no gold, chaos nor item (StructMonster::onDead, if( !m_bTamedSuccess )).
        if (_creatures?.MonsterKilled(instanceId) == true)
        {
            lootFactor = 0;
        }

        // StructMonster::onDead: the pick_up_order is the three best groups by contribution (greaterByContribute), and a
        // raid boss's loot carries none, its party breaking up at once.
        var lootOwner = byContribution.FirstOrDefault()?.Representative ?? client;
        var following = byContribution.Skip(1).Take(2).Select(group => group.Representative).ToArray();
        var unclaimed = instance.IsDungeonRaidMonster && instance.MonsterType >= 13;
        if (_guilds?.IsObjective(instanceId) != true && (!instance.IsDungeonRaidMonster || instance.MonsterType >= 13))
        {
            var luck = _stats.Compute(lootOwner.ConnectionInfo).Total;
            _groundItemService.DropForMonster(lootOwner, instance.MonsterId, dropX, dropY, instance.Z, instanceId,
                lootFactor, following, unclaimed, luck?.ItemChance ?? 0, luck?.CreatureCardChance ?? 0);
        }

        AwardKill(client, instanceId, targetHandle, instance, lootFactor, dropX, dropY, instance.Z, info.Layer, contribution);
        // Between the experience and the quests: what the monster says or leaves to the one who struck the last blow.
        if (_quests is not null) _ = _quests.RunDeathScriptAsync(client, (int)instance.MonsterId, dropX, dropY, instance.Z);
        // procQuestAndTitle: the quests of the best contributing group (vPartyContribute.front()), not of the last hitter.
        if (_quests is not null)
            foreach (var member in _parties.RewardMembers(lootOwner, dropX, dropY, info.Layer))
                _ = _quests.OnMonsterKilledAsync(member, instance.MonsterId, dropX, dropY, instance.Z);
        return targetHp;
    }

    /// <summary>
    /// The kill's rewards from the monster's own resource row: gold and chaos drawn once behind their per-cent
    /// chances (scaled by the rates and the level-gap loot factor), the gold left on the ground, experience, JP
    /// and chaos shared by the party members within 500 of the corpse: chaos equally, experience and JP by level
    /// (<see cref="PartyExperience"/>), less 5 % per level the beneficiary has over the monster (<c>addEXP</c>).
    /// </summary>
    private void AwardKill(GameClient killer, long instanceId, uint corpseHandle, MonsterInstance monster,
        double lootFactor, float x, float y, float z, byte layer, IReadOnlyList<MonsterRewardGroup> contribution)
    {
        var reward = CombatRewards.Roll(monster.Rewards, _rates, _random, lootFactor);
        if (_guildEvents?.Killed is not null)
        {
            _ = AwardGuildKillAsync(killer, instanceId, corpseHandle, monster, reward, x, y, z, layer, contribution);
            return;
        }
        AwardReward(killer, instanceId, corpseHandle, monster, reward, x, y, z, layer, contribution);
    }

    private async Task AwardGuildKillAsync(GameClient killer, long instanceId, uint corpseHandle, MonsterInstance monster,
        MonsterKillReward reward, float x, float y, float z, byte layer, IReadOnlyList<MonsterRewardGroup> contribution)
    {
        try
        {
            reward = await _guildEvents.OnKilledAsync(killer, monster, instanceId, reward);
            AwardReward(killer, instanceId, corpseHandle, monster, reward, x, y, z, layer, contribution);
        }
        catch (Exception ex) { _logger.Error(ex, "Guild kill rewards failed for {Instance}", instanceId); }
    }

    private void AwardReward(GameClient killer, long instanceId, uint corpseHandle, MonsterInstance monster,
        MonsterKillReward reward, float x, float y, float z, byte layer, IReadOnlyList<MonsterRewardGroup> contribution)
    {
        if (reward.Gold > 0 && (!monster.IsDungeonRaidMonster || monster.MonsterType >= 13))
        {
            var byContribution = contribution.OrderByDescending(group => group.Factor)
                .Select(group => group.Representative).ToArray();
            _groundItemService.DropGoldForMonster(byContribution.FirstOrDefault() ?? killer, reward.Gold, x, y, z,
                instanceId, byContribution.Skip(1).Take(2).ToArray(),
                monster.IsDungeonRaidMonster && monster.MonsterType >= 13);
        }
        foreach (var group in contribution)
        {
            var members = _parties.RewardMembers(group.Representative, x, y, layer).Distinct().ToArray();
            if (members.Length == 0) members = new[] { group.Representative };
            // addEXP and addChaos count the members within 500 of the corpse alone: a far one takes nothing and leaves its
            // part to the others.
            members = members.Where(member =>
            {
                var (px, py) = Buffs.SkillCastRangeRules.PlayerPosition(member.ConnectionInfo, ServerClock.Now);
                return MonsterRewardRules.WithinRewardRange(px, py, x, y);
            }).ToArray();
            var pool = PartyExperience.Of(MonsterContribution.Scale(reward.Exp, group.Factor),
                MonsterContribution.Scale(reward.Jp, group.Factor),
                members.Select(member => member.ConnectionInfo.CharacterLevel).ToArray(),
                members.Length > 1 ? _parties.OnlineMemberCount(group.Representative) : 1);
            for (var i = 0; i < members.Length; i++)
            {
                var client = members[i];
                var info = client.ConnectionInfo;
                lock (info.ProgressLock)
                {
                    if (info.CharacterHp > 0 && info.ImmoralPoint > 0m && monster.Level >= info.CharacterLevel)
                        MoralityRules.Set(client, MoralityRules.AfterMonsterKill(info.ImmoralPoint, monster.Level, info.CharacterLevel,
                            info.PartyId.HasValue ? Math.Max(1, _parties.MemberCount(client)) : 0));

                    var (exp, jp) = pool.For(i, monster.Level, _rates.Scale(1, Rates.RateType.Exp), Random.Shared);
                    var maxChaos = reward.Chaos > 0 ? CombatRewards.ChaosCapacity(_stats.Compute(info).Total.MaxChaos) : 0;
                    exp = MoralityRules.RewardExperience(exp, info.ImmoralPoint);
                    exp = _creatures?.LimitPlayerExperience(client, exp) ?? exp;
                    var pcBangMode = Math.Max(info.PcBangMode, _rules?.CurrentValue?.DefaultPcBangMode ?? 0);
                    var pcBangRate = Progression.MonsterRewardBonuses.PcBangRate(pcBangMode,
                        _rules?.CurrentValue?.AllyPcBangBonusRate ?? 0.1m, _rules?.CurrentValue?.PremiumPcBangBonusRate ?? 1.2m);
                    // m_fEXPMod and m_fActiveSummonExpAmp of the active states (the Grace: +50 % and +25 %).
                    var inGame = Progression.InGameBonus.From(info, _states);
                    // The EF_MISC savers: stamina saver, growth potion (m_bSuperSave), creature cracker.
                    var savers = Progression.ExpSavers.From(info);
                    var rules = _rules?.CurrentValue;
                    // AddExp: nSummonStaminaSaveBonusEXP is taken from the plain gain, before any bonus joins it.
                    var summonSaveRate = rules?.SummonStaminaSaveBonusRate ?? 0.5m;
                    var summonSaveBonus = savers.SummonSave == Progression.SummonStaminaSave.None
                        ? 0 : Progression.ExpSavers.SummonBonus(exp, summonSaveRate);
                    var bonus = Progression.MonsterRewardBonuses.Apply(exp, jp, info.CharacterStamina, info.CharacterLevel,
                        rules?.StaminaBonusRate ?? 1m, Progression.MonsterRewardBonuses.InDungeon(x, y),
                        rules?.DungeonRewardBonusRate ?? 0m, out var bonusLines, savers.StaminaSave,
                        pcBangRate, inGame.ExpMod, pcBangMode, savers.SuperSave, rules?.SuperSaveBonusRate ?? 2m,
                        rules?.ApplyStaminaBonusInPremiumPcBang ?? false);
                    exp = bonus.Exp; jp = bonus.Jp;
                    // distributeExpToSummons: after the bonuses, before the player's own exp is applied; an active
                    // creature gets input.exp x m_fActiveSummonExpAmp (1, plus the states'), rounded at random
                    // (GetIntValueByRandom), plus the cracker's bonus; its line (BONUS_SUMMON_STAMINA) comes last.
                    var summonSupplied = _creatures?.ExperienceGained(client, inGame.ActiveSummonExpAmp > 0
                        ? Rates.RateMath.ScaleRandom(exp, (double)(1 + inGame.ActiveSummonExpAmp), Random.Shared)
                        : exp, summonSaveBonus, savers.SummonSave) == true;
                    if (summonSupplied)
                        bonusLines = bonusLines.Append(new Progression.BonusLine(
                            Progression.MonsterRewardBonuses.BonusSummonStamina, (int)(summonSaveRate * 100),
                            summonSaveBonus, 0)).ToArray();
                    if (info.CharacterStamina != bonus.Stamina)
                    {
                        info.CharacterStamina = bonus.Stamina;
                        client.Connection.Send(GameStatPackets.BuildProperty(info.CharacterHandle, "stamina", bonus.Stamina));
                    }
                    info.CharacterExp = CombatRewards.AddProgress(info.CharacterExp, exp);
                    info.CharacterJp = CombatRewards.AddProgress(info.CharacterJp, jp);
                    // The PC bang chaos bonus (fAllyPCBangChaosBonusRate / fPremiumPCBangChaosBonusRate).
                    var chaosRate = Progression.MonsterRewardBonuses.PcBangRate(pcBangMode,
                        _rules?.CurrentValue?.AllyPcBangChaosBonusRate ?? 0.1m, _rules?.CurrentValue?.PremiumPcBangChaosBonusRate ?? 0.1m);
                    var chaosShare = CombatRewards.Share(MonsterContribution.Scale(reward.Chaos, group.Factor), members.Length, i);
                    var chaosBonus = (int)Math.Floor(chaosShare * chaosRate);
                    var gainedChaos = (int)Math.Min(chaosShare + chaosBonus, Math.Max(0L, (long)maxChaos - info.CharacterChaos));
                    info.CharacterChaos += gainedChaos;
                    // Keep notifications and level resolution in the same order as concurrent kill credits.
                    client.Connection.Send(GameCharacterPackets.BuildExpUpdate(info.CharacterHandle, info.CharacterExp, info.CharacterJp));
                    // onExpChange: SendExpMsg then sendBonusExpJpMsg, only when a bonus applied.
                    if (GameCharacterPackets.BuildBonusExpJp(info.CharacterHandle, bonusLines) is { } bonusFrame)
                        client.Connection.Send(bonusFrame);
                    if (gainedChaos > 0)
                    {
                        // procDropChaos: 213 to the region, then StructPlayer::AddChaos's "chaos" property. The kill
                        // sends no 1001: the gold is on the ground until it is picked up.
                        // procDropChaos: the bonus is in nChaos and detailed in the three bonus fields (none without one).
                        var bonusType = (sbyte)(chaosBonus > 0 ? Math.Clamp((int)pcBangMode, 0, 2) : 0);
                        SendChaos(client, killer, instanceId, corpseHandle, gainedChaos, bonusType,
                            (sbyte)(bonusType == 0 ? 0 : (int)(chaosRate * 100)), bonusType == 0 ? 0 : chaosBonus);
                        client.Connection.Send(GameStatPackets.BuildProperty(info.CharacterHandle, "chaos", info.CharacterChaos));
                    }

                    _levelingService.ApplyExperience(client);
                    RewardKillProcs(client, instanceId);
                    if (_titles is not null) _ = _titles.RecordMonsterKillAsync(client, monster);
                }
            }
        }
    }

    private void SendChaos(GameClient recipient, GameClient killer, long instanceId, uint killerCorpseHandle, int amount,
        sbyte bonusType = 0, sbyte bonusPercent = 0, int bonus = 0)
    {
        var viewers = new HashSet<GameClient> { recipient };
        if (_players is not null && _players.Registry is not null)
            foreach (var viewer in _players.Registry.Clients) viewers.Add(viewer);
        foreach (var viewer in viewers)
        {
            if (!ReferenceEquals(viewer, recipient))
            {
                lock (viewer.ConnectionInfo.PlayerVisibilityLock)
                    if (!viewer.ConnectionInfo.SpawnedPlayers.ContainsKey(recipient.ConnectionInfo.CharacterHandle)) continue;
            }
            var corpse = viewer.ConnectionInfo.GetMonsterHandle(instanceId);
            if (corpse == 0 && ReferenceEquals(viewer, killer)) corpse = killerCorpseHandle;
            if (corpse != 0) viewer.Connection.Send(GameRewardPackets.BuildGetChaos(
                recipient.ConnectionInfo.CharacterHandle, corpse, amount, bonusType, bonusPercent, bonus));
        }
    }

    private void ProcessPendingLeaves(DateTime now)
    {
        List<PendingLeave> due = null;

        lock (_lock)
        {
            for (var i = _pendingLeaves.Count - 1; i >= 0; i--)
            {
                if (_pendingLeaves[i].LeaveAt <= now)
                {
                    (due ??= new List<PendingLeave>()).Add(_pendingLeaves[i]);
                    _pendingLeaves.RemoveAt(i);
                }
            }
        }

        if (due == null)
        {
            return;
        }

        foreach (var leave in due)
        {
            var info = leave.Client.ConnectionInfo;
            lock (info.MonsterVisibilityLock)
            {
                if (info.SpawnedMonsters.TryGetValue(leave.InstanceId, out var handle) && handle == leave.Handle)
                {
                    leave.Client.Connection.Send(GameSpawnPackets.BuildLeave(leave.Handle));
                    info.SpawnedMonsters.Remove(leave.InstanceId);
                }
            }
        }
    }

    /// <summary>One turn of the returns: what is due comes back, and is shown to every player near it.</summary>
    public void ProcessRespawns(DateTime now)
    {
        // A reinforcement whose time is over goes away without dying: nothing is won nor dropped.
        var expired = _worldState.RemoveExpired(ServerClock.Now);
        if (expired.Count > 0)
        {
            foreach (var client in _players?.Registry?.Clients ?? Array.Empty<GameClient>())
            {
                if (expired.Any(id => client.ConnectionInfo.GetMonsterHandle(id) != 0)) _spawnService.Sync(client);
            }
        }

        var respawned = _worldState.CollectRespawns(now);
        if (respawned.Count == 0) return;

        // Whoever stands near sees it come back, not only its killer: a player who does not move is synced by nothing else.
        var places = new List<(float X, float Y, byte Layer)>(respawned.Count);
        foreach (var instanceId in respawned)
        {
            if (!_worldState.TryGetInstance(instanceId, out var monster)) continue;
            var (x, y) = _worldState.GetPosition(instanceId);
            places.Add((x, y, monster.Layer));
        }

        foreach (var client in _players?.Registry?.Clients ?? Array.Empty<GameClient>())
        {
            var info = client.ConnectionInfo;
            foreach (var (x, y, layer) in places)
            {
                if (info.Layer != layer || CombatRange.Distance(x, y, info.X, info.Y) > WorldVisibility.ViewRange) continue;
                _spawnService.Sync(client);
                break;
            }
        }
    }

    private sealed class AttackSession
    {
        public GameClient Client;
        public long TargetInstanceId;
        public uint TargetHandle;
        public uint AttackerHandle;
        public DateTime NextSwingAt;

        /// <summary>A bow's aiming half is done: the next turn shoots.</summary>
        public bool Aimed;

        /// <summary>The player attacked, in a duel or a PK fight; null for a monster.</summary>
        public GameClient TargetPlayer;
    }

    private sealed class PendingLeave
    {
        public GameClient Client;
        public long InstanceId;
        public uint Handle;
        public DateTime LeaveAt;
    }
}
