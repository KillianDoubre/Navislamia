using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Party;
using Navislamia.Game.Services.Stats;
using Serilog;

namespace Navislamia.Game.Services.Creatures;

public interface ICreatureService
{
    /// <summary>The summon's hunting expertise (<c>EF_HUNTING_TRAINING</c> among its skills).</summary>
    CreatureExpertise ExpertiseOf(ConnectionInfo info, CreatureCard card) => CreatureExpertise.None;

    /// <summary>
    /// <c>StructPlayer::setSummonUpdate</c>: the master's passives changed (10031/10032 feed its summons), so every
    /// announced summon gets its stats again.
    /// </summary>
    void RefreshSummonStats(GameClient client) { }

    /// <summary>World entry: the cards, the formation, the 301 of each slotted summon, and the main summon back.</summary>
    Task OnWorldEntryAsync(GameClient client);

    /// <summary>
    /// Lobby or disconnect: the taming is abandoned, the summon attacks stop and the cards take the vitals their summons
    /// leave with, for the save that follows. The task ends once the second summon out is written.
    /// </summary>
    Task OnWorldExit(GameClient client);

    /// <summary>Writes the experience, the level and the vitals of the creatures that changed since their last save.</summary>
    Task SaveAsync(GameClient client) => Task.CompletedTask;

    /// <summary><c>StructSkill</c>'s taming checks, in their order; <c>Success</c> when 4003 may be cast.</summary>
    ResultCode CheckTaming(ConnectionInfo info, long instanceId);

    /// <summary><c>CREATURE_TAMING</c> → <c>SetTamer</c>; false when the monster or the card no longer qualifies.</summary>
    bool StartTaming(GameClient client, long instanceId, int skillLevel);

    /// <summary>
    /// <c>/tame</c>: the empty creature card in the first slot of the bag becomes a tamed one, without a monster, a draw
    /// nor Creature Taming.
    /// </summary>
    Task<CardTamingResult> TameFirstCardAsync(GameClient client) =>
        Task.FromResult(new CardTamingResult(CardTamingStatus.NoEmptyCard));

    /// <summary>Whether a card may be summoned (4001) or sent back (4002).</summary>
    ResultCode CheckSummon(ConnectionInfo info, uint cardHandle, bool summon);

    bool Summon(GameClient client, uint cardHandle);

    bool Unsummon(GameClient client, uint cardHandle);

    /// <summary><c>TM_EQUIP_SUMMON</c> (303) from the client: <c>StructPlayer::EquipSummon</c>.</summary>
    Task EquipAsync(GameClient client, IReadOnlyList<uint> cardHandles, bool openDialog);

    /// <summary>Whether a handle is one of the client's summons in the world.</summary>
    bool OwnsSummon(GameClient client, uint handle);

    /// <summary>A move request naming a summon: its position is kept and the walk echoed.</summary>
    /// <summary>The creature stops where it stands, for its master and those who see it.</summary>
    void StopSummon(GameClient client, uint summonHandle) { }

    void MoveSummon(GameClient client, uint summonHandle, float x, float y, uint clientTime, byte speedSync,
        ReadOnlySpan<byte> waypoints);

    /// <summary>An attack request naming a summon (target 0 stops it).</summary>
    void SummonAttack(GameClient client, uint summonHandle, uint targetHandle);
    bool HoldSummon(GameClient client, uint summonHandle, bool hold) => false;
    bool ShowNameChange(GameClient client, uint summonOrSlot) => false;
    int NameIdOf(CreatureCard card) => 0;
    Task ChangeNameAsync(GameClient client, string name) => Task.CompletedTask;
    void SetSp(GameClient client, CreatureCard card, int sp) { }

    /// <summary>The item that casts the taming could not be spent: the taming it started is given up.</summary>
    void AbandonTaming(GameClient client) { }

    /// <summary>The client's own living summon out in the world under <paramref name="handle"/>, null for anything else.</summary>
    CreatureCard FindOwnSummonOut(GameClient client, uint handle) => null;

    /// <summary>
    /// <c>RENAME_SUMMON</c> judged before its item is spent: <c>AccessDenied</c> for anything but one's own summon out,
    /// <c>InvalidText</c> for a name that cannot be given.
    /// </summary>
    ResultCode CheckRenameByItem(GameClient client, uint handle, string name) => ResultCode.NotActable;

    /// <summary>Gives the name <see cref="CheckRenameByItem"/> accepted, at no price; false when it was not saved.</summary>
    Task<bool> RenameByItemAsync(GameClient client, uint handle, string name) => Task.FromResult(false);
    void SyncSp(GameClient client, uint summonHandle, int maxSp) { }

    /// <summary>Before a warp: removes active summons via <c>TS_SC_LEAVE</c> (without 305) so they re-enter after <c>TS_SC_WARP</c>.</summary>
    void LeaveForWarp(GameClient client) { }

