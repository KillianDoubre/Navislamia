using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Dungeons;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Jobs;

namespace Navislamia.Game.Services;

/// <summary>
/// What the effects of an item will do, judged before anything is spent. <paramref name="Commit"/> runs once the item is
/// gone and gives it back when it answers false; <paramref name="After"/> runs after the use was acknowledged.
/// </summary>
public sealed record ItemEffectPlan(ResultCode Refusal, Func<Task<bool>> Commit = null, Func<Task> After = null, long Gold = 0)
{
    public static readonly ItemEffectPlan Nothing = new(ResultCode.Success);
    public static ItemEffectPlan Refused(ResultCode code) => new(code);
}

public interface IItemEffectService
{
    /// <summary>The effects of <c>onItemUseEffect</c> that touch the player's account, name, job, look or place.</summary>
    Task<ItemEffectPlan> PlanAsync(GameClient client, ItemUseFields fields, uint target, string parameter);

    /// <summary>The scroll that started a taming (<c>CREATURE_TAMING</c> with <c>m_hCastItem</c>) could not be spent.</summary>
    void AbandonTaming(GameClient client);
}

/// <summary><c>StructCreature::onItemUseEffect</c> (<c>StructCreature.cpp</c>) for the effects <see cref="ItemUseService"/> does not apply itself.</summary>
public sealed class ItemEffectService : IItemEffectService
{
    /// <summary>The Lua of an item's <c>script_text</c>, and the tickets whose <c>on_use_item</c> opens a window.</summary>
    public const string MasterResetScript = "item_skill_reset()";
    public const string ResetCountScript = "Skill_reset_count_init()";
    public const string UseItemScript = "on_use_item";
    public const int StorageTicket = 608410, AuctionTicket = 608411, BoostChipTicket = 608412;
    public const string BoostChipMarket = "boost_chip";

    /// <summary>What the Item Shop coupons credit: their tooltip's amount, the resource carrying none.</summary>
    public const long CouponPoints = 100;

    private const byte AuctionWindowDialogType = 4;
    private const short EventMapLocationType = 7, SecretDungeonLocationType = 12;

    private readonly ICharacterService _characters;
    private readonly ISkillCastService _states;
    private readonly IStatService _stats;
    private readonly Stats.IStateCatalog _stateCatalog;
    private readonly IWarpService _warp;
    private readonly IPlayerVisibilityService _players;
    private readonly DungeonRooms _rooms;
    private readonly DungeonCatalog _dungeons;
    private readonly Huntaholic.IHuntaholicCatalog _huntaholic;
    private readonly Deathmatch.IDeathmatchCatalog _deathmatch;
    private readonly IPkFieldService _places;
    private readonly IJobChangeService _jobs;
    private readonly Creatures.ICreatureService _creatures;
    private readonly ItemShop.IItemShopService _shop;
    private readonly IStorageService _storage;
    private readonly IMarketService _markets;
    private readonly Auction.IAuctionCatalog _names;
    private readonly CharacterRenamer _renamer;
    private readonly IHiddenVillagePassService _pass;
    private readonly Random _random;

    private readonly System.Threading.Lock _worldStateLock = new();
    private readonly Dictionary<int, uint> _worldStateReadyAt = new();

    public ItemEffectService(ICharacterService characters, ISkillCastService states, IStatService stats,
        Stats.IStateCatalog stateCatalog, IWarpService warp, IPlayerVisibilityService players,
        DungeonRooms rooms = null, DungeonCatalog dungeons = null, Huntaholic.IHuntaholicCatalog huntaholic = null,
        Deathmatch.IDeathmatchCatalog deathmatch = null, IPkFieldService places = null, IJobChangeService jobs = null,
        Creatures.ICreatureService creatures = null, ItemShop.IItemShopService shop = null, IStorageService storage = null,
        IMarketService markets = null, Auction.IAuctionCatalog names = null, Auction.IAuctionService auctions = null,
        Party.IPartyService parties = null, Guilds.IGuildService guilds = null, Friends.IFriendService friends = null,
        Random random = null, IHiddenVillagePassService pass = null)
    {
        _pass = pass;
        _characters = characters;
        _states = states;
        _stats = stats;
        _stateCatalog = stateCatalog;
        _warp = warp;
        _players = players;
        _rooms = rooms;
        _dungeons = dungeons;
        _huntaholic = huntaholic;
        _deathmatch = deathmatch;
        _places = places;
        _jobs = jobs;
        _creatures = creatures;
        _shop = shop;
        _storage = storage;
        _markets = markets;
        _names = names;
        _renamer = new CharacterRenamer(characters, auctions, parties, guilds, friends);
        _random = random ?? Random.Shared;
    }

