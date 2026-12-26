using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Stats;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>The official damage types that matter to the wear: the swing, the left hand, a skill, a damage over time.</summary>
public enum EtherealHit { Normal, LeftHand, Skill, Periodic }

/// <summary>
/// An item the wear can reach, read from the session rather than the database: a main-slot item of the player with a
/// grade and an ethereal maximum, or a belt equipment card (<c>StructItem::ProcEtherealDurabilityConsumption</c>).
/// </summary>
public readonly record struct EtherealCandidate(long ItemId, int Rank, int Grade, ItemWearType Wear, bool Weapon, bool Belt);

/// <summary>The official ethereal durability rules (<c>GameRule.cpp</c>, <c>StructPlayer/StructSummon/StructItem.cpp</c>).</summary>
public static class EtherealWearRules
{
    /// <summary>
    /// <c>(GetEtherealDurabilityConsumeRate + GetEtherealDurabilityConsumeRateByItem) × base × environment</c>, the rates
    /// in 1/10000 like <c>c_fixed10</c>, with the official integer roundings.
    /// </summary>
    public static int Consumption(int level, int jobClass, bool attacker, int damage, int rank, int grade,
        EtherealHit hit, decimal environment = 1m)
    {
        var rate = ((Math.Max(0, level) * 10L / 3 + 5) / 10 * 100)
            + ((Math.Max(0, damage) * (attacker ? 1L : 20L) + 90) / 100 * 100);
        rate += jobClass switch { 1 => attacker ? 4500 : 500, 2 => attacker ? 2000 : 1500,
            3 => attacker ? 1000 : 5000, 4 => 2500, _ => 0 };
        rate += ((Math.Max(0, rank) * (long)Math.Max(0, rank) * 10 / 2 + 9) / 10 * 500) + Math.Max(0, grade) * 5000L;
        var basis = !attacker ? 98 : hit is EtherealHit.Normal or EtherealHit.LeftHand ? 31 : 51;
        return (int)Math.Clamp(decimal.Truncate(rate * basis / 10000m * environment), 0, int.MaxValue);
    }

    /// <summary>An item whose maximum is not zero and whose durability is: it gives no stats (<c>CalculateStat</c>).</summary>
    public static bool Exhausted(ItemEntity item, IItemMatchCatalog catalog) => Exhausted(BagItem.Of(item), catalog);

    /// <inheritdoc cref="Exhausted(ItemEntity, IItemMatchCatalog)"/>
    public static bool Exhausted(in BagItem item, IItemMatchCatalog catalog) =>
        item.EtherealDurability <= 0 && MaxDurability(item, catalog) > 0;

    /// <summary><c>StructItem::GetMaxEtherealDurability</c>: a creature card's comes from its enhancement.</summary>
    public static int MaxDurability(ItemEntity item, IItemMatchCatalog catalog) => MaxDurability(BagItem.Of(item), catalog);

    private static int MaxDurability(in BagItem item, IItemMatchCatalog catalog) =>
        catalog?.TryGetFields(item.ItemResourceId, out var row) != true ? 0
        : row.Group == ItemGroup.Summoncard ? Math.Max(0, catalog.CardDurability((int)item.Enhance))
        : Math.Max(0, row.Mix?.MaxEtherealDurability ?? 0);

    /// <summary><c>StructItem::AllocItem</c>: a new item starts at its resource's maximum durability and endurance.</summary>
    public static void Initialize(ItemEntity item, IItemMatchCatalog catalog)
    {
        if (catalog?.TryGetFields(item.ItemResourceId, out var row) != true || row.Mix is null) return;
        item.EtherealDurability = MaxDurability(item, catalog);
        item.Endurance = Math.Max(0, row.Mix.Endurance);
    }

    /// <summary>
    /// The player's items the wear can reach: <c>aeRightHand</c>/<c>aeLeftHand</c>/<c>aeArmors</c> (slots 0-11) with a
    /// grade, and the belt's <c>GROUP_EQUIPMENT_ON_BELT</c> cards, grade or not. An item already at 0 is left out.
    /// </summary>
    public static EtherealCandidate[] PlayerCandidates(IEnumerable<ItemEntity> items, IReadOnlyCollection<long> belt,
        IItemMatchCatalog catalog)
    {
        if (catalog is null || items is null) return Array.Empty<EtherealCandidate>();
        var result = new List<EtherealCandidate>();
        foreach (var item in items)
        {
            if (item.EtherealDurability <= 0 || !catalog.TryGetFields(item.ItemResourceId, out var fields)
                || fields.Mix is not { MaxEtherealDurability: > 0 } mix) continue;
            var onBelt = belt?.Contains(item.Id) == true && fields.Group == ItemGroup.EquipmentOnBelt;
            if (onBelt || mix.Grade > 0 && ItemWearRules.IsWornByPlayer(item) && (int)item.WearInfo is >= 0 and <= 11)
                result.Add(new EtherealCandidate(item.Id, fields.Rank, mix.Grade, item.WearInfo,
                    SkillWeaponGate.IsWeapon(fields.Class), onBelt));
        }

        return result.ToArray();
    }

