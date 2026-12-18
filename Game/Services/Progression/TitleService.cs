using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;
using Serilog;

namespace Navislamia.Game.Services.Progression;

public interface ITitleService
{
    Task RefreshAsync(GameClient client);
    Task RecordMonsterKillAsync(GameClient client, MonsterInstance monster);
    Task<bool> SetConditionAsync(GameClient client, int conditionId, long count);
    Task<IReadOnlyList<int>> GetOwnedAsync(GameClient client);
    Task<bool> SelectAsync(GameClient client, int titleId);

    /// <summary>An event of <see cref="TitleEvents"/>: each condition type takes its increment.</summary>
    Task RecordAsync(GameClient client, Func<TitleConditionType, long?> increment) => Task.CompletedTask;

    /// <summary><c>StructPlayer::SetMainTitle</c>, with the reason of a refusal.</summary>
    Task<TitleChoice> ChooseMainAsync(GameClient client, int titleId) => Task.FromResult(TitleChoice.Failed);

    /// <summary><c>StructPlayer::SetSubTitle</c>: slot 0..4, 0 empties it.</summary>
    Task<TitleChoice> ChooseSubAsync(GameClient client, int slot, int titleId) => Task.FromResult(TitleChoice.Failed);

    /// <summary>The titles of the character after an evaluation: owned, opened and the condition counters.</summary>
    Task<TitleSheet> GetSheetAsync(GameClient client) => Task.FromResult(TitleSheet.Empty);

    /// <summary>A staff grant: the title is owned at once, and so is every title it completes.</summary>
    Task<TitleChoice> GrantAsync(GameClient target, int titleId) => Task.FromResult(TitleChoice.Failed);

    /// <summary>A staff revoke: the title is no longer owned, and taken off if it was worn.</summary>
    Task<TitleChoice> RevokeAsync(GameClient target, int titleId) => Task.FromResult(TitleChoice.Failed);

    /// <summary>The definitions, for the names and the conditions the commands show.</summary>
    TitleCatalog Catalog => null;
}

/// <summary>What <see cref="ITitleService.GetSheetAsync"/> reads.</summary>
public sealed record TitleSheet(IReadOnlyList<int> Owned, IReadOnlyList<int> Opened, IReadOnlyDictionary<int, long> Counters)
{
    public static TitleSheet Empty { get; } = new(Array.Empty<int>(), Array.Empty<int>(), new Dictionary<int, long>());
}

/// <summary>The answer to a title choice; everything but <see cref="Done"/> leaves the titles as they were.</summary>
public enum TitleChoice
{
    Done,
    NotOwned,
    InUse,
    CoolingDown,
    RateTooHigh,
    InvalidSlot,
    AlreadyOwned,
    Failed
}

public sealed class TitleService : ITitleService
{
    private readonly DbContextOptions<TelecasterContext> _options;
    private readonly CharacterGate _gate;
    private readonly TitleCatalog _catalog;
    private readonly IStatService _stats;
    private readonly Creatures.ICreatureCatalog _creatures;
    private readonly ILogger _logger = Log.ForContext<TitleService>();

    /// <summary>The system chat line every server answer uses (<c>CHAT_EXP</c>), not <c>CHAT_ADV</c> (2).</summary>
    private const byte SystemLine = 0x1E;

    private readonly IPlayerVisibilityService _players;

    /// <param name="feed">Every inventory change: an item-held condition may have moved (<c>onAdd</c>, <c>onRemove</c>,
    /// <c>onChangeCount</c> call <c>UpdateTitleConditionByItemGet</c>).</param>
    /// <param name="leveling">Every level change: the highest level reached may have risen (<c>on_player_level_up.lua</c>).</param>
    public TitleService(DbContextOptions<TelecasterContext> options, CharacterGate gate, TitleCatalog catalog,
        IStatService stats, Creatures.ICreatureCatalog creatures = null, Weight.IInventoryChangeFeed feed = null,
        IPlayerVisibilityService players = null, ILevelingService leveling = null)
    {
        _options = options; _gate = gate; _catalog = catalog; _stats = stats; _creatures = creatures; _players = players;
        if (feed is not null && players is not null) feed.Changed += OnInventoryChanged;
        if (leveling is not null) leveling.LevelChanged += client => _ = RefreshAsync(client);
    }