    public void AbandonTaming(GameClient client) => _creatures?.AbandonTaming(client);

    public async Task<ItemEffectPlan> PlanAsync(GameClient client, ItemUseFields fields, uint target, string parameter)
    {
        var slots = ItemEffects.Slots(fields).ToArray();
        var gold = 0L;
        Func<Task<bool>> commit = null;
        Func<Task> after = null;
        foreach (var slot in slots)
        {
            var plan = await PlanSlotAsync(client, fields, slots, slot, target, parameter ?? string.Empty);
            if (plan.Refusal != ResultCode.Success) return plan;
            gold += plan.Gold;
            if (plan.Commit is not null) commit = Then(commit, plan.Commit);
            if (plan.After is not null) after = Then(after, plan.After);
        }

        if (fields.Script is not null)
        {
            var script = await PlanScriptAsync(client, fields, slots.Length > 0);
            if (script.Refusal != ResultCode.Success) return script;
            if (script.Commit is not null) commit = Then(commit, script.Commit);
            if (script.After is not null) after = Then(after, script.After);
        }

        return new ItemEffectPlan(ResultCode.Success, commit, after, gold);
    }

    private static Func<Task<bool>> Then(Func<Task<bool>> first, Func<Task<bool>> second) =>
        first is null ? second : async () => await first() && await second();

    private static Func<Task> Then(Func<Task> first, Func<Task> second) => first is null ? second : async () =>
    {
        await first();
        await second();
    };

    private async Task<ItemEffectPlan> PlanSlotAsync(GameClient client, ItemUseFields fields, ItemEffectSlot[] slots,
        ItemEffectSlot slot, uint target, string parameter)
    {
        switch (slot.Effect)
        {
            case ItemEffectInstant.IncStamina:
                return Later(() => AddStamina(client, (int)slot.Var1));
            case ItemEffectInstant.IncGold:
                return ItemEffectPlan.Nothing with { Gold = Draw(slot) };
            case ItemEffectInstant.IncHuntaholicPoint:
                var points = Draw(slot);
                return Later(() => client.Connection.Send(GameStatPackets.BuildProperty(client.ConnectionInfo.CharacterHandle,
                    "huntaholicpoint", client.ConnectionInfo.AddHuntaholicPoint(points))));
            case ItemEffectInstant.AddState:
                return ItemEffectPlan.Refused(fields.StateId is > 0 && fields.StateTime > 0
                    ? CheckState(client.ConnectionInfo, (int)fields.StateId.Value) : ResultCode.NotActable);
            case ItemEffectInstant.AddStateEx:
                var check = CheckState(client.ConnectionInfo, (int)slot.Var1);
                return check != ResultCode.Success ? ItemEffectPlan.Refused(check)
                    : Later(() => _states.ApplyState(client, (int)slot.Var1, (int)slot.Var2, ServerClock.FromSeconds(fields.StateTime)));
            case ItemEffectInstant.ResetSkill:
                var both = slots.Any(s => s.Effect == ItemEffectInstant.ResetJob);
                return PlanReset(client, both ? ItemReset.SkillsAndJob : ItemReset.Skills, (int)slot.Var1);
            case ItemEffectInstant.ResetJob:
                // Judged and done with the skills when the item carries both effects.
                return slots.Any(s => s.Effect == ItemEffectInstant.ResetSkill)
                    ? ItemEffectPlan.Nothing : PlanReset(client, ItemReset.Job, (int)slot.Var1);
            case ItemEffectInstant.RenameSummon:
                var renamable = _creatures?.CheckRenameByItem(client, target, parameter) ?? ResultCode.NotActable;
                return renamable != ResultCode.Success ? ItemEffectPlan.Refused(renamable)
                    : new ItemEffectPlan(ResultCode.Success, () => _creatures.RenameByItemAsync(client, target, parameter));
            case ItemEffectInstant.ResetSummonSkill:
                return PlanSummonReset(client, target);
            case ItemEffectInstant.RenameCharacter:
                var keepListed = slot.Var1 == 0;
                return !await _renamer.CheckAsync(client, parameter) ? ItemEffectPlan.Refused(ResultCode.Unknown)
                    : new ItemEffectPlan(ResultCode.Success, () => _renamer.RenameAsync(client, parameter, byItem: true, keepListed));
            case ItemEffectInstant.WarpToPlayer:
                var refusal = CheckWarpTo(client, parameter, slot.Var2 != 0, tell: true, out _);
                return refusal != ResultCode.Success ? ItemEffectPlan.Refused(refusal)
                    : new ItemEffectPlan(ResultCode.Success, null, () => WarpToAsync(client, parameter, slot.Var2 != 0));
            case ItemEffectInstant.AddCash:
                return PlanCoupon(client, slot.Var1 > 0 ? (long)slot.Var1 : CouponPoints);
            case ItemEffectInstant.HairDyeing:
                return PlanHair(client, null, ((int)slot.Var1, (int)slot.Var2), onlyChange: slots.All(s => s.Effect != ItemEffectInstant.SetHairStyle));
            case ItemEffectInstant.SetHairStyle:
                return PlanHair(client, (int)slot.Var1, null, onlyChange: slots.All(s => s.Effect != ItemEffectInstant.HairDyeing));
            case ItemEffectInstant.HiddenVillagePass:
                return _pass is null || _pass.SecondsOf((int)fields.Id) == 0 ? ItemEffectPlan.Refused(ResultCode.NotActable)
                    : new ItemEffectPlan(ResultCode.Success, () => _pass.ExtendAsync(client, (int)fields.Id));
            case ItemEffectInstant.CastWorldState:
                return PlanWorldState(client, fields, (int)slot.Var1);
            default:
                return ItemEffects.IsApplied(slot.Effect) ? ItemEffectPlan.Nothing : ItemEffectPlan.Refused(ResultCode.NotActable);
        }
    }

