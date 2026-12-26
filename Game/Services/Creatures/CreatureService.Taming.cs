using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services.Creatures;

/// <summary>The taming of a monster, from the mark to the bound card.</summary>
public sealed partial class CreatureService
{
    // ---- taming -----------------------------------------------------------------------------------------------

    public ResultCode CheckTaming(ConnectionInfo info, long instanceId)
    {
        if (!_world.TryGetInstance(instanceId, out var monster) || !_world.IsAlive(instanceId))
        {
            return ResultCode.NotActable;
        }

        var cardCode = CardFor(monster);
        bool hasTamer;
        lock (_lock)
        {
            hasTamer = _tamings.ContainsKey(instanceId);
        }

        var attempt = new TamingAttempt(true, cardCode, hasTamer, _world.GetHp(instanceId), monster.Hp,
            FindEmptyCard(info, cardCode) is not null, info.TamingTargetInstanceId >= 0);
        return TamingRules.ResultCodeOf(TamingRules.Resolve(attempt));
    }

    /// <summary><c>GetTameItemCode</c>: <c>SummonResource[taming_code].card_id</c>, 0 when not tamable.</summary>
    private int CardFor(MonsterInstance monster) =>
        monster.TamingId != 0 && _catalog.TryGetSummon(monster.TamingId, out var summon) ? summon.CardId : 0;

    /// <summary><c>FindEmptySummonCard</c>: the card code, without the summon flag.</summary>
    private static CreatureCard FindEmptyCard(ConnectionInfo info, int code)
    {
        if (code == 0)
        {
            return null;
        }

        lock (info.SummonLock)
        {
            return info.CreatureCards.Values.FirstOrDefault(c => c.Code == code && !c.IsBound && c.Amount > 0);
        }
    }

    public bool StartTaming(GameClient client, long instanceId, int skillLevel)
    {
        var info = client.ConnectionInfo;
        if (CheckTaming(info, instanceId) != ResultCode.Success
            || !_world.TryGetInstance(instanceId, out var monster))
        {
            return false;
        }

        var card = FindEmptyCard(info, CardFor(monster));
        lock (_lock)
        {
            if (card is null || _tamings.ContainsKey(instanceId))
            {
                return false;
            }

            _tamings[instanceId] = new Taming(client, card.ItemId, skillLevel, monster.MonsterId)
            {
                Deadline = unchecked(ServerClock.Now + CreatureRules.TamingIntervalTicks)
            };
        }

        info.TamingTargetInstanceId = instanceId;
        info.TamingCardItemId = card.ItemId;

        // CREATURE_TAMING: a successful SetTamer draws the monster's attention (AddHate 1).
        _world.AddHate(instanceId, client, 1);
        Broadcast(client, instanceId, monster.MonsterId, GameSummonPackets.TamingModeStart);
        return true;
    }

    public void OnMonsterDamaged(GameClient attacker, long instanceId)
    {
        lock (_lock)
        {
            if (_tamings.TryGetValue(instanceId, out var taming) && ReferenceEquals(taming.Tamer, attacker))
            {
                taming.Deadline = unchecked(ServerClock.Now + CreatureRules.TamingIntervalTicks);
            }
        }
    }

    /// <summary>
    /// <c>ProcTame</c>, at the monster's death. The draw is decided now, since a success takes the loot away; the
    /// cards change once the database has them.
    /// </summary>
    public bool OnMonsterKilled(long instanceId)
    {
        Taming taming;
        lock (_lock)
        {
            if (!_tamings.Remove(instanceId, out taming))
            {
                return false;
            }
        }

        var tamer = taming.Tamer;
        var info = tamer.ConnectionInfo;
        ForgetTaming(info, instanceId);

        // A tamer gone or dead fails without a frame (BroadcastTamingMessage with no player sends nothing).
        if (!IsOnline(tamer) || info.CharacterHp <= 0)
        {
            return false;
        }

        var (mx, my) = _world.GetPosition(instanceId);
        var (tx, ty) = info.PositionAt(ServerClock.Now);
        CreatureCard card;
        lock (info.SummonLock)
        {
            card = info.CreatureCards.GetValueOrDefault(taming.CardItemId);
        }

        if (CombatRange.Distance(mx, my, tx, ty) > CreatureRules.TamingRange || card is null || card.Amount <= 0
            || card.IsBound || !_world.TryGetInstance(instanceId, out var monster))
        {
            Broadcast(tamer, instanceId, taming.MonsterId, GameSummonPackets.TamingModeFailed);
            return false;
        }

        var (var0, var1) = TamingVars();
        var success = CreatureRules.TamingSucceeds(monster.TamingPercentage, var0, var1, taming.SkillLevel,
            info.BoundSkillCardEnhance(TamingSkill), _random.Next(1_000_000) + 1);
        _ = CommitTamingAsync(tamer, instanceId, monster, card, success);
        return success;
    }

