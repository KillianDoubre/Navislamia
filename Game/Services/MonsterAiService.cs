using System;
using System.Collections.Generic;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.MonsterSkills;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// Drives monster aggression: aggressive monsters acquire a player on sight, every monster chases and
/// attacks its aggro target, and combat damage lands on the player. The player-facing half of combat;
/// damage to the monster, death and respawn stay in <see cref="CombatService"/>.
/// </summary>
/// <remarks>
/// Structured like <see cref="MonsterMovementService"/>: a periodic tick over the authorized clients,
/// reading player position from <c>ConnectionInfo</c> and monster position from
/// <c>MonsterWorldState</c>. It holds <c>NetworkService</c> only for the client list, the same way the
/// movement service does, and never reaches back into it for anything else.
/// </remarks>
public class MonsterAiService
{
    private const int TickIntervalMs = 300;
    /// <summary>The move speed of a monster without combat stats (a creature's base).</summary>
    private const float FallbackMoveSpeed = 120f;

    /// <summary>
    /// A chase move is only re-issued when the desired destination has drifted this far from the one
    /// already in flight — otherwise the client would get a fresh move every tick and stutter.
    /// </summary>
    private const float ChaseReissueThreshold = 60f;

    private readonly ILogger _logger = Log.ForContext<MonsterAiService>();
    private readonly MonsterWorldState _worldState;
    private readonly NetworkService _networkService;
    private readonly ICombatService _combat;
    private readonly IMonsterSkillService _skills;
    private readonly Creatures.ICreatureService _creatures;
    private readonly Guilds.GuildRuntime _guilds;

    public MonsterAiService(MonsterWorldState worldState, NetworkService networkService, ICombatService combat,
        IMonsterSkillService skills, Creatures.ICreatureService creatures = null, Guilds.GuildRuntime guilds = null)
    {
        _worldState = worldState;
        _networkService = networkService;
        _combat = combat;
        _skills = skills;
        _creatures = creatures;
        _guilds = guilds;
        PeriodicLoop.Start("monster-ai", TimeSpan.FromMilliseconds(TickIntervalMs), () => Tick(DateTime.UtcNow));
    }

    private void Tick(DateTime now)
    {
        if (_networkService.AuthorizedGameClients.IsEmpty)
        {
            return;
        }

        var clients = new List<GameClient>(_networkService.AuthorizedGameClients.Values);
        if (clients.Count == 0)
        {
            return;
        }

        PeriodicLoop.Each("monster-ai", _worldState.StatefulInstances(), id => Restrain(clients, id));
        PeriodicLoop.Each("monster-ai", clients, Acquire);
        PeriodicLoop.Step("monster-ai", () => StopPatrols(clients));
        PeriodicLoop.Step("monster-ai", () => EnterFrenzies(clients));
        // A fight that fails is given up: the monster would fail again at every turn.
        PeriodicLoop.Each("monster-ai", _worldState.SnapshotAggro(), Act, fight => _worldState.ClearAggro(fight.InstanceId));
    }

    /// <summary>A patrol one of whose members fights stops where it is (<c>PauseRoaming</c>).</summary>
    private void StopPatrols(List<GameClient> clients)
    {
        foreach (var id in _worldState.StopPausedPatrols())
        {
            var now = ServerClock.Now;
            ToWatchers(clients, id, (info, handle) => GameMovePackets.BuildStopMove(handle,
                now, info.Layer));
        }
    }

    /// <summary>The state a monster takes when a player who ran off comes back at it.</summary>
    private void EnterFrenzies(List<GameClient> clients)
    {
        foreach (var (id, level) in _worldState.TakeFrenzies())
        {
            if (!_worldState.IsAlive(id)) continue;
            var now = ServerClock.Now;
            var state = _worldState.AddState(id, MonsterWorldState.FrenzyState, 0, level, now,
                unchecked(now + MonsterWorldState.FrenzyTicks(level)));
            ToWatchers(clients, id, (_, handle) => GameSkillPackets.BuildState(handle, state.StateHandle,
                (uint)state.StateId, (ushort)state.StateLevel, state.EndTick, state.StartTick));
        }
    }

