using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Progression;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Creatures;

/// <summary>What a summon learns and becomes: experience, levels, skills, evolution, resets.</summary>
public sealed partial class CreatureService
{
    // ---- experience -------------------------------------------------------------------------------------------

    public long OnLimitPlayerExperience(GameClient player, long exp)
    {
        var info = player.ConnectionInfo;
        var above = OutCards(info).Any(pair => pair.Card.Level > info.CharacterLevel);
        return above ? Math.Min(exp, SummonProgression.PlayerExpLimit(Math.Max(1, info.CharacterLevel))) : exp;
    }

    /// <summary>
    /// <c>distributeExpToSummons</c>: every summon out in the world, alive, within <c>VISIBLE_RANGE</c> of its master
    /// and below its level takes the master's hunting exp whole (the master loses nothing). A summon kept in its card
    /// takes <c>m_fDeactiveSummonExpAmp</c> = 0 of it: nothing. The creature cracker adds
    /// <paramref name="staminaSaveBonus"/> to every active summon it covers (<see cref="ExpSavers.SummonTakesBonus"/>),
    /// at or above its master's level too without penalty.
    /// </summary>
    /// <returns><c>bBonusSupplied</c>: an active summon took the cracker's bonus, so the master's 1004 carries line 3.</returns>
    public bool OnExperienceGained(GameClient player, long exp, long staminaSaveBonus = 0,
        SummonStaminaSave save = SummonStaminaSave.None)
    {
        if (exp <= 0 && save == SummonStaminaSave.None)
        {
            return false;
        }

        var info = player.ConnectionInfo;
        var (px, py) = info.PositionAt(ServerClock.Now);
        var (activeRatio, inactiveRatio) = PassiveModifiers.SummonExpRatios(info.RulePassives);
        var supplied = false;
        var activeIds = new HashSet<long>();
        foreach (var (card, presence) in OutCards(info))
        {
            activeIds.Add(card.ItemId);
            if (presence.Hp <= 0 || SummonProgression.IsExpLimitReached(card.Exp, _catalog.NeedExp))
            {
                continue;
            }

            var (sx, sy) = SummonPosition(presence.Handle, ServerClock.Now);
            if (CombatRange.Distance(px, py, sx, sy) > SummonProgression.VisibleRange)
            {
                continue;
            }

            var scaled = (long)(Math.Max(0, exp) * activeRatio);
            var gain = card.Level < info.CharacterLevel ? scaled : 0;
            if (ExpSavers.SummonTakesBonus(save, card.Level, info.CharacterLevel))
            {
                supplied = true;
                gain += Math.Max(0, staminaSaveBonus);
            }

            if (gain > 0)
            {
                GainExperience(player, card, gain);
            }
        }

        // EF_AMPLIFY_EXP_FOR_SUMMON (32001, skill 1821): formed but inactive summons take inactiveRatio of hunting exp.
        if (inactiveRatio > 0f && exp > 0 && info.SummonSlots is { Length: > 0 })
        {
            var inactiveGain = (long)(exp * inactiveRatio);
            if (inactiveGain > 0)
            {
                List<CreatureCard> inactive;
                lock (info.SummonLock)
                {
                    inactive = info.SummonSlots
                        .Where(slotId => slotId != 0 && !activeIds.Contains(slotId)
                            && info.CreatureCards.TryGetValue(slotId, out var c) && c.HasSummon)
                        .Select(slotId => info.CreatureCards[slotId])
                        .ToList();
                }

                foreach (var card in inactive)
                {
                    if (card.Level < info.CharacterLevel && !SummonProgression.IsExpLimitReached(card.Exp, _catalog.NeedExp))
                    {
                        GainExperience(player, card, inactiveGain);
                    }
                }
            }
        }

        return supplied;
    }