    private static ItemEffectPlan Later(Action action) => new(ResultCode.Success, null, () =>
    {
        action();
        return Task.CompletedTask;
    });

    private long Draw(ItemEffectSlot slot)
    {
        var low = (long)Math.Min(slot.Var1, slot.Var2);
        return Math.Max(0, _random.NextInt64(low, (long)Math.Max(slot.Var1, slot.Var2) + 1));
    }

    private async Task<ItemEffectPlan> PlanScriptAsync(GameClient client, ItemUseFields fields, bool hasEffects)
    {
        var info = client.ConnectionInfo;
        switch (fields.Script)
        {
            case MasterResetScript:
                var reset = PlanReset(client, ItemReset.MasterSkills, JobChangeRules.MasterDepth);
                return reset with { After = () => Say(client, "@90604808") };
            case ResetCountScript:
                // A counter already at zero would spend the item for nothing.
                return SkillResetRules.ResetCount(await _characters.GetFlagsAsync(info.CharacterName)) == 0
                    ? ItemEffectPlan.Refused(ResultCode.NotActable)
                    : new ItemEffectPlan(ResultCode.Success,
                        () => _characters.RemoveFlagAsync(info.CharacterName, SkillResetRules.ResetCountFlag),
                        () => Say(client, "@90604807"));
            case UseItemScript when fields.Id == StorageTicket && _storage is not null:
                return new ItemEffectPlan(ResultCode.Success, null, () => _storage.OpenAsync(client));
            case UseItemScript when fields.Id == AuctionTicket:
                return Later(() => client.Connection.Send(GameNpcDialogPackets.BuildDialog(info.CharacterHandle, "Auction",
                    string.Empty, Array.Empty<Navislamia.Configuration.Options.NpcDialogMenuEntry>(), AuctionWindowDialogType)));
            case UseItemScript when fields.Id == BoostChipTicket && _markets is not null:
                return Later(() => OpenMarket(client));
            default:
                return ItemEffectPlan.Refused(hasEffects ? ResultCode.Success : ResultCode.NotActable);
        }
    }

    private void OpenMarket(GameClient client)
    {
        var info = client.ConnectionInfo;
        info.ClearNpcDialog();
        if (!_markets.OpenWithoutNpc(client, BoostChipMarket)) return;
        info.OpenMarketName = BoostChipMarket;
        info.CarriesMarket = true;
    }

