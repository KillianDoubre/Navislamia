using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Creatures;

/// <summary>The walk and the swings of a summon.</summary>
public sealed partial class CreatureService
{
    // ---- movement and attack ---------------------------------------------------------------------------------

    private static bool IsDeadSummon(ConnectionInfo info, uint handle) =>
        Array.Find(info.Summons, s => s.Handle == handle) is { Hp: <= 0 };

    public bool OwnsSummon(GameClient client, uint handle) =>
        handle != 0 && client.ConnectionInfo.Summons.Any(summon => summon.Handle == handle);

    public bool HoldSummon(GameClient client, uint summonHandle, bool hold)
    {
        var presence = Array.Find(client.ConnectionInfo.Summons, s => s.Handle == summonHandle);
        if (presence is null || presence.Hp <= 0 || client.ConnectionInfo.RideHandle == summonHandle) return false;
        if (!hold) { presence.Held = false; return true; }
        _castInterrupts?.InterruptSummon(client, summonHandle);
        StopSwing(summonHandle, client);
        presence.Held = true;
        StopSummon(client, summonHandle);
        return true;
    }

    public void StopSummon(GameClient client, uint summonHandle)
    {
        lock (_lock)
        {
            var p = SummonPosition(summonHandle, ServerClock.Now);
            if (_moves.TryGetValue(summonHandle, out var move))
            { move.X = move.DestX = p.X; move.Y = move.DestY = p.Y; move.StartTick = ServerClock.Now; }
        }
        var frame = GameMovePackets.BuildStopMove(summonHandle,
            ServerClock.Now, client.ConnectionInfo.Layer);
        client.Connection.Send(frame); _players?.SendToObservers(client, frame);
    }

    private Combat.ActionBlock BlockedActions(ConnectionInfo info, uint summonHandle)
    {
        if (Array.Find(info.Summons, s => s.Handle == summonHandle) is not { } presence) return Combat.ActionBlock.None;
        lock (presence.BuffLock) return Combat.Restraint.Of(_states, presence.ActiveBuffs, ServerClock.Now);
    }

    public void MoveSummon(GameClient client, uint summonHandle, float x, float y, uint clientTime, byte speedSync,
        ReadOnlySpan<byte> waypoints)
    {
        var info = client.ConnectionInfo;
        if (!OwnsSummon(client, summonHandle) || IsDeadSummon(info, summonHandle) || info.RideHandle == summonHandle)
        {
            return;
        }

        if (speedSync != 0 && Array.Find(info.Summons, s => s.Handle == summonHandle)?.Held == true) return;
        if ((BlockedActions(info, summonHandle) & Combat.ActionBlock.Move) != 0)
        {
            StopSummon(client, summonHandle);
            return;
        }

        var now = ServerClock.Now;
        var (masterX, masterY) = Buffs.SkillCastRangeRules.PlayerPosition(info, now);
        var count = waypoints.Length / 8;
        SummonMove move;
        (float X, float Y)? sentBack = null;
        lock (_lock)
        {
            if (!_moves.TryGetValue(summonHandle, out move))
            {
                return;
            }

            // onMoveRequest: a summon walks at its own speed, or at its master's when it follows (speed_sync), faster
            // when it trails behind and not at all from too far.
            var speed = Array.Find(info.Summons, s => s.Handle == summonHandle)?.Stats is { } stats
                ? MonsterMovement.SpeedByte(stats.MoveSpeed)
                : move.Speed;
            if (speedSync != 0)
            {
                var behind = CombatRange.Distance(x, y, masterX, masterY);
                if (behind >= CreatureRules.FollowLimitRange)
                {
                    client.SendResult((ushort)GamePackets.TM_CS_MOVE_REQUEST, (ushort)ResultCode.TooFar);
                    return;
                }

                speed = CreatureRules.FollowSpeed(info.MoveSpeed != 0 ? info.MoveSpeed : ConnectionInfo.EchoedMoveSpeed, behind);
            }

            // GetValidWayPoint: judged against where the server has the summon, like its master's own walk.
            var (serverX, serverY) = SummonPosition(summonHandle, now);
            var claimed = Movement.PlayerMoveRules.Distance(serverX, serverY, x, y);
            var destination = count > 0
                ? (X: BinaryPrimitives.ReadSingleLittleEndian(waypoints.Slice((count - 1) * 8, 4)),
                    Y: BinaryPrimitives.ReadSingleLittleEndian(waypoints.Slice((count - 1) * 8 + 4, 4)))
                : (X: x, Y: y);
            if (!Movement.PlayerMoveRules.InMap(x, y) || !Movement.PlayerMoveRules.InMap(destination.X, destination.Y)
                || !(claimed <= Movement.PlayerMoveRules.VisibleRange) || !move.Lead.Take(claimed, speed, now))
            {
                (move.X, move.Y, move.DestX, move.DestY, move.StartTick) = (serverX, serverY, serverX, serverY, now);
                sentBack = (serverX, serverY);
            }
            else
            {
                move.Speed = speed;
                (move.X, move.Y, move.DestX, move.DestY, move.StartTick) = (x, y, destination.X, destination.Y, now);
            }
        }

        if (sentBack is { } back)
        {
            _logger.Debug("{clientTag} summon {summon} walk refused: claimed ({x}, {y}), server has ({serverX}, {serverY})",
                client.ClientTag, summonHandle, x, y, back.X, back.Y);
            client.SendResult((ushort)GamePackets.TM_CS_MOVE_REQUEST, (ushort)ResultCode.AccessDenied);
            client.Connection.Send(GameMovePackets.BuildMove(summonHandle, clientTime, info.Layer, move.Speed, back.X, back.Y));
            return;
        }

        if (count == 0) return;
        var frame = GameMovePackets.BuildMove(summonHandle, clientTime, info.Layer, move.Speed, waypoints);
        client.Connection.Send(frame);
        _players?.SendToObservers(client, frame);
    }