    private (decimal Var0, decimal Var1) TamingVars()
    {
        if (_skills is not null && _skills.TryGet(TamingSkill, out var fields) && fields.Vars is { Length: >= 2 } vars)
        {
            return (vars[0], vars[1]);
        }

        // Epic 7 SkillResource 4003: var1 0.06, var2 0.03.
        return (0.06m, 0.03m);
    }

    private async Task CommitTamingAsync(GameClient tamer, long instanceId, MonsterInstance monster,
        CreatureCard card, bool success)
    {
        try
        {
            var saved = await ApplyTamingAsync(tamer, card, monster.TamingId, success);
            Broadcast(tamer, instanceId, monster.MonsterId, success && saved is not null
                ? GameSummonPackets.TamingModeSuccess : GameSummonPackets.TamingModeFailed);
            if (saved is null)
            {
                return;
            }

            // UpdateTitleConditionBySummonTame, after the draw; the new card counts for the card conditions too.
            if (monster.TamingId != 0 && _titles is not null)
            {
                var rate = _catalog.TryGetSummon(monster.TamingId, out var tamed) ? tamed.Rate : 0;
                _ = _titles.RecordAsync(tamer, Progression.TitleEvents.SummonTame(monster.TamingId, rate, success));
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Taming of monster {instanceId} by {clientTag} could not be saved", instanceId,
                tamer.ClientTag);
        }
    }

    /// <summary>The draw of <c>ProcTame</c> on the card: the save, the session's cards and the tamer's bag; null = not saved.</summary>
    private async Task<TamingCommit> ApplyTamingAsync(GameClient tamer, CreatureCard card, int summonCode, bool success)
    {
        var info = tamer.ConnectionInfo;
        string name = null;
        int hp = 0, mp = 0;
        if (success && _catalog.TryGetSummon(summonCode, out var resource))
        {
            name = _catalog.RandomName(_random.Next);
            var stats = CreatureRules.SummonStats(resource, 1, new SummonStatContext(info.CharacterLevel,
                CreatureMastery(info)));
            hp = (int)stats.MaxHp;
            mp = (int)stats.MaxMp;
        }

        var commit = await _characters.CommitTamingAsync(info.CharacterName, card.ItemId, success, summonCode, name, hp, mp);
        if (commit is null)
        {
            return null;
        }

        CreatureCard createdCard = null;
        lock (info.SummonLock)
        {
            if (commit.RemainingAmount > 0)
            {
                card.Amount = commit.RemainingAmount;
            }
            else
            {
                info.CreatureCards.Remove(card.ItemId);
            }

            if (commit.NewCard is not null && commit.Summon is not null)
            {
                createdCard = ToCard(new CreatureCardRecord(commit.NewCard, commit.Summon));
                info.CreatureCards[commit.NewCard.Id] = createdCard;
            }
        }

        tamer.Connection.Send(commit.RemainingAmount > 0
            ? GameCharacterPackets.BuildUpdateItemCount(card.Handle, commit.RemainingAmount)
            : GameCharacterPackets.BuildDestroyItem(card.Handle));
        if (commit.MirrorItemId is { } mirror)
        {
            // The broken Mirror of Taming Card, and its "@243" on the item line (ProcTame).
            tamer.Connection.Send(commit.MirrorRemaining > 0
                ? GameCharacterPackets.BuildUpdateItemCount((uint)mirror, commit.MirrorRemaining)
                : GameCharacterPackets.BuildDestroyItem((uint)mirror));
            tamer.Connection.Send(GameChatPackets.BuildChat("@SYSTEM", (byte)ChatType.Item, "@243"));
        }
        if (createdCard is not null)
        {
            // Register the new summon with the client (301) before TS_SC_INVENTORY so the client populates
            // SCreatureInfo immediately (required by the creature farm UI and creature skill tree).
            SendSummonInfo(tamer, createdCard);
        }
        if (commit.NewCard is not null)
        {
            foreach (var frame in GameCharacterPackets.BuildInventory(new[] { commit.NewCard }))
            {
                tamer.Connection.Send(frame);
            }
        }

        return commit;
    }

