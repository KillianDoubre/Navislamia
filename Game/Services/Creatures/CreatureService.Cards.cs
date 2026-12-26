using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services.Creatures;

/// <summary>The cards a player holds and the creatures bound to them: read with the bag, kept in the session, saved at the exit.</summary>
public sealed partial class CreatureService
{
    // ---- world entry and exit -------------------------------------------------------------------------------

    public async Task OnWorldEntryAsync(GameClient client)
    {
        var info = client.ConnectionInfo;
        CreatureState state;
        IReadOnlyList<SummonSkillRecord> skills = null;
        IReadOnlyList<ItemEntity> equipment = null;
        try
        {
            state = await _characters.GetCreatureStateAsync(info.CharacterName, _catalog.CardIds);
            if (state is not null)
            {
                skills = await _characters.GetSummonSkillsAsync(info.CharacterName);
                equipment = await _characters.GetSummonEquipmentAsync(info.CharacterName);
            }
        }
        catch (Exception exception)
        {
            // All or none: a creature without its skills or its gear would be played, and saved, as such.
            _logger.Error(exception, "Could not load the creatures of {clientTag}", client.ClientTag);
            state = null;
        }

        if (state is null)
        {
            // The bootstrap keeps its 303, empty.
            client.Connection.Send(GameCharacterPackets.BuildEquipSummon(info.SummonSlots));
            return;
        }

        skills ??= Array.Empty<SummonSkillRecord>();
        equipment ??= Array.Empty<ItemEntity>();

        CreatureCard main = null, sub = null;
        List<long> orphans;
        lock (info.SummonLock)
        {
            info.CreatureCards.Clear();
            foreach (var record in state.Cards)
            {
                var card = ToCard(record);
                info.CreatureCards[card.ItemId] = card;
                Unpark(card);
                if (info.StoredCardCooldowns.Remove(card.ItemId, out var coolTimes))
                {
                    foreach (var coolTime in coolTimes)
                    {
                        card.SkillCooldowns[coolTime.Code] = coolTime.ReadyAt;
                        card.SkillCooldownDurations[coolTime.Code] = coolTime.TotalTicks;
                    }
                }

                foreach (var worn in equipment.Where(item => card.HasSummon && SummonWearRules.IsWornBy(item, card.SummonId)))
                {
                    card.Equipment.Add(SummonWornItem.From(worn, EtherealWearRules.Exhausted(worn, _itemMatch)));
                }
            }

            foreach (var skill in skills)
            {
                var owner = info.CreatureCards.Values.FirstOrDefault(c => c.SummonId == skill.SummonId);
                if (owner is not null)
                {
                    owner.Skills[skill.SkillId] = skill.Level;
                }
            }

            info.SummonSlots = state.Slots;
            if (state.MainSummonId is { } mainId)
            {
                main = info.CreatureCards.Values.FirstOrDefault(c => c.SummonId == mainId);
            }

            if (state.SubSummonId is { } subId)
            {
                sub = info.CreatureCards.Values.FirstOrDefault(c => c.SummonId == subId);
            }

            info.CreatureCardsLoaded = true;
            orphans = equipment.Where(item => item.EquippedBySummonId is { } summonId
                    && !info.CreatureCards.Values.Any(card => card.HasSummon && card.SummonId == summonId))
                .Select(item => item.Id).ToList();
        }

        // DB_Login::readEquipItemList skips an item whose summon is not the character's (GetSummon fails): the
        // equipment of a creature whose card left with someone else comes back to the bag unworn.
        if (orphans.Count > 0)
        {
            try
            {
                await _characters.UnwearItemsAsync(info.CharacterName, orphans);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Could not unwear the items left by a departed summon of {clientTag}",
                    client.ClientTag);
            }
        }

        // SendCharacterInfo: every non-farmed bound creature card in the bag gets its 301 so the client registers its
        // SCreatureInfo (required for the creature farm UI check at SFrame.exe 0x616105 and for unformed cards).
        // StructPlayer.cpp:6431 / SGameSystem.cpp:6030: the client fills SCreatureInfo::m_nCreatureLevel from the
        // card's socket[1..3] when TS_SC_INVENTORY arrives AFTER TS_SC_ADD_SUMMON_INFO (301), so each card's inventory
        // record goes out right after its 301 to unlock its creature skill tree.
        var cardItems = state.Cards.ToDictionary(r => r.Card.Id, r => r.Card);
        var boundCards = BoundBagCards(info);
        foreach (var card in boundCards)
        {
            SendSummonInfo(client, card);
            if (cardItems.TryGetValue(card.ItemId, out var cardItem))
            {
                CreatureRules.SyncCardSockets(cardItem, card.SummonId, card.Level, card.PreviousLevels);
                foreach (var frame in GameCharacterPackets.BuildInventory(new[] { cardItem }))
                {
                    client.Connection.Send(frame);
                }
            }
        }