    public void SummonAttack(GameClient client, uint summonHandle, uint targetHandle)
    {
        var info = client.ConnectionInfo;
        if (!OwnsSummon(client, summonHandle) || IsDeadSummon(info, summonHandle) || info.RideHandle == summonHandle)
        {
            return;
        }

        if (targetHandle == 0)
        {
            StopSwing(summonHandle, client);
            return;
        }

        if (!info.TryResolveMonster(targetHandle, out var instanceId) || !_world.IsAlive(instanceId))
        {
            // onAttackRequest: an attack in progress ends, otherwise the master is told the target does not exist.
            _logger.Debug("{clientTag} summon {summon} cannot attack {target}: no such living monster",
                client.ClientTag, summonHandle, targetHandle);
            if (!StopSwing(summonHandle, client))
                client.Connection.Send(GameStateResultPackets.CantAttack(summonHandle, targetHandle, ResultCode.NotExist));
            return;
        }

        // The creature has its master's enemies: neither what no blow can reach nor a protected siege target.
        if (_combat.IsUntouchable(new Combat.CombatActor(client, MonsterId: instanceId)))
        {
            if (!StopSwing(summonHandle, client))
                client.Connection.Send(GameStateResultPackets.CantAttack(summonHandle, targetHandle, ResultCode.NotActable));
            return;
        }

        CreatureCard card;
        lock (info.SummonLock)
        {
            card = info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == summonHandle);
        }

        if (card is null)
        {
            return;
        }