    /// <summary>The cards whose summon is out in the world, with their presence.</summary>
    private static List<(CreatureCard Card, SummonPresence Presence)> OutCards(ConnectionInfo info)
    {
        var result = new List<(CreatureCard, SummonPresence)>();
        lock (info.SummonLock)
        {
            foreach (var presence in info.Summons)
            {
                var card = info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == presence.Handle);
                if (card is not null)
                {
                    result.Add((card, presence));
                }
            }
        }

        return result;
    }

    /// <summary><c>StructSummon::AddExp</c> then <c>onExpChange</c>: the exp update, and a level-up when one is reached.</summary>
    public void GainExperience(GameClient master, CreatureCard card, long gain, bool force = false)
    {
        if (!_catalog.TryGetSummon(card.SummonCode, out var resource))
        {
            return;
        }

        var info = master.ConnectionInfo;
        long exp;
        int previous;
        SummonLevelChange change;
        lock (info.SummonLock)
        {
            gain = SummonProgression.CapGain(card.Exp, gain, card.Level, Math.Max(1, resource.Form), _catalog.NeedExp,
                force);
            if (gain <= 0)
            {
                return;
            }

            card.Exp += gain;
            exp = card.Exp;
            previous = card.Level;
            change = SummonProgression.ResolveLevel(card.Exp, Math.Max(1, resource.Form), card.MaxReachedLevel,
                card.Level, _catalog.NeedExp);
            card.Level = change.Level;
            card.MaxReachedLevel = change.MaxReachedLevel;
            card.Jp += change.JpGained;
        }

        // SendExpMsg: the master's creature window.
        master.Connection.Send(GameCharacterPackets.BuildExpUpdate(card.SummonHandle, exp, card.Jp));
        if (change.LevelChanged(previous))
        {
            OnLevelChanged(master, card, resource, previous);
        }
    }

    /// <summary>
    /// The level part of <c>onExpChange</c>: stats again, full HP/MP on a gain (alive), the <c>jp</c> property, the
    /// level to the master and to whoever sees the summon, and the summon row saved (<c>DB_UpdateSummon</c>).
    /// </summary>
    private void OnLevelChanged(GameClient master, CreatureCard card, SummonResourceInfo resource, int previous)
    {
        var info = master.ConnectionInfo;
        var stats = StatsOf(info, card, resource);
        var presence = Array.Find(info.Summons, s => s.Handle == card.SummonHandle);
        var gained = card.Level > previous;
        if (presence is not null)
        {
            presence.Entry.Level = card.Level;
            presence.Entry.GearStates = GearStatesOf(info, card);
            _summons.RefreshStats(presence, stats);
        }

        var maxHp = (int)(presence?.Stats ?? stats).MaxHp;
        var maxMp = (int)(presence?.Stats ?? stats).MaxMp;
        int prevHp, prevMp, hp, mp;
        lock (info.SummonLock)
        {
            var vitals = presence?.Vitals ?? new Combat.Vitals(card.Hp, card.Mp);
            (prevHp, prevMp, hp, mp) = vitals.Change((oldHp, oldMp) => gained && !card.IsDead && oldHp > 0
                ? (maxHp, maxMp) : (Math.Min(oldHp, maxHp), Math.Min(oldMp, maxMp)));
            card.Hp = hp;
            card.Mp = mp;
            card.HpKnown = true;
        }
        var hpmp = GameStatPackets.BuildHpMp(card.SummonHandle, hp - prevHp, hp, maxHp, mp - prevMp, mp, maxMp);
        var level = GameCharacterPackets.BuildLevelUpdate(card.SummonHandle, card.Level, card.Level);
        master.Connection.Send(GameStatPackets.BuildStatInfo(card.SummonHandle, presence?.Stats ?? stats,
            StatInfoType.Total));
        master.Connection.Send(hpmp);
        if (gained)
        {
            master.Connection.Send(GameStatPackets.BuildProperty(card.SummonHandle, "jp", card.Jp));
        }

        master.Connection.Send(level);
        if (presence is not null)
        {
            _players?.SendToObservers(master, hpmp);
            _players?.SendToObservers(master, level);
        }

        _ = SaveAndRefreshCardAsync(master, card);
    }

    private async Task SaveAndRefreshCardAsync(GameClient client, CreatureCard card)
    {
        await SaveProgressAsync(client.ConnectionInfo, new[] { card });
        await SendCardInventoryAsync(client, card);
    }

    private async Task SendCardInventoryAsync(GameClient client, CreatureCard card)
    {
        try
        {
            var item = await _characters.GetItemByHandleAsync(client.ConnectionInfo.CharacterName, card.Handle);
            if (item is null)
            {
                return;
            }

            CreatureRules.SyncCardSockets(item, card.SummonId, card.Level, card.PreviousLevels);
            foreach (var frame in GameCharacterPackets.BuildInventory(new[] { item }))
            {
                client.Connection.Send(frame);
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not refresh creature card {card} for {clientTag}", card.ItemId,
                client.ClientTag);
        }
    }

    /// <summary>
    /// A card that may leave the bag from now on: whoever receives it reads its row, and the periodic save only writes the
    /// creatures of the player who has them.
    /// </summary>
    private Task SaveCardAsync(ConnectionInfo info, CreatureCard card)
    {
        lock (info.SummonLock)
        {
            if (!card.HasSummon || card.Progress().SameAs(card.Saved)) return Task.CompletedTask;
        }

        return SaveProgressAsync(info, new[] { card });
    }

    private async Task SaveProgressAsync(ConnectionInfo info, IReadOnlyList<CreatureCard> cards)
    {
        try
        {
            await WriteProgressAsync(info, cards);
        }
        catch (Exception exception)
        {
            // What is not written still differs from Saved: the next save of the character takes it.
            _logger.Error(exception, "Could not save the summons of {name}", info.CharacterName);
        }
    }

    private async Task WriteProgressAsync(ConnectionInfo info, IReadOnlyList<CreatureCard> cards)
    {
        List<(CreatureCard Card, SummonProgress Progress)> written;
        lock (info.SummonLock)
        {
            written = cards.Where(card => card.HasSummon).Select(card => (card, card.Progress())).ToList();
        }

        if (!await _characters.SaveSummonProgressAsync(info.CharacterName, written.Select(line => line.Progress).ToList())) return;
        lock (info.SummonLock)
        {
            foreach (var (card, progress) in written) card.Saved = progress;
        }
    }

    // ---- skills ----------------------------------------------------------------------------------------------

    /// <summary><c>SKILL_CREATURE_RIDING</c>: a summon that learned it can be ridden (<c>onCompleteCalculateStat</c>).</summary>
    public const int CreatureRidingSkill = 11001;

    private const ushort LearnSkillRequestId = (ushort)GamePackets.TM_CS_LEARN_SKILL;

    /// <summary>
    /// <c>TM_CS_LEARN_SKILL</c> (402) naming one of the client's summons: <c>StructSummon::IsLearnableSkill</c> — the
    /// trees of the forms left behind first, each at the level it reached, then the current form's at the summon's
    /// level, the card's enhance bounding each rule — paid with the summon's JP. False when the handle is not a summon
    /// of this client, so the player's own path answers it.
    /// </summary>
    public async Task<bool> TryLearnSkillAsync(GameClient client, GameActionPackets.LearnSkillRequest request)
    {
        var info = client.ConnectionInfo;
        if (request.Handle == 0 || request.Handle == info.CharacterHandle)
        {
            return false;
        }

        CreatureCard card;
        lock (info.SummonLock)
        {
            card = info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == request.Handle && c.HasSummon);
        }

        if (card is null)
        {
            return false;
        }

        if (_skillTrees is null)
        {
            client.SendResult(LearnSkillRequestId, (ushort)ResultCode.NotActable, request.SkillId);
            return true;
        }

        await info.SkillLearnLock.WaitAsync();
        try
        {
            byte currentLevel;
            Dictionary<int, byte> learned;
            List<(int, int)> forms;
            lock (info.SummonLock)
            {
                currentLevel = card.Skills.GetValueOrDefault(request.SkillId);
                learned = new Dictionary<int, byte>(card.Skills);
                forms = Enumerable.Range(0, 2).Where(i => card.PreviousSummonIds[i] != 0)
                    .Select(i => ((int)card.PreviousSummonIds[i], card.PreviousLevels[i])).ToList();
            }

            var evaluation = _skillTrees.EvaluateAcrossJobs(forms, card.SummonCode, card.Level, card.Level,
                request.SkillId, currentLevel, request.TargetLevel, learned, card.Jp, _rates?.SkillJpCost ?? 1,
                card.Enhance);
            if (!evaluation.IsSuccess)
            {
                client.SendResult(LearnSkillRequestId, (ushort)evaluation.Result, request.SkillId);
                return true;
            }

            var remaining = (int)Math.Max(0, card.Jp - evaluation.Cost);
            bool saved;
            try
            {
                saved = await _characters.SaveSummonSkillAsync(info.CharacterName, card.SummonId, request.SkillId,
                    request.TargetLevel, remaining);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Could not save skill {skillId} of summon {summonId} for {clientTag}",
                    request.SkillId, card.SummonId, client.ClientTag);
                saved = false;
            }

            if (!saved)
            {
                client.SendResult(LearnSkillRequestId, (ushort)ResultCode.DBError, request.SkillId);
                return true;
            }

            lock (info.SummonLock)
            {
                card.Jp = (int)Math.Max(0, card.Jp - evaluation.Cost);
                card.Skills[request.SkillId] = request.TargetLevel;
            }

            // onJPChange then onRegisterSkill: the summon's JP, its new skill level, then the result.
            client.Connection.Send(GameStatPackets.BuildProperty(card.SummonHandle, "jp", card.Jp));
            SkillListEntry learnedEntry;
            var now = ServerClock.Now;
            lock (info.SummonLock)
            {
                var remain = card.SkillCooldowns.TryGetValue(request.SkillId, out var ready)
                    ? (uint)Math.Max(0, unchecked((int)(ready - now))) : 0u;
                var duration = card.SkillCooldownDurations.GetValueOrDefault(request.SkillId);
                var total = remain > 0 ? Math.Max(duration, remain) : 0u;
                learnedEntry = new SkillListEntry(request.SkillId, request.TargetLevel, total, remain);
            }
            client.Connection.Send(GameCharacterPackets.BuildSkillList(card.SummonHandle, new[] { learnedEntry }));
            client.SendResult(LearnSkillRequestId, (ushort)ResultCode.Success, request.SkillId);

            // A passive (Creature Riding among them) moves the summon's stats.
            if (_catalog.TryGetSummon(card.SummonCode, out var resource))
            {
                RefreshSummonStats(client, card, resource);
            }

            return true;
        }
        finally
        {
            info.SkillLearnLock.Release();
        }
    }

    public void RefreshSummonStats(GameClient client)
    {
        CreatureCard[] cards;
        lock (client.ConnectionInfo.SummonLock)
        {
            cards = client.ConnectionInfo.CreatureCards.Values.Where(c => c.HasSummon && c.InfoSent).ToArray();
        }

        foreach (var card in cards)
        {
            if (_catalog.TryGetSummon(card.SummonCode, out var resource))
            {
                RefreshSummonStats(client, card, resource);
            }
        }
    }

    /// <summary>The stats of a summon whose skills or master changed, out in the world or kept in its card.</summary>
    private void RefreshSummonStats(GameClient client, CreatureCard card, SummonResourceInfo resource)
    {
        var info = client.ConnectionInfo;
        var stats = StatsOf(info, card, resource);
        var presence = Array.Find(info.Summons, s => s.Handle == card.SummonHandle);
        if (presence is not null)
        {
            presence.Entry.GearStates = GearStatesOf(info, card);
            _summons.RefreshStats(presence, stats);
            stats = presence.Stats;
        }

        client.Connection.Send(GameStatPackets.BuildStatInfo(card.SummonHandle, stats, StatInfoType.Total));
        SendSp(client, card, stats);
    }

    /// <summary>onSummonCardSkillList: 451 with base levels, or an empty list for an unbound card.</summary>
    public async Task SendCardSkillListAsync(GameClient client, uint itemHandle)
    {
        // StructItem::FindItem is global: the card may be another player's, shown in a trade window, a booth or an
        // auction. The cards of the players online are held in memory and read first; any other card (an auction, an
        // offline owner) is read from the database.
        if (TryFindOnlineCard(client, itemHandle, out var skills))
        {
            client.Connection.Send(GameSmallPackets.SkillLevels(skills));
            return;
        }

        try
        {
            skills = await _characters.GetCardSkillsAsync(itemHandle);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Summon card skill list of item {itemHandle} could not be read", itemHandle);
            skills = null;
        }

        if (skills is null)
        {
            client.SendResult((ushort)GamePackets.TM_CS_SUMMON_CARD_SKILL_LIST, (ushort)ResultCode.NotExist);
            return;
        }
        client.Connection.Send(GameSmallPackets.SkillLevels(skills));
    }

    private bool TryFindOnlineCard(GameClient client, uint itemHandle, out KeyValuePair<int, byte>[] skills)
    {
        var owner = client.ConnectionInfo;
        var card = OwnedCard(owner, itemHandle);
        if (card is null && _players?.Registry is { } registry)
        {
            foreach (var other in registry.Clients)
            {
                if (ReferenceEquals(other, client) || OwnedCard(other.ConnectionInfo, itemHandle) is not { } found)
                {
                    continue;
                }

                owner = other.ConnectionInfo;
                card = found;
                break;
            }
        }

        skills = card is null ? null
            : card.HasSummon ? SkillsOf(owner, card) : Array.Empty<KeyValuePair<int, byte>>();
        return card is not null;
    }

    private static CreatureCard OwnedCard(ConnectionInfo info, uint itemHandle)
    {
        lock (info.SummonLock)
            return info.CreatureCards.Values.FirstOrDefault(c => c.Handle == itemHandle && c.Amount > 0);
    }

    private static SkillListEntry[] SkillEntriesOf(ConnectionInfo info, CreatureCard card)
    {
        var now = ServerClock.Now;
        lock (info.SummonLock)
            return card.Skills.Select(s =>
            {
                var remain = card.SkillCooldowns.TryGetValue(s.Key, out var ready)
                    ? (uint)Math.Max(0, unchecked((int)(ready - now))) : 0u;
                var duration = card.SkillCooldownDurations.GetValueOrDefault(s.Key);
                var total = remain > 0 ? Math.Max(duration, remain) : 0u;
                return new SkillListEntry(s.Key, s.Value, total, remain);
            }).ToArray();
    }

    private static KeyValuePair<int, byte>[] SkillsOf(ConnectionInfo info, CreatureCard card)
    {
        lock (info.SummonLock)
        {
            return card.Skills.ToArray();
        }
    }

    // ---- the creature keeper's dialogs ---------------------------------------------------------------------

    /// <summary>The summons of the formation, in slot order (<c>get_creature_handle(0..5)</c>).</summary>
    public IReadOnlyList<CreatureCard> FormedCards(ConnectionInfo info)
    {
        lock (info.SummonLock)
        {
            return info.SummonSlots.Where(id => id != 0)
                .Select(id => info.CreatureCards.GetValueOrDefault(id))
                .Where(card => card is { HasSummon: true })
                .ToList();
        }
    }

    public CreatureCard CardInSlot(ConnectionInfo info, int slot)
    {
        if (slot < 1 || slot > CreatureRules.MaxSlots)
        {
            return null;
        }

        lock (info.SummonLock)
        {
            if (info.SummonSlots is null || slot > info.SummonSlots.Length)
            {
                return null;
            }

            var itemId = info.SummonSlots[slot - 1];
            return itemId != 0 && info.CreatureCards.TryGetValue(itemId, out var card) && card.HasSummon
                ? card
                : null;
        }
    }

    public SummonLevelResult RaiseSummonLevel(GameClient master, CreatureCard card, int targetLevel)
    {
        if (card is not { HasSummon: true } || !_catalog.TryGetSummon(card.SummonCode, out var resource))
        {
            return new SummonLevelResult(SummonLevelStatus.Unavailable, card?.Level ?? 0, 0);
        }

        var form = Math.Max(1, resource.Form);
        var maxLevel = SummonProgression.MaxLevel(form);
        if (targetLevel <= card.Level)
        {
            return new SummonLevelResult(SummonLevelStatus.AlreadyAtOrAbove, card.Level, maxLevel);
        }

        if (targetLevel > maxLevel)
        {
            return new SummonLevelResult(SummonLevelStatus.ExceedsFormMax, card.Level, maxLevel);
        }

        var targetExp = _catalog.NeedExp(targetLevel - 1);
        if (targetExp <= 0)
        {
            return new SummonLevelResult(SummonLevelStatus.NoExpCurve, card.Level, maxLevel);
        }

        var gain = targetExp - card.Exp;
        if (gain > 0)
        {
            GainExperience(master, card, gain, force: true);
        }

        return new SummonLevelResult(SummonLevelStatus.Raised, card.Level, maxLevel);
    }

    public SummonEvolveResult EvolveSummon(GameClient client, CreatureCard card)
    {
        if (card is not { HasSummon: true } || !_catalog.TryGetSummon(card.SummonCode, out var resource))
        {
            return new SummonEvolveResult(SummonEvolveStatus.Unavailable, 0, 0);
        }

        if (resource.EvolveTarget == 0 || !_catalog.TryGetSummon(resource.EvolveTarget, out _))
        {
            return new SummonEvolveResult(SummonEvolveStatus.FinalForm, Math.Max(1, resource.Form), 0);
        }

        var form = Math.Max(1, resource.Form);
        var required = form == 1 ? SummonProgression.NormalEvolveLevel : SummonProgression.GrowthEvolveLevel;
        if (card.Level < required)
        {
            return new SummonEvolveResult(SummonEvolveStatus.LevelTooLow, form, required);
        }

        if (IsCardInWorld(client.ConnectionInfo, card.ItemId))
        {
            Unsummon(client, card.Handle);
        }

        return Evolve(client, card)
            ? new SummonEvolveResult(SummonEvolveStatus.Evolved, FormOf(card), required)
            : new SummonEvolveResult(SummonEvolveStatus.Unavailable, form, required);
    }

    public async Task<SummonSkillResetResult> ResetSummonSkillsAsync(GameClient client, CreatureCard card)
    {
        // Not while it learns one: the levels paid back would be kept by the skill saved in the meantime.
        var gate = client.ConnectionInfo.SkillLearnLock;
        await gate.WaitAsync();
        try
        {
            return await ResetSkillsAsync(client, card);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SummonSkillResetResult> ResetSkillsAsync(GameClient client, CreatureCard card)
    {
        if (card is not { HasSummon: true } || !_catalog.TryGetSummon(card.SummonCode, out var resource))
        {
            return new SummonSkillResetResult(SummonSkillResetStatus.Unavailable, 0, 0);
        }

        var info = client.ConnectionInfo;
        int removedCount;
        int restoredJp;
        lock (info.SummonLock)
        {
            removedCount = card.Skills.Count;
            if (removedCount == 0)
            {
                return new SummonSkillResetResult(SummonSkillResetStatus.AlreadyEmpty, 0, card.Jp);
            }

            var form = Math.Max(1, resource.Form);
            var maxReached = Math.Max(card.MaxReachedLevel, card.Level);
            var enhanceJp = _catalog.Enhance(card.Enhance).JpAddition;
            restoredJp = SummonProgression.JpAfterSkillReset(form, maxReached, card.PreviousLevels, enhanceJp);
        }

        bool reset;
        try
        {
            reset = await _characters.ResetSummonSkillsAsync(info.CharacterName, card.SummonId, restoredJp);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not reset the skills of summon {summonId} for {clientTag}", card.SummonId,
                client.ClientTag);
            reset = false;
        }

        if (!reset)
        {
            return new SummonSkillResetResult(SummonSkillResetStatus.NotSaved, 0, card.Jp);
        }

        var presence = Array.Find(info.Summons, s => s.Handle == card.SummonHandle);
        lock (info.SummonLock)
        {
            card.Skills.Clear();
            card.SkillCooldowns.Clear();
            card.SkillCooldownDurations.Clear();
            card.Jp = restoredJp;
        }

        var stats = StatsOf(info, card, resource);
        int hp, mp, maxHp, maxMp;
        if (presence is not null)
        {
            presence.Entry.GearStates = GearStatesOf(info, card);
            _summons.RefreshStats(presence, stats);
            maxHp = Math.Max(1, (int)presence.Stats.MaxHp);
            maxMp = Math.Max(0, (int)presence.Stats.MaxMp);
            var capped = presence.Vitals.Cap(maxHp, maxMp);
            (hp, mp) = (capped.Hp, capped.Mp);
        }
        else
        {
            maxHp = Math.Max(1, (int)stats.MaxHp);
            maxMp = Math.Max(0, (int)stats.MaxMp);
            (hp, mp) = Vitals(card, stats);
        }

        lock (info.SummonLock)
        {
            card.Hp = hp;
            card.Mp = mp;
            card.HpKnown = true;
        }

        if (card.SummonHandle != 0)
        {
            // StructSummon::onResetSkill: SendSkillMessage(..., -1, true) clears the client creature skill window.
            client.Connection.Send(GameCharacterPackets.BuildSkillList(card.SummonHandle,
                Array.Empty<SkillListEntry>(), refresh: true));
            client.Connection.Send(GameCharacterPackets.BuildExpUpdate(card.SummonHandle, card.Exp, card.Jp));
            client.Connection.Send(GameStatPackets.BuildProperty(card.SummonHandle, "jp", card.Jp));
            client.Connection.Send(GameStatPackets.BuildStatInfo(card.SummonHandle, presence?.Stats ?? stats,
                StatInfoType.Total));
            var hpmp = GameStatPackets.BuildHpMp(card.SummonHandle, 0, hp, maxHp, 0, mp, maxMp);
            client.Connection.Send(hpmp);
            if (presence is not null)
            {
                _players?.SendToObservers(client, hpmp);
            }
        }

        return new SummonSkillResetResult(SummonSkillResetStatus.Reset, removedCount, restoredJp);
    }

    public CreatureCard FindCard(ConnectionInfo info, uint cardHandle)
    {
        lock (info.SummonLock)
        {
            return info.CreatureCards.Values.FirstOrDefault(c => c.Handle == cardHandle && c.HasSummon);
        }
    }

    public bool IsOut(ConnectionInfo info, CreatureCard card) => IsCardInWorld(info, card.ItemId);

    /// <summary>The summon's evolution depth (<c>evolution_depth</c>: 1 basic, 2 grown, 3 evolved).</summary>
    public int FormOf(CreatureCard card) =>
        _catalog.TryGetSummon(card.SummonCode, out var resource) ? Math.Max(1, resource.Form) : 1;

    /// <summary>The summon's HP and MP with their maxima, out in the world or kept in its card.</summary>
    public (int Hp, int MaxHp, int Mp, int MaxMp) VitalsOf(GameClient client, CreatureCard card)
    {
        var info = client.ConnectionInfo;
        var presence = Array.Find(info.Summons, s => s.Handle == card.SummonHandle);
        if (presence is not null)
        {
            lock (info.SummonLock)
            {
                return (presence.Hp, (int)presence.Stats.MaxHp, presence.Mp, (int)presence.Stats.MaxMp);
            }
        }

        if (!_catalog.TryGetSummon(card.SummonCode, out var resource))
        {
            return (0, 0, 0, 0);
        }

        var stats = StatsOf(info, card, resource);
        var (hp, mp) = Vitals(card, stats);
        return (hp, (int)stats.MaxHp, mp, (int)stats.MaxMp);
    }

    /// <summary>
    /// <c>StructSummon::DoEvolution</c> through <c>Creature_Evolution_exe</c>: a summon kept in its card, at level 50
    /// in its first form or 100 in its second, becomes its <c>evolve_target</c>; the form it leaves and the level it
    /// reached are kept (<c>ev_N_ID</c>/<c>ev_N_level</c>), the level stays, the stats follow, and the master gets
    /// 307, the stats, vitals, level and exp of the summon. False when it may not evolve.
    /// </summary>
    public bool Evolve(GameClient client, CreatureCard card)
    {
        var info = client.ConnectionInfo;
        if (!_catalog.TryGetSummon(card.SummonCode, out var resource) || resource.EvolveTarget == 0
            || !_catalog.TryGetSummon(resource.EvolveTarget, out var target) || IsCardInWorld(info, card.ItemId))
        {
            return false;
        }

        var form = Math.Max(1, resource.Form);
        var evolvable = form switch
        {
            1 => card.Level >= SummonProgression.NormalEvolveLevel,
            2 => card.Level >= SummonProgression.GrowthEvolveLevel,
            _ => false
        };
        if (!evolvable)
        {
            return false;
        }

        int previousHp, previousMp;
        lock (info.SummonLock)
        {
            previousHp = card.Hp;
            previousMp = card.Mp;
            card.PreviousSummonIds[form - 1] = card.SummonCode;
            card.PreviousLevels[form - 1] = card.Level;
            card.SummonCode = target.Id;
        }

        var stats = StatsOf(info, card, target);
        var (hp, mp) = Vitals(card, stats);
        lock (info.SummonLock)
        {
            card.Hp = hp;
            card.Mp = mp;
            card.HpKnown = true;
        }

        if (card.SummonHandle != 0)
        {
            client.Connection.Send(GameSummonPackets.BuildSummonEvolution(card.Handle, card.SummonHandle,
                card.SummonName, target.Id));
            client.Connection.Send(GameStatPackets.BuildStatInfo(card.SummonHandle, stats, StatInfoType.Total));
            client.Connection.Send(GameStatPackets.BuildHpMp(card.SummonHandle, hp - previousHp, hp, (int)stats.MaxHp,
                mp - previousMp, mp, (int)stats.MaxMp));
            client.Connection.Send(GameCharacterPackets.BuildLevelUpdate(card.SummonHandle, card.Level, card.Level));
            client.Connection.Send(GameCharacterPackets.BuildExpUpdate(card.SummonHandle, card.Exp, card.Jp));
        }

        // DoEvolution: persist the new form and evolution levels first, then update the card's summon code and
        // resend TS_SC_INVENTORY so both the creature portrait and skill tree evolution levels update on the client.
        _ = SaveEvolutionAndCardAsync(client, card, target.Id);
        return true;
    }

    private async Task SaveEvolutionAndCardAsync(GameClient client, CreatureCard card, int summonCode)
    {
        await SaveProgressAsync(client.ConnectionInfo, new[] { card });
        await SendCardSummonCodeAsync(client, card.ItemId, summonCode, card);
    }

    private async Task SendCardSummonCodeAsync(GameClient client, long cardItemId, int summonCode, CreatureCard card = null)
    {
        try
        {
            var item = await _characters.SetCardSummonCodeAsync(client.ConnectionInfo.CharacterName, cardItemId, summonCode);
            if (item is null)
            {
                return;
            }

            if (card is not null)
            {
                CreatureRules.SyncCardSockets(item, card.SummonId, card.Level, card.PreviousLevels);
            }

            foreach (var frame in GameCharacterPackets.BuildInventory(new[] { item }))
            {
                client.Connection.Send(frame);
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not write the summon code of card {card} for {clientTag}", cardItemId,
                client.ClientTag);
        }
    }
}