    private static Task Say(GameClient client, string text)
    {
        client.Connection.Send(GameChatPackets.BuildChat("@SCRIPT", Props.TownTeleportRules.ChatNpc, text));
        return Task.CompletedTask;
    }

    /// <summary><c>StructPlayer::AddStamina</c>: never above the maximum, and a stamina already above it stays.</summary>
    private void AddStamina(GameClient client, int amount)
    {
        var info = client.ConnectionInfo;
        var max = (int)_stats.Compute(info).Total.MaxStamina;
        int stamina;
        lock (info.ProgressLock)
        {
            stamina = info.CharacterStamina = Math.Max(info.CharacterStamina, (int)Math.Min(max, (long)info.CharacterStamina + amount));
        }

        client.Connection.Send(GameStatPackets.BuildProperty(info.CharacterHandle, "stamina", stamina));
    }

    /// <summary>
    /// The refusals of <c>ADD_STATE</c>: an unknown state, a mount where none may be ridden, a stamina or super saver
    /// already running.
    /// </summary>
    private ResultCode CheckState(ConnectionInfo info, int stateId)
    {
        if (_stateCatalog?.Exists(stateId) != true) return ResultCode.NotActable;
        if (_stateCatalog.TryGetRiding(stateId, out _))
        {
            var (x, y) = info.PositionAt(ServerClock.Now);
            if (info.RideHandle != 0 || Riding.ItemRiding.IsRiding(info)
                || !Riding.ItemRiding.IsMountablePlace(x, y, _places?.LocationType(info) ?? (short)0))
            {
                return ResultCode.AccessDenied;
            }
        }

        if (ItemEffects.IsStaminaSaver(stateId)) return Carries(ItemEffects.IsStaminaSaver) ? ResultCode.AlreadyStaminaSaved : ResultCode.Success;
        return ItemEffects.IsSuperSaver(stateId) && Carries(ItemEffects.IsSuperSaver) ? ResultCode.AlreadySuperSaver : ResultCode.Success;

        bool Carries(Predicate<int> saver)
        {
            lock (info.BuffLock) return info.ActiveBuffs.Exists(buff => saver(buff.StateId));
        }
    }

    private ItemEffectPlan PlanReset(GameClient client, ItemReset reset, int minDepth) =>
        _jobs?.CanResetByItem(client, reset, minDepth) != true
            ? ItemEffectPlan.Refused(ResultCode.AccessDenied)
            : new ItemEffectPlan(ResultCode.Success, () => _jobs.ResetByItemAsync(client, reset, minDepth));

    private ItemEffectPlan PlanSummonReset(GameClient client, uint target)
    {
        if (_creatures?.FindOwnSummonOut(client, target) is not { Skills.Count: > 0 } card)
        {
            return ItemEffectPlan.Refused(ResultCode.AccessDenied);
        }

        return new ItemEffectPlan(ResultCode.Success, async () =>
            (await _creatures.ResetSummonSkillsAsync(client, card)).Status == Creatures.SummonSkillResetStatus.Reset);
    }

    private ItemEffectPlan PlanCoupon(GameClient client, long points) => _shop?.Enabled != true
        ? ItemEffectPlan.Refused(ResultCode.NotActable)
        : new ItemEffectPlan(ResultCode.Success, async () =>
        {
            var balance = await _shop.AddPointsAsync(client.ConnectionInfo.AccountId, points);
            if (balance is null) return false;
            client.Connection.Send(GameChatPackets.BuildChat("@SYSTEM", (byte)ChatType.System,
                $"Item Shop points: {ItemShop.ItemShopPages.Points(balance.Value)}"));
            return true;
        });