    /// <summary>Reused across ticks: the tick runs on one timer, never concurrently.</summary>
    private readonly List<long> _visible = new();
    private readonly List<(MonsterInstance Instance, float X, float Y)> _candidates = new();

    /// <summary>The feared monsters that are running, by the tick their fear began. The tick runs on one timer.</summary>
    private readonly Dictionary<long, uint> _fleeing = new();

    /// <summary>
    /// <c>StructCreature::procMoveSpeedChangement</c> and the fear of <c>StructCreature::onProcess</c>: a monster a state holds
    /// stops where it stands, and a frightened one runs in every direction.
    /// </summary>
    private void Restrain(List<GameClient> clients, long id)
    {
        if ((_worldState.BlockedActions(id) & Combat.ActionBlock.Move) == 0 || !_worldState.IsAlive(id)
            || !_worldState.TryGetInstance(id, out var instance))
        {
            _fleeing.Remove(id);
            return;
        }

        if (MonsterFightType.IsMovable(instance.FightType) && _worldState.TryGetFear(id, out var fear, out var extraSpeed))
        {
            Flee(clients, id, fear, extraSpeed);
            return;
        }

        _fleeing.Remove(id);
        if (!_worldState.IsMoving(id)) return;
        _worldState.StopMove(id);
        var now = ServerClock.Now;
        ToWatchers(clients, id, (info, handle) => GameMovePackets.BuildStopMove(handle,
            now, info.Layer));
    }

    private void Flee(List<GameClient> clients, long id, Buffs.ActiveBuff fear, float extraSpeed)
    {
        var running = _fleeing.TryGetValue(id, out var since) && since == fear.StartTick;
        if (running && _worldState.IsMoving(id)) return;

        var (x, y) = _worldState.GetPosition(id);
        (float X, float Y)? from = null;
        if (!running && clients.Find(c => c.ConnectionInfo.CharacterHandle == fear.SourceHandle) is { } source)
        {
            from = source.ConnectionInfo.PositionAt(ServerClock.Now);
        }

        _fleeing[id] = fear.StartTick;
        var (toX, toY) = Combat.Restraint.FlightEnd(x, y, from, Random.Shared.NextDouble() * Math.PI * 2);
        var speed = MonsterMovement.SpeedByte((_combat.GetMonsterStats(id)?.MoveSpeed ?? FallbackMoveSpeed) + extraSpeed);
        if (_worldState.BeginFlight(id, toX, toY, speed) is { } order)
        {
            ToWatchers(clients, id, (info, handle) => MonsterMovement.Frame(handle,
                order.StartTick, info.Layer, order));
        }
    }

    private static void ToWatchers(List<GameClient> clients, long id, Func<ConnectionInfo, uint, byte[]> frame)
    {
        foreach (var client in clients)
        {
            var handle = client.ConnectionInfo.GetMonsterHandle(id);
            if (handle != 0) client.Connection.Send(frame(client.ConnectionInfo, handle));
        }
    }

    /// <summary>An aggressive monster with no target takes a player it can see and is close to.</summary>
    private void Acquire(GameClient client)
    {
        var info = client.ConnectionInfo;

        if (!MonsterAiRules.IsAlive(info.CharacterHp) || IsOutOfReach(client) || _combat.IsUntouchable(new Combat.CombatActor(client)))
        {
            return;
        }

        _visible.Clear();
        lock (info.MonsterVisibilityLock)
        {
            if (info.SpawnedMonsters.Count == 0)
            {
                return;
            }

            _visible.AddRange(info.SpawnedMonsters.Keys);
        }

        _worldState.JoinBattles(_visible);
        _worldState.CollectAcquireCandidates(_visible, _candidates);

        foreach (var (instance, mx, my) in _candidates)
        {
            if (instance.Layer != info.Layer || !MonsterFightType.CanAttack(instance.FightType)) continue;
            if (_guilds?.CanDamage(client, instance.InstanceId) == false) continue;
            var instanceId = instance.InstanceId;
            var action = MonsterAiRules.Decide(false, true, true, false,
                mx, my, instance.X, instance.Y, info.X, info.Y,
                instance.VisibleRange, instance.ChaseRange, Reach(instance));

            if (action == MonsterAiAction.Acquire)
            {
                // processFirstAttack: AddHate(target, 1).
                _worldState.AddHate(instanceId, client, 1, alone: true);
                _worldState.RallyGroup(instance, _visible, client);
            }
        }
    }

