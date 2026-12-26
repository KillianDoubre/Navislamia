using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using MoonSharp.Interpreter;
using Navislamia.Configuration.Options;
using Microsoft.Extensions.Options;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Scripting;
using Navislamia.Game.Services.Auction;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Weight;
using Navislamia.Game.Services.Props;
using Serilog;

namespace Navislamia.Game.Services;

/// <param name="QuestInfo">The quest whose own page the script asks for instead (<c>show_quest_info_without_npc</c>).</param>
public sealed record NpcScriptPage(NpcDialogDefinition Dialog, bool IncludeQuests, int QuestInfo = 0);

public interface INpcScriptService
{
    bool Handles(string function);
    Task<NpcScriptPage> RunAsync(GameClient client, uint npcHandle, long revision, string trigger);
    Task<bool> RunEventAreaAsync(GameClient client, EventAreaResourceEntity area, bool enter) => Task.FromResult(false);

    /// <summary>A field prop's <c>script_text</c>, run by <c>UseProp</c> with no dialogue around it.</summary>
    Task RunPropScriptAsync(GameClient client, string script) => Task.CompletedTask;
    Task RunWindowScriptAsync(GameClient client, string script) => Task.CompletedTask;

    /// <summary>
    /// The script a quest runs when it is accepted, handed in or given up (<c>script_start_text</c>, <c>script_end_text</c>,
    /// <c>script_drop_text</c>). Answers the page it shows, if any.
    /// </summary>
    /// <param name="npcId">The NPC the player deals with, 0 for a quest without one.</param>
    Task<NpcScriptPage> RunQuestAsync(GameClient client, int npcId, int code, string script) => Task.FromResult<NpcScriptPage>(null);
}

/// <summary>Only the exact server-advertised trigger may reach this interpreter (NpcDialogService).</summary>
public sealed class NpcScriptService : INpcScriptService
{
    /// <summary>StructState::GAIA_MEMBER_SHIP (StructMisc.h:50): the Hidden Village pass that is_premium() reads.</summary>
    public const int HiddenVillagePassState = 9004;

    /// <summary>The title condition of the lak handed over in one exchange.</summary>
    private const int LakTraderCondition = 9002003;

    /// <summary>TS_SC_DIALOG::TYPE_AUCTION_WINDOW (GameMessage.h:2282).</summary>
    public const int AuctionWindowDialogType = 4;

    private readonly NpcScriptCatalog _scripts;
    private readonly ICharacterRepositoryFactory _repositories;
    private readonly CharacterGate _gate;
    private readonly IItemMatchCatalog _items;
    private readonly IAuctionCatalog _names;
    private readonly IQuestService _quests;
    private readonly IStatService _stats;
    private readonly ICreatureEvents _creatures;
    private readonly ICastInterrupts _states;
    private readonly IWarpService _warp;
    private readonly IInventoryChangeFeed _feed;
    private readonly NpcScriptOptions _options;
    private readonly ILevelingService _leveling;
    private readonly IEventAreaWorldEffects _worldEffects;
    private readonly TimeProvider _time;
    private readonly ICreatureService _summonService;
    private readonly Dungeons.IDungeonService _dungeons;
    private readonly Progression.ITitleService _titles;
    private readonly IItemUseCatalog _useCatalog;
    private readonly ItemRights _rights;
    private readonly Dungeons.DungeonRooms _rooms;
    private readonly IGroundItemService _ground;
    private readonly Channels.IChannelManager _channels;

    private sealed record QuestRun(int NpcId, int Code);

    /// <summary>A monster's death: where it fell, and the items its script counts.</summary>
    private sealed record Death(float X, float Y, float Z, int[] Items);
    private static readonly QuestRun NoQuest = new(0, 0);

    public NpcScriptService(NpcScriptCatalog scripts, ICharacterRepositoryFactory repositories, CharacterGate gate,
        IItemMatchCatalog items, IAuctionCatalog names, IQuestService quests = null, IStatService stats = null,
        ICreatureEvents creatures = null, ICastInterrupts states = null, IWarpService warp = null,
        IInventoryChangeFeed feed = null, IOptions<NpcScriptOptions> options = null, ILevelingService leveling = null,
        IEventAreaWorldEffects worldEffects = null, TimeProvider time = null, ICreatureService summonService = null,
        Dungeons.IDungeonService dungeons = null, Progression.ITitleService titles = null,
        IItemUseCatalog useCatalog = null, Dungeons.DungeonRooms rooms = null, IGroundItemService ground = null,
        Channels.IChannelManager channels = null)
    {
        _channels = channels;
        _ground = ground;
        _rooms = rooms;
        _scripts = scripts; _repositories = repositories; _gate = gate; _items = items; _names = names;
        _quests = quests; _stats = stats; _creatures = creatures; _states = states; _warp = warp; _feed = feed;
        _options = options?.Value ?? new NpcScriptOptions();
        _leveling = leveling;
        _worldEffects = worldEffects; _time = time ?? TimeProvider.System; _summonService = summonService;
        _dungeons = dungeons;
        _titles = titles;
        _useCatalog = useCatalog;
        _rights = new ItemRights(useCatalog, items);
        _quests?.AttachDeathScripts(RunDeathAsync);
    }

    public bool Handles(string function) => _scripts.Handles(function)
        || function is "set_flag" or "warp" or "dlg_general" or "dlg_special" or "creature_name_change_box"
            or "show_channel_set" or "enter_secret_dungeon" or "enter_instance_dungeon" or "leave_instance_dungeon"
            or "recall_feather";

    public async Task<NpcScriptPage> RunAsync(GameClient client, uint npcHandle, long revision, string trigger)
    {
        ScriptQuests after = new();
        var page = await RunCoreAsync(client, npcHandle, revision, trigger, questCalls: after);
        foreach (var (started, textId) in after.Start) await _quests.ForceStartQuestAsync(client, after.NpcId, started, textId);
        return page;
    }

    public Task RunPropScriptAsync(GameClient client, string script) =>
        Handles(NpcDialogService.ReadFunctionName(script) ?? string.Empty)
            ? RunCoreAsync(client, 0, 0, script, prop: true)
            : Task.CompletedTask;