    private void OnInventoryChanged(string name)
    {
        var client = _players.Registry.Clients.FirstOrDefault(candidate =>
            string.Equals(candidate.ConnectionInfo.CharacterName, name, StringComparison.Ordinal));
        if (client is not null) _ = RefreshHeldItemsAsync(client);
    }

    /// <summary>
    /// After an inventory change: one query over the watched items, and an evaluation only when their counts moved since
    /// the last one. Every pickup, sale and potion changes the inventory; an evaluation is four queries and a save.
    /// </summary>
    public async Task RefreshHeldItemsAsync(GameClient client)
    {
        var info = client.ConnectionInfo;
        var name = info.CharacterName;
        if (_catalog.HeldItemIds.Count == 0 || info.CharacterHandle == 0 || string.IsNullOrEmpty(name)) return;
        try
        {
            long[] held;
            await using (var db = new TelecasterContext(_options))
            {
                held = await HeldCountsAsync(db.Items.Where(i => i.Character.CharacterName == name));
            }

            if (info.TitleHeldItems is { } last && last.AsSpan().SequenceEqual(held)) return;
            await UpdateAsync(client, null);
        }
        catch (Exception ex) { _logger.Error(ex, "Could not read the held items of {Character}", name); }
    }

    /// <summary>The count of each of <see cref="TitleCatalog.HeldItemIds"/> among <paramref name="items"/>.</summary>
    private async Task<long[]> HeldCountsAsync(IQueryable<ItemEntity> items)
    {
        var ids = _catalog.HeldItemIds as long[] ?? _catalog.HeldItemIds.ToArray();
        var counts = (await items.Where(i => ids.Contains(i.ItemResourceId))
                .GroupBy(i => i.ItemResourceId).Select(g => new { Id = g.Key, Count = g.Sum(i => i.Amount) }).ToArrayAsync())
            .ToDictionary(c => c.Id, c => c.Count);
        return ids.Select(id => counts.GetValueOrDefault(id)).ToArray();
    }

    /// <summary>The count of <paramref name="itemId"/> in <paramref name="held"/>, laid out as <see cref="TitleCatalog.HeldItemIds"/>.</summary>
    private long HeldCount(long[] held, int itemId)
    {
        var ids = _catalog.HeldItemIds;
        for (var i = 0; i < ids.Count && i < held.Length; i++)
            if (ids[i] == itemId) return held[i];
        return 0;
    }

    /// <summary>The summon codes of the creature cards on the belt; belt equipment counts for no creature.</summary>
    private IReadOnlyCollection<int> BeltCodesOf(ConnectionInfo info)
    {
        var belt = info.BeltItemIds;
        if (belt is not { Length: > 0 }) return Array.Empty<int>();
        lock (info.SummonLock)
        {
            return belt.Where(id => id != 0 && info.CreatureCards.ContainsKey(id))
                .Select(id => TamingCodeOf(info.CreatureCards[id].SummonCode)).ToArray();
        }
    }

    private int TamingCodeOf(int summonCode) =>
        summonCode != 0 && _creatures is not null ? _creatures.TamingCodeOf(summonCode) : summonCode;

    public Task RecordAsync(GameClient client, Func<TitleConditionType, long?> increment) => UpdateAsync(client, counts =>
    {
        foreach (var type in _catalog.Types.Values)
            if (increment(type) is { } count)
                counts[type.Id] = type.Set ? count : CombatRewards.AddProgress(counts.GetValueOrDefault(type.Id), count);
    });

    /// <summary>The session's creature cards as the summon conditions read them (formation, mount, cards held).</summary>
    private IReadOnlyCollection<TitleEvents.Card> CardsOf(ConnectionInfo info)
    {
        lock (info.SummonLock)
        {
            if (info.CreatureCards.Count == 0) return Array.Empty<TitleEvents.Card>();
            var formed = info.SummonSlots.Where(slot => slot != 0).ToHashSet();
            return info.CreatureCards.Values.Select(card => new TitleEvents.Card(TamingCodeOf(card.SummonCode),
                _creatures is not null && _creatures.TryGetSummon(card.SummonCode, out var summon) ? summon.Rate : 0,
                card.Enhance, Creatures.CreatureRules.IsBound(card.Flag), formed.Contains(card.ItemId),
                info.RideHandle != 0 && card.SummonHandle == info.RideHandle)).ToArray();
        }
    }

    public Task RefreshAsync(GameClient client) => UpdateAsync(client, null);