    /// <summary>Chases, attacks or drops one monster in combat.</summary>
    private void Act((long InstanceId, GameClient Enemy, uint NextAttackTick) fight)
    {
        var (instanceId, enemy, nextAttackTick) = fight;
        if (enemy is null || !_worldState.IsAlive(instanceId)
            || !_worldState.TryGetInstance(instanceId, out var instance))
        {
            _worldState.ClearAggro(instanceId);
            return;
        }

        var info = enemy.ConnectionInfo;
        if (_guilds?.CanDamage(enemy, instanceId) == false) { _worldState.ClearAggro(instanceId); return; }

        // StructMonster::IsAttackable: a trap (a training scarecrow), an environment object or an immortal dummy
        // takes the hits and never answers them.
        if (!MonsterFightType.CanAttack(instance.FightType)) { _worldState.ClearAggro(instanceId); return; }

        // processAttack: a monster that cannot act does nothing at all, and takes up its fight again afterwards.
        var blocked = _worldState.BlockedActions(instanceId);
        if (blocked == Combat.ActionBlock.Everything) return;

        uint handle;
        bool streamed;
        lock (info.MonsterVisibilityLock)
        {
            streamed = info.SpawnedMonsters.TryGetValue(instanceId, out handle);
        }

        // A character at 0 HP is not a target any more: the monster stops swinging and walks home
        // instead of hitting a corpse. Death carries no packet of its own, so the value of
        // CharacterHp is the whole of the dead state.
        if (!MonsterAiRules.IsAlive(info.CharacterHp) || instance.Layer != info.Layer || IsOutOfReach(enemy))
        {
            GoHome(enemy, instanceId, handle, info, streamed);
            return;
        }

        // The hate toward this player is mostly their summon's: the monster fights the summon.
        if (_creatures is not null && _worldState.TryGetSummonFocus(instanceId, enemy, out var summonHandle))
        {
            if (!_creatures.TryGetSummonTarget(enemy, summonHandle, out var summon) || summon.Hp <= 0
                || summon.Layer != instance.Layer || _combat.IsHidden(new Combat.CombatActor(enemy, summonHandle)))
            {
                _worldState.ForgetSummon(enemy, summonHandle);
                return;
            }

            ActOnSummon(enemy, instanceId, instance, handle, streamed, nextAttackTick, info, summon);
            return;
        }

        var (mx, my) = _worldState.GetPosition(instanceId);
        var now = ServerClock.Now;
        var reach = Reach(instance);

        // AI_processAttack judges it from where the player is now, not from its last request.
        var (ex, ey) = info.PositionAt(now);
        var walking = CombatRange.Distance(ex, ey, info.DestinationX, info.DestinationY) > 1f;
        if (_worldState.GivesUpOn(instanceId, enemy, CombatRange.Distance(mx, my, ex, ey), walking, now))
        {
            GoHome(enemy, instanceId, handle, info, streamed);
            return;
        }

        var action = MonsterAiRules.Decide(true, instance.FirstAttack, streamed,
            unchecked((int)(now - nextAttackTick)) >= 0,
            mx, my, instance.X, instance.Y, info.X, info.Y,
            instance.VisibleRange, instance.ChaseRange, reach);

        // Monster skills and Lua triggers are tried before the melee distance gate (official AI).
        if (action is MonsterAiAction.Chase or MonsterAiAction.Attack
            && unchecked((int)(now - nextAttackTick)) >= 0
            && _worldState.HasLineOfSight(mx, my, info.X, info.Y)
            && TryAttackSkill(enemy, instanceId, handle, info, now)) return;

        switch (action)
        {
            case MonsterAiAction.Attack when (blocked & Combat.ActionBlock.Attack) != 0:
                break;
            case MonsterAiAction.Chase:
                Chase(enemy, instanceId, handle, mx, my, info, reach);
                break;
            case MonsterAiAction.Attack:
                Attack(enemy, instanceId, handle, info, now);
                break;
            case MonsterAiAction.Drop:
                GoHome(enemy, instanceId, handle, info, streamed);
                break;
        }
    }