    public async Task<CardTamingResult> TameFirstCardAsync(GameClient client)
    {
        var info = client.ConnectionInfo;
        try
        {
            // The bag shows the worn items too, but not a card gone to the farm.
            var bag = await _characters.GetCarriedItemsAsync(info.CharacterName);
            var first = bag.Where(i => !CreatureFarmRules.IsFarmed(i.Flag)).OrderBy(i => i.Idx).ThenBy(i => i.Id).FirstOrDefault();
            var creature = first is null || CreatureRules.IsBound(first.Flag)
                ? null : _catalog.FirstSummonForCard((int)first.ItemResourceId);
            CreatureCard card = null;
            if (creature is not null)
            {
                lock (info.SummonLock)
                {
                    card = info.CreatureCards.GetValueOrDefault(first.Id);
                }
            }

            if (card is null)
            {
                return new CardTamingResult(CardTamingStatus.NoEmptyCard);
            }

            var saved = await ApplyTamingAsync(client, card, creature.Id, success: true);
            return new CardTamingResult(saved is null ? CardTamingStatus.NotSaved : CardTamingStatus.Tamed, creature.Name,
                saved?.Summon?.Name);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "The first card of {clientTag} could not be tamed", client.ClientTag);
            return new CardTamingResult(CardTamingStatus.NotSaved);
        }
    }

    /// <summary><c>ClearTamer</c>: the monster forgets its tamer, the card its taming mark, and the region is told.</summary>
    private void ClearTamer(long instanceId, bool broadcast)
    {
        Taming taming;
        lock (_lock)
        {
            if (!_tamings.Remove(instanceId, out taming))
            {
                return;
            }
        }

        ForgetTaming(taming.Tamer.ConnectionInfo, instanceId);
        if (broadcast && IsOnline(taming.Tamer))
        {
            Broadcast(taming.Tamer, instanceId, taming.MonsterId, GameSummonPackets.TamingModeAbandon);
        }
    }

    public void AbandonTaming(GameClient client)
    {
        var instanceId = client.ConnectionInfo.TamingTargetInstanceId;
        if (instanceId >= 0) ClearTamer(instanceId, broadcast: true);
    }

    private static void ForgetTaming(ConnectionInfo info, long instanceId)
    {
        if (info.TamingTargetInstanceId == instanceId)
        {
            info.TamingTargetInstanceId = -1;
            info.TamingCardItemId = 0;
        }
    }

    /// <summary>
    /// <c>BroadcastTamingMessage</c>: 310 to every player who sees the monster (each with its own handle for it),
    /// then the <c>TAMING_*|name|</c> line to the tamer's party, or to the tamer alone from <c>@SYSTEM</c>.
    /// </summary>
    private void Broadcast(GameClient tamer, long instanceId, int monsterId, sbyte mode)
    {
        var tamerHandle = tamer.ConnectionInfo.CharacterHandle;
        var recipients = new HashSet<GameClient> { tamer };
        if (_players?.Registry is { } registry)
        {
            foreach (var client in registry.Clients)
            {
                recipients.Add(client);
            }
        }

        foreach (var client in recipients)
        {
            var handle = client.ConnectionInfo.GetMonsterHandle(instanceId);
            if (handle != 0)
            {
                client.Connection.Send(GameSummonPackets.BuildTamingInfo(mode, tamerHandle, handle));
            }
        }

        var text = mode switch
        {
            GameSummonPackets.TamingModeStart => "TAMING_START",
            GameSummonPackets.TamingModeSuccess => "TAMING_SUCCESS",
            _ => "TAMING_FAILED"
        } + "|" + _catalog.MonsterName(monsterId) + "|";
        if (_parties?.TrySendPartyLine(tamer, text) != true)
        {
            tamer.Connection.Send(GameChatPackets.BuildChat("@SYSTEM", ChatPartySystem, text));
        }
    }

    private bool IsOnline(GameClient client) =>
        client.ConnectionInfo.CharacterHandle != 0
        && (_players?.Registry is null
            || _players.Registry.TryResolve(client.ConnectionInfo.CharacterHandle, out var current)
            && ReferenceEquals(current, client));
}