    public Task RecordMonsterKillAsync(GameClient client, MonsterInstance monster)
    {
        // A kill no condition counts changes no counter. The evaluation would then only re-read what the session can
        // tell (gold, skills, PK, immorality, PC bang, cards, the date windows): when none of it moved since the last
        // evaluation, the stored state is exactly what that evaluation produced, and running it again would open,
        // acquire and save nothing. That re-reading — four queries and a save under the character's gate, at every
        // kill — was the hot spot of the 500-client combat test.
        var counted = _catalog.KilledMonsterIds.Contains(monster.MonsterId)
                      || monster.TamingId > 0 && _catalog.KilledTamingIds.Contains(monster.TamingId);
        if (!counted && client.ConnectionInfo.TitleSignature is { } last && Signature(client.ConnectionInfo) is { } now
            && last.AsSpan().SequenceEqual(now))
        {
            return Task.CompletedTask;
        }

        return UpdateAsync(client, counts =>
        {
            foreach (var type in _catalog.Types.Values)
                if (type.Category == 1001 && type.Values[0] == monster.MonsterId
                    || type.Category == 1002 && monster.TamingId > 0 && type.Values[0] == monster.TamingId)
                    counts[type.Id] = type.Set ? 1 : CombatRewards.AddProgress(counts.GetValueOrDefault(type.Id), 1);
        });
    }

    /// <summary>
    /// The value of a condition the session itself answers (gold, PC bang, PK, immorality, creature cards), or null for
    /// one it does not. Shared by the evaluation and by <see cref="Signature"/>, so both read the session the same way.
    /// </summary>
    private static long? SessionValue(TitleConditionType type, ConnectionInfo info, IReadOnlyCollection<TitleEvents.Card> cards,
        IReadOnlyCollection<int> belt) =>
        type.Category switch
        {
            // StructTitleManager: nValue[0] <= gold / 10000 (Millionaire asks 10000: 100,000,000 pieces).
            9001 => info.CharacterGold / 10000 >= type.Values[0] ? 1 : 0,
            TitleEvents.PcBangMode => type.Values is { Length: >= 3 } && type.Values[0] == info.PcBangMode
                && type.Values[1] == 0 && type.Values[2] == 0 ? 1 : 0,
            6001 => info.PkMode ? 1 : 0,
            6101 => info.ImmoralPoint >= type.Values[0] && info.ImmoralPoint <= type.Values[1] ? 1 : 0,
            TitleEvents.SummonPutOnBelt => TitleEvents.FromBelt(type, belt),
            _ => TitleEvents.FromCards(type, cards)
        };

    /// <summary>
    /// Everything an evaluation reads from outside the stored title state, except the quests (their start and end
    /// refresh the titles themselves, <c>QuestService</c>): each session-answered condition, each skill condition
    /// against the session's learned skills, and the date window of each periodic title. Null when the session cannot
    /// be read safely, which forces a full evaluation.
    /// </summary>
    private long[] Signature(ConnectionInfo info)
    {
        try
        {
            var cards = CardsOf(info);
            var belt = BeltCodesOf(info);
            var now = DateTime.UtcNow;
            var values = new long[_catalog.Types.Count + _catalog.PeriodicTitleIds.Count];
            var i = 0;
            foreach (var type in _catalog.Types.Values)
            {
                values[i++] = type.Id == TitleEvents.MaxReachedLevel ? info.CharacterLevel : type.Category switch
                {
                    // The items held refresh the titles themselves (RefreshHeldItemsAsync), like the quests.
                    4001 or 4002 or TitleEvents.ItemGetByCode => 0,
                    7001 => info.LearnedSkills.TryGetValue(type.Values[0], out var level) && level >= type.Values[1] ? 1 : 0,
                    _ => SessionValue(type, info, cards, belt) ?? long.MinValue
                };
            }

            foreach (var id in _catalog.PeriodicTitleIds) values[i++] = _catalog.IsAvailable(id, now) ? 1 : 0;
            return values;
        }
        catch (InvalidOperationException)
        {
            // The learned skills are being written by the client's thread: judge again, fully.
            return null;
        }
    }

    public async Task<bool> SetConditionAsync(GameClient client, int conditionId, long count)
    {
        if (!_catalog.Types.ContainsKey(conditionId) || count < 0) return false;
        return await UpdateAsync(client, counts => counts[conditionId] = _catalog.Types[conditionId].Set
            ? count : CombatRewards.AddProgress(counts.GetValueOrDefault(conditionId), count));
    }