    public async Task<NpcScriptPage> RunQuestAsync(GameClient client, int npcId, int code, string script)
    {
        if (!_scripts.HandlesQuest(NpcDialogService.ReadFunctionName(script ?? string.Empty))) return null;
        // A quest may give a talent point, which learning a skill spends under this lock.
        var learning = client.ConnectionInfo.SkillLearnLock;
        await learning.WaitAsync();
        ScriptQuests after = new();
        NpcScriptPage page;
        try { page = await RunCoreAsync(client, 0, 0, script, quest: new QuestRun(npcId, code), questCalls: after); }
        finally { learning.Release(); }

        // Each takes the character gate, and a quest started here runs its own script: both wait for this one's end.
        foreach (var finished in after.Reset) await _quests.ResetFinishedQuestAsync(client, finished);
        foreach (var (started, textId) in after.Start) await _quests.ForceStartQuestAsync(client, npcId, started, textId);
        return page;
    }

    /// <summary><c>StructMonster::onDead</c>: <c>script_on_dead</c>, for the killer alone.</summary>
    public async Task RunDeathAsync(GameClient killer, int monsterId, float x, float y, float z)
    {
        if (_scripts.DeathOf(monsterId) is not { } death) return;
        if (death.Quests.Length > 0 && !await _quests.HasInProgressAsync(killer, death.Quests)) return;
        await RunCoreAsync(killer, 0, 0, death.Script, quest: NoQuest, death: new Death(x, y, z, death.Items));
    }

    /// <summary>The quests a script starts by itself and those it makes takeable again.</summary>
    private sealed class ScriptQuests
    {
        public int NpcId { get; set; }
        public List<int> Reset { get; } = new();
        public List<(int Code, int TextId)> Start { get; } = new();
    }

    public Task RunWindowScriptAsync(GameClient client, string script) => RunPropScriptAsync(client, script);

    public async Task<bool> RunEventAreaAsync(GameClient client, EventAreaResourceEntity area, bool enter)
    {
        if (!_scripts.HasAreas) return false;
        var success = false;
        await RunCoreAsync(client, 0, 0, enter ? area.EnterHandler : area.LeaveHandler, area, enter, () => success = true);
        return success;
    }