    /// <summary>A summon's worn items the wear can reach (<c>StructSummon::m_anWear</c>), any slot.</summary>
    public static EtherealCandidate[] SummonCandidates(CreatureCard card, IItemMatchCatalog catalog)
    {
        if (catalog is null || card is null) return Array.Empty<EtherealCandidate>();
        var result = new List<EtherealCandidate>();
        foreach (var worn in card.Equipment)
        {
            if (worn.Exhausted || !catalog.TryGetFields(worn.ResourceId, out var fields)
                || fields.Mix is not { MaxEtherealDurability: > 0, Grade: > 0 } mix) continue;
            result.Add(new EtherealCandidate(worn.ItemId, fields.Rank, mix.Grade, (ItemWearType)worn.Slot,
                SkillWeaponGate.IsWeapon(fields.Class), false));
        }

        return result.ToArray();
    }

    /// <summary>
    /// What one hit takes from each candidate. The attacker wears its right hand (the left on a left-hand swing) and a
    /// summon its weapons; the target wears what is not a weapon, plus the belt cards.
    /// </summary>
    public static IEnumerable<(long ItemId, int Loss)> Losses(IEnumerable<EtherealCandidate> gear, bool attacker,
        EtherealHit hit, bool summon, int level, int jobClass, int damage, decimal environment)
    {
        foreach (var item in gear)
        {
            if (attacker)
            {
                if (item.Belt || !item.Weapon) continue;
                if (!summon && item.Wear != (hit == EtherealHit.LeftHand ? ItemWearType.Shield : ItemWearType.Weapon)) continue;
            }
            else if (!item.Belt && (item.Weapon || !summon && (int)item.Wear is < 1 or > 11))
            {
                continue;
            }

            var loss = Consumption(level, jobClass, attacker, damage, item.Rank, item.Grade, hit, environment);
            if (loss > 0) yield return (item.ItemId, loss);
        }
    }
}

/// <summary>Worn items changed outside an equip: effects, weapon and passives again, both stat packets and the maxima.</summary>
public static class EquipmentStatRefresh
{
    public static void Send(GameClient client, IStatService stats, IReadOnlyList<ItemEntity> carried)
    {
        if (stats is null) return;
        var info = client.ConnectionInfo;
        var beforeSkills = Belt.BeltRules.ActiveAddedSkills(info);
        stats.RefreshEquipment(info, carried);
        SendStats(client, stats);
        var afterSkills = Belt.BeltRules.ActiveAddedSkills(info);
        var addedDelta = Belt.BeltRules.DiffAddedSkills(beforeSkills, afterSkills);
        if (info.CharacterHandle != 0 && addedDelta.Count > 0)
        {
            client.Connection.Send(GameCharacterPackets.BuildAddedSkillList(info.CharacterHandle, addedDelta));
        }
    }

    /// <summary>The same frames for a session whose equipment is already up to date.</summary>
    public static void SendStats(GameClient client, IStatService stats)
    {
        var info = client.ConnectionInfo;
        var result = stats.Compute(info);
        if (result.Total is null) return;
        client.Connection.Send(GameStatPackets.BuildStatInfo(info.CharacterHandle, result.Total, StatInfoType.Total));
        client.Connection.Send(GameStatPackets.BuildStatInfo(info.CharacterHandle, result.ByItem, StatInfoType.ByItem));
        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "max_hp", (int)result.Total.MaxHp));
        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "max_mp", (int)result.Total.MaxMp));
        client.Connection.Send(GameStatPackets.BuildProperty(info.CharacterHandle, "max_chaos", CombatRewards.ChaosCapacity(result.Total.MaxChaos)));
    }
}

public interface IEtherealWear
{
    void Hit(GameClient player, bool attacker, int damage, EtherealHit hit = EtherealHit.Normal, CreatureCard summon = null,
        bool competing = false);

    /// <summary>A skill has completed: the stones of the hands that cast it wear.</summary>
    void SkillUsed(GameClient player, CreatureCard summon = null) { }