    /// <param name="grant">A staff grant, given the owned and opened titles and the list of titles acquired by this
    /// evaluation, before the evaluation runs (so the titles the grant completes come with it).</param>
    private async Task<bool> UpdateAsync(GameClient client, Action<Dictionary<int, long>> update,
        Action<HashSet<int>, HashSet<int>, List<int>> grant = null)
    {
        var name = client.ConnectionInfo.CharacterName;
        if (client.ConnectionInfo.CharacterHandle == 0 || string.IsNullOrEmpty(name)) return false;
        try
        {
            return await _gate.RunAsync(name, async () =>
            {
                await using var db = new TelecasterContext(_options);
                var character = await db.Characters.Include(c => c.Skills).SingleOrDefaultAsync(c => c.CharacterName == name);
                if (character is null) return false;
                var state = await db.CharacterTitleStates.SingleOrDefaultAsync(s => s.CharacterId == character.Id);
                if (state is null)
                {
                    state = new CharacterTitleStateEntity { CharacterId = character.Id };
                    db.CharacterTitleStates.Add(state);
                }
                var counters = state.ConditionIds.Select((id, i) => (id, count: state.ConditionCounts[i]))
                    .ToDictionary(c => c.id, c => c.count);
                var opened = state.OpenedTitleIds.ToHashSet();
                var owned = state.OwnedTitleIds.ToHashSet();
                var started = (await db.CharacterQuests.IgnoreQueryFilters(new[] { Navislamia.Game.DataAccess.Contexts.SoftDeletionContext.SoftDeleteFilter }).Where(q => q.CharacterId == character.Id)
                    .Select(q => q.Code).ToArrayAsync()).ToHashSet();
                var cards = CardsOf(client.ConnectionInfo);
                var belt = BeltCodesOf(client.ConnectionInfo);
                var signature = Signature(client.ConnectionInfo);
                var ended = (await db.CharacterQuestCompletions.Where(q => q.CharacterId == character.Id)
                    .Select(q => q.Code).ToArrayAsync()).ToHashSet();
                var held = _catalog.HeldItemIds.Count == 0 ? Array.Empty<long>()
                    : await HeldCountsAsync(db.Items.Where(i => i.CharacterId == character.Id));
                foreach (var type in _catalog.Types.Values)
                {
                    long? value = type.Category switch
                    {
                        4001 => started.Contains(type.Values[0]) || ended.Contains(type.Values[0]) ? 1 : 0,
                        4002 => ended.Contains(type.Values[0]) ? 1 : 0,
                        7001 => character.Skills?.Any(s => s.SkillId == type.Values[0] && s.Level >= type.Values[1]) == true ? 1 : 0,
                        // UpdateTitleConditionByItemGet sets the count held.
                        TitleEvents.ItemGetByCode => HeldCount(held, type.Values[0]),
                        _ => SessionValue(type, client.ConnectionInfo, cards, belt)
                    };
                    if (value.HasValue) counters[type.Id] = value.Value;
                }
                // on_login.lua and on_player_level_up.lua: the highest level reached, never lowered.
                if (_catalog.Types.ContainsKey(TitleEvents.MaxReachedLevel))
                    counters[TitleEvents.MaxReachedLevel] = Math.Max(
                        counters.GetValueOrDefault(TitleEvents.MaxReachedLevel), client.ConnectionInfo.CharacterLevel);
                update?.Invoke(counters);
                var acquired = new List<int>();
                grant?.Invoke(owned, opened, acquired);
                bool changed;
                do
                {
                    changed = false;
                    foreach (var type in _catalog.Types.Values.Where(t => t.Category == 8001))
                        counters[type.Id] = owned.Contains(type.Values[0]) ? 1 : 0;
                    foreach (var (id, conditions) in _catalog.Conditions.OrderBy(p => p.Key))
                    {
                        if (owned.Contains(id) || !_catalog.IsAvailable(id, DateTime.UtcNow)) continue;
                        if (!opened.Contains(id) && TitleCatalog.Satisfied(conditions.Where(c => !c.Achieve), counters))
                            opened.Add(id);
                        if (opened.Contains(id) && TitleCatalog.Satisfied(conditions.Where(c => c.Achieve), counters))
                        { owned.Add(id); acquired.Add(id); changed = true; }
                    }
                } while (changed);
                state.OpenedTitleIds = opened.OrderBy(id => id).ToArray();
                state.OwnedTitleIds = owned.OrderBy(id => id).ToArray();
                state.ConditionIds = counters.Keys.OrderBy(id => id).ToArray();
                state.ConditionCounts = state.ConditionIds.Select(id => counters[id]).ToArray();
                if (character.MainTitleId != 0 && !_catalog.IsAvailable(character.MainTitleId, DateTime.UtcNow))
                    character.MainTitleId = 0;
                var subs = SubTitlesOf(character);
                for (var slot = 0; slot < subs.Length; slot++)
                    if (subs[slot] != 0 && !_catalog.IsAvailable(subs[slot], DateTime.UtcNow)) subs[slot] = 0;
                character.SubTitleIds = subs;
                await db.SaveChangesAsync();
                // What this evaluation read: a later kill that counts nothing skips it while the session says the same.
                client.ConnectionInfo.TitleSignature = signature;
                client.ConnectionInfo.TitleHeldItems = held;
                ApplySelection(client, character.MainTitleId, subs);
                // onTitleAchieved tells the player and wears nothing: the choice of a main title is the player's.
                foreach (var id in acquired) client.Connection.Send(GameChatPackets.BuildChat("@SYSTEM", SystemLine,
                    $"Title acquired: {TitleTexts.Label(_catalog, id)}. /title {id} to wear it."));
                return true;
            });
        }
        catch (Exception ex) { _logger.Error(ex, "Could not update titles for {Character}", name); return false; }
    }