    /// <summary>After a warp: re-enters the summons left by <see cref="LeaveForWarp"/> at the master's new position.</summary>
    void EnterAfterWarp(GameClient client) => FollowWarp(client);

    /// <summary>After a warp the summons in the world follow their master.</summary>
    void FollowWarp(GameClient client);

    /// <summary>A summon of <paramref name="master"/> in the world, as a monster sees it to fight it.</summary>
    bool TryGetSummonTarget(GameClient master, uint summonHandle, out SummonTarget target);

    /// <summary>A monster's (or a player's) hit on a summon; the HP left.</summary>
    int DamageSummon(GameClient master, uint summonHandle, int damage, bool byMonster = true);

    /// <summary>A 402 naming one of the client's summons; false when the handle is not one.</summary>
    Task<bool> TryLearnSkillAsync(GameClient client, GameActionPackets.LearnSkillRequest request);

    /// <summary>452: the skills of a card's summon.</summary>
    Task SendCardSkillListAsync(GameClient client, uint itemHandle);

    /// <summary><c>/ride &lt;handle&gt;</c>: the master mounts its summon.</summary>
    bool Mount(GameClient client, uint summonHandle);

    /// <summary><c>/unride</c>, or a fall.</summary>
    void Unmount(GameClient client, sbyte flag = 0);

    /// <summary>The speed byte of a rider, null when not riding.</summary>
    byte? RidingSpeed(ConnectionInfo info);

    IReadOnlyList<CreatureCard> FormedCards(ConnectionInfo info);

    /// <summary>The bound creature card in 1-based formation slot <paramref name="slot"/> (1..6), or null when empty.</summary>
    CreatureCard CardInSlot(ConnectionInfo info, int slot) => null;

    /// <summary>
    /// Raises <paramref name="card"/>'s level to <paramref name="targetLevel"/> through the ordinary progression path
    /// (<see cref="GainExperience"/> with <c>force: true</c>), bounded by its current evolution stage.
    /// </summary>
    SummonLevelResult RaiseSummonLevel(GameClient master, CreatureCard card, int targetLevel) =>
        new(SummonLevelStatus.Unavailable, card?.Level ?? 0, 0);

    /// <summary>
    /// Evolves <paramref name="card"/>, unsummoning it first if it is currently out in the world.
    /// </summary>
    SummonEvolveResult EvolveSummon(GameClient client, CreatureCard card) =>
        new(SummonEvolveStatus.Unavailable, 0, 0);

    /// <summary>
    /// <c>StructSummon::ResetSkill</c>: clears every learned skill of <paramref name="card"/>'s summon, restores its
    /// JP (<see cref="SummonProgression.JpAfterSkillReset"/>), saves to the database, and refreshes the client.
    /// </summary>
    Task<SummonSkillResetResult> ResetSummonSkillsAsync(GameClient client, CreatureCard card) =>
        Task.FromResult(new SummonSkillResetResult(SummonSkillResetStatus.Unavailable, 0, 0));

    CreatureCard FindCard(ConnectionInfo info, uint cardHandle);

    bool IsOut(ConnectionInfo info, CreatureCard card);

    int FormOf(CreatureCard card);

    /// <summary>
    /// <c>StructSummon::AddExp</c> then <c>onExpChange</c> for a gain the caller already capped. <paramref
    /// name="force"/> skips the <c>level² × 200</c> limit of a hunting gain: the farm's gain is only capped by
    /// the summon's own curve.
    /// </summary>
    void GainExperience(GameClient master, CreatureCard card, long gain, bool force = false);

    /// <summary>
    /// A card went to the creature farm (<paramref name="farmed"/>) or came back: the session's card follows its
    /// <c>ITEM_FLAG_FARMED_SUMMON</c>, and the client loses it from the bag and the creature window
    /// (<c>FarmSummon</c>: <c>PopItem</c> → <c>TS_SC_DESTROY_ITEM</c>, <c>RemoveSummon</c> → 302) or gets it back
    /// (<c>RegainSummon</c>: <c>PushItem</c> → <c>AddSummon</c> 301, <c>SendItemMessage</c> 207).
    /// </summary>
    Task OnCardFarmedAsync(GameClient client, long cardId, bool farmed) => Task.CompletedTask;

    (int Hp, int MaxHp, int Mp, int MaxMp) VitalsOf(GameClient client, CreatureCard card);

    void SetSummonVitals(GameClient master, CreatureCard card, int hp, int mp);

    /// <summary>
    /// The vitals a summon out has now, on its card and to whoever sees it. What changes them goes through
    /// <see cref="Combat.Vitals"/> first: a value read before is never handed back.
    /// </summary>
    void ShowSummonVitals(GameClient master, CreatureCard card);

