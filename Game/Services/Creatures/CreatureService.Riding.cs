using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services.Creatures;

/// <summary>The player on the back of a summon.</summary>
public sealed partial class CreatureService
{
    /// <summary>Whether a summon may be ridden: it learned Creature Riding (11001).</summary>
    public static bool IsRidable(CreatureCard card) => card.Skills.ContainsKey(CreatureRidingSkill);

    // ---- mount ---------------------------------------------------------------------------------------------------

    public const sbyte UnmountNormal = 0;
    public const sbyte UnmountFall = 1;
    public const sbyte UnmountUnsummon = 2;

    /// <summary><c>GameRule::DEFAULT_UNMOUNT_PROBABILITY_ON_DAMAGE</c>: the chance in 100 a hit throws the rider off.</summary>
    public const int UnmountProbabilityOnDamage = 30;

    /// <summary><c>GameRule::UNMOUNT_PENALTY</c>: a fall costs 5 % of the rider's max HP.</summary>
    public const float UnmountPenalty = 0.05f;

    /// <summary>
    /// <c>/ride &lt;handle&gt;</c>, <c>StructPlayer::MountSummon</c>: the master, able to act, not sitting, not in a
    /// dungeon, mounts its summon out in the world when it is alive and learned Creature Riding. 320 to everyone who
    /// sees the master on success, to the master alone (success 0) otherwise.
    /// </summary>
    public bool Mount(GameClient client, uint summonHandle)
    {
        var info = client.ConnectionInfo;
        var presence = Array.Find(info.Summons, s => s.Handle == summonHandle);
        CreatureCard card;
        lock (info.SummonLock)
        {
            card = info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == summonHandle);
        }

        var (x, y) = info.PositionAt(ServerClock.Now);
        var mountable = info.RideHandle == 0 && !Riding.ItemRiding.IsRiding(info)
                        && info.CharacterHp > 0 && !info.IsSitting
                        && !SummonFall.IsActive(info, ServerClock.Now)
                        && presence is { Hp: > 0 } && card is not null && IsRidable(card)
                        && Riding.ItemRiding.IsMountablePlace(x, y, _pkFields?.LocationType(info) ?? (short)0);
        if (!mountable)
        {
            client.Connection.Send(GameSummonPackets.BuildMountSummon(info.CharacterHandle, summonHandle, 0, 0, false));
            return false;
        }

        info.RideHandle = summonHandle;
        _castInterrupts?.RevealRider(client);
        _combat.StopAttack(client);
        lock (_lock)
        {
            _swings.Remove(summonHandle);
        }

        var frame = GameSummonPackets.BuildMountSummon(info.CharacterHandle, summonHandle, x, y, true);
        client.Connection.Send(frame);
        _players?.SendToObservers(client, frame);
        // UpdateTitleConditionBySummonMount.
        _ = _titles?.RefreshAsync(client);
        return true;
    }

    /// <summary>
    /// <c>StructPlayer::UnMount</c>: 321 to everyone who sees the master; a fall (<see cref="UnmountFall"/>) costs the
    /// living rider 5 % of their max HP.
    /// </summary>
    public void Unmount(GameClient client, sbyte flag = UnmountNormal)
    {
        var info = client.ConnectionInfo;
        var summonHandle = info.RideHandle;
        if (summonHandle == 0)
        {
            return;
        }

        info.RideHandle = 0;
        var frame = GameSummonPackets.BuildUnmountSummon(info.CharacterHandle, summonHandle, flag);
        client.Connection.Send(frame);
        _players?.SendToObservers(client, frame);
        _ = _titles?.RefreshAsync(client);
        if (flag == UnmountFall && info.CharacterHp > 0)
        {
            _combat.StopAttack(client);
            var now = ServerClock.Now;
            var (x, y) = info.PositionAt(now);
            info.X = info.DestinationX = x;
            info.Y = info.DestinationY = y;
            var stop = GameMovePackets.BuildStopMove(info.CharacterHandle, now, info.Layer);
            client.Connection.Send(stop);
            _players?.SendToObservers(client, stop);
            _castInterrupts?.ApplyState(client, SummonFall.StateId, 1, SummonFall.Duration);
            _combat.DamagePlayer(client, (int)(Math.Max(0, info.CharacterMaxHp) * UnmountPenalty));
        }
    }

    /// <summary>
    /// The speed byte of a rider (<c>StructSummon::GetRidingMoveSpeed</c>: <c>riding_speed / 7 × m_fRideSpeedMod</c>,
    /// the modifier 0.9 plus Creature Riding's <c>var0 + var1 × level</c>, at most 1), null when not riding. The rider
    /// keeps its own speed when that is faster (<c>IsApplyingFasterSpeedInRiding</c>).
    /// </summary>
    public byte? RidingSpeed(ConnectionInfo info)
    {
        var summonHandle = info.RideHandle;
        if (summonHandle == 0)
        {
            return null;
        }

        CreatureCard card;
        lock (info.SummonLock)
        {
            card = info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == summonHandle);
        }

        if (card is null || !_catalog.TryGetSummon(card.SummonCode, out var resource))
        {
            return null;
        }

        var level = card.Skills.GetValueOrDefault(CreatureRidingSkill);
        var (var0, var1) = (0.1m, 0.01m);
        if (_skills is not null && _skills.TryGet(CreatureRidingSkill, out var fields) && fields.Vars is { Length: >= 2 } vars)
        {
            (var0, var1) = (vars[0], vars[1]);
        }

        var modifier = Math.Min(1m, 0.9m + var0 + var1 * level);
        return (byte)Math.Clamp((int)(resource.RidingSpeed / 7m * modifier), 0, byte.MaxValue);
    }

    public void OnSummonReflected(GameClient master, uint handle, int damage) => DamageSummon(master, handle, damage, byMonster: false);

    public void OnPlayerDamaged(GameClient player, int damage, bool died)
    {
        var info = player.ConnectionInfo;
        if (info.RideHandle == 0)
        {
            return;
        }

        // StructPlayer::onDead / onDamage: a dead rider falls, a hit rider falls 30 times in 100.
        if (died || (damage > 0 && _random.Next(100) <= UnmountProbabilityOnDamage))
        {
            Unmount(player, UnmountFall);
        }
    }
}