        _logger.Debug("{clientTag} summon {summon} attacks monster {target} (instance {instance})",
            client.ClientTag, summonHandle, targetHandle, instanceId);
        lock (_lock)
        {
            var lastCantAttack = _swings.TryGetValue(summonHandle, out var previous)
                && previous.TargetInstanceId == instanceId
                ? previous.LastCantAttackTick
                : 0u;
            _swings[summonHandle] = new SummonSwing
            {
                Master = client,
                CardItemId = card.ItemId,
                TargetInstanceId = instanceId,
                NextSwingAt = card.NextSwingAt > DateTime.UtcNow ? card.NextSwingAt : DateTime.UtcNow,
                LastCantAttackTick = lastCantAttack
            };
        }
    }

    private bool StopSwing(uint summonHandle, GameClient client)
    {
        SummonSwing swing;
        lock (_lock)
        {
            if (!_swings.Remove(summonHandle, out swing))
            {
                return false;
            }
        }

        var target = client.ConnectionInfo.GetMonsterHandle(swing.TargetInstanceId);
        client.Connection.Send(GameAttackPackets.BuildEndAttack(summonHandle, target));
        return true;
    }

    /// <summary>Whether the summon's last move has not ended yet at <paramref name="now"/> (<c>IsMoving(t)</c>).</summary>
    private bool SummonIsMoving(uint handle, uint now)
    {
        lock (_lock)
        {
            if (!_moves.TryGetValue(handle, out var move))
            {
                return false;
            }

            var end = MonsterMovement.EndTick(move.StartTick, CombatRange.Distance(move.X, move.Y, move.DestX, move.DestY),
                move.Speed);
            return unchecked((int)(end - now)) > 0;
        }
    }

    public void PlaceSummon(GameClient master, uint handle, float x, float y)
    {
        lock (_lock)
        {
            if (!_moves.TryGetValue(handle, out var move) || !master.ConnectionInfo.Summons.Any(s => s.Handle == handle)) return;
            (move.X, move.Y, move.DestX, move.DestY, move.StartTick) = (x, y, x, y, ServerClock.Now);
        }
    }

    private (float X, float Y) SummonPosition(uint handle, uint now)
    {
        lock (_lock)
        {
            if (!_moves.TryGetValue(handle, out var move))
            {
                return (0, 0);
            }

            var length = CombatRange.Distance(move.X, move.Y, move.DestX, move.DestY);
            var end = MonsterMovement.EndTick(move.StartTick, length, move.Speed);
            return MonsterMovement.PositionAt(move.X, move.Y, move.DestX, move.DestY, move.StartTick, end, now);
        }
    }

    /// <summary>
    /// One swing of a summon: the official rule (<see cref="CombatFormulas.Resolve"/>) from the summon's stats, landed
    /// through <see cref="ICombatService.ApplyDamage(GameClient, long, uint, int, int)"/> so the kill, the reward and
    /// the loot are the master's (<c>StructMonster::onDamage</c> credits a summon's damage to its master).
    /// </summary>
    public void ProcessSwings(DateTime now)
    {
        List<(uint Handle, SummonSwing Swing)> due;
        lock (_lock)
        {
            due = _swings.Where(pair => pair.Value.NextSwingAt <= now).Select(pair => (pair.Key, pair.Value)).ToList();
        }

        // An attack that fails ends: left in place, it would come back at every turn.
        PeriodicLoop.Each("creatures", due, swing => ProcessSwing(swing.Handle, swing.Swing, now),
            swing => StopSwing(swing.Handle, swing.Swing.Master));
    }

    private void ProcessSwing(uint handle, SummonSwing swing, DateTime now)
    {
        var client = swing.Master;
        var info = client.ConnectionInfo;
        CreatureCard card;
        lock (info.SummonLock)
        {
            card = info.CreatureCards.GetValueOrDefault(swing.CardItemId);
        }

        var monsterHandle = info.GetMonsterHandle(swing.TargetInstanceId);
        if (card is null || !OwnsSummon(client, handle) || monsterHandle == 0 || IsDeadSummon(info, handle)
            || !_world.IsAlive(swing.TargetInstanceId)
            || !_world.TryGetInstance(swing.TargetInstanceId, out var monster)
            || !_catalog.TryGetSummon(card.SummonCode, out var resource))
        {
            StopSwing(handle, client);
            return;
        }

        // An attack asked while this turn ran starts from a pace already past.
        if (card.NextSwingAt > now)
        {
            swing.NextSwingAt = card.NextSwingAt;
            return;
        }

        var tick = ServerClock.Now;
        // processAttack: a creature a state holds gives no swing; its attack goes on afterwards.
        if ((BlockedActions(info, handle) & Combat.ActionBlock.Attack) != 0)
        {
            swing.NextSwingAt = now.AddMilliseconds(200);
            return;
        }

        // processAttack: a creature still walking neither strikes nor reports TOO_FAR; it is judged where it stops.
        if (SummonIsMoving(handle, tick))
        {
            swing.NextSwingAt = now.AddMilliseconds(200);
            return;
        }

        var (sx, sy) = SummonPosition(handle, tick);
        var (mx, my) = _world.GetPosition(swing.TargetInstanceId);
        if (!CreatureRules.SummonInReach(resource, sx, sy, mx, my, monster.Size, monster.Scale,
                _world.IsMoving(swing.TargetInstanceId)))
        {
            // StructSummon::onCantAttack: TS_SC_CANT_ATTACK (102) TOO_FAR to the master, once a second. The 7.3
            // client walks its summon only on that answer — SCreatureStateMachine::OnNetInput turns a TOO_FAR with
            // a target into a fresh attack input, which paths the creature to the target and sends its moves.
            // Without it the summon stood still, or kept following its master, and never struck.
            if (swing.LastCantAttackTick == 0
                || unchecked((int)(tick - swing.LastCantAttackTick)) > (int)CantAttackIntervalTicks)
            {
                swing.LastCantAttackTick = tick == 0 ? 1u : tick;
                if (_logger.IsEnabled(Serilog.Events.LogEventLevel.Debug))
                    _logger.Debug("{clientTag} summon {summon} too far from monster {target}: {distance} units",
                        client.ClientTag, handle, monsterHandle, (int)CombatRange.Distance(sx, sy, mx, my));
                client.Connection.Send(GameStateResultPackets.CantAttack(handle, monsterHandle, ResultCode.TooFar));
            }

            swing.NextSwingAt = now.AddMilliseconds(200);
            return;
        }

        // The summon's own stats, its buffs included (SummonBuffStats), once it is in the world.
        var presence = Array.Find(info.Summons, s => s.Handle == handle);
        var stats = presence?.Stats ?? StatsOf(info, card, resource);
        var defender = _combat.GetMonsterStats(swing.TargetInstanceId) ?? new StatBlock();
        Combat.CombatActor self = new(client, handle), victim = new(client, MonsterId: swing.TargetInstanceId);
        // ProvideAttackerInfo: the hunting expertise against the monster's creature type, before the defence.
        var hit = CombatFormulas.Resolve(Combatant.From(stats, card.Level), Combatant.From(defender, monster.Level),
            stats.AttackPointRight * ExpertiseOf(info, card).DamageAgainst(monster.CreatureGroup), DamageKind.Physical, 0,
            0, _random, modifiers: _combat.ModifiersOf(self, victim, HitNature.Swing));
        // The states of both sides count for a creature's swing as they do for its master's.
        int[] elemental = null;
        hit = hit with { Damage = hit.Damage + _combat.AdditionalDamageOf(self, victim, hit, HitNature.Swing, 0, false, ref elemental) };
        var intervalMs = CombatService.IntervalMs(CombatFormulas.AttackIntervalTicks(stats.AttackSpeed));
        // StructMonster::onDamage: the hate goes to the summon that hit, the kill and the reward to its master.
        var targetHp = _combat.ApplyDamage(client, swing.TargetInstanceId, monsterHandle, hit.Damage, 0);
        _combat.NotifyHit(self, victim, hit);
        _ethereal?.Hit(client, true, hit.Damage, summon: card);
        if (targetHp > 0)
        {
            _world.AddSummonHate(swing.TargetInstanceId, client, handle, hit.Damage);
        }

        var vitals = Vitals(card, stats);
        var summonHp = presence?.Hp ?? vitals.Hp;
        var summonMp = presence?.Mp ?? vitals.Mp;
        var monsterMp = _world.GetMp(swing.TargetInstanceId);

        AttackHit[] hits = [new(hit.Damage, (byte)hit.Flags, targetHp, monsterMp, elemental)];
        client.Connection.Send(GameAttackPackets.BuildAttackEvent(handle, monsterHandle, intervalMs, intervalMs,
            GameAttackPackets.ActionAttack, 0, hits, summonHp, summonMp));
        ObserverFrames.SendMonsterFrame(_players, client, swing.TargetInstanceId, (_, observerHandle) =>
            GameAttackPackets.BuildAttackEvent(handle, observerHandle, intervalMs, intervalMs,
                GameAttackPackets.ActionAttack, 0, hits, summonHp, summonMp));

        swing.NextSwingAt = card.NextSwingAt = now.AddMilliseconds(intervalMs);
        if (targetHp <= 0) StopSwing(handle, client);
    }
}