        client.Connection.Send(GameCharacterPackets.BuildEquipSummon(info.SummonSlots));

        // The inventory went out with the summons' items unworn: each one now goes on its summon, whose handle the
        // client has just learnt (SendItemWearInfoMessage of DB_Login's summon branch).
        foreach (var card in boundCards)
        {
            foreach (var worn in equipment.Where(item => SummonWearRules.IsWornBy(item, card.SummonId)))
            {
                SendSummonItemWear(client, card, worn);
            }
        }

        // The main summon comes back with its master (StructPlayer::onLogin, AddNoise 50), and so does the second one,
        // with a 306 carrying what is left of its time (DB_Login, SendCharacterInfo).
        if (main is not null && main.HasSummon && Array.IndexOf(info.SummonSlots, main.ItemId) >= 0
            && EnterWorld(client, main, SummonWorldService.LoginNoiseRange))
        {
            info.MainSummonCardId = main.ItemId;
            if (sub is not null && sub != main && sub.HasSummon && Array.IndexOf(info.SummonSlots, sub.ItemId) >= 0
                && EnterWorld(client, sub, SummonWorldService.LoginNoiseRange))
            {
                var now = ServerClock.Now;
                info.SubSummonCardId = sub.ItemId;
                info.NextUnsummonTick = unchecked(now + (uint)state.RemainSummonTime);
                info.InfiniteSummonTime = InfiniteSummonGrace(info, out var grace);
                info.InfiniteSummonGrace = grace;
                SendUnsummonNotice(client, sub.ItemId, DoubleSummonRules.LoginNotice(state.RemainSummonTime));
            }
        }