    /// <summary>
    /// <c>HAIR_DYEING</c> and <c>SET_HAIR_STYLE</c>: the look already worn is refused, the new one is saved and
    /// <c>TS_SC_HAIR_INFO</c> (220) goes to everyone who sees the player.
    /// </summary>
    private ItemEffectPlan PlanHair(GameClient client, int? style, (int Index, int Rgb)? color, bool onlyChange)
    {
        var info = client.ConnectionInfo;
        if (info.Appearance is not { } look || style is <= 0) return ItemEffectPlan.Refused(ResultCode.NotActable);
        var sameStyle = style is null || look.HairId == (uint)style.Value;
        var sameColor = color is null || (look.HairColorIndex == (uint)color.Value.Index && look.HairColorRgb == (uint)color.Value.Rgb);
        if (onlyChange && sameStyle && sameColor) return ItemEffectPlan.Refused(ResultCode.AccessDenied);
        return new ItemEffectPlan(ResultCode.Success, async () =>
        {
            var worn = info.Appearance;
            var hair = (Id: style ?? (int)worn.HairId, Index: color?.Index ?? (int)worn.HairColorIndex, Rgb: color?.Rgb ?? (int)worn.HairColorRgb);
            if (!await _characters.SaveHairAsync(info.CharacterName, hair.Id, hair.Index, hair.Rgb)) return false;
            info.Appearance = worn.WithHair((uint)hair.Id, (uint)hair.Index, (uint)hair.Rgb);
            client.SendToSelfAndObservers(GameCharacterPackets.BuildHairInfo(info.CharacterHandle, (uint)hair.Id, hair.Index, hair.Rgb));
            return true;
        });
    }

    /// <summary><c>StructPlayer::CastWorldState</c>: a blessing of the whole server, one at a time per state.</summary>
    private ItemEffectPlan PlanWorldState(GameClient client, ItemUseFields fields, int cooldownSeconds)
    {
        var state = (int)(fields.StateId ?? 0);
        if (_stateCatalog?.Exists(state) != true || _players?.Registry is not { } registry || fields.StateTime <= 0)
        {
            return ItemEffectPlan.Refused(ResultCode.NotActable);
        }

        if (Remaining(ServerClock.Now) is > 0 and var left) return Cooling(left);
        return new ItemEffectPlan(ResultCode.Success, () =>
        {
            var now = ServerClock.Now;
            lock (_worldStateLock)
            {
                // Two players can hold one each: the second one keeps its own.
                if (Remaining(now) is > 0 and var wait)
                {
                    Cooling(wait);
                    return Task.FromResult(false);
                }

                _worldStateReadyAt[state] = unchecked(now + ServerClock.FromSeconds(cooldownSeconds));
            }

            var name = _names?.TryGetItem(fields.Id, out var item) == true ? item.NameId : 0;
            var line = GameChatPackets.BuildChat("@NOTICE", (byte)ChatType.Notice,
                $"@2932\v#@avatar_name@#\v{client.ConnectionInfo.CharacterName}\v#@use_item_name@#\v@{name}");
            foreach (var player in registry.Clients)
            {
                player.Connection.Send(line);
                _states.ApplyWorldState(player, state, fields.StateLevel, ServerClock.FromSeconds(fields.StateTime));
            }

            return Task.FromResult(true);
        });

        int Remaining(uint now)
        {
            lock (_worldStateLock)
            {
                return _worldStateReadyAt.TryGetValue(state, out var readyAt)
                    ? Math.Max(0, unchecked((int)(readyAt - now))) / (int)ServerClock.TicksPerSecond : 0;
            }
        }

        ItemEffectPlan Cooling(int seconds)
        {
            client.Connection.Send(GameChatPackets.BuildChat("@SYSTEM", (byte)ChatType.Item,
                $"@2931\v#@world_buff_cooltime@#\v{seconds / 60}:{seconds % 60}"));
            return ItemEffectPlan.Refused(ResultCode.CoolTime);
        }
    }

