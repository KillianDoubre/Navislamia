using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Creatures;

namespace Navislamia.Game.Services;

public partial class SkillCastService
{
    private IReadOnlyList<Combat.ActiveStateRule> ActiveStatesOf(ConnectionInfo info)
    {
        ActiveBuff[] buffs;
        lock (info.BuffLock)
        {
            if (info.ActiveBuffs.Count == 0) return info.GearStates;
            buffs = info.ActiveBuffs.ToArray();
        }

        return RulesOf(buffs, info.GearStates);
    }

    /// <summary>The states as they act, those another one weakens included, then those of the gear.</summary>
    private Combat.ActiveStateRule[] RulesOf(IReadOnlyList<ActiveBuff> buffs, IReadOnlyList<Combat.ActiveStateRule> gear)
    {
        buffs = _stateCatalog.Effective(buffs);
        var rules = new Combat.ActiveStateRule[buffs.Count + gear.Count];
        for (var i = 0; i < gear.Count; i++) rules[buffs.Count + i] = gear[i];
        for (var i = 0; i < buffs.Count; i++)
        {
            rules[i] = new Combat.ActiveStateRule(_stateCatalog.GetRule(buffs[i].StateId), buffs[i].StateLevel);
        }

        return rules;
    }

    public bool IsHelpless(ConnectionInfo info) => Blocked(info) == Combat.ActionBlock.Everything;

    public bool Blocks(ConnectionInfo info, Combat.ActionBlock action) => (Blocked(info) & action) != 0;

    private Combat.ActionBlock Blocked(ConnectionInfo info)
    {
        lock (info.BuffLock) return Combat.Restraint.Of(_stateCatalog, info.ActiveBuffs, ServerClock.Now);
    }

    /// <summary>
    /// <c>StructCreature::procMoveSpeedChangement</c>: the states changed while the player walks. Rooted, it stops where
    /// it is; faster or slower, the rest of its walk goes on at the new speed.
    /// </summary>
    private void ReviewWalk(GameClient client, Stats.StatBlock total)
    {
        var info = client.ConnectionInfo;
        if (!SkillCastRangeRules.IsPlayerMoving(info, ServerClock.Now)) return;
        if (Blocks(info, Combat.ActionBlock.Move))
        {
            if (info.FleeingSince is not null) return;
            Movement.PlayerMoves.Stop(client, _players);
            return;
        }

        if (info.RideHandle != 0 || Riding.ItemRiding.IsRiding(info)) return;
        var speed = Weight.WeightRules.RealMoveSpeed(total.MoveSpeed, info.CarriedWeight, total.MaxWeight);
        if (speed != info.MoveSpeed) Movement.PlayerMoves.ChangeSpeed(client, _players, speed);
    }

    /// <summary>
    /// The fear of <c>StructCreature::onProcess</c>: a frightened player runs, away from what frightened it then in every
    /// direction, one leg after the other. Its own walk requests are refused meanwhile.
    /// </summary>
    private void RunFrightened(GameClient client, uint now)
    {
        var info = client.ConnectionInfo;
        ActiveBuff fear;
        float extraSpeed;
        lock (info.BuffLock)
        {
            if (!Combat.Restraint.TryGetFear(_stateCatalog, info.ActiveBuffs, now, out fear, out extraSpeed))
            {
                info.FleeingSince = null;
                return;
            }
        }

        if (info.CharacterHp <= 0 || info.IsHeld(now)) return;
        var running = info.FleeingSince == fear.StartTick;
        if (running && SkillCastRangeRules.IsPlayerMoving(info, now)) return;
        info.FleeingSince = fear.StartTick;
        var (x, y) = SkillCastRangeRules.PlayerPosition(info, now);
        var (toX, toY) = Combat.Restraint.FlightEnd(x, y, running ? null : PlaceOf(client, fear.SourceHandle, now),
            Random.Shared.NextDouble() * Math.PI * 2);
        if (!_monsterState.CanFlee(x, y, toX, toY)) return;
        var stats = _statService.Compute(info).Total;
        Movement.PlayerMoves.Run(client, _players, toX, toY, MonsterMovement.SpeedByte(
            Weight.WeightRules.RealMoveSpeed(stats.MoveSpeed, info.CarriedWeight, stats.MaxWeight) * 7 + extraSpeed));
    }