    public async Task<IReadOnlyList<int>> GetOwnedAsync(GameClient client) => (await GetSheetAsync(client)).Owned;

    public async Task<TitleSheet> GetSheetAsync(GameClient client)
    {
        await RefreshAsync(client);
        var name = client.ConnectionInfo.CharacterName;
        if (string.IsNullOrEmpty(name)) return TitleSheet.Empty;
        await using var db = new TelecasterContext(_options);
        var state = await (from character in db.Characters
                           where character.CharacterName == name
                           join s in db.CharacterTitleStates on character.Id equals s.CharacterId
                           select s).SingleOrDefaultAsync();
        if (state is null) return TitleSheet.Empty;
        var counters = new Dictionary<int, long>();
        for (var i = 0; i < state.ConditionIds.Length && i < state.ConditionCounts.Length; i++)
            counters[state.ConditionIds[i]] = state.ConditionCounts[i];
        return new TitleSheet(state.OwnedTitleIds, state.OpenedTitleIds, counters);
    }

    public async Task<TitleChoice> GrantAsync(GameClient target, int titleId)
    {
        if (!_catalog.IsAvailable(titleId, DateTime.UtcNow)) return TitleChoice.Failed;
        var choice = TitleChoice.Failed;
        var saved = await UpdateAsync(target, null, (owned, opened, acquired) =>
        {
            if (!owned.Add(titleId)) { choice = TitleChoice.AlreadyOwned; return; }
            opened.Add(titleId);
            acquired.Add(titleId);
            choice = TitleChoice.Done;
        });
        // The grant is decided inside the evaluation, which logs and answers false when its save fails.
        return saved ? choice : TitleChoice.Failed;
    }

    public async Task<TitleChoice> RevokeAsync(GameClient target, int titleId)
    {
        var name = target.ConnectionInfo.CharacterName;
        if (target.ConnectionInfo.CharacterHandle == 0 || string.IsNullOrEmpty(name)) return TitleChoice.Failed;
        return await _gate.RunAsync(name, async () =>
        {
            await using var db = new TelecasterContext(_options);
            var character = await db.Characters.SingleOrDefaultAsync(c => c.CharacterName == name);
            if (character is null) return TitleChoice.Failed;
            var state = await db.CharacterTitleStates.SingleOrDefaultAsync(s => s.CharacterId == character.Id);
            if (state?.OwnedTitleIds.Contains(titleId) != true) return TitleChoice.NotOwned;
            state.OwnedTitleIds = state.OwnedTitleIds.Where(id => id != titleId).ToArray();
            if (character.MainTitleId == titleId) character.MainTitleId = 0;
            var subs = SubTitlesOf(character);
            for (var slot = 0; slot < subs.Length; slot++)
                if (subs[slot] == titleId) subs[slot] = 0;
            character.SubTitleIds = subs;
            await db.SaveChangesAsync();
            ApplySelection(target, character.MainTitleId, subs);
            return TitleChoice.Done;
        });
    }

    public TitleCatalog Catalog => _catalog;

    public async Task<bool> SelectAsync(GameClient client, int titleId) =>
        await ChooseMainAsync(client, titleId) == TitleChoice.Done;