        if (info.CreatureCardRefresh.IsDue)
        {
            _ = RefreshCardsAsync(client);
        }
    }

    // ---- cards entering and leaving the bag (301 / 302) ---------------------------------------------------------

    private void OnBagRead(GameClient client, IReadOnlyList<BagItem> bag)
    {
        if (!client.ConnectionInfo.CreatureCardsLoaded)
        {
            // The bag changes while the entry reads it: the entry ends with one more read.
            client.ConnectionInfo.CreatureCardRefresh.Ask();
        }
        else if (client.ConnectionInfo.CreatureCardRefresh.IsDue)
        {
            // The read under way may have begun before this change: what the session holds says nothing yet.
            _ = RefreshCardsAsync(client);
        }
        else
        {
            switch (Compare(client.ConnectionInfo, bag, out var cards))
            {
                case CardChange.Summon:
                    _ = RefreshCardsAsync(client);
                    break;
                case CardChange.Blank:
                    ApplyCardChanges(client, cards, Array.Empty<SummonSkillRecord>());
                    break;
            }
        }
    }

    private enum CardChange { None, Blank, Summon }

    /// <summary>
    /// The creature cards of the bag against the session's. Most changes touch no card, and reading them is five queries: that
    /// is for a card that left or came with its summon. Blank cards, a count or a wear are applied from
    /// <paramref name="cards"/> at once.
    /// </summary>
    private CardChange Compare(ConnectionInfo info, IReadOnlyList<BagItem> bag, out List<CreatureCardRecord> cards)
    {
        cards = new List<CreatureCardRecord>();
        var change = CardChange.None;
        lock (info.SummonLock)
        {
            var known = 0;
            foreach (var item in bag)
            {
                if (item.Amount <= 0 || !_cardIds.Contains(item.ItemResourceId))
                {
                    continue;
                }

                if (info.CreatureCards.TryGetValue(item.Id, out var card))
                {
                    known++;
                    if (card.Amount != item.Amount || card.WornOut != EtherealWearRules.Exhausted(item, _itemMatch))
                    {
                        change = CardChange.Blank;
                    }
                }
                else if (CreatureRules.IsBound(item.Flag))
                {
                    return CardChange.Summon;
                }
                else
                {
                    change = CardChange.Blank;
                }

                cards.Add(new CreatureCardRecord(new ItemEntity
                {
                    Id = item.Id, ItemResourceId = item.ItemResourceId, Amount = item.Amount, Flag = item.Flag,
                    Enhance = item.Enhance, EtherealDurability = item.EtherealDurability
                }, null));
            }

            return known == info.CreatureCards.Count ? change : CardChange.Summon;
        }
    }

    /// <summary>
    /// <c>StructPlayer::onAdd</c>/<c>onRemove</c> for the creature cards, after each announced inventory change: one read of
    /// the bag at a time per session. The task ends once a read begun after this call has been applied.
    /// </summary>
    public async Task RefreshCardsAsync(GameClient client)
    {
        try
        {
            await client.ConnectionInfo.CreatureCardRefresh.RunAsync(() => ReadCardsAsync(client));
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not re-read the creature cards of {clientTag}", client.ClientTag);
        }
    }

    private async Task ReadCardsAsync(GameClient client)
    {
        var info = client.ConnectionInfo;
        var name = info.CharacterName;
        if (string.IsNullOrEmpty(name) || !info.CreatureCardsLoaded)
        {
            return;
        }

        var state = await _characters.GetCreatureStateAsync(name, _catalog.CardIds);
        if (state is null || info.CharacterName != name)
        {
            return;
        }

        bool newSummon;
        lock (info.SummonLock)
        {
            newSummon = state.Cards.Any(r => r.Summon is not null && !info.CreatureCards.ContainsKey(r.Card.Id));
        }

        var skills = newSummon
            ? await _characters.GetSummonSkillsAsync(name) ?? Array.Empty<SummonSkillRecord>()
            : Array.Empty<SummonSkillRecord>();
        if (info.CharacterName == name)
        {
            ApplyCardChanges(client, state.Cards, skills);
        }
    }

    /// <summary>
    /// The bag's creature cards against the session's. A card gone with its summon (a trade, a booth, the storage, an
    /// auction, a drop, its destruction) takes it off the creature window with <c>TS_SC_REMOVE_SUMMON_INFO</c> (302,
    /// <c>RemoveSummon</c>); a card come in with its summon brings it with 301, its stats and skills (<c>AddSummon</c>,
    /// <c>SendSkillMessage</c>). A stack of blank cards only changes its amount.
    /// </summary>
    public void ApplyCardChanges(GameClient client, IReadOnlyList<CreatureCardRecord> held,
        IReadOnlyList<SummonSkillRecord> skills)
    {
        var info = client.ConnectionInfo;
        var byId = new Dictionary<long, CreatureCardRecord>();
        foreach (var record in held.Where(r => r.Card.Amount > 0))
        {
            byId[record.Card.Id] = record;
        }

        List<CreatureCard> gone;
        lock (info.SummonLock)
        {
            gone = info.CreatureCards.Values.Where(card => !byId.ContainsKey(card.ItemId)).ToList();
        }

        // IsErasable keeps a card whose summon is out, or a formed card, in the bag. One that left anyway (nothing
        // here refuses it yet) has its summon sent back and its slot emptied before it goes.
        foreach (var card in gone.Where(card => IsCardInWorld(info, card.ItemId)))
        {
            Unsummon(client, card.Handle);
        }

        var added = new List<CreatureCard>();
        var unformed = false;
        lock (info.SummonLock)
        {
            foreach (var card in gone)
            {
                info.CreatureCards.Remove(card.ItemId);
                Park(card);
                var slot = Array.IndexOf(info.SummonSlots, card.ItemId);
                if (slot >= 0)
                {
                    var slots = (long[])info.SummonSlots.Clone();
                    slots[slot] = 0;
                    info.SummonSlots = slots;
                    unformed = true;
                }
            }

            if (gone.Any(card => card.ItemId == info.MainSummonCardId))
            {
                info.MainSummonCardId = 0;
            }

            foreach (var record in byId.Values)
            {
                if (info.CreatureCards.TryGetValue(record.Card.Id, out var known))
                {
                    known.Amount = record.Card.Amount;
                    known.WornOut = EtherealWearRules.Exhausted(record.Card, _itemMatch);
                    continue;
                }

                var card = ToCard(record);
                foreach (var skill in skills.Where(s => card.HasSummon && s.SummonId == card.SummonId))
                {
                    card.Skills[skill.SkillId] = skill.Level;
                }

                Unpark(card);
                info.CreatureCards[card.ItemId] = card;
                added.Add(card);
            }
        }

        foreach (var card in gone.Where(card => card.HasSummon))
        {
            client.Connection.Send(GameSummonPackets.BuildRemoveSummonInfo(card.Handle));
            HandCooldownsOver(client, card.ItemId);
        }

        if (unformed)
        {
            client.Connection.Send(GameCharacterPackets.BuildEquipSummon(info.SummonSlots));
            _ = SaveFormationAsync(info);
        }

        foreach (var card in added.Where(card => card.HasSummon))
        {
            SendSummonInfo(client, card);
            if (byId.TryGetValue(card.ItemId, out var record))
            {
                CreatureRules.SyncCardSockets(record.Card, card.SummonId, card.Level, card.PreviousLevels);
                foreach (var frame in GameCharacterPackets.BuildInventory(new[] { record.Card }))
                {
                    client.Connection.Send(frame);
                }
            }
        }
    }

    /// <summary>
    /// The cool times belong to the creature (<c>StructSummon</c>), not to its master: they wait here for the next bag that
    /// holds the card, whether it was traded, sold, stored or dropped.
    /// </summary>
    private void Park(CreatureCard card)
    {
        var now = ServerClock.Now;
        var running = card.SkillCooldowns.Where(pair => unchecked((int)(pair.Value - now)) > 0)
            .Select(pair => new Buffs.SavedCoolTime(pair.Key, pair.Value, card.SkillCooldownDurations.GetValueOrDefault(pair.Key))).ToArray();
        if (running.Length > 0) _parkedCooldowns[card.ItemId] = running;
        foreach (var (id, parked) in _parkedCooldowns)
        {
            if (parked.All(coolTime => unchecked((int)(coolTime.ReadyAt - now)) <= 0)) _parkedCooldowns.TryRemove(id, out _);
        }
    }

    private bool Unpark(CreatureCard card)
    {
        if (!_parkedCooldowns.TryRemove(card.ItemId, out var parked)) return false;
        foreach (var coolTime in parked)
        {
            card.SkillCooldowns[coolTime.Code] = coolTime.ReadyAt;
            card.SkillCooldownDurations[coolTime.Code] = coolTime.TotalTicks;
        }

        return true;
    }

    /// <summary>A trade is read by its two players in any order: the new master may have the card already.</summary>
    private void HandCooldownsOver(GameClient from, long cardItemId)
    {
        if (!_parkedCooldowns.ContainsKey(cardItemId)) return;
        foreach (var client in _players?.Registry?.Clients ?? Array.Empty<GameClient>())
        {
            var info = client.ConnectionInfo;
            if (ReferenceEquals(client, from)) continue;
            CreatureCard card;
            lock (info.SummonLock)
            {
                if (!info.CreatureCards.TryGetValue(cardItemId, out card) || !Unpark(card)) continue;
            }

            client.Connection.Send(GameCharacterPackets.BuildSkillList(card.SummonHandle, SkillEntriesOf(info, card)));
            return;
        }
    }

    public Task OnWorldExit(GameClient client)
    {
        List<long> tamed;
        lock (_lock)
        {
            tamed = _tamings.Where(pair => ReferenceEquals(pair.Value.Tamer, client)).Select(pair => pair.Key).ToList();
            foreach (var handle in _swings.Where(pair => ReferenceEquals(pair.Value.Master, client)).Select(p => p.Key).ToList())
            {
                _swings.Remove(handle);
            }

            _pendingWarpCards.Remove(client);
        }

        foreach (var instanceId in tamed)
        {
            ClearTamer(instanceId, broadcast: true);
        }

        foreach (var summon in client.ConnectionInfo.Summons)
        {
            _castInterrupts?.ForgetSummon(client, summon.Handle);
            lock (_lock)
            {
                _moves.Remove(summon.Handle);
                _deadSince.Remove(summon.Handle);
            }
        }

        // The summons' exp, level and vitals go with the master's save (Summons rows, DB_UpdateSummon).
        var info = client.ConnectionInfo;
        info.RideHandle = 0;
        KeepVitals(info);

        CreatureCard sub;
        lock (info.SummonLock)
        {
            if (string.IsNullOrEmpty(info.CharacterName) || !info.CreatureCards.Values.Any(card => card.HasSummon))
            {
                return Task.CompletedTask;
            }

            sub = info.CreatureCards.GetValueOrDefault(info.SubSummonCardId);
        }

        // DB_UpdateCharacter: the second summon out and what is left of its time, cleared when there is none.
        if (sub is not null && !IsCardInWorld(info, sub.ItemId)) sub = null;
        return SaveSubSummonAsync(info.CharacterName, sub?.SummonId,
            sub is null ? 0 : DoubleSummonRules.Remaining(ServerClock.Now, info.NextUnsummonTick));
    }

    /// <summary>A card out holds the vitals its summon has now.</summary>
    private static void KeepVitals(ConnectionInfo info)
    {
        foreach (var (card, presence) in OutCards(info)) KeepVitals(info, card, presence);
    }

    private static void KeepVitals(ConnectionInfo info, CreatureCard card, SummonPresence presence)
    {
        lock (info.SummonLock)
        {
            card.Hp = presence.Hp;
            card.Mp = presence.Mp;
            card.HpKnown = true;
        }
    }

    public Task SaveAsync(GameClient client)
    {
        var info = client.ConnectionInfo;
        if (string.IsNullOrEmpty(info.CharacterName)) return Task.CompletedTask;

        KeepVitals(info);
        CreatureCard[] changed;
        lock (info.SummonLock)
        {
            changed = info.CreatureCards.Values.Where(card => card.HasSummon && !card.Progress().SameAs(card.Saved)).ToArray();
        }

        return changed.Length == 0 ? Task.CompletedTask : WriteProgressAsync(info, changed);
    }

    private async Task SaveSubSummonAsync(string characterName, long? subSummonId, int remainTicks)
    {
        try
        {
            await _characters.SaveSubSummonAsync(characterName, subSummonId, remainTicks);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not save the second summon of {name}", characterName);
        }
    }

    private CreatureCard ToCard(CreatureCardRecord record)
    {
        var card = ReadCard(record);
        card.Saved = card.Progress();
        return card;
    }

    private CreatureCard ReadCard(CreatureCardRecord record) => new()
    {
        ItemId = record.Card.Id,
        Code = (int)record.Card.ItemResourceId,
        Amount = record.Card.Amount,
        Flag = record.Card.Flag,
        Enhance = (int)record.Card.Enhance,
        WornOut = EtherealWearRules.Exhausted(record.Card, _itemMatch),
        SummonId = record.Summon?.Id ?? 0,
        SummonCode = record.Summon?.SummonResourceId ?? 0,
        SummonName = record.Summon?.Name ?? string.Empty,
        Level = Math.Max(1, record.Summon?.Lv ?? 1),
        Exp = record.Summon?.Exp ?? 0,
        Sp = record.Summon?.Sp ?? 0,
        Hp = record.Summon?.Hp ?? 0,
        Mp = record.Summon?.Mp ?? 0,
        HpKnown = record.Summon is not null,
        Jp = record.Summon?.Jp ?? 0,
        MaxReachedLevel = Math.Max(1, Math.Max(record.Summon?.MaxLevel ?? 1, record.Summon?.Lv ?? 1)),
        LastDecreasedExp = record.Summon?.LastDecreasedExp ?? 0,
        PreviousSummonIds = Pad(record.Summon?.PreviousSummonResourceIds),
        PreviousLevels = Pad(record.Summon?.PreviousLevel)
    };

    private static T[] Pad<T>(T[] values)
    {
        var padded = new T[2];
        if (values is not null)
        {
            Array.Copy(values, padded, Math.Min(values.Length, padded.Length));
        }

        return padded;
    }

    private static List<CreatureCard> BoundBagCards(ConnectionInfo info)
    {
        lock (info.SummonLock)
        {
            var ordered = new List<CreatureCard>();
            var seen = new HashSet<long>();
            foreach (var id in info.SummonSlots)
            {
                if (id != 0 && seen.Add(id)
                    && info.CreatureCards.TryGetValue(id, out var card)
                    && card is { HasSummon: true, Amount: > 0 }
                    && !CreatureFarmRules.IsFarmed(card.Flag))
                {
                    ordered.Add(card);
                }
            }

            foreach (var card in info.CreatureCards.Values)
            {
                if (card is { HasSummon: true, Amount: > 0 }
                    && !CreatureFarmRules.IsFarmed(card.Flag)
                    && seen.Add(card.ItemId))
                {
                    ordered.Add(card);
                }
            }

            return ordered;
        }
    }

    public async Task OnCardFarmedAsync(GameClient client, long cardId, bool farmed)
    {
        var info = client.ConnectionInfo;
        CreatureCard card;
        lock (info.SummonLock)
        {
            card = info.CreatureCards.GetValueOrDefault(cardId);
            if (card is not null)
            {
                card.Flag = farmed ? CreatureFarmRules.WithFarmedSummon(card.Flag)
                    : CreatureFarmRules.WithoutFarmedSummon(card.Flag);
            }
        }

        if (farmed)
        {
            client.Connection.Send(GameCharacterPackets.BuildDestroyItem(unchecked((uint)cardId)));
            if (card is { HasSummon: true, InfoSent: true })
            {
                client.Connection.Send(GameSummonPackets.BuildRemoveSummonInfo(card.Handle));
                card.InfoSent = false;
            }

            return;
        }

        if (card is { HasSummon: true })
        {
            SendSummonInfo(client, card);
        }

        var item = await _characters.GetItemByHandleAsync(info.CharacterName, unchecked((uint)cardId));
        if (item is not null)
        {
            foreach (var frame in GameCharacterPackets.BuildInventory(new[] { item }))
            {
                client.Connection.Send(frame);
            }
        }
    }
}