    /// <summary>
    /// <c>WARP_TO_PLAYER</c>: a companion of the party, the guild or the alliance, in a place anybody may walk into.
    /// </summary>
    private ResultCode CheckWarpTo(GameClient client, string name, bool intoSecretDungeon, bool tell, out GameClient target)
    {
        var info = client.ConnectionInfo;
        target = string.IsNullOrEmpty(name) ? null : _players?.Registry.Clients.FirstOrDefault(player =>
            player.ConnectionInfo.CharacterHandle != 0
            && string.Equals(player.ConnectionInfo.CharacterName, name, StringComparison.OrdinalIgnoreCase));
        if (target is null || ReferenceEquals(target, client)) return ResultCode.AccessDenied;
        var other = target.ConnectionInfo;
        var companions = (info.PartyId is { } party && party == other.PartyId) || (info.GuildId is > 0 && info.GuildId == other.GuildId)
                         || Guilds.GuildRules.SameAlliance(info, other);
        if (!companions) return ResultCode.AccessDenied;

        var place = _places?.LocationType(other) ?? 0;
        if (other.LocationId is 130100 or 130101 or 130107) return ResultCode.TargetInSecroute;
        if (_rooms?.RoomOf(target) is { } room)
        {
            return room.Key.Kind == DungeonRoomKind.Instance ? ResultCode.TargetInInstanceDungeon : ResultCode.TargetInSiegeOrRaid;
        }

        if (place == SecretDungeonLocationType && !intoSecretDungeon) return ResultCode.TargetInSecretDungeon;
        if (place == EventMapLocationType) return ResultCode.TargetInEventMap;
        var (x, y) = other.PositionAt(ServerClock.Now);
        if (_deathmatch?.IsInDeathmatch(x, y) == true) return ResultCode.TargetInDeathmatch;
        if (_huntaholic?.GetHuntaholicId(x, y) is > 0) return ResultCode.TargetInHuntaholic;

        var dungeon = _dungeons?.Dungeons.Values.FirstOrDefault(d => d.CellX == (int)(x / 16128) && d.CellY == (int)(y / 16128));
        if (dungeon is null || info.CharacterLevel >= Math.Max(1, dungeon.Level - 40)) return ResultCode.Success;
        if (tell)
        {
            var line = GameChatPackets.BuildChat("@NOTICE", (byte)ChatType.Notice, $"@563\v#@player_name@#\v{info.CharacterName}");
            client.Connection.Send(line);
            target.Connection.Send(line);
        }

        return ResultCode.AccessDenied;
    }

    private Task WarpToAsync(GameClient client, string name, bool intoSecretDungeon)
    {
        // The item went through the database meanwhile: the companion may have entered a room, or left.
        if (CheckWarpTo(client, name, intoSecretDungeon, tell: false, out var target) == ResultCode.Success)
        {
            var (x, y) = target.ConnectionInfo.PositionAt(ServerClock.Now);
            _warp.Warp(client, x, y, target.ConnectionInfo.Layer);
        }

        return Task.CompletedTask;
    }
}

/// <summary>One effect slot of a consumable.</summary>
public readonly record struct ItemEffectSlot(ItemEffectInstant Effect, decimal Var1, decimal Var2);

public static class ItemEffects
{
    public static IEnumerable<ItemEffectSlot> Slots(ItemUseFields fields)
    {
        foreach (var (types, first, second) in new[] { (fields.BaseTypes, fields.BaseVar1, fields.BaseVar2),
                     (fields.OptTypes, fields.OptVar1, fields.OptVar2) })
        {
            for (var i = 0; i < (types?.Length ?? 0); i++)
            {
                if (types[i] != 0) yield return new ItemEffectSlot((ItemEffectInstant)types[i], At(first, i), At(second, i));
            }
        }

        static decimal At(decimal[] values, int index) => values is not null && index < values.Length ? values[index] : 0m;
    }

    /// <summary>The effects <see cref="ItemUseService"/> and the pet service apply themselves.</summary>
    public static bool IsApplied(ItemEffectInstant effect) => effect is ItemEffectInstant.IncHp or ItemEffectInstant.IncMp
        or ItemEffectInstant.IncHpPercent or ItemEffectInstant.IncMpPercent or ItemEffectInstant.Skill
        or ItemEffectInstant.ToggleState or ItemEffectInstant.AddImmoralPoint or ItemEffectInstant.SetImmoralPoint
        or ItemEffectInstant.WarpToSpecialPosition or ItemEffectInstant.GenerateItem or ItemEffectInstant.Recall
        or ItemEffectInstant.SummonPet or ItemEffectInstant.RenamePet;

    /// <summary>The effects <see cref="ItemEffectService"/> carries out.</summary>
    public static bool NeedsService(ItemEffectInstant effect) => effect != ItemEffectInstant.AddState && !IsApplied(effect);

    public static bool IsStaminaSaver(int stateId) => stateId == 4003;
    public static bool IsSuperSaver(int stateId) => stateId is 4102 or 4110 or 4111 or 4112;
}