    /// <summary>Where the unit of a handle stands, as this player knows it: another player, or a monster it sees.</summary>
    private (float X, float Y)? PlaceOf(GameClient client, uint handle, uint now)
    {
        if (handle == 0 || handle == client.ConnectionInfo.CharacterHandle) return null;
        if (client.ConnectionInfo.TryResolveMonster(handle, out var monster)) return _monsterState.GetPosition(monster);
        return _players?.Registry.TryResolve(handle, out var other) == true
            ? SkillCastRangeRules.PlayerPosition(other.ConnectionInfo, now)
            : null;
    }

    private IReadOnlyList<Combat.ActiveStateRule> ActiveStatesOf(SummonPresence summon)
    {
        ActiveBuff[] buffs;
        lock (summon.BuffLock)
        {
            if (summon.ActiveBuffs.Count == 0) return summon.Entry.GearStates;
            buffs = summon.ActiveBuffs.ToArray();
        }

        return RulesOf(buffs, summon.Entry.GearStates);
    }

    /// <summary>
    /// Item creation (9001, e.g. creature creation skills 45801–45829 / 45901–45929): grants var0 item
    /// (count max(1, var2)) to the master's inventory via <see cref="IItemCostLedger.GrantAsync"/>.
    /// </summary>
    private void FireCreateItem(GameClient client, CastableBuffFields fields)
    {
        var itemCode = (int)SupportVar(fields, 0);
        var count = Math.Max(1L, (long)SupportVar(fields, 2));
        if (itemCode <= 0 || _costs is null) return;
        _ = _costs.GrantAsync(client, itemCode, count);
    }

    /// <summary>
    /// The devil's dice of a creature (30701): the stake leaves the master's purse, then a multiple of it comes back or
    /// nothing does. What would pass the carried maximum is lost, as <c>SKILL_LOTTO</c> does.
    /// </summary>
    private void FireLotto(GameClient client, CastableBuffFields fields, int level)
    {
        var info = client.ConnectionInfo;
        var stake = SkillEffectRules.Stake(fields, level);
        if (!info.TryDebitGold(stake)) return;
        var won = SkillEffectRules.Winnings(fields, level, stake, _random.Next(10_000) + 1);
        if (won > 0 && !info.TryCreditGold(won, GoldRules.MaxCarried))
        {
            info.TryCreditGold(Math.Max(0, GoldRules.MaxCarried - info.CharacterGold), GoldRules.MaxCarried);
        }

        client.Connection.Send(GameCharacterPackets.BuildGoldUpdate(info.CharacterGold, info.CharacterChaos));
        _logger.Information("{clientTag} staked {stake} gold and got {won}", client.ClientTag, stake, won);
    }

    private bool TryResolveDeadSummon(ConnectionInfo info, uint handle, out CreatureCard card)
    {
        lock (info.SummonLock)
        {
            card = info.CreatureCards.Values.FirstOrDefault(c =>
                (handle == 0 || handle == info.CharacterHandle || c.SummonHandle == handle || c.Handle == handle)
                && c.IsDead && !c.WornOut);
            return card is not null;
        }
    }

    private SkillHit? ResurrectSummon(GameClient client, CastableBuffFields fields, int skillLevel, uint handle)
    {
        if (_creatures is null || !TryResolveDeadSummon(client.ConnectionInfo, handle, out var card))
        {
            return null;
        }

        var presence = Array.Find(client.ConnectionInfo.Summons, s => s.Handle == card.SummonHandle);
        var maxHp = presence is not null ? Math.Max(1f, presence.Stats.MaxHp) : Math.Max(100f, card.Level * 50f);
        var maxMp = presence is not null ? Math.Max(0f, presence.Stats.MaxMp) : Math.Max(100f, card.Level * 30f);
        var effect = (Navislamia.Game.DataAccess.Entities.Enums.SkillEffectType)fields.EffectType;
        var (hp, mp) = ResurrectionRules.VitalsBySkill(effect, fields.Vars, skillLevel, maxHp, maxMp, card.Mp);
        var previousMp = card.Mp;
        _creatures.SetSummonVitals(client, card, Math.Max(1, hp), mp);
        _ = _creatures.OnSummonResurrectedAsync(client, card);
        var targetHandle = card.SummonHandle != 0 ? card.SummonHandle : card.Handle;
        return new SkillHit(SkillHitType.Rebirth, targetHandle, Math.Max(1, hp), Math.Max(1, hp),
            IncMp: mp - previousMp, TargetMp: mp);
    }
}