    /// <summary>No monster detects a hidden player (<c>IsVisible</c>), nor a staff member who made themselves invisible.</summary>
    private bool IsOutOfReach(GameClient client) =>
        client.ConnectionInfo.IsInvisible || _combat.IsHidden(new Combat.CombatActor(client));

    private static float Reach(MonsterInstance instance) =>
        CombatRange.MeleeReach(instance.AttackRange, instance.Size, instance.Scale);

    /// <summary>
    /// The monster against a summon: the same decision, chase and swing as against a player, at the summon's
    /// position and with the summon's body, rolled on its stats (<c>RollMonsterHitOn</c>) and landed through
    /// <see cref="Creatures.ICreatureService.DamageSummon"/>. A monster skill is not tried on a summon.
    /// </summary>
    private void ActOnSummon(GameClient master, long instanceId, MonsterInstance instance, uint handle, bool streamed,
        uint nextAttackTick, ConnectionInfo info, Creatures.SummonTarget summon)
    {
        var (mx, my) = _worldState.GetPosition(instanceId);
        var now = ServerClock.Now;
        var reach = CombatRange.InterUnitReach(instance.AttackRange, instance.Size, instance.Scale, summon.Size,
            summon.Scale);
        var action = MonsterAiRules.Decide(true, instance.FirstAttack, streamed,
            unchecked((int)(now - nextAttackTick)) >= 0,
            mx, my, instance.X, instance.Y, summon.X, summon.Y,
            instance.VisibleRange, instance.ChaseRange, reach);
        switch (action)
        {
            case MonsterAiAction.Attack when (_worldState.BlockedActions(instanceId) & Combat.ActionBlock.Attack) != 0:
                break;
            case MonsterAiAction.Chase:
                ChaseTo(master, instanceId, handle, mx, my, info, summon.X, summon.Y, reach);
                break;
            case MonsterAiAction.Attack:
                StopToAttack(master, instanceId, handle, info, now);
                // ProvideTargetInfo: the summon's hunting expertise avoids part of what this creature type deals.
                var hit = _combat.RollMonsterHitOn(instanceId, summon.Stats, summon.Level,
                    summon.Expertise?.DamageTakenFrom(instance.CreatureGroup) ?? 1f, out var intervalTicks);
                var wasAlive = summon.Hp > 0;
                var summonHp = _creatures.DamageSummon(master, summon.Handle, hit.Damage);
                _combat.NotifyHit(new Combat.CombatActor(master, MonsterId: instanceId), new Combat.CombatActor(master, summon.Handle), hit);
                if (wasAlive && summonHp <= 0) _combat.NotifyDeath(new Combat.CombatActor(master, MonsterId: instanceId), new Combat.CombatActor(master, summon.Handle));
                if (summonHp > 0) _combat.Reflect(new Combat.CombatActor(master, summon.Handle), new Combat.CombatActor(master, MonsterId: instanceId), hit.Damage, false);
                var intervalMs = CombatService.IntervalMs(intervalTicks);
                var monsterHp = _worldState.GetHp(instanceId);
                var monsterMp = _worldState.GetMp(instanceId);
                master.Connection.Send(GameAttackPackets.BuildAttackEvent(handle, summon.Handle, intervalMs, intervalMs,
                    GameAttackPackets.ActionAttack, hit.Damage, summonHp, summon.Mp, monsterHp, monsterMp, (byte)hit.Flags));
                ToOtherWatchers(master, instanceId, true, (_, otherHandle) => GameAttackPackets.BuildAttackEvent(
                    otherHandle, summon.Handle, intervalMs, intervalMs, GameAttackPackets.ActionAttack, hit.Damage,
                    summonHp, summon.Mp, monsterHp, monsterMp, (byte)hit.Flags));
                _worldState.SetNextAttack(instanceId, unchecked(now + intervalTicks));
                _worldState.SetMovableAt(instanceId, unchecked(now + Math.Max(1u, intervalTicks / 2)));
                break;
            case MonsterAiAction.Drop:
                _worldState.ForgetSummon(master, summon.Handle);
                break;
        }
    }

    private void Chase(GameClient client, long instanceId, uint handle, float mx, float my,
        ConnectionInfo info, float reach) => ChaseTo(client, instanceId, handle, mx, my, info, info.X, info.Y, reach);