    /// <summary>A summon moved by a spell: it stands there from now on.</summary>
    void PlaceSummon(GameClient master, uint handle, float x, float y) { }

    /// <summary>A summon brought back to life by a spell or a state: its card gets back the point its death took.</summary>
    Task OnSummonResurrectedAsync(GameClient master, CreatureCard card) => Task.CompletedTask;

    bool Evolve(GameClient client, CreatureCard card);

    /// <summary>
    /// <c>TM_CS_PUTON_ITEM</c> (200) on a summon handle (<c>onPutonItem</c> with a summon target): answers the request
    /// itself, <c>AccessDenied</c> when the handle is not one of the master's summons.
    /// </summary>
    Task EquipItemAsync(GameClient client, GameActionPackets.PutonItemRequest request) => Task.CompletedTask;

    /// <summary><c>TM_CS_PUTOFF_ITEM</c> (201) on a summon handle (<c>onPutoffItem</c>).</summary>
    Task UnequipItemAsync(GameClient client, GameActionPackets.PutoffItemRequest request) => Task.CompletedTask;

    /// <summary>An item is about to vanish: its summon takes it off, and the summon of a card hands its own gear back.</summary>
    Task ReleaseItemAsync(GameClient client, ItemEntity item) => Task.CompletedTask;
}

/// <summary>A summon in the world as a monster fights it: where it is, how alive it is, and its body and stats.</summary>
public readonly record struct SummonTarget(uint Handle, float X, float Y, byte Layer, int Hp, int Mp, int Level,
    StatBlock Stats, float Size, float Scale, CreatureExpertise Expertise = null);

public enum CardTamingStatus { Tamed, NoEmptyCard, NotSaved }

/// <summary><paramref name="Creature"/> is the resource's name, <paramref name="Name"/> the one the new creature drew.</summary>
public readonly record struct CardTamingResult(CardTamingStatus Status, string Creature = null, string Name = null);

public enum SummonLevelStatus { Raised, AlreadyAtOrAbove, ExceedsFormMax, NoExpCurve, Unavailable }

public readonly record struct SummonLevelResult(SummonLevelStatus Status, int Level, int MaxLevel);

public enum SummonEvolveStatus { Evolved, LevelTooLow, FinalForm, Unavailable }

public readonly record struct SummonEvolveResult(SummonEvolveStatus Status, int NewForm, int RequiredLevel);

public enum SummonSkillResetStatus { Reset, AlreadyEmpty, NotSaved, Unavailable }

public readonly record struct SummonSkillResetResult(SummonSkillResetStatus Status, int RemovedCount, int RestoredJp);

/// <summary>
/// Taming, formation and summoning, ported from the official server source: <c>GameProc.cpp</c>
/// (<c>SetTamer</c>, <c>ClearTamer</c>, <c>ProcTame</c>, <c>AllocNewSummon</c>),
/// <c>StructPlayer::EquipSummon</c>/<c>DoSummon</c>/<c>DoUnSummon</c>, <c>StructSkill</c>'s taming checks and
/// <c>BroadcastTamingMessage</c>.
/// </summary>
public sealed partial class CreatureService : ICreatureService, ICreatureEventListener, IDisposable
{
    private const int TamingSkill = BuffCatalog.TamingSkill;
    private const byte ChatPartySystem = (byte)ChatType.PartySystem;

    private readonly ILogger _logger = Log.ForContext<CreatureService>();
    private readonly ICreatureCatalog _catalog;
    private readonly ICharacterService _characters;
    private readonly Dungeons.DungeonRooms _rooms;
    private readonly MonsterWorldState _world;
    private readonly ICombatService _combat;
    private readonly SummonWorldService _summons;
    private readonly IPlayerVisibilityService _players;
    private readonly IPartyService _parties;
    private readonly IBuffCatalog _skills;
    private readonly ICombatRandom _random;
    private readonly System.Threading.Lock _lock = new();
    private readonly Dictionary<long, Taming> _tamings = new();
    private readonly Dictionary<uint, SummonMove> _moves = new();
    private readonly Dictionary<uint, SummonSwing> _swings = new();
    private readonly Dictionary<GameClient, List<CreatureCard>> _pendingWarpCards = new();
    private readonly SkillCatalog _skillTrees;
    private readonly IPkFieldService _pkFields;
    private readonly ISkillPassiveCatalog _passives;
    private readonly Rates.IRateService _rates;

    /// <summary>Dead summons still in the world, by handle, with their master and the tick they died at.</summary>
    private readonly Dictionary<uint, (GameClient Master, uint Since)> _deadSince = new();
    private readonly PeriodicLoop _loop;