    public async Task<TitleChoice> ChooseMainAsync(GameClient client, int titleId)
    {
        if (titleId < 0) return TitleChoice.NotOwned;
        var info = client.ConnectionInfo;
        // SetMainTitle: 5 minutes between two changes of a worn main title, its removal included.
        var now = ServerClock.Now;
        if (info.MainTitleId != 0 && info.MainTitleLockedUntil != 0 && unchecked((int)(now - info.MainTitleLockedUntil)) < 0)
            return TitleChoice.CoolingDown;
        await RefreshAsync(client);
        return await ChooseAsync(client, titleId, (character, subs) =>
        {
            // IsUsableTitle: a title worn already, as main or secondary, is not chosen again.
            if (titleId != 0 && (character.MainTitleId == titleId || subs.Contains(titleId))) return TitleChoice.InUse;
            character.MainTitleId = titleId;
            if (titleId != 0) info.MainTitleLockedUntil = Deadline(now);
            return TitleChoice.Done;
        });
    }

    public async Task<TitleChoice> ChooseSubAsync(GameClient client, int slot, int titleId)
    {
        if (slot < 0 || slot >= TitleCatalog.SubTitleCount) return TitleChoice.InvalidSlot;
        if (titleId < 0) return TitleChoice.NotOwned;
        // SetSubTitle: rate 5 at most.
        if (titleId != 0 && _catalog.RateOf(titleId) > TitleCatalog.SubTitleRateLimit) return TitleChoice.RateTooHigh;
        await RefreshAsync(client);
        return await ChooseAsync(client, titleId, (character, subs) =>
        {
            if (titleId != 0 && (character.MainTitleId == titleId || subs.Contains(titleId))) return TitleChoice.InUse;
            subs[slot] = titleId;
            return TitleChoice.Done;
        });
    }

    private Task<TitleChoice> ChooseAsync(GameClient client, int titleId, Func<CharacterEntity, int[], TitleChoice> choose)
    {
        return _gate.RunAsync(client.ConnectionInfo.CharacterName, async () =>
        {
            await using var db = new TelecasterContext(_options);
            var character = await db.Characters.SingleOrDefaultAsync(c => c.CharacterName == client.ConnectionInfo.CharacterName);
            if (character is null) return TitleChoice.Failed;
            var state = await db.CharacterTitleStates.SingleOrDefaultAsync(s => s.CharacterId == character.Id);
            if (titleId != 0 && (state?.OwnedTitleIds.Contains(titleId) != true || !_catalog.IsAvailable(titleId, DateTime.UtcNow)))
                return TitleChoice.NotOwned;
            var subs = SubTitlesOf(character);
            var choice = choose(character, subs);
            if (choice != TitleChoice.Done) return choice;
            character.SubTitleIds = subs;
            await db.SaveChangesAsync();
            ApplySelection(client, character.MainTitleId, subs);
            return TitleChoice.Done;
        });
    }

    private static int[] SubTitlesOf(CharacterEntity character)
    {
        var subs = new int[TitleCatalog.SubTitleCount];
        if (character.SubTitleIds is { } stored) Array.Copy(stored, subs, Math.Min(stored.Length, subs.Length));
        return subs;
    }

    private static uint Deadline(uint now)
    {
        var at = unchecked(now + TitleCatalog.MainTitleCoolTicks);
        return at == 0 ? 1 : at;
    }

    private void ApplySelection(GameClient client, int id, int[] subs)
    {
        var info = client.ConnectionInfo;
        if (info.MainTitleId == id && info.SubTitleIds.AsSpan().SequenceEqual(subs)) return;
        info.MainTitleId = id;
        info.SubTitleIds = subs.ToArray();
        info.TitleEffects = _catalog.GetEffects(id, info.SubTitleIds);
        var result = _stats.Compute(info);
        client.Connection.Send(GameStatPackets.BuildStatInfo(info.CharacterHandle, result.Total,
            StatInfoType.Total));
        info.CharacterMaxHp = (int)result.Total.MaxHp;
        info.CharacterHp = Math.Min(info.CharacterHp, info.CharacterMaxHp);
        info.CharacterMp = Math.Min(info.CharacterMp, (int)result.Total.MaxMp);
        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "max_hp", info.CharacterMaxHp));
        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "max_mp", (int)result.Total.MaxMp));
        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", info.CharacterHp));
        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", info.CharacterMp));
    }
}