    /// <summary>Completes when the losses pending for this player are written (before a save).</summary>
    Task FlushAsync(GameClient player);
}

/// <summary>
/// The wear runs on every hit, so it is judged in memory (<see cref="ConnectionInfo.EtherealGear"/>, a summon's card) and
/// the losses are summed per item; one write per player is in flight at a time, under the inventory gate shared with
/// crafts, equipment changes and repairs, and it takes everything summed meanwhile.
/// </summary>
public sealed class EtherealWear : IEtherealWear
{
    private readonly ICharacterService _characters;
    private readonly IItemMatchCatalog _items;
    private readonly IStatService _stats;
    private readonly ICreatureEvents _creatures;
    private readonly Dictionary<int, JobWearFields> _jobs;
    private readonly Dictionary<GameClient, Pending> _pending = new();
    private readonly System.Threading.Lock _lock = new();

    private sealed class Pending
    {
        public readonly Dictionary<long, int> Losses = new();
        public readonly Dictionary<long, int> Stones = new();
        public string Character;
        public Task Flush = Task.CompletedTask;
        public bool Running;
    }

    /// <summary>Half a point of endurance: under it the wear of the stones stays in the session, a swing not being worth a write.</summary>
    private const int StoneBatch = SoulstoneEndurance.Point / 2;

    public EtherealWear(ICharacterService characters, IItemMatchCatalog items, IJobResourceRepository jobs,
        IStatService stats = null, ICreatureEvents creatures = null)
    {
        _characters = characters; _items = items; _stats = stats; _creatures = creatures;
        _jobs = (jobs.GetWearFields() ?? Array.Empty<JobWearFields>()).GroupBy(j => j.Job).ToDictionary(g => g.Key, g => g.First());
    }

    public void Hit(GameClient player, bool attacker, int damage, EtherealHit hit = EtherealHit.Normal, CreatureCard summon = null,
        bool competing = false)
    {
        var info = player.ConnectionInfo;
        if (damage <= 0 || info.CharacterHandle == 0) return;
        if (hit != EtherealHit.Skill || !attacker)
        {
            WearStones(player, summon, slot => SoulstoneEndurance.Reaches(slot, attacker, hit),
                attacker ? SoulstoneEndurance.PerSwing : SoulstoneEndurance.PerHitTaken);
        }

        EtherealCandidate[] gear;
        if (summon is null)
        {
            gear = info.EtherealGear as EtherealCandidate[] ?? info.EtherealGear.ToArray();
        }
        else
        {
            lock (info.SummonLock) gear = EtherealWearRules.SummonCandidates(summon, _items);
        }

        if (gear.Length == 0) return;

        // The summon follows its master's situation (StructSummon::ProcEtherealDurabilityConsumption).
        var environment = competing ? 0.05m : info.PkMode || info.TurnOffPkAt != 0 ? 2m : 1m;
        var level = summon?.Level ?? info.CharacterLevel;
        var jobClass = summon is null && _jobs.TryGetValue(info.CharacterJob, out var job) && job.JobDepth != 0 ? job.JobClass : 0;
        var losses = EtherealWearRules.Losses(gear, attacker, hit, summon is not null, level, jobClass, damage, environment).ToArray();
        if (losses.Length == 0) return;

        lock (_lock) Enqueue(player, pending => pending.Losses, losses);
    }

    public void SkillUsed(GameClient player, CreatureCard summon = null) => WearStones(player, summon,
        slot => slot is ItemWearType.Weapon or ItemWearType.Shield, SoulstoneEndurance.PerSkill);

    private void WearStones(GameClient player, CreatureCard summon, Func<ItemWearType, bool> reaches, int loss)
    {
        var info = player.ConnectionInfo;
        long[] items;
        if (summon is null)
        {
            items = info.WornItems.Where(item => item.Endurance > 0 && reaches(item.WearInfo) && SoulstoneEndurance.HasStone(item))
                .Select(item => item.Id).ToArray();
        }
        else
        {
            lock (info.SummonLock)
                items = summon.Equipment.Where(worn => worn.Worn.Endurance > 0 && reaches((ItemWearType)worn.Slot)
                    && worn.Worn.Sockets?.Any(code => code != 0) == true).Select(worn => worn.ItemId).ToArray();
        }

        if (items.Length == 0) return;
        lock (_lock)
        {
            foreach (var id in items)
            {
                var total = info.StoneWear.GetValueOrDefault(id) + loss;
                info.StoneWear[id] = total;
                if (total < StoneBatch) continue;
                info.StoneWear.Remove(id);
                Enqueue(player, pending => pending.Stones, new[] { (id, total) });
            }
        }
    }