    private void ChaseTo(GameClient client, long instanceId, uint handle, float mx, float my,
        ConnectionInfo info, float targetX, float targetY, float reach)
    {
        // StructMonster::IsMovable: a monster that cannot walk only strikes what comes within its reach.
        if (_worldState.TryGetInstance(instanceId, out var self) && !MonsterFightType.IsMovable(self.FightType))
        {
            return;
        }

        if ((_worldState.BlockedActions(instanceId) & Combat.ActionBlock.Move) != 0)
        {
            return;
        }

        // StructCreature::SetMovableTime: wait for the current swing animation to unlock before issuing a chase move,
        // otherwise SWorkAttackEx resets the client animation to Default() while the monster slides.
        if (!_worldState.CanMove(instanceId, ServerClock.Now))
        {
            return;
        }

        var (x, y) = MonsterAiRules.ChaseStep(mx, my, targetX, targetY, reach);

        // Let a move already heading to about the same spot play out rather than restarting the
        // client animation every tick.
        if (_worldState.IsMoving(instanceId)
            && _worldState.TryGetMoveDestination(instanceId, out var cx, out var cy)
            && CombatRange.Distance(x, y, cx, cy) < ChaseReissueThreshold)
        {
            return;
        }

        // The official chase speed: the real move speed (run_speed / 7, states included) times 1.00..1.09
        // (AI_processAttack: XFastRandom / 100 + 1 before GetRealMoveSpeed; NGemity Monster.cpp:803-812).
        var moveSpeed = _combat.GetMonsterStats(instanceId)?.MoveSpeed ?? FallbackMoveSpeed;
        var speed = MonsterMovement.SpeedByte(moveSpeed * (1f + Random.Shared.Next(0, 10) / 100f));

        // Around the obstacles; with no path the monster holds rather than walk through a wall.
        if (_worldState.BeginWalk(instanceId, x, y, speed) is { } order)
        {
            Broadcast(client, instanceId, handle, info, order);
        }
    }

    private void Attack(GameClient client, long instanceId, uint handle, ConnectionInfo info, uint now)
    {
        StopToAttack(client, instanceId, handle, info, now);
        var hit = _combat.RollMonsterHit(instanceId, client, out var intervalTicks);
        var taken = _combat.Foresee(client, hit.Damage, false);

        var intervalMs = CombatService.IntervalMs(intervalTicks);
        var monsterHp = _worldState.GetHp(instanceId);
        var monsterMp = _worldState.GetMp(instanceId);
        var blow = new[] { new AttackHit(taken.Damage, (byte)hit.Flags, taken.Hp, taken.Mp, MpDamage: taken.MpDamage) };
        byte[] Swing(uint monster) => GameAttackPackets.BuildAttackEvent(monster, info.CharacterHandle, intervalMs,
            intervalMs, GameAttackPackets.ActionAttack, 0, blow, monsterHp, monsterMp);
        client.Connection.Send(Swing(handle));
        ToOtherWatchers(client, instanceId, true, (_, otherHandle) => Swing(otherHandle));

        // HP, property and, on the killing swing, the death penalty: after the swing that shows it.
        _combat.DamagePlayer(client, hit.Damage, instanceId, false);
        _combat.NotifyHit(new Combat.CombatActor(client, MonsterId: instanceId), new Combat.CombatActor(client), hit);

        _worldState.SetNextAttack(instanceId, unchecked(now + intervalTicks));
        _worldState.SetMovableAt(instanceId, unchecked(now + Math.Max(1u, intervalTicks / 2)));
    }

    private void StopToAttack(GameClient client, long instanceId, uint handle, ConnectionInfo info, uint now)
    {
        // Stand still to attack: a chase move still in flight would slide the monster through its swing.
        if (_worldState.IsMoving(instanceId))
        {
            _worldState.StopMove(instanceId);
            client.Connection.Send(GameMovePackets.BuildStopMove(handle, now, info.Layer));
            ToOtherWatchers(client, instanceId, false, (other, otherHandle) => GameMovePackets.BuildStopMove(
                otherHandle, now, other.ConnectionInfo.Layer));
        }

    }

