using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services.Creatures;

/// <summary>The formation, and a summon entering the world and leaving it.</summary>
public sealed partial class CreatureService
{
    // ---- formation (303) -----------------------------------------------------------------------------------

    public async Task EquipAsync(GameClient client, IReadOnlyList<uint> cardHandles, bool openDialog)
    {
        // A card is formed or on the belt, never both: the two changes take turns.
        var gate = client.ConnectionInfo.BeltGate;
        await gate.WaitAsync();
        try
        {
            await FormAsync(client, cardHandles, openDialog);
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool Knows(ConnectionInfo info, uint cardHandle)
    {
        lock (info.SummonLock) return info.CreatureCards.ContainsKey(cardHandle);
    }

    private async Task FormAsync(GameClient client, IReadOnlyList<uint> cardHandles, bool openDialog)
    {
        var info = client.ConnectionInfo;
        // A card just received is read again behind the change that brought it: the request may come first.
        if (cardHandles.Any(card => card != 0 && !Knows(info, card)))
        {
            await RefreshCardsAsync(client);
        }

        var slotCount = CreatureRules.SlotCount(info.LearnedSkills.GetValueOrDefault(CreatureRules.CreatureControlSkill));
        long[] current;
        lock (info.SummonLock)
        {
            current = info.SummonSlots.Length == CreatureRules.MaxSlots
                ? (long[])info.SummonSlots.Clone()
                : new long[CreatureRules.MaxSlots];
        }

        var resolved = CreatureRules.ResolveFormation(current, cardHandles, slotCount,
            card => CanBind(info, card), card => IsCardInWorld(info, card));
        if (resolved is null)
        {
            // A summon in the world cannot leave the formation (EquipSummon throws): the stored one goes back.
            _logger.Information("{clientTag} formation refused: a summon out in the world would leave it", client.ClientTag);
            client.Connection.Send(GameCharacterPackets.BuildEquipSummon(current, openDialog));
            return;
        }

        // A bound card with no summon yet gets one (AllocNewSummon), and its 301 the first time it is formed.
        foreach (var cardId in resolved.Where(id => id != 0))
        {
            CreatureCard card;
            lock (info.SummonLock)
            {
                card = info.CreatureCards.GetValueOrDefault(cardId);
            }

            if (card is null)
            {
                continue;
            }

            var created = false;
            if (!card.HasSummon)
            {
                if (!await CreateSummonAsync(info, card))
                {
                    Array.Clear(resolved, Array.IndexOf(resolved, cardId), 1);
                    continue;
                }

                created = true;
            }

            var sentInfo = false;
            if (!card.InfoSent)
            {
                SendSummonInfo(client, card);
                sentInfo = true;
            }

            // Send TS_SC_INVENTORY AFTER TS_SC_ADD_SUMMON_INFO (301) so SCreatureSlotMgr::SetCreatureEvolutionLevel
            // finds the creature slot and populates m_nCreatureLevel for its skill tree.
            if (created)
            {
                await SendCardSummonCodeAsync(client, card.ItemId, card.SummonCode, card);
            }
            else if (sentInfo)
            {
                await SendCardInventoryAsync(client, card);
            }
        }

        // An unformed main summon is no longer the main one.
        var main = info.MainSummonCardId;
        if (main != 0 && Array.IndexOf(resolved, main) < 0)
        {
            info.MainSummonCardId = 0;
        }

        CreatureCard[] unformed;
        lock (info.SummonLock)
        {
            info.SummonSlots = resolved;
            unformed = current.Except(resolved).Select(id => info.CreatureCards.GetValueOrDefault(id)).Where(card => card is not null).ToArray();
        }

        // One left in its card learned with its master.
        foreach (var card in unformed) await SaveCardAsync(info, card);
        await _characters.SaveCreatureFormationAsync(info.CharacterName, resolved, MainSummonId(info));
        client.Connection.Send(GameCharacterPackets.BuildEquipSummon(resolved, openDialog));
        // The client keeps no reason: say in the log which card was left out and why.
        foreach (var (card, reason) in CreatureRules.FormationRefusals(cardHandles, resolved, slotCount, id => CanBind(info, id)))
        {
            _logger.Information("{clientTag} formation: card {card} left out, {reason}", client.ClientTag, card, reason);
        }

        _logger.Debug("{clientTag} formation {formation} sent back (Creature Control {slots} slot(s))", client.ClientTag,
            string.Join(",", resolved), slotCount);

        // UpdateTitleConditionBySummonEquip: the formation conditions follow the new formation.
        _ = _titles?.RefreshAsync(client);
    }

    private bool CanBind(ConnectionInfo info, long cardId)
    {
        lock (info.SummonLock)
        {
            // A card at the farm is out of the bag (FarmSummon's PopItem): it cannot be formed.
            return info.CreatureCards.TryGetValue(cardId, out var card) && card.IsBound && card.Amount > 0
                   && !card.WornOut
                   && !CreatureFarmRules.IsFarmed(card.Flag) && Array.IndexOf(info.BeltItemIds, cardId) < 0;
        }
    }

    private static bool IsCardInWorld(ConnectionInfo info, long cardId) => HeldItemRules.IsCardInWorld(info, cardId);

    private async Task<bool> CreateSummonAsync(ConnectionInfo info, CreatureCard card)
    {
        // A bound card names its creature only through its summon row; a card bound outside taming has none,
        // and its summon code is the card's first summon resource.
        var resource = _catalog.FirstSummonForCard(card.Code);
        if (resource is null)
        {
            return false;
        }

        var stats = CreatureRules.SummonStats(resource, 1, new SummonStatContext(info.CharacterLevel,
            CreatureMastery(info), _catalog.Enhance(card.Enhance).StatAmplify));
        var summon = await _characters.CreateSummonAsync(info.CharacterName, card.ItemId, resource.Id,
            _catalog.RandomName(_random.Next), (int)stats.MaxHp, (int)stats.MaxMp);
        if (summon is null)
        {
            return false;
        }

        card.SummonId = summon.Id;
        card.SummonCode = summon.SummonResourceId;
        card.SummonName = summon.Name;
        card.Level = Math.Max(1, summon.Lv);
        card.Hp = summon.Hp;
        card.Mp = summon.Mp;
        card.HpKnown = true;
        card.MaxReachedLevel = Math.Max(1, summon.MaxLevel);
        return true;
    }

    private static long? MainSummonId(ConnectionInfo info)
    {
        lock (info.SummonLock)
        {
            return info.CreatureCards.GetValueOrDefault(info.MainSummonCardId)?.SummonId is { } id and > 0 ? id : null;
        }
    }

    // ---- summon (4001) and unsummon (4002) ------------------------------------------------------------------

    public ResultCode CheckSummon(ConnectionInfo info, uint cardHandle, bool summon)
    {
        CreatureCard card;
        lock (info.SummonLock)
        {
            card = info.CreatureCards.GetValueOrDefault(cardHandle);
        }

        if (card is null || !card.IsBound || !card.HasSummon)
        {
            return ResultCode.NotExist;
        }

        var inWorld = IsCardInWorld(info, card.ItemId);
        if (summon)
        {
            if (card.WornOut)
            {
                return ResultCode.NotActable;
            }

            // PrepareSummon: one of the formation's cards, its summon not already in the world, and no second summon
            // out (StructSkill's EF_SUMMON check: GetSubSummon() refuses the cast).
            return Array.IndexOf(info.SummonSlots, card.ItemId) < 0 || inWorld
                   || info.SubSummonCardId != 0 && IsCardInWorld(info, info.SubSummonCardId)
                ? ResultCode.NotActable
                : ResultCode.Success;
        }

        return inWorld ? ResultCode.Success : ResultCode.NotActable;
    }

    public bool Summon(GameClient client, uint cardHandle)
    {
        var info = client.ConnectionInfo;
        if (CheckSummon(info, cardHandle, true) != ResultCode.Success)
        {
            return false;
        }

        CreatureCard card;
        lock (info.SummonLock)
        {
            card = info.CreatureCards.GetValueOrDefault(cardHandle);
        }

        // StructPlayer::Summon: with a main summon out, the new one is the second summon, which stays only
        // m_nDoubleSummonTime. NGemity sent the main one back instead.
        var mainOut = info.MainSummonCardId != 0 && info.MainSummonCardId != card.ItemId
                      && IsCardInWorld(info, info.MainSummonCardId);
        if (!EnterWorld(client, card, SummonWorldService.SummonNoiseRange))
        {
            return false;
        }

        if (mainOut)
        {
            BeginSubSummon(client, card.ItemId);
        }
        else
        {
            info.MainSummonCardId = card.ItemId;
        }

        _ = SaveFormationAsync(info);
        return true;
    }

    /// <summary>
    /// The second summon is out: <c>SetMainAndSubSummon</c> decides which of the two is the main one, then the second
    /// one gets its 306 and its deadline (<c>StructPlayer::Summon</c>).
    /// </summary>
    private void BeginSubSummon(GameClient client, long newCardId)
    {
        var info = client.ConnectionInfo;
        var (main, sub) = DoubleSummonRules.Order(info.SummonSlots, info.MainSummonCardId, newCardId,
            info.LearnedSkills.GetValueOrDefault(CreatureRules.CreatureControlSkill));
        info.MainSummonCardId = main;
        info.SubSummonCardId = sub;

        var infinite = InfiniteSummonGrace(info, out var grace);
        info.InfiniteSummonTime = infinite;
        info.InfiniteSummonGrace = grace;
        var duration = DoubleSummonRules.NoticeDuration(infinite, DoubleSummonTime(info));
        info.NextUnsummonTick = unchecked(ServerClock.Now + duration);
        SendUnsummonNotice(client, sub, duration);
    }

    /// <summary><c>m_nDoubleSummonTime</c> from the master's Technical Creature Control and creature parameter states.</summary>
    private uint DoubleSummonTime(ConnectionInfo info)
    {
        var level = Belt.BeltRules.EffectiveSkillLevel(info, DoubleSummonRules.TechnicalCreatureControlSkill);
        var var0 = _passives?.FirstVar(DoubleSummonRules.TechnicalCreatureControlSkill) ?? 0m;
        return DoubleSummonRules.DoubleSummonTime(level, var0,
            StatesWithEffect(info, DoubleSummonRules.CreatureParameterAmpEffect, 4));
    }

    /// <summary>
    /// Whether an <c>EF_INFINITE_SUMMON_TIME</c> state holds the second summon, and the <c>value_0</c> seconds its end
    /// leaves it (<c>onAfterRemoveState</c>), in ticks.
    /// </summary>
    private bool InfiniteSummonGrace(ConnectionInfo info, out uint graceTicks)
    {
        var states = StatesWithEffect(info, DoubleSummonRules.InfiniteSummonTimeEffect, 0);
        graceTicks = states.Count == 0 ? 0 : (uint)Math.Clamp(states[0].Value * 100m, 0m, int.MaxValue);
        return states.Count > 0;
    }

    private List<(int Level, decimal Value)> StatesWithEffect(ConnectionInfo info, int effectType, int valueIndex)
    {
        var found = new List<(int, decimal)>();
        if (_states is null)
        {
            return found;
        }

        lock (info.BuffLock)
        {
            foreach (var buff in info.ActiveBuffs)
            {
                var rule = _states.GetRule(buff.StateId);
                if (rule.EffectType == effectType)
                {
                    found.Add((buff.StateLevel,
                        rule.Values is { } values && values.Length > valueIndex ? values[valueIndex] : 0m));
                }
            }
        }

        return found;
    }

    private void SendUnsummonNotice(GameClient client, long cardId, uint duration)
    {
        CreatureCard card;
        lock (client.ConnectionInfo.SummonLock)
        {
            card = client.ConnectionInfo.CreatureCards.GetValueOrDefault(cardId);
        }

        if (card is not null && card.SummonHandle != 0)
        {
            client.Connection.Send(GameSummonPackets.BuildUnsummonNotice(card.SummonHandle, duration));
        }
    }

    /// <summary>
    /// <c>StructPlayer::OnUpdate</c> for the second summons: one goes back once its time is up, unless an infinite
    /// summon state holds it. Such a state turning on announces 0 (<c>applyState</c>); turning off, it leaves its
    /// <c>value_0</c> seconds (<c>onAfterRemoveState</c>). The official server reads both on its stat passes; they are
    /// polled here every second.
    /// </summary>
    public void ProcessSubSummons(uint now)
    {
        var clients = _players?.Registry?.Clients;
        if (clients is null)
        {
            return;
        }

        PeriodicLoop.Each("creatures", clients, master => ProcessSubSummon(master, now));
    }

    private void ProcessSubSummon(GameClient master, uint now)
    {
        var info = master.ConnectionInfo;
        var sub = info.SubSummonCardId;
        if (sub == 0)
        {
            return;
        }

        if (!IsCardInWorld(info, sub))
        {
            info.SubSummonCardId = 0;
            return;
        }

        var infinite = InfiniteSummonGrace(info, out var grace);
        if (infinite != info.InfiniteSummonTime)
        {
            info.InfiniteSummonTime = infinite;
            var duration = infinite ? 0 : info.InfiniteSummonGrace;
            if (!infinite)
            {
                info.NextUnsummonTick = unchecked(now + duration);
            }

            SendUnsummonNotice(master, sub, duration);
        }

        if (infinite)
        {
            info.InfiniteSummonGrace = grace;
            return;
        }

        if (DoubleSummonRules.IsDue(now, info.NextUnsummonTick))
        {
            Unsummon(master, (uint)sub);
        }
    }

    public bool Unsummon(GameClient client, uint cardHandle)
    {
        var info = client.ConnectionInfo;
        CreatureCard card;
        lock (info.SummonLock)
        {
            card = info.CreatureCards.GetValueOrDefault(cardHandle);
        }

        if (card is null || !IsCardInWorld(info, card.ItemId))
        {
            return false;
        }

        lock (_lock)
        {
            _moves.Remove(card.SummonHandle);
            _swings.Remove(card.SummonHandle);
            _deadSince.Remove(card.SummonHandle);
        }

        _castInterrupts?.ForgetSummon(client, card.SummonHandle);
        _world.ForgetSummon(client, card.SummonHandle);
        if (info.RideHandle == card.SummonHandle)
        {
            Unmount(client, UnmountUnsummon);
        }

        // The card keeps the vitals its summon leaves with.
        if (Array.Find(info.Summons, s => s.Handle == card.SummonHandle) is { } presence)
        {
            card.Hp = presence.Hp;
            card.Mp = presence.Mp;
        }

        _summons.Leave(info, client.ClientTag, client.Connection, card.SummonHandle, client);
        _ = SaveCardAsync(info, card);
        // StructPlayer::unSummon: the second summon going back ends its time; the main one going back leaves the
        // second one as the main summon, its time no longer counted.
        if (info.SubSummonCardId == card.ItemId)
        {
            info.SubSummonCardId = 0;
            info.NextUnsummonTick = 0;
        }
        else if (info.MainSummonCardId == card.ItemId)
        {
            info.MainSummonCardId = info.SubSummonCardId;
            info.SubSummonCardId = 0;
            info.NextUnsummonTick = 0;
            _ = SaveFormationAsync(info);
        }

        return true;
    }

    private async Task SaveFormationAsync(ConnectionInfo info)
    {
        try
        {
            await _characters.SaveCreatureFormationAsync(info.CharacterName, (long[])info.SummonSlots.Clone(),
                MainSummonId(info));
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not save the creature formation of {name}", info.CharacterName);
        }
    }

    private bool EnterWorld(GameClient client, CreatureCard card, int noiseRange)
    {
        if (!_catalog.TryGetSummon(card.SummonCode, out var resource))
        {
            return false;
        }

        var info = client.ConnectionInfo;
        if (!card.InfoSent)
        {
            SendSummonInfo(client, card);
        }

        var stats = StatsOf(info, card, resource);
        var (hp, mp) = Vitals(card, stats);
        var entry = new SummonWorldEntry
        {
            CardHandle = card.Handle,
            Code = card.SummonCode,
            Name = card.SummonName,
            CreatureGroup = resource.Type,
            Level = card.Level,
            Sp = card.Sp,
            Hp = hp,
            MaxHp = (int)stats.MaxHp,
            Mp = mp,
            MaxMp = (int)stats.MaxMp,
            // The stats the summon buffs are folded into (SummonBuffStats.Refresh) and its swings read.
            BaseStats = stats,
            GearStates = GearStatesOf(info, card),
            Z = info.Z,
            NoiseRange = noiseRange,
            IsFirstEnter = true
        };

        var handle = _summons.Enter(info, client.ClientTag, client.Connection, entry, client, card.SummonHandle,
            sendInfo: false, ready: Register);
        if (handle == 0)
        {
            return false;
        }

        if (card.SkillCooldowns.Count > 0)
            client.Connection.Send(GameCharacterPackets.BuildSkillList(handle, SkillEntriesOf(info, card)));
        if (info.Summons.FirstOrDefault(s => s.Handle == handle) is { } entered) SendSp(client, card, entered.Stats);
        return true;

        void Register(SummonPresence presence)
        {
            card.SummonHandle = presence.Handle;
            lock (_lock)
            {
                // StructPlayer::Summon: a dead summon summoned again is still dead, and is sent back after its hold.
                if (hp <= 0)
                {
                    _deadSince[presence.Handle] = (client, ServerClock.Now);
                }

                _moves[presence.Handle] = new SummonMove
                {
                    X = presence.X,
                    Y = presence.Y,
                    DestX = presence.X,
                    DestY = presence.Y,
                    StartTick = ServerClock.Now,
                    Speed = MonsterMovement.SpeedByte(stats.MoveSpeed)
                };
            }

            presence.PositionProvider = tick => SummonPosition(presence.Handle, tick);
        }
    }

    public void LeaveForWarp(GameClient client)
    {
        var info = client.ConnectionInfo;
        var cards = new List<CreatureCard>();
        foreach (var presence in info.Summons.ToArray())
        {
            _castInterrupts?.ForgetSummon(client, presence.Handle);
            CreatureCard card;
            lock (info.SummonLock)
            {
                card = info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == presence.Handle);
            }

            if (card is null)
            {
                continue;
            }

            lock (_lock)
            {
                _moves.Remove(presence.Handle);
                _swings.Remove(presence.Handle);
            }

            _summons.Leave(info, client.ClientTag, client.Connection, presence.Handle, client, unsummon: false);
            cards.Add(card);
        }

        if (cards.Count > 0)
        {
            lock (_lock)
            {
                _pendingWarpCards[client] = cards;
            }
        }
    }

    public void EnterAfterWarp(GameClient client)
    {
        List<CreatureCard> cards;
        lock (_lock)
        {
            if (!_pendingWarpCards.Remove(client, out cards))
            {
                return;
            }
        }

        foreach (var card in cards)
        {
            EnterWorld(client, card, SummonWorldService.WarpNoiseRange);
        }
    }

    public void FollowWarp(GameClient client)
    {
        LeaveForWarp(client);
        EnterAfterWarp(client);
    }
}