    private async Task<NpcScriptPage> RunCoreAsync(GameClient client, uint npcHandle, long revision, string trigger,
        EventAreaResourceEntity area = null, bool enter = false, Action completed = null, bool prop = false,
        QuestRun quest = null, ScriptQuests questCalls = null, Death death = null)
    {
        var info = client.ConnectionInfo;
        using var settlement = info.Settle();
        if (settlement is null) return null;
        // An NPC page must still be the one shown when the script starts and commits; a prop, an area or a quest has none.
        var dialog = area is null && !prop && quest is null;
        var characterName = info.CharacterName; var characterHandle = info.CharacterHandle;
        // set_quest_status takes the character gate itself: it runs once the script's own gate is released.
        var questStatuses = new List<(int Code, int Index, int Value)>();
        // update_title_condition takes it too.
        var titleConditions = new List<(int Id, long Count)>();
        var committed = false;
        try
        {
            var result = await _gate.RunAsync(info.CharacterName, async () =>
            {
                long npcId = quest?.NpcId ?? 0;
                if (info.CharacterName != characterName || info.CharacterHandle != characterHandle) return null;
                if (dialog) lock (info.NpcVisibilityLock)
                    if (info.NpcDialogHandle != npcHandle || info.NpcDialogRevision != revision
                        || !info.SpawnedNpcIdsByHandle.TryGetValue(npcHandle, out npcId)) return null;
                using var repository = _repositories.Create();
                var character = death is not null
                    ? await repository.GetCharacterWithItemsAsync(info.CharacterName, _ => i => death.Items.Contains((int)i.ItemResourceId))
                    : dialog && !_scripts.NeedsBag(NpcDialogService.ReadFunctionName(trigger))
                    ? await repository.GetCharacterWithItemsAsync(info.CharacterName, _ => _ => false)
                    : await repository.GetCharacterByNameWithItemsAsync(info.CharacterName);
                if (character is null) return null;
                if (area is not null && (character.Id != characterHandle || characterHandle == 0)) return null;
                var function = NpcDialogService.ReadFunctionName(trigger);
                var flags = ReadFlags(character.FlagList);
                var questLog = _quests is null ? QuestLog.None : await _quests.GetQuestLogAsync(client);
                if (area is not null && enter)
                {
                    if (!EventAreaActivation.Allows(area, client, character, flags, _time.GetUtcNow(), questLog)) return null;
                    if (area.CountLimit > 0)
                    {
                        var key = EventAreaActivation.CountKey(area.Id);
                        long.TryParse(flags.GetValueOrDefault(key), out var count);
                        flags[key] = checked(count + 1).ToString(CultureInfo.InvariantCulture);
                    }
                }
                // The menu checks these too; repeat under the character gate to prevent replay after a new contact.
                var giftFlag = function switch { "second_present_weapon" => "q18", "second_present_armor" => "q19",
                    "dormancyuser_item_weapon_receive" => "rental_weapon", "dormancyuser_item_armor_receive" => "rental_armor", _ => null };
                if (giftFlag is not null && flags.GetValueOrDefault(giftFlag) == "1") return null;
                if ((function.StartsWith("dormancyuser_item_", StringComparison.Ordinal) || function.StartsWith("second_present", StringComparison.Ordinal))
                    && flags.GetValueOrDefault("event_code") != "1") return null;

                var script = death is not null ? _scripts.CreateDeath()
                    : quest is null ? _scripts.Create(area is not null) : _scripts.CreateQuest();
                var page = new NpcDialogDefinition();
                var show = false;
                // The quest menu comes with dlg_text; the calls "without" it only change the text, whichever comes last.
                bool withQuests = false, withoutQuests = false;
                var dirty = area is not null && enter && area.CountLimit > 0;
                var inventory = (character.Items ??= new List<ItemEntity>()).Where(i => i.AccountId == null
                    && i.AuctionId == null && i.StorageId == null && i.Amount > 0).ToList();
                var summonRows = info.CreatureCards.Count == 0 ? new Dictionary<long, SummonEntity>()
                    : (await repository.GetSummonsAsync(character.Id)).ToDictionary(s => s.Id);
                var changedSp = new Dictionary<long, int>();
                var changed = new HashSet<ItemEntity>();
                var created = new List<ItemEntity>();
                var messages = new List<string>();
                var buffs = new List<(int Id, int Level, uint Duration)>();
                var worldEffects = new List<Action>();
                var uiEffects = new List<Action>();
                (float X, float Y, byte Layer)? destination = null;
                var goldBefore = info.CharacterGold;
                var gold = goldBefore;
                var chaosBefore = info.CharacterChaos;
                long chaos = chaosBefore;
                long expBefore, jpBefore;
                lock (info.ProgressLock) { expBefore = info.CharacterExp; jpBefore = info.CharacterJp; }
                var exp = expBefore; var jp = jpBefore;
                long stone = character.EtherealStoneDurability;
                var stoneBefore = stone;
                var staminaBefore = info.CharacterStamina;
                long stamina = staminaBefore;
                var talentBefore = info.CharacterTalentPoint;
                var talent = talentBefore;
                var questStarts = new List<(int Code, int TextId)>();
                var questResets = new List<int>();
                var questInfo = 0;
                var healed = -1L;

                ItemEntity Item(long handle) => inventory.SingleOrDefault(i => i.Id == handle && i.Amount > 0)
                    ?? throw new InvalidOperationException("NPC item handle is no longer carried");
                bool Erasable(ItemEntity item) => item.WearInfo == ItemWearType.None && item.EquippedBySummonId is null
                    && item.Summon is null && !(character.BeltItemIds ?? Array.Empty<long>()).Contains(item.Id)
                    && !(character.SummonSlotItemIds ?? Array.Empty<long>()).Contains(item.Id)
                    && _rights.IsErasable(info, item);
                int MaxDurability(ItemEntity item) => _items.TryGetFields(item.ItemResourceId, out var row)
                    ? Math.Max(0, row.Mix?.MaxEtherealDurability ?? 0) : 0;
                void Mutate(long handle, Action<ItemEntity> mutation) { var item = Item(handle); mutation(item); changed.Add(item); dirty = true; }
                void Bind(string name, Func<CallbackArguments, DynValue> action) =>
                    script.Globals[name] = DynValue.NewCallback((_, args) => action(args));
                static long Number(CallbackArguments a, int index) => checked((long)a[index].CastToNumber().GetValueOrDefault());
                static string Text(CallbackArguments a, int index) => a[index].CastToString() ?? string.Empty;
                static DynValue Nil() => DynValue.Nil;
                static DynValue Numeric(double value) => DynValue.NewNumber(value);

                Bind("dlg_title", a => { page.Title = Text(a, 0); return Nil(); });
                Bind("dlg_text", a => { page.Text = Text(a, 0); withQuests = true; return Nil(); });
                Bind("dlg_text_without_quest_menu", a => { page.Text = Text(a, 0); withoutQuests = true; return Nil(); });
                Bind("quest_text_without_quest_menu", a => { page.Text = $"QUEST|{Number(a, 0)}|{Number(a, 1)}"; withoutQuests = true; return Nil(); });
                Bind("dlg_menu", a => { page.Menu.Add(new NpcDialogMenuEntry { Label = Text(a, 0), Trigger = Text(a, 1).Trim() }); return Nil(); });
                Bind("dlg_show", _ => { show = true; return Nil(); });
                bool Recipient(CallbackArguments a, int index) => a.Count <= index || a[index].IsNil()
                    || Text(a, index) == info.CharacterName;
                Bind("dlg_general", a => {
                    if (a.Count < 1 || !Recipient(a, 1)) return Nil();
                    var frame = GameSmallPackets.GeneralMessageBox(Text(a, 0));
                    if (frame is not null) uiEffects.Add(() => client.Connection.Send(frame));
                    return Nil();
                });
                Bind("dlg_special", a => {
                    if (a.Count < 3 || !Recipient(a, 3)) return Nil();
                    var callback = Text(a, 1).Split('\0')[0].Trim();
                    var windowName = Text(a, 0); var argument = Text(a, 2);
                    if (GameSmallPackets.ShowWindow(windowName, argument, callback) is not null)
                        uiEffects.Add(() => ScriptWindows.Show(client, windowName, argument, callback));
                    return Nil();
                });
                Bind("show_channel_set", a => {
                    if (Recipient(a, 0)) uiEffects.Add(() => ScriptWindows.Show(client, "number_input_window", info.CharacterName, "on_channel_set"));
                    return Nil();
                });
                foreach (var name in new[] { "enter_secret_dungeon", "enter_instance_dungeon", "leave_instance_dungeon" })
                {
                    var windowEntry = name;
                    Bind(windowEntry, a => {
                        if (a.Count < 1 || !Recipient(a, 1) || _dungeons is null) return Nil();
                        var action = PropScript.Parse(windowEntry + "(" + Number(a, 0).ToString(CultureInfo.InvariantCulture) + ")");
                        uiEffects.Add(() => _ = _dungeons.ConfirmAsync(client, action)); return Nil();
                    });
                }
                foreach (var name in new[] { "warp_to_secret_dungeon", "warp_to_instance_dungeon", "exit_indun" })
                {
                    var dungeonEntry = name;
                    Bind(dungeonEntry, a => {
                        if (a.Count < 1 || _dungeons is null) return Nil();
                        var hasType = dungeonEntry == "warp_to_instance_dungeon" && a.Count > 1 && a[1].Type == DataType.Number;
                        if (!Recipient(a, hasType ? 2 : 1)) return Nil();
                        var expression = dungeonEntry + "(" + Number(a, 0).ToString(CultureInfo.InvariantCulture)
                            + (hasType ? "," + Number(a, 1).ToString(CultureInfo.InvariantCulture) : "") + ")";
                        var action = PropScript.Parse(expression);
                        uiEffects.Add(() => _ = _dungeons.ExecuteAsync(client, action)); return Nil();
                    });
                }
                Bind("recall_feather", a => {
                    if (a.Count < 3 || !Recipient(a, 3) || _warp is null) return Nil();
                    // SCRIPT_RecallFeather truncates x/y to int, unlike SCRIPT_Warp's AR_UNIT.
                    destination = (checked((int)Number(a, 0)), checked((int)Number(a, 1)), checked((byte)Number(a, 2)));
                    return Nil();
                });
                Bind("get_layer_of_channel", a => Numeric(_channels?.GetLayerOfChannel((int)Number(a, 0), (int)Number(a, 1)) ?? 0));
                Bind("get_user_count_in_channel", a => {
                    var (channel, number) = ((int)Number(a, 0), (int)Number(a, 1));
                    return Numeric(_channels is not null && number >= 1 && number <= _channels.GetMaxChannelNumber(channel)
                        ? _channels.GetPlayerCount(channel, _channels.GetLayerOfChannel(channel, number)) : 0); });
                Bind("get_min_channel_num", _ => Numeric(1));
                Bind("get_max_channel_num", a => Numeric(_channels?.GetMaxChannelNumber((int)Number(a, 0)) ?? 1));
                CreatureCard Creature(long target) {
                    lock (info.SummonLock)
                        return target is >= 0 and < CreatureRules.MaxSlots
                            ? target < info.SummonSlots.Length ? info.CreatureCards.GetValueOrDefault(info.SummonSlots[target]) : null
                            : info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == target && c.HasSummon);
                }
                Bind("get_creature_handle", a => Numeric(Creature(Number(a, 0))?.SummonHandle ?? 0));
                Bind("get_creature_value", a => {
                    var card = Creature(Number(a, 0));
                    if (card is null) return Numeric(0);
                    return Text(a, 1) switch {
                        "name" => DynValue.NewString(card.SummonName), "level" => Numeric(card.Level),
                        "sp" => Numeric(changedSp.GetValueOrDefault(card.SummonId, card.Sp)), "max_sp" => Numeric(card.MaxSp), _ => Numeric(0) };
                });
                Bind("set_creature_value", a => {
                    if (Text(a, 1) != "sp") throw new InvalidOperationException("Unsupported summon script property");
                    var card = Creature(Number(a, 0));
                    if (card is null || _summonService is null || !summonRows.TryGetValue(card.SummonId, out var row)) return Numeric(0);
                    var sp = (int)Math.Clamp(Number(a, 2), 0, card.MaxSp);
                    row.Sp = sp; changedSp[card.SummonId] = sp; dirty = true;
                    uiEffects.Add(() => _summonService.SetSp(client, card, sp));
                    return Numeric(sp);
                });
                Bind("get_creature_name_id", a => Numeric(Creature(Number(a, 0)) is { } card ? _summonService?.NameIdOf(card) ?? 0 : 0));
                Bind("creature_name_change_box", a => {
                    var card = Creature(Number(a, 0));
                    if (card is null || _summonService is null) return Numeric(0);
                    var target = card.SummonHandle;
                    uiEffects.Add(() => _summonService.ShowNameChange(client, target));
                    return Numeric(1);
                });
                foreach (var name in new[] { "cprint", "message" }) Bind(name, a => { messages.Add(Text(a, 0)); return Nil(); });
                Bind("sconv", a => DynValue.NewString(string.Join("\v", Enumerable.Range(0, a.Count).Select(i => Text(a, i)))));
                Bind("get_npc_id", _ => Numeric(npcId));
                Bind("get_local_info", _ => Numeric(_options.LocalInfo));
                Bind("get_env", _ => Numeric(0));
                // SCRIPT_IsPremium: the Hidden Village pass, StructState::GAIA_MEMBER_SHIP (9004, "Travel Pass to Hidden
                // Village"), which StructPlayer::SetSetSecrouteFreePass puts on the player.
                Bind("is_premium", _ => {
                    lock (info.BuffLock) return DynValue.NewBoolean(info.ActiveBuffs.Any(b => b.StateId == HiddenVillagePassState
                        && (b.EndTick == uint.MaxValue || unchecked((int)(b.EndTick - ServerClock.Now)) > 0)));
                });
                // The guild dungeon shortcut of the teleporters is not served (Point de retour): no owned dungeon.
                Bind("get_own_dungeon_id", _ => Numeric(0));
                Bind("get_siege_dungeon_id", _ => Numeric(0));
                // SCRIPT_ShowAuctionWindow: an empty TS_SC_DIALOG of TYPE_AUCTION_WINDOW (4) opens the auction house.
                Bind("show_auction_window", _ => {
                    if (dialog) uiEffects.Add(() => client.Connection.Send(GameNpcDialogPackets.BuildDialog(npcHandle, "Auction",
                        string.Empty, Array.Empty<NpcDialogMenuEntry>(), AuctionWindowDialogType)));
                    return Nil();
                });
                Bind("get_flag", a => {
                    var key = Text(a, 0);
                    var value = flags.GetValueOrDefault(key) ?? (key is "q18" or "q19" or "rental_weapon" or "rental_armor" ? "0" : string.Empty);
                    // The official flags API exposes numeric values as numbers; an unset flag is an empty string.
                    return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? Numeric(n) : DynValue.NewString(value);
                });
                Bind("set_flag", a => { flags[Text(a, 0)] = Text(a, 1); dirty = true; return Nil(); });
                Bind("del_flag", a => { flags.Remove(Text(a, 0)); dirty = true; return Nil(); });
                Bind("random", a => Numeric(a.Count == 1 ? Random.Shared.Next(1, checked((int)Number(a, 0)) + 1)
                    : Random.Shared.Next(checked((int)Number(a, 0)), checked((int)Number(a, 1)) + 1)));
                DynValue Value(CallbackArguments a) => Text(a, 0) switch {
                    "name" => DynValue.NewString(info.CharacterName), "level" => Numeric(info.CharacterLevel),
                    "auto_user" => DynValue.NewNumber(info.AutoUsed ? 1 : 0),
                    "job" => Numeric(info.CharacterJob), "job_level" => Numeric(info.CharacterJobLevel),
                    "job_depth" => Numeric(JobDepths.ToIndex((short)character.JobDepth, true)), "race" => Numeric(info.CharacterRace),
                    "layer" => Numeric(info.Layer), "gold" => Numeric(gold), "chaos" => Numeric(chaos), "exp" => Numeric(exp), "jp" => Numeric(jp),
                    "ethereal_stone" => Numeric(stone),
                    "x" => Numeric(info.X), "y" => Numeric(info.Y), "sex" => Numeric(character.Sex),
                    "hp" => Numeric(healed < 0 ? info.CharacterHp : healed), "max_hp" => Numeric(info.CharacterMaxHp),
                    "mp" => Numeric(info.CharacterMp),
                    "stamina" => Numeric(stamina), "tp" => Numeric(talent),
                    "event_code" => Numeric(flags.GetValueOrDefault("event_code") == "1" ? 1 : 0), _ => Numeric(0) };
                Bind("get_value", Value); Bind("gv", Value);
                DynValue SetValue(CallbackArguments a) {
                    var value = Number(a, 1);
                    if (value < 0) throw new InvalidOperationException("Invalid NPC property value");
                    switch (Text(a, 0)) {
                        case "gold": if (value > GoldRules.MaxCarried) throw new InvalidOperationException("Invalid NPC gold balance"); gold = value; break;
                        case "chaos": if (value > chaosBefore) throw new InvalidOperationException("An NPC script only takes lak"); chaos = value; break;
                        case "exp": exp = value; break;
                        case "jp": jp = value; break;
                        case "ethereal_stone":
                            if (value > CraftingEngine.MaxEtherealStone) throw new InvalidOperationException("Invalid ethereal stone durability");
                            stone = value; character.EtherealStoneDurability = (int)stone; break;
                        case "hp": healed = value; break;
                        case "stamina" when quest is not null: stamina = value; break;
                        case "tp" when quest is not null: talent = character.TalentPoint = checked((int)value); break;
                        default: throw new InvalidOperationException("Use the job change service for job changes");
                    }
                    dirty = true; return Nil(); }
                Bind("set_value", SetValue); Bind("sv", SetValue);
                Bind("get_main_title", _ => Numeric(info.MainTitleId));
                Bind("update_title_condition", a => {
                    // ChipExchange_RP_num counts the lak asked for even when the player no longer has it.
                    if (Number(a, 0) == LakTraderCondition && chaos == chaosBefore) return Nil();
                    titleConditions.Add((checked((int)Number(a, 0)), Number(a, 1))); return Nil(); });
                // NPC_ChipExchange.lua takes an exchange made while quest 1032 waits to be handed in for a bot's: flag,
                // 24 hours of state 5997, another world. A player whose quest completes with the menu open does the same,
                // so the exchange is refused as a whole and nobody is punished.
                foreach (var name in new[] { "set_auto_user", "kick_auto_to_another_world" })
                    Bind(name, _ => throw new InvalidOperationException("Exchange made outside of the offered menu"));
                Bind("set_quest_status", a => { questStatuses.Add(((int)Number(a, 0), (int)Number(a, 1), (int)Number(a, 2))); return Nil(); });
                Bind("get_quest_status", a => Numeric(questLog.Status((int)Number(a, 0), (int)Number(a, 1))));
                Bind("force_start_quest", a => { questStarts.Add(((int)Number(a, 0), (int)Number(a, 1))); return Numeric(1); });
                Bind("show_quest_info_without_npc", a => { questInfo = (int)Number(a, 0); return Nil(); });
                if (quest is not null)
                {
                    Bind("get_last_accept_quest", _ => Numeric(quest.Code));
                    Bind("reset_finished_quest", a => { questResets.Add((int)Number(a, 0)); return Numeric(1); });
                    Bind("get_event_area_enter_count", a => Numeric(
                        long.TryParse(flags.GetValueOrDefault(EventAreaActivation.CountKey((int)Number(a, 0))), out var entries) ? entries : 0));
                    Bind("set_event_area_enter_count", a => {
                        flags[EventAreaActivation.CountKey((int)Number(a, 0))] = Number(a, 1).ToString(CultureInfo.InvariantCulture);
                        dirty = true; return Nil(); });
                    // The instance the player is in: its id, and the state its scenario keeps while it lasts.
                    var room = _rooms?.RoomOf(client) is { Key.Kind: Dungeons.DungeonRoomKind.Instance } visited ? visited : null;
                    Dungeons.DungeonRoom Room(CallbackArguments a) => room?.Key.DungeonId == Number(a, 0) && room.Layer == Number(a, 1) ? room : null;
                    Bind("get_instance_dungeon_id", _ => Numeric(room?.Key.DungeonId ?? 0));
                    Bind("get_instance_dungeon_flag", a => {
                        if (Room(a) is not { } instance) return Numeric(0);
                        lock (instance.Flags) return Numeric(instance.Flags.GetValueOrDefault(Text(a, 2))); });
                    Bind("set_instance_dungeon_flag", a => {
                        if (Room(a) is { } instance) lock (instance.Flags) instance.Flags[Text(a, 2)] = checked((int)Number(a, 3));
                        return Nil(); });
                }
                Bind("get_quest_progress", a => Numeric(questLog.Progress((int)Number(a, 0))));
                Bind("is_able_to_jobchange", _ => DynValue.NewBoolean(info.CharacterJobLevel >= 10));
                Bind("find_item", a => Numeric(inventory.Where(i => i.ItemResourceId == Number(a, 0)).Sum(i => i.Amount)));
                Bind("has_item", a => Numeric(inventory.Where(i => i.ItemResourceId == Number(a, 0)).Sum(i => i.Amount)));
                Bind("get_item_handle", a => Numeric(inventory.FirstOrDefault(i => i.ItemResourceId == Number(a, 0) && i.Amount > 0)?.Id ?? 0));
                Bind("get_item_handle_list", a => {
                    var table = new Table(script); var index = 1;
                    foreach (var item in inventory.Where(i => i.ItemResourceId == Number(a, 0) && i.Amount > 0)) table[index++] = Numeric(item.Id);
                    return DynValue.NewTable(table);
                });
                Bind("get_wear_item_handle", a => Numeric(inventory.FirstOrDefault(i => ItemWearRules.IsWornByPlayerAt(i, (ItemWearType)Number(a, 0)))?.Id ?? 0));
                // The official script API answers numbers (SCRIPT_IsErasableItem: 0 for an unknown handle).
                Bind("is_erasable_item", a => Numeric(inventory.SingleOrDefault(i => i.Id == Number(a, 0) && i.Amount > 0) is { } item && Erasable(item) ? 1 : 0));
                // 0 for an item no longer held: the enchanters go on through their list after having taken theirs.
                Bind("get_item_code", a => Numeric(inventory.SingleOrDefault(i => i.Id == Number(a, 0))?.ItemResourceId ?? 0));
                Bind("get_item_enhance", a => Numeric(Item(Number(a, 0)).Enhance));
                Bind("get_item_level", a => Numeric(Item(Number(a, 0)).Level));
                Bind("get_item_rank", a => Numeric(_items.TryGetFields(Item(Number(a, 0)).ItemResourceId, out var row) ? row.Rank : 0));
                // SCRIPT_GetItemPrice answers 0 for a handle nobody holds: the chip menu asks it with item codes.
                Bind("get_item_price", a => Numeric(inventory.SingleOrDefault(i => i.Id == Number(a, 0)) is { } priced
                    && _items.TryGetFields(priced.ItemResourceId, out var row) ? row.Mix?.Price ?? 0 : 0));
                // The name itself, not its @id: the stone menu writes the charge right behind it.
                Bind("get_item_name", a => DynValue.NewString(inventory.SingleOrDefault(i => i.Id == Number(a, 0)) is { } named
                    && _names.TryGetItem((int)named.ItemResourceId, out var row) ? row.Name ?? string.Empty : string.Empty));
                Bind("get_item_name_id", a => Numeric(_names.TryGetItem((int)Number(a, 0), out var row) ? row.NameId : 0));
                Bind("get_item_name_by_code", a => DynValue.NewString(_names.TryGetItem((int)Number(a, 0), out var row) ? $"@{row.NameId}" : string.Empty));
                Bind("get_item_ethereal_durability", a => Numeric(Item(Number(a, 0)).EtherealDurability));
                Bind("get_max_item_ethereal_durability", a => Numeric(MaxDurability(Item(Number(a, 0)))));
                Bind("set_item_ethereal_durability", a => { Mutate(Number(a, 0), i => i.EtherealDurability = (int)Math.Clamp(Number(a, 1), 0, MaxDurability(i))); return Nil(); });
                Bind("set_item_level", a => { Mutate(Number(a, 0), i => i.Level = checked((uint)Number(a, 1))); return Numeric(Number(a, 1)); });
                Bind("set_item_enhance", a => { Mutate(Number(a, 0), i => i.Enhance = checked((uint)Number(a, 1))); return Numeric(Number(a, 1)); });
                Bind("get_item_random_option", a => {
                    var item = Item(Number(a, 0)); var index = checked((int)Number(a, 1)) - 1;
                    if (index is < 0 or > 1) throw new InvalidOperationException("Invalid random option index");
                    var table = new Table(script);
                    table[1] = Numeric(item.RandomOptionTypes?.ElementAtOrDefault(index) ?? 0);
                    table[2] = Numeric(item.RandomOptionVars?.ElementAtOrDefault(index) ?? 0);
                    table[3] = Numeric((double)(item.RandomOptionValues?.ElementAtOrDefault(index) ?? 0));
                    return DynValue.NewTable(table);
                });
                Bind("set_item_random_option", a => {
                    var index = checked((int)Number(a, 1)) - 1;
                    if (index is < 0 or > 1) throw new InvalidOperationException("Invalid random option index");
                    Mutate(Number(a, 0), item => {
                        item.RandomOptionTypes = Two(item.RandomOptionTypes); item.RandomOptionVars = Two(item.RandomOptionVars);
                        item.RandomOptionValues = Two(item.RandomOptionValues);
                        item.RandomOptionTypes[index] = checked((int)Number(a, 2)); item.RandomOptionVars[index] = checked((int)Number(a, 3));
                        item.RandomOptionValues[index] = (decimal)a[4].CastToNumber().GetValueOrDefault();
                    }); return Nil();
                });
                Bind("change_item_code", a => {
                    var code = checked((int)Number(a, 1));
                    if (!_names.TryGetItem(code, out _)) throw new InvalidOperationException("Replacement item is not available in Epic 7.3");
                    Mutate(Number(a, 0), i => i.ItemResourceId = code); return Numeric(1);
                });
                Bind("delete_item", a => {
                    // SCRIPT_DeleteItem answers 0 for what is no longer there, and the quest and prop scripts count on it: they ask
                    // for the same items several times. An exchange refuses as a whole instead (below).
                    if ((quest is not null || prop) && (Number(a, 1) <= 0 || inventory.SingleOrDefault(i => i.Id == Number(a, 0)) is not { } held
                        || !Erasable(held) || inventory.Where(i => i.ItemResourceId == held.ItemResourceId && i.Flag == held.Flag && Erasable(i)).Sum(i => i.Amount) < Number(a, 1)))
                        return Numeric(0);
                    var item = Item(Number(a, 0)); var count = Number(a, 1);
                    // find_item counts every pile of a code while the script names the first one: a joinable item is taken
                    // from the other piles too, which the official server would have kept as a single one.
                    var piles = new List<ItemEntity> { item };
                    if (item.Amount < count && (quest is not null || prop || ItemObtainedNotice.IsJoinable(_useCatalog?.UseFlags((int)item.ItemResourceId) ?? 0, item.Flag)))
                        piles.AddRange(inventory.Where(i => i != item && i.ItemResourceId == item.ItemResourceId
                            && i.Flag == item.Flag && Erasable(i)));
                    if (count <= 0 || piles.Sum(i => i.Amount) < count || !Erasable(item)) throw new InvalidOperationException("NPC exchange material is unavailable");
                    foreach (var pile in piles)
                    {
                        var taken = Math.Min(count, pile.Amount);
                        if (taken == 0) break;
                        pile.Amount -= taken; count -= taken; changed.Add(pile); dirty = true;
                        if (pile.Amount == 0) { repository.DeleteItem(pile); inventory.Remove(pile); }
                    }
                    // The scripts test "delete_item(...) == 1"; a refusal throws rather than answer 0, so the whole
                    // exchange is rolled back instead of trusting every script to check.
                    return Numeric(1);
                });
                Bind("insert_item", a => {
                    // The chip exchange divides by 1000 and back: 0.9999999999998899 is one chip, not none.
                    var code = checked((int)Number(a, 0)); var count = checked((long)Math.Round(a[1].CastToNumber().GetValueOrDefault(), 6));
                    // SCRIPT_InsertItem answers 0 for less than one, which is a thousand chips' empty remainder.
                    if (count < 1) return Numeric(0);
                    if (!_names.TryGetItem(code, out _)) throw new InvalidOperationException("Reward item is not available in Epic 7.3");
                    var item = new ItemEntity { CharacterId = character.Id, ItemResourceId = code, Amount = count,
                        WearInfo = ItemWearType.None, GenerateBySource = ItemGenerateSource.Script,
                        Idx = Math.Max(InventoryArrange.FirstIndex, character.Items.Select(i => i.Idx).DefaultIfEmpty(0).Max() + 1), SocketItemIds = new long[4] };
                    ItemBirth.Apply(item, _items);
                    if (ItemPiles.Join(inventory, item, _useCatalog) is { } pile) { changed.Add(pile); dirty = true; return Numeric(1); }
                    character.Items.Add(item); inventory.Add(item); created.Add(item); changed.Add(item); dirty = true;
                    return Numeric(1);
                });
                Bind("get_state_level", a => {
                    lock (info.BuffLock) return Numeric(info.ActiveBuffs.Where(b => b.StateId == Number(a, 0)
                        && (b.EndTick == uint.MaxValue || unchecked((int)(b.EndTick - ServerClock.Now)) > 0)).Select(b => (int)b.StateLevel).DefaultIfEmpty(0).Max());
                });
                Bind("add_state", a => { if (_states is null) throw new InvalidOperationException("State relay is unavailable");
                    buffs.Add(((int)Number(a, 0), (int)Number(a, 1), checked((uint)Number(a, 2)))); return Nil(); });
                Bind("remove_state", a => {
                    var state = (int)Number(a, 0);
                    uiEffects.Add(() => _states?.RemoveState(client, state));
                    return Nil(); });
                if (area is not null || quest is not null || prop)
                {
                    Bind("add_npc", a => {
                        if (_worldEffects is null) throw new InvalidOperationException("World effects unavailable");
                        var x = (float)a[0].Number; var y = (float)a[1].Number; var code = checked((int)Number(a, 2));
                        var count = a.Count > 3 ? checked((int)Number(a, 3)) : 1;
                        var duration = a.Count > 4 ? checked((uint)Number(a, 4)) : 0;
                        var layer = info.Layer;
                        if (count is < 1 or > 100) throw new InvalidOperationException("Invalid script spawn count");
                        worldEffects.Add(() => _worldEffects.SpawnMonsters(code, count, x, y, layer, duration)); return Numeric(0);
                    });
                    Bind("add_field_prop", a => {
                        if (_worldEffects is null) throw new InvalidOperationException("World effects unavailable");
                        var code = checked((int)Number(a, 0)); var duration = checked((uint)Number(a, 1));
                        var x = a.Count > 2 ? (float)a[2].Number : info.X; var y = a.Count > 3 ? (float)a[3].Number : info.Y;
                        var layer = a.Count > 4 ? checked((byte)Number(a, 4)) : info.Layer;
                        worldEffects.Add(() => _worldEffects.SpawnProp(code, duration, x, y, layer)); return Numeric(0);
                    });
                }
                if (death is not null)
                {
                    // The official reads the killer's target, the monster in its place: the target may have changed since.
                    Bind("get_target_value", a => Text(a, 0) switch {
                        "x" => Numeric(death.X), "y" => Numeric(death.Y), "layer" => Numeric(info.Layer),
                        var name => throw new InvalidOperationException($"Unsupported target value {name}") });
                    Bind("drop_item", a => {
                        var (x, y, code, count) = ((float)a[0].Number, (float)a[1].Number, checked((int)Number(a, 3)), a.Count > 4 ? Number(a, 4) : 1);
                        if (_ground is null || count is < 1 or > 100) throw new InvalidOperationException("Invalid script drop");
                        worldEffects.Add(() => { for (var i = 0; i < count; i++) _ground.DropQuestItem(client, code, x, y, death.Z); });
                        return Nil();
                    });
                }
                Bind("warp", a => { if (_warp is null) throw new InvalidOperationException("Warp service is unavailable");
                    // warp( x, y, layer ), or warp( x, y, channel_id, channel_no ) as on_channel_set writes it.
                    var layer = a.Count > 3 && _channels is not null ? _channels.GetLayerOfChannel((int)Number(a, 2), (int)Number(a, 3))
                        : a.Count == 3 ? checked((byte)Number(a, 2)) : info.Layer;
                    destination = ((float)a[0].Number, (float)a[1].Number, layer); return Nil(); });
                // Saving remains atomic at the end of the function, including legacy explicit save() calls.
                Bind("save", _ => Nil()); Bind("update_gold_chaos", _ => Nil());
                // Lua 5.0's table.getn is still used by the card exchange.
                var tableModule = script.Globals.Get("table").Table;
                tableModule["getn"] = DynValue.NewCallback((_, a) => Numeric(a[0].Table.Length));

                var budget = new LuaBudget(script);
                void Run(string chunk) => budget.Run(chunk);

                // The blacksmith's button carries its price, and nothing looks at the level again when it is pressed: with the
                // page left open while the item goes up another way, the official server sold a high level at a low one's
                // price, past the last level too. The offer is made again, and the button only counts if it is still in it.
                if (dialog && function.StartsWith("ItemLevelUp_", StringComparison.Ordinal) && trigger.IndexOf(',') is var comma and > 0)
                {
                    Run(function + "_check" + trigger[trigger.IndexOf('(')..comma] + ")");
                    if (page.Menu.All(choice => choice.Trigger != trigger.Trim()))
                    {
                        return show ? new NpcScriptPage(page, withQuests || !withoutQuests) : null;
                    }

                    page = new NpcDialogDefinition();
                    show = false;
                }

                Run(string.IsNullOrWhiteSpace(trigger) || trigger.Trim() == "0" ? "return" : trigger);

                var stagedQuests = new List<CharacterQuestEntity>();
                if (area is not null)
                    foreach (var (code, index, value) in questStatuses)
                    {
                        var quest = _quests is null ? null : await _quests.StageScriptStatusAsync(client, repository, code, index, value);
                        if (quest is null) throw new InvalidOperationException("Event script objective is not active");
                        stagedQuests.Add(quest); dirty = true;
                    }

                character.FlagList = flags.Select(f => $"{f.Key}:{f.Value}").ToArray();
                if (info.CharacterName != characterName || info.CharacterHandle != characterHandle) return null;
                if (dialog) lock (info.NpcVisibilityLock)
                    if (info.NpcDialogHandle != npcHandle || info.NpcDialogRevision != revision
                        || !info.SpawnedNpcIdsByHandle.ContainsKey(npcHandle)) return null;
                var debit = goldBefore - gold;
                var expGain = checked(exp - expBefore); var jpGain = checked(jp - jpBefore);
                if (expGain < 0 || jpGain < 0) throw new InvalidOperationException("NPC experience must be a reward");
                lock (info.ProgressLock)
                {
                    character.Exp = checked(info.CharacterExp + expGain);
                    character.Jp = checked(info.CharacterJp + jpGain);
                    character.Lv = info.CharacterLevel;
                    if (expGain > 0)
                        while (_leveling?.TryGetExperienceFor(character.Lv + 1, out var required) == true && character.Exp >= required)
                            character.Lv++;
                }
                if (debit > 0 && !info.TryDebitGold(debit)) throw new InvalidOperationException("NPC gold balance changed");
                if (debit < 0 && !info.TryCreditGold(-debit, GoldRules.MaxCarried)) throw new InvalidOperationException("NPC gold limit exceeded");
                var chaosDebit = chaosBefore - (int)chaos;
                try
                {
                    if (chaosDebit > 0)
                        lock (info.ProgressLock)
                        {
                            if (info.CharacterChaos < chaosDebit) throw new InvalidOperationException("NPC lak balance changed");
                            info.CharacterChaos -= chaosDebit;
                            character.Chaos = info.CharacterChaos;
                        }
                }
                catch { info.AddGold(debit); throw; }
                try { if (dirty) { character.Gold = info.CharacterGold; await repository.SaveChangesAsync(); } }
                catch
                {
                    info.AddGold(debit);
                    if (chaosDebit > 0) lock (info.ProgressLock) info.CharacterChaos += chaosDebit;
                    throw;
                }
                info.EtherealStone = stone;
                committed = true;
                questCalls?.Reset.AddRange(questResets);
                questCalls?.Start.AddRange(questStarts);
                if (questCalls is not null) questCalls.NpcId = (int)npcId;
                // Three scripts write the return point's flags themselves (the island's teleport, the Flea Market's way out).
                if (ReturnPoints.ReturnPointRules.TryRead(character.FlagList, out var home))
                {
                    info.RespawnX = home.X;
                    info.RespawnY = home.Y;
                }
                // The healers. The dead are brought back by a resurrection only.
                if (healed > 0 && info.CharacterHp > 0)
                {
                    info.Vitals.Change((hp, mp) => (hp <= 0 ? hp : (int)Math.Min(healed, info.CharacterMaxHp), mp));
                    client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", info.CharacterHp));
                }
                if (talent != talentBefore)
                {
                    info.CharacterTalentPoint = talent;
                    client.Connection.Send(GameStatPackets.BuildProperty(info.CharacterHandle, "tp", talent));
                }
                if (stamina > staminaBefore && _stats is not null)
                {
                    // StructPlayer::AddStamina: never above the maximum, and a stamina already above it stays.
                    var most = (int)_stats.Compute(info).Total.MaxStamina;
                    int given;
                    lock (info.ProgressLock) given = info.CharacterStamina = Math.Max(info.CharacterStamina,
                        (int)Math.Min(most, info.CharacterStamina + stamina - staminaBefore));
                    client.Connection.Send(GameStatPackets.BuildProperty(info.CharacterHandle, "stamina", given));
                }
                completed?.Invoke();
                foreach (var quest in stagedQuests.Distinct()) _quests.PublishScriptStatus(client, quest);
                if (expGain > 0 || jpGain > 0)
                    lock (info.ProgressLock)
                    {
                        info.CharacterExp = checked(info.CharacterExp + expGain); info.CharacterJp = checked(info.CharacterJp + jpGain);
                        _leveling?.ApplyExperience(client);
                        client.Connection.Send(GameCharacterPackets.BuildExpUpdate(info.CharacterHandle, info.CharacterExp, info.CharacterJp));
                    }
                if (changed.Count > 0)
                {
                    foreach (var item in changed.Where(i => i.Amount == 0)) client.Connection.Send(GameCharacterPackets.BuildDestroyItem((uint)item.Id));
                    var carried = changed.Where(i => i.Amount > 0).ToArray();
                    if (carried.Length > 0)
                        foreach (var frame in GameCharacterPackets.BuildInventory(carried)) client.Connection.Send(frame);
                }
                // TS_SC_GOLD_UPDATE carries both: the client has no "gold" property.
                if (chaosDebit > 0 || debit != 0) client.Connection.Send(GameCharacterPackets.BuildGoldUpdate(info.CharacterGold, info.CharacterChaos));
                if (stone != stoneBefore)
                    client.Connection.Send(GameStatPackets.BuildProperty(info.CharacterHandle, "ethereal_stone", (int)stone));
                foreach (var message in messages) client.Connection.Send(GameChatPackets.BuildChat("@SCRIPT", TownTeleportRules.ChatNpc, message));
                foreach (var state in buffs) _states.ApplyState(client, state.Id, state.Level, state.Duration);
                foreach (var effect in worldEffects) effect();
                foreach (var effect in uiEffects) effect();
                if (changed.Count > 0)
                {
                    _creatures?.EquipmentDurabilityChanged(client, changed.ToArray());
                    EquipmentStatRefresh.Send(client, _stats, inventory);
                    _feed?.Publish(info.CharacterName);
                }
                if (destination is { } point) _warp.Warp(client, point.X, point.Y, point.Layer);
                if (questInfo != 0 && dialog) return new NpcScriptPage(page, false, questInfo);
                return show && (dialog || quest is not null) ? new NpcScriptPage(page, withQuests || !withoutQuests) : null;
            });

            foreach (var (code, index, value) in committed && area is null ? questStatuses : new())
                // A quest's script moves another's counter whether or not the player has that one.
                if ((_quests is null || !await _quests.SetQuestStatusAsync(client, code, index, value)) && quest is null)
                    Log.Warning("NPC script quest status {Code}/{Index} = {Value} not applied for {Character}", code, index, value, info.CharacterName);
            if (committed && _titles is not null)
                foreach (var (id, count) in titleConditions) await _titles.SetConditionAsync(client, id, count);
            return result;
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "NPC script {Function} rejected for {Character}", NpcDialogService.ReadFunctionName(trigger), info.CharacterName);
            // A prop's or an area's script fails silently, like a Lua error under UseProp or an enter handler.
            if (dialog)
                client.Connection.Send(GameChatPackets.BuildChat("@SCRIPT", TownTeleportRules.ChatNpc,
                    "This operation is not available for your character or your items."));
            return null;
        }
    }

    private static Dictionary<string, string> ReadFlags(string[] entries) => (entries ?? Array.Empty<string>())
        .Where(e => e?.Contains(':') == true).Select(e => e.Split(':', 2)).GroupBy(e => e[0], StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.Last()[1], StringComparer.Ordinal);
    private static T[] Two<T>(T[] source) { var result = new T[2]; if (source is not null) Array.Copy(source, result, Math.Min(source.Length, 2)); return result; }
}