    private bool TryAttackSkill(GameClient client, long instanceId, uint handle, ConnectionInfo info, uint now)
    {
        var attackSpeed = _combat.GetMonsterStats(instanceId)?.AttackSpeed ?? 100f;
        var interval = CombatFormulas.AttackIntervalTicks(attackSpeed);
        if (!_worldState.TrySkillOpportunity(instanceId, now, interval)
            || !_skills.TryCast(client, instanceId, handle, now, out var castTicks)) return false;
        StopToAttack(client, instanceId, handle, info, now);
        _worldState.SetNextAttack(instanceId, unchecked(now + Math.Max(castTicks, interval)));
        return true;
    }

    private void GoHome(GameClient client, long instanceId, uint handle, ConnectionInfo info, bool streamed)
    {
        // comeBackHome: a monster that cannot walk waits, its fight kept, until it can.
        if ((_worldState.BlockedActions(instanceId) & Combat.ActionBlock.Move) != 0)
        {
            return;
        }

        // Read the pre-aggro position before clearing the target, then walk back to it at double speed.
        var hasHome = _worldState.TryGetAggroHome(instanceId, out var homeX, out var homeY);

        // A target lost within the chase range hands over to the next most hated enemy (findNextEnemy); pulled
        // past the chase range, the monster gives everything up and goes home.
        var (mx, my) = _worldState.GetPosition(instanceId);
        var pulledAway = hasHome && _worldState.TryGetInstance(instanceId, out var self)
                         && !self.IsDungeonRaidMonster
                         && MonsterAiRules.Distance(homeX, homeY, mx, my)
                         > MonsterAiRules.ScaledChaseRange(self.ChaseRange);
        if (!pulledAway && _worldState.DropTarget(instanceId))
        {
            return;
        }

        _worldState.ClearAggro(instanceId);

        if (!hasHome || (_worldState.TryGetInstance(instanceId, out var standing)
                         && !MonsterFightType.IsMovable(standing.FightType)))
        {
            return;
        }

        // Home at twice the move speed (NGemity Monster.cpp:688, 2 × move speed / 7).
        var moveSpeed = _combat.GetMonsterStats(instanceId)?.MoveSpeed ?? FallbackMoveSpeed;
        var order = _worldState.ReturnHome(instanceId, homeX, homeY, MonsterMovement.SpeedByte(2f * moveSpeed),
            invincible: pulledAway);
        if (streamed)
        {
            Broadcast(client, instanceId, handle, info, order);
        }
        else
        {
            ToOtherWatchers(client, instanceId, false, (other, otherHandle) => MoveFrame(other, otherHandle, order));
        }
    }

    private void Broadcast(GameClient client, long instanceId, uint handle, ConnectionInfo info, MoveOrder order)
    {
        client.Connection.Send(MoveFrame(client, handle, order));
        ToOtherWatchers(client, instanceId, false, (other, otherHandle) => MoveFrame(other, otherHandle, order));
    }

    /// <summary>A monster move for one client: its handle for the monster and its layer.</summary>
    private static byte[] MoveFrame(GameClient recipient, uint handle, MoveOrder order)
    {
        var info = recipient.ConnectionInfo;
        return MonsterMovement.Frame(handle, order.StartTick, info.Layer, order);
    }

    /// <summary>
    /// A frame about a monster for every other client that has it streamed, under that client's handle for
    /// it. With <paramref name="mustSeeTarget"/>, only the clients that also see the target player get it:
    /// an attack on a player they do not know is not theirs.
    /// </summary>
    private void ToOtherWatchers(GameClient target, long instanceId, bool mustSeeTarget,
        Func<GameClient, uint, byte[]> build)
    {
        var targetHandle = target.ConnectionInfo.CharacterHandle;
        foreach (var (_, other) in _networkService.AuthorizedGameClients)
        {
            if (ReferenceEquals(other, target))
            {
                continue;
            }

            var otherInfo = other.ConnectionInfo;
            var handle = otherInfo.GetMonsterHandle(instanceId);
            if (handle == 0)
            {
                continue;
            }

            if (mustSeeTarget)
            {
                lock (otherInfo.PlayerVisibilityLock)
                {
                    if (!otherInfo.SpawnedPlayers.ContainsKey(targetHandle))
                    {
                        continue;
                    }
                }
            }

            other.Connection.Send(build(other, handle));
        }
    }
}