    private readonly Progression.ITitleService _titles;
    private readonly IItemWearCatalog _wearCatalog;
    private readonly IItemMatchCatalog _itemMatch;
    private readonly Casting.ICastInterrupts _castInterrupts;
    private readonly Stats.IItemStatCatalog _itemStats;
    private readonly Stats.ItemGrowthCatalog _growth;
    private readonly FrozenSet<long> _cardIds;
    private readonly IEtherealWear _ethereal;
    private readonly IStateCatalog _states;
    private readonly IStatService _stats;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, Buffs.SavedCoolTime[]> _parkedCooldowns = new();

    public CreatureService(ICreatureCatalog catalog, ICharacterService characters, MonsterWorldState world,
        ICombatService combat, SummonWorldService summons, IPlayerVisibilityService players = null,
        IPartyService parties = null, IBuffCatalog skills = null, CreatureEvents events = null,
        ICombatRandom random = null, bool runTicks = true, SkillCatalog skillTrees = null,
        ISkillPassiveCatalog passives = null, Rates.IRateService rates = null, IPkFieldService pkFields = null,
        Progression.ITitleService titles = null, IItemWearCatalog wearCatalog = null,
        IItemMatchCatalog itemMatch = null, Stats.IItemStatCatalog itemStats = null,
        Casting.ICastInterrupts castInterrupts = null, IEtherealWear ethereal = null, IStateCatalog states = null,
        Weight.IInventoryChangeFeed inventory = null, IStatService stats = null,
        Stats.ItemGrowthCatalog growth = null, Dungeons.DungeonRooms rooms = null)
    {
        _rooms = rooms;
        _growth = growth;
        _stats = stats;
        _ethereal = ethereal;
        _states = states;
        if (inventory is not null)
        {
            inventory.BagRead += OnBagRead;
        }

        _wearCatalog = wearCatalog;
        _castInterrupts = castInterrupts;
        _itemMatch = itemMatch;
        _itemStats = itemStats;
        _titles = titles;
        _pkFields = pkFields;
        _skillTrees = skillTrees;
        _passives = passives;
        _rates = rates;
        _catalog = catalog;
        _cardIds = (catalog?.CardIds ?? Array.Empty<int>()).Select(id => (long)id).ToFrozenSet();
        _characters = characters;
        _world = world;
        _combat = combat;
        _summons = summons;
        _players = players;
        _parties = parties;
        _skills = skills;
        _random = random ?? CombatRandom.Shared;
        events?.Attach(this);
        if (runTicks)
        {
            _loop = PeriodicLoop.Start("creatures", TimeSpan.FromMilliseconds(100), Tick);
        }
    }

    private sealed record Taming(GameClient Tamer, long CardItemId, int SkillLevel, int MonsterId)
    {
        public uint Deadline { get; set; }
    }

    private sealed class SummonMove
    {
        public float X, Y, DestX, DestY;
        public uint StartTick;
        public byte Speed;
        public Movement.WalkLead Lead { get; } = new();
    }

    private sealed class SummonSwing
    {
        public GameClient Master;
        public long CardItemId;
        public long TargetInstanceId;
        public DateTime NextSwingAt;

        /// <summary>The last <c>TOO_FAR</c> sent for this swing (<c>m_nLastCantAttackTime</c>), 0 before the first.</summary>
        public uint LastCantAttackTick;
    }

    /// <summary><c>StructSummon::onCantAttack</c>: at most one <c>TOO_FAR</c> per 100 ticks (1 s).</summary>
    public const uint CantAttackIntervalTicks = 100;

    /// <summary>
    /// The taming window: past <see cref="CreatureRules.TamingIntervalTicks"/> without a hit of the tamer, or when
    /// the monster has given up its enemy (it goes home), the tamer is cleared (<c>MonsterAI.cpp</c>).
    /// </summary>
    public void ProcessTamings(uint now)
    {
        List<long> expired;
        lock (_lock)
        {
            expired = _tamings
                .Where(pair => unchecked((int)(now - pair.Value.Deadline)) > 0
                               || !_world.TryGetAggro(pair.Key, out _, out _))
                .Select(pair => pair.Key)
                .ToList();
        }

        foreach (var instanceId in expired)
        {
            if (_world.IsAlive(instanceId))
            {
                ClearTamer(instanceId, broadcast: true);
            }
        }
    }

    private int _ticks;

    private void Tick()
    {
        PeriodicLoop.Step("creatures", () => ProcessSwings(DateTime.UtcNow));
        if (++_ticks % 10 == 0)
        {
            var now = ServerClock.Now;
            PeriodicLoop.Step("creatures", () => ProcessTamings(now));
            PeriodicLoop.Step("creatures", () => ProcessDeadSummons(now));
            PeriodicLoop.Step("creatures", () => ProcessSubSummons(now));
        }

        if (_ticks % 30 == 0) PeriodicLoop.Step("creatures", ProcessRegeneration);
    }

    public void Dispose() => _loop?.Dispose();
}
