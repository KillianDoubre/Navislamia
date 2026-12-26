using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services.Creatures;

/// <summary>The HP and MP of a summon, its death and the way back.</summary>
public sealed partial class CreatureService
{
    // ---- a summon in a fight ---------------------------------------------------------------------------------

    /// <summary><c>GameRule::GetDeadSummonHoldTime</c>: a dead summon stays 60 s in the world, then is sent back.</summary>
    public const uint DeadHoldTicks = 6000;

    public bool TryGetSummonTarget(GameClient master, uint summonHandle, out SummonTarget target)
    {
        target = default;
        var info = master.ConnectionInfo;
        var presence = Array.Find(info.Summons, s => s.Handle == summonHandle);
        if (presence is null)
        {
            return false;
        }

        CreatureCard card;
        lock (info.SummonLock)
        {
            card = info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == summonHandle);
        }

        if (card is null || !_catalog.TryGetSummon(card.SummonCode, out var resource))
        {
            return false;
        }

        var (x, y) = SummonPosition(summonHandle, ServerClock.Now);
        target = new SummonTarget(summonHandle, x, y, presence.Layer, presence.Hp, presence.Mp, card.Level, presence.Stats,
            resource.Size, resource.Scale, ExpertiseOf(info, card));
        return true;
    }

    /// <summary>
    /// <c>StructSummon::onDamage</c>: the summon loses HP, its master's creature window and whoever sees it get the
    /// vitals (509), and at 0 HP it dies (<see cref="OnSummonDeath"/>). Returns the HP left.
    /// </summary>
    public int DamageSummon(GameClient master, uint summonHandle, int damage, bool byMonster = true)
    {
        var info = master.ConnectionInfo;
        var presence = Array.Find(info.Summons, s => s.Handle == summonHandle);
        if (presence is null)
        {
            return 0;
        }

        int hp, mp, maxHp, maxMp;
        bool died;
        lock (info.SummonLock)
        {
            var change = presence.Vitals.Change((old, left) => (Math.Max(0, old - Math.Max(0, damage)), left));
            if (!change.WasAlive)
            {
                return 0;
            }

            var card = info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == summonHandle);
            if (card is not null) _ethereal?.Hit(master, false, damage, summon: card);

            (hp, mp, died) = (change.Hp, change.Mp, change.Died);
            maxHp = (int)presence.Stats.MaxHp;
            maxMp = (int)presence.Stats.MaxMp;
        }

        var frame = GameStatPackets.BuildHpMp(summonHandle, -Math.Max(0, damage), hp, maxHp, 0, mp, maxMp);
        if (died) _castInterrupts?.ForgetSummon(master, summonHandle);
        else if (damage > 0) _castInterrupts?.SummonDamaged(master, summonHandle, damage);
        master.Connection.Send(frame);
        _players?.SendToObservers(master, frame);
        if (!died && damage > 0) _castInterrupts?.Struck(new Combat.CombatActor(master, summonHandle));

        // StructSummon::onDamage: a hit on the mount throws its rider off 30 times in 100.
        if (!died && damage > 0 && info.RideHandle == summonHandle && _random.Next(100) <= UnmountProbabilityOnDamage)
        {
            Unmount(master, UnmountFall);
        }

        if (died)
        {
            OnSummonDeath(master, summonHandle, byMonster);
        }

        return hp;
    }

    /// <summary>
    /// <c>StructSummon::onDead</c>: the summon stops fighting, the monsters forget it, a death by a monster above
    /// level 5 costs <c>GetDeadEXPPenalty</c> (a level can be lost, no JP is given back), and it is sent back after
    /// <see cref="DeadHoldTicks"/>. It stays dead — 0 HP on its card — until revived.
    /// </summary>
    private void OnSummonDeath(GameClient master, uint summonHandle, bool byMonster)
    {
        var info = master.ConnectionInfo;
        CreatureCard card;
        lock (info.SummonLock)
        {
            card = info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == summonHandle);
            if (card is not null)
            {
                card.Hp = 0;
                card.HpKnown = true;
            }
        }

        var now = ServerClock.Now;
        var (x, y) = SummonPosition(summonHandle, now);
        lock (_lock)
        {
            _swings.Remove(summonHandle);
            _deadSince[summonHandle] = (master, now);
            if (_moves.TryGetValue(summonHandle, out var move))
            {
                move.X = move.DestX = x;
                move.Y = move.DestY = y;
                move.StartTick = now;
            }
        }

        _world.ForgetSummon(master, summonHandle);
        if (info.RideHandle == summonHandle)
        {
            Unmount(master, UnmountFall);
        }

        if (card is null)
        {
            return;
        }

        _ = WearOnDeathAsync(master, card, byMonster);

        if (byMonster && _catalog.TryGetSummon(card.SummonCode, out var resource))
        {
            var penalty = SummonProgression.DeathPenalty(card.Level, _catalog.NeedExp);
            if (penalty > 0)
            {
                int previous;
                SummonLevelChange change;
                lock (info.SummonLock)
                {
                    penalty = Math.Min(penalty, card.Exp);
                    card.Exp -= penalty;
                    card.LastDecreasedExp = penalty;
                    previous = card.Level;
                    change = SummonProgression.ResolveLevel(card.Exp, Math.Max(1, resource.Form), card.MaxReachedLevel,
                        card.Level, _catalog.NeedExp);
                    card.Level = change.Level;
                }

                master.Connection.Send(GameCharacterPackets.BuildExpUpdate(summonHandle, card.Exp, card.Jp));
                if (change.LevelChanged(previous))
                {
                    OnLevelChanged(master, card, resource, previous);
                    return;
                }
            }
        }

        _ = SaveProgressAsync(info, new[] { card });
    }

    /// <summary>
    /// <c>StructSummon::onDead</c>, out of a duel, a deathmatch, a siege and a raid: the card loses a point of ethereal
    /// durability and, killed by a monster, the summon's items a tenth of theirs.
    /// </summary>
    private async Task WearOnDeathAsync(GameClient master, CreatureCard card, bool byMonster)
    {
        var info = master.ConnectionInfo;
        if (info.IsCompeting || info.DeathmatchEntry is not null
            || _rooms?.RoomOf(master)?.Key.Kind is Dungeons.DungeonRoomKind.Raid or Dungeons.DungeonRoomKind.Siege)
        {
            return;
        }

        try
        {
            var changed = await _characters.WearOnSummonDeathAsync(info.CharacterName, card.ItemId, card.SummonId, byMonster);
            PublishDurability(master, card, changed);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not wear the card of the dead summon of {clientTag}", master.ClientTag);
        }
    }

    public async Task OnSummonResurrectedAsync(GameClient master, CreatureCard card)
    {
        try
        {
            var restored = await _characters.RestoreCardDurabilityAsync(master.ConnectionInfo.CharacterName, card.ItemId);
            if (restored is not null)
            {
                PublishDurability(master, card, new[] { restored });
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not restore the card of the summon of {clientTag}", master.ClientTag);
        }
    }

    private void PublishDurability(GameClient master, CreatureCard card, IReadOnlyList<ItemEntity> changed)
    {
        if (changed is not { Count: > 0 })
        {
            return;
        }

        if (changed.FirstOrDefault(item => item.Id == card.ItemId) is { } row)
        {
            card.Flag = row.Flag;
            card.WornOut = EtherealWearRules.Exhausted(row, _itemMatch);
        }

        foreach (var frame in GameCharacterPackets.BuildInventory(changed.ToArray()))
        {
            master.Connection.Send(frame);
        }

        if (changed.Any(item => item.Id != card.ItemId && item.EtherealDurability == 0))
        {
            OnEquipmentDurabilityChanged(master, changed);
        }
    }

    /// <summary>
    /// A summon's vitals set from outside the fight (the creature keeper's care, a revival): alive again when its HP
    /// rises above 0, which takes it off the dead hold. Nothing is written: a cure ticks every second, and the save of the
    /// character finds what changed.
    /// </summary>
    public void SetSummonVitals(GameClient master, CreatureCard card, int hp, int mp)
    {
        var info = master.ConnectionInfo;
        var presence = Array.Find(info.Summons, s => s.Handle == card.SummonHandle);
        int maxHp, maxMp;
        lock (info.SummonLock)
        {
            if (presence is not null)
            {
                maxHp = (int)presence.Stats.MaxHp;
                maxMp = (int)presence.Stats.MaxMp;
                (hp, mp) = (Math.Clamp(hp, 0, maxHp), Math.Clamp(mp, 0, maxMp));
                presence.Vitals.Set(hp, mp);
            }
            else
            {
                maxHp = Math.Max(hp, 1);
                maxMp = Math.Max(mp, 0);
            }

            card.Hp = hp;
            card.Mp = mp;
            card.HpKnown = true;
        }

        if (hp > 0)
        {
            lock (_lock)
            {
                _deadSince.Remove(card.SummonHandle);
            }
        }

        SendVitals(master, card.SummonHandle, presence is not null, hp, maxHp, mp, maxMp);
    }

    public void ShowSummonVitals(GameClient master, CreatureCard card)
    {
        var info = master.ConnectionInfo;
        if (Array.Find(info.Summons, s => s.Handle == card.SummonHandle) is not { } presence) return;
        KeepVitals(info, card, presence);
        SendVitals(master, presence.Handle, true, presence.Hp, (int)presence.Stats.MaxHp, presence.Mp, (int)presence.Stats.MaxMp);
    }

    private void SendVitals(GameClient master, uint handle, bool seen, int hp, int maxHp, int mp, int maxMp)
    {
        if (handle == 0) return;
        var frame = GameStatPackets.BuildHpMp(handle, 0, hp, maxHp, 0, mp, maxMp);
        master.Connection.Send(frame);
        if (seen) _players?.SendToObservers(master, frame);
    }

    /// <summary>A dead summon is sent back once its hold is over (<c>SummonAI.cpp</c>, <c>PendUnSummon</c>).</summary>
    public void ProcessDeadSummons(uint now)
    {
        List<(uint Handle, GameClient Master)> due = null;
        lock (_lock)
        {
            foreach (var (handle, (master, since)) in _deadSince)
            {
                if (unchecked((int)(now - since)) >= (int)DeadHoldTicks)
                {
                    (due ??= new List<(uint, GameClient)>()).Add((handle, master));
                }
            }

            if (due is not null)
            {
                foreach (var (handle, _) in due)
                {
                    _deadSince.Remove(handle);
                }
            }
        }

        if (due is null)
        {
            return;
        }

        PeriodicLoop.Each("creatures", due, dead => SendBackDead(dead.Handle, dead.Master));
    }

    private void SendBackDead(uint handle, GameClient master)
    {
        CreatureCard card;
        lock (master.ConnectionInfo.SummonLock)
        {
            card = master.ConnectionInfo.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == handle);
        }

        if (card is not null && IsCardInWorld(master.ConnectionInfo, card.ItemId))
        {
            Unsummon(master, card.Handle);
        }
    }

    /// <summary>
    /// <c>StructCreature::regenHPMP</c> for the summons out in the world: every 3 s, the regeneration of their stats,
    /// nothing for a dead one (516 to the master and to whoever sees it).
    /// </summary>
    public void ProcessRegeneration()
    {
        var clients = _players?.Registry?.Clients;
        if (clients is null)
        {
            return;
        }

        PeriodicLoop.Each("creatures", clients, Regenerate);
    }

    private void Regenerate(GameClient master)
    {
        foreach (var (_, presence) in OutCards(master.ConnectionInfo))
        {
            var stats = presence.Stats;
            var (maxHp, maxMp) = ((int)stats.MaxHp, (int)stats.MaxMp);
            var hpGain = PlayerRegenerationService.Gain(maxHp, stats.HpRegenPoint, stats.HpRegenPercentage, 1);
            var mpGain = PlayerRegenerationService.Gain(maxMp, stats.MpRegenPoint, stats.MpRegenPercentage, 1);
            var change = presence.Vitals.Change((hp, mp) => hp <= 0 ? (hp, mp)
                : (stats.HpRegenStop > 0 ? hp : Math.Min(maxHp, hp + hpGain),
                    stats.MpRegenStop > 0 ? mp : Math.Min(maxMp, mp + mpGain)));
            if (!change.Any) continue;

            var frame = GameStatPackets.BuildRegenHpMp(presence.Handle, change.HpGain, change.MpGain, change.Hp, change.Mp);
            master.Connection.Send(frame);
            _players.SendToObservers(master, frame);
        }
    }
}