    /// <summary>Adds losses to the pending ones and starts the write if none runs; called under the lock.</summary>
    private void Enqueue(GameClient player, Func<Pending, Dictionary<long, int>> kind, IEnumerable<(long ItemId, int Loss)> losses)
    {
        var name = player.ConnectionInfo.CharacterName;
        if (!_pending.TryGetValue(player, out var pending) || pending.Character != name)
        {
            if (pending is { Running: true }) return; // the previous character's write still runs: drop this hit
            _pending[player] = pending = new Pending { Character = name };
        }

        var totals = kind(pending);
        foreach (var (id, loss) in losses)
            totals[id] = (int)Math.Min(int.MaxValue, (long)totals.GetValueOrDefault(id) + loss);
        if (!pending.Running)
        {
            pending.Running = true;
            pending.Flush = FlushLoopAsync(player, pending);
        }
    }

    public Task FlushAsync(GameClient player)
    {
        lock (_lock)
        {
            var stones = player.ConnectionInfo.StoneWear;
            if (stones.Count > 0)
            {
                Enqueue(player, pending => pending.Stones, stones.Select(entry => (entry.Key, entry.Value)).ToArray());
                stones.Clear();
            }

            return _pending.TryGetValue(player, out var pending) ? pending.Flush : Task.CompletedTask;
        }
    }

    private async Task FlushLoopAsync(GameClient player, Pending pending)
    {
        await Task.Yield();
        while (true)
        {
            Dictionary<long, int> batch, stones;
            lock (_lock)
            {
                if (pending.Losses.Count == 0 && pending.Stones.Count == 0)
                {
                    pending.Running = false;
                    if (_pending.TryGetValue(player, out var current) && current == pending) _pending.Remove(player);
                    return;
                }

                batch = new Dictionary<long, int>(pending.Losses);
                pending.Losses.Clear();
                stones = new Dictionary<long, int>(pending.Stones);
                pending.Stones.Clear();
            }

            if (batch.Count > 0) await WriteAsync(player, pending.Character, batch);
            if (stones.Count > 0) await WriteStonesAsync(player, pending.Character, stones);
        }
    }

    private async Task WriteStonesAsync(GameClient player, string name, IReadOnlyDictionary<long, int> batch)
    {
        try
        {
            var changed = await _characters.ConsumeEnduranceAsync(name, batch.Keys.ToArray(), item =>
                item.WearInfo != ItemWearType.None ? batch.GetValueOrDefault(item.Id) : 0);
            var info = player.ConnectionInfo;
            if (changed.Count == 0 || info.CharacterName != name) return;

            // GetDecreasedEndurancePoint: the client is told when a whole point is gone.
            var shown = changed.Where(entry => SoulstoneEndurance.Points(entry.Item.Endurance) != SoulstoneEndurance.Points(entry.Before))
                .Select(entry => entry.Item).ToArray();
            if (shown.Length > 0)
                foreach (var frame in GameCharacterPackets.BuildInventory(shown)) player.Connection.Send(frame);
            if (changed.Any(entry => entry.Item.Endurance == 0))
            {
                _creatures?.EquipmentDurabilityChanged(player, changed.Select(entry => entry.Item).ToArray());
                EquipmentStatRefresh.Send(player, _stats, await _characters.GetCarriedItemsAsync(name));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not persist the wear of the soulstones of {Character}", name);
        }
    }

    private async Task WriteAsync(GameClient player, string name, IReadOnlyDictionary<long, int> batch)
    {
        try
        {
            var belt = player.ConnectionInfo.BeltItemIds;
            // An item taken off between the hit and the write is no longer worn: it keeps its durability.
            var changed = await _characters.ConsumeEtherealAsync(name, batch.Keys.ToArray(), item =>
                item.WearInfo != ItemWearType.None || belt.Contains(item.Id) ? batch.GetValueOrDefault(item.Id) : 0);
            if (changed.Count == 0 || player.ConnectionInfo.CharacterName != name) return;

            // SendItemMessage for each item worn down.
            foreach (var frame in GameCharacterPackets.BuildInventory(changed.ToArray())) player.Connection.Send(frame);
            if (changed.Any(item => item.EtherealDurability == 0))
            {
                // A newly exhausted item gives nothing any more: CalculateStat.
                _creatures?.EquipmentDurabilityChanged(player, changed);
                EquipmentStatRefresh.Send(player, _stats, await _characters.GetCarriedItemsAsync(name));
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not persist ethereal wear for {Character}", name);
        }
    }
}
