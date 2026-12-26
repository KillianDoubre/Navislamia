using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Network.Clients;

public class ConnectionInfo
{
    /// <summary>The jobs left behind, the oldest first. Read by the combat while a job changes: replaced whole, never changed in place.</summary>
    public IReadOnlyList<(int Job, int JobLevel)> PreviousJobs { get; set; } = Array.Empty<(int Job, int JobLevel)>();
    public long[] BeltItemIds { get; set; } = Array.Empty<long>();

    /// <summary>The cards of <see cref="BeltItemIds"/>, slot for slot, null where the slot is empty.</summary>
    public Navislamia.Game.Services.Belt.BeltCard[] BeltCards { get; set; } = Array.Empty<Navislamia.Game.Services.Belt.BeltCard>();

    /// <summary>The slots the worn belt opens (<c>m_nBeltSlotMax</c>).</summary>
    public int BeltSlotCount { get; set; }

    /// <summary>One belt change at a time: each reads the session the previous one left.</summary>
    public System.Threading.SemaphoreSlim BeltGate { get; } = new(1, 1);

    /// <summary>The worn items the ethereal wear can reach (<see cref="Navislamia.Game.Services.EtherealWear"/>), set with the stats.</summary>
    public IReadOnlyList<Navislamia.Game.Services.EtherealCandidate> EtherealGear { get; set; } = Array.Empty<Navislamia.Game.Services.EtherealCandidate>();
    public IReadOnlyList<StatEffect> ItemEffects { get; set; } = Array.Empty<StatEffect>();
    public IReadOnlyList<StatEffect> PassiveEffects { get; set; } = Array.Empty<StatEffect>();
    public IReadOnlyList<StatEffect> BuffEffects { get; set; } = Array.Empty<StatEffect>();

    /// <summary>What the passives take from other stats, the character's own or its main summon's (32301, 32304).</summary>
    public IReadOnlyList<ParamBasedEffect> ParamEffects { get; set; } = Array.Empty<ParamBasedEffect>();

    /// <summary>The learned passives that are rules and not stats (<see cref="PassiveModifiers"/>).</summary>
    public IReadOnlyList<ActivePassive> RulePassives { get; set; } = Array.Empty<ActivePassive>();
    public int MainTitleId { get; set; }
    public IReadOnlyList<StatEffect> TitleEffects { get; set; } = Array.Empty<StatEffect>();

    /// <summary>The five secondary titles (<c>m_pSubTitle</c>), 0 for an empty slot.</summary>
    public int[] SubTitleIds { get; set; } = new int[Navislamia.Game.Services.Progression.TitleCatalog.SubTitleCount];

    /// <summary>The tick before which the main title may not change again (<c>m_tRemainTitleTime</c>). Session only.</summary>
    public uint MainTitleLockedUntil { get; set; }

    /// <summary><c>GetWeaponClass</c>: the main-hand weapon's class, the double one with its twin in the other hand.</summary>
    public ItemType? EquippedWeapon { get; set; }

    /// <summary><c>IsWearShield</c>: a shield (class 210) in the shield slot, what shield-only passives ask for.</summary>
    public bool WearsShield { get; set; }

    /// <summary>
    /// What the shield slot holds when it is not a shield: a second weapon (dual wield) or the arrows of an archer,
    /// with its handle and count. Seeded with the stats.
    /// </summary>
    public Navislamia.Game.Services.Combat.LeftHandItem LeftHand { get; set; }

    /// <summary>The main-hand weapon's <c>AttackRange</c> (its range × 100); 0 bare-handed.</summary>
    public float WeaponAttackRange { get; set; }

    /// <summary><c>m_fBowInterval</c>: the share of the interval the bow or crossbow in hand rests after its shot.</summary>
    public float BowInterval { get; set; }

    /// <summary>The main-hand weapon's own effects, which the left hand of a dual wielder does not share.</summary>
    public IReadOnlyList<Navislamia.Game.Services.Stats.StatEffect> RightWeaponEffects { get; set; } =
        Array.Empty<Navislamia.Game.Services.Stats.StatEffect>();

    /// <summary>The items worn when <see cref="ItemEffects"/> was resolved, and the character level it was resolved for:
    /// what an item gives grows with its wearer's level, so a level-up resolves it again.</summary>
    public IReadOnlyList<Navislamia.Game.DataAccess.Entities.Telecaster.ItemEntity> WornItems { get; set; } =
        Array.Empty<Navislamia.Game.DataAccess.Entities.Telecaster.ItemEntity>();

    public int GearLevel { get; set; }

    /// <summary>The endurance the soulstones lost and that is not written yet, by item; held by <c>EtherealWear</c>'s lock.</summary>
    public Dictionary<long, int> StoneWear { get; private set; } = new();

    /// <summary>
    /// The jeweller who opened the socketing window and the one who opened the repair window: <c>SetLastContact</c>. Neither
    /// request is served to a player who did not ask an NPC in view for it.
    /// </summary>
    public uint SoulstoneCraftNpc { get; set; }

    public uint SoulstoneRepairNpc { get; set; }

    /// <summary>The state effects and the skills the worn items give for as long as they are worn.</summary>
    public IReadOnlyList<Navislamia.Game.Services.Combat.ActiveStateRule> GearStates { get; set; } =
        Array.Empty<Navislamia.Game.Services.Combat.ActiveStateRule>();

    public IReadOnlyList<Navislamia.Game.Network.Packets.Game.AddedSkillEntry> GearSkills { get; set; } =
        Array.Empty<Navislamia.Game.Network.Packets.Game.AddedSkillEntry>();

    /// <summary>Guards <see cref="ActiveBuffs"/>: the expiry tick and the client thread both touch it.</summary>
    public System.Threading.Lock BuffLock { get; } = new();

    public List<ActiveBuff> ActiveBuffs { get; } = new();

    /// <summary>What the last death took off <see cref="ActiveBuffs"/>, and when. Guarded by <see cref="BuffLock"/>.</summary>
    public ActiveBuff[] StatesLostAtDeath { get; set; } = Array.Empty<ActiveBuff>();

    public uint DiedAt { get; set; }
    public Dictionary<uint, List<ActiveBuff>> StoredSummonBuffs { get; } = new();

    /// <summary>Active auras by <see cref="Services.Buffs.AuraToggle.Group"/>: one aura per group at a time.</summary>
    public Dictionary<int, int> ActiveAuras { get; } = new();

    /// <summary>When each lit aura last took its mana. Guarded by <see cref="BuffLock"/>.</summary>
    public Dictionary<int, uint> AuraPaidAt { get; } = new();

    /// <summary>Guarded by <see cref="CastLock"/>.</summary>
    public Dictionary<int, uint> SkillCooldowns { get; } = new();

    /// <summary>
    /// When the character may strike again (<c>StructCreature::m_nNextAttackableTime</c>). It outlives the attack: a request
    /// repeated or aimed at another target never brings the next swing forward.
    /// </summary>
    public DateTime NextSwingAt { get; set; }

    public DateTime NextSwingFrom(DateTime now) => NextSwingAt > now ? NextSwingAt : now;

    /// <summary>
    /// The saved cool times of the creatures' skills, by card, until the card is loaded. Guarded by <see cref="SummonLock"/>.
    /// </summary>
    public Dictionary<long, List<SavedCoolTime>> StoredCardCooldowns { get; } = new();

    public SemaphoreSlim ItemUseLock { get; } = new(1, 1);
    public SemaphoreSlim EquipmentLock { get; } = new(1, 1);
    public SemaphoreSlim SkillLearnLock { get; } = new(1, 1);
    public SemaphoreSlim StorageLock { get; } = new(1, 1);
    public SemaphoreSlim LobbyLock { get; } = new(1, 1);

    /// <summary>
    /// Held through a request of the creature farm: each reads the farm, judges it and writes it back, so two sent together
    /// would pay the same hours, or the gift of the same day, twice.
    /// </summary>
    public SemaphoreSlim FarmLock { get; } = new(1, 1);

    /// <summary>Held while a skill card is bound or freed, so that <see cref="BoundSkillCards"/> follows the saves in order.</summary>
    public SemaphoreSlim SkillCardLock { get; } = new(1, 1);

    /// <summary>The ready tick of each <c>cool_time_group</c>; locked on itself.</summary>
    public Dictionary<int, uint> ItemCooldowns { get; } = new();
    public ushort NextStateHandle { get; set; }
    public string AccountName { get; set; }
    public List<string> CharacterList { get; set; } = new();
    public uint CharacterHandle { get; set; }
    public byte[] WearFrame { get; set; }
    public long? PartyId { get; set; }
    public long? GuildId { get; set; }
    public long? AllianceId { get; set; }
    public byte GuildPermission { get; set; }
    public int CharacterStamina { get; set; }
    public uint TargetHandle { get; set; }
    /// <summary>The HP and MP: what is worked out from them goes through its methods, never read here and written back.</summary>
    public Navislamia.Game.Services.Combat.Vitals Vitals { get; } = new();
    public int CharacterHp { get => Vitals.Hp; set => Vitals.Hp = value; }
    public int CharacterMaxHp { get; set; }
    public int CharacterMp { get => Vitals.Mp; set => Vitals.Mp = value; }
    public int CharacterLevel { get; set; }
    public int CharacterRace { get; set; }
    public int CharacterJob { get; set; }
    public int CharacterJobLevel { get; set; }
    public long CharacterExp { get; set; }
    public System.Threading.Lock ProgressLock { get; } = new();
    public long CharacterJp { get; set; }

    /// <summary>The talent points (<c>tp</c>): granted by the master class, spent on talent skills, given back by a reset.</summary>
    public int CharacterTalentPoint { get; set; }
    /// <summary>
    /// The gold the session holds, persisted on save. A booth trade moves gold between two sessions from
    /// two receiving threads, so a check followed by a write would let two purchases spend the same coins:
    /// every change goes through <see cref="AddGold"/>, <see cref="TryDebitGold"/> or
    /// <see cref="TryCreditGold"/>, which judge and write under <see cref="GoldLock"/>.
    /// </summary>
    public long CharacterGold
    {
        get { lock (GoldLock) { return _characterGold; } }
        set { lock (GoldLock) { _characterGold = value; } }
    }

    public readonly System.Threading.Lock GoldLock = new();

    private long _characterGold;

    /// <summary>
    /// The exit save is written: what the session holds no longer reaches the character, so it neither spends nor
    /// receives. An operation still queued behind it would otherwise move gold the character has already taken along.
    /// </summary>
    private bool _progressClosed;

    /// <summary>What the exit save writes; nothing changes the balances of this session afterwards.</summary>
    public Navislamia.Game.Services.CharacterProgress CloseProgress()
    {
        lock (ProgressLock)
        lock (GoldLock)
        {
            _progressClosed = true;
            return ReadProgress();
        }
    }

    /// <summary>A character enters the world: its balances are read from the database.</summary>
    public void OpenProgress()
    {
        lock (ProgressLock)
        lock (GoldLock)
        {
            _progressClosed = false;
        }

        lock (_settlementLock) _leaving = false;
    }

    private readonly System.Threading.Lock _settlementLock = new();
    private int _settlements;
    private bool _leaving;
    private System.Threading.Tasks.TaskCompletionSource _settled;

    /// <summary>
    /// Holds the exit save back while an operation changes both the session's balances and the database: saved in the
    /// middle, one of the two would be missing — gold made or lost. Null once the character leaves; nothing starts then.
    /// </summary>
    public IDisposable Settle()
    {
        lock (_settlementLock)
        {
            if (_leaving) return null;
            _settlements++;
            return new Settlement(this);
        }
    }

    /// <summary>The character leaves: no operation starts any more, and the task ends with the last one running.</summary>
    public System.Threading.Tasks.Task LeaveAsync()
    {
        lock (_settlementLock)
        {
            _leaving = true;
            if (_settlements == 0) return System.Threading.Tasks.Task.CompletedTask;
            _settled ??= new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            return _settled.Task;
        }
    }

    private sealed class Settlement(ConnectionInfo info) : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            lock (info._settlementLock)
            {
                if (_ended) return;
                _ended = true;
                if (--info._settlements > 0) return;
                info._settled?.TrySetResult();
                info._settled = null;
            }
        }
    }

    public Navislamia.Game.Services.CharacterProgress ReadProgress()
    {
        lock (ProgressLock)
        lock (GoldLock)
        {
            return new(CharacterLevel, CharacterJobLevel, CharacterExp, CharacterJp, CharacterGold, CharacterChaos, X, Y,
                PkMode, GetPvpProgress(), CharacterStamina, GetHuntaholicProgress());
        }
    }

    /// <summary>Takes <paramref name="amount"/> JP if the session holds them; nothing changes otherwise.</summary>
    public bool TrySpendJp(long amount)
    {
        lock (ProgressLock)
        {
            if (_progressClosed || amount < 0 || CharacterJp < amount)
            {
                return false;
            }

            CharacterJp -= amount;
            return true;
        }
    }

    /// <summary>Takes <paramref name="amount"/> lak if the session holds it; nothing changes otherwise.</summary>
    public bool TrySpendLak(int amount)
    {
        lock (ProgressLock)
        {
            if (_progressClosed || amount < 0 || CharacterChaos < amount) return false;
            CharacterChaos -= amount;
            return true;
        }
    }

    public void RefundLak(int amount)
    {
        lock (ProgressLock) CharacterChaos += amount;
    }

    /// <summary>Gives back JP taken by <see cref="TrySpendJp"/> for something that did not happen.</summary>
    public void RefundJp(long amount)
    {
        lock (ProgressLock) CharacterJp += amount;
    }

    /// <summary>Adds (or, negative, removes) gold without a bound, as a kill reward or a GM command does.</summary>
    public long AddGold(long amount)
    {
        lock (GoldLock)
        {
            _characterGold += amount;
            return _characterGold;
        }
    }

    /// <summary>Takes <paramref name="amount"/> if the session holds it; nothing changes otherwise.</summary>
    public bool TryDebitGold(long amount)
    {
        lock (GoldLock)
        {
            if (_progressClosed || amount < 0 || _characterGold < amount)
            {
                return false;
            }

            _characterGold -= amount;
            return true;
        }
    }

    /// <summary>Adds <paramref name="amount"/> unless the balance would pass <paramref name="max"/>.</summary>
    public bool TryCreditGold(long amount, long max)
    {
        lock (GoldLock)
        {
            if (_progressClosed || amount < 0 || _characterGold + _expectedGold > max - amount)
            {
                return false;
            }

            _characterGold += amount;
            return true;
        }
    }

    private long _expectedGold;

    /// <summary>
    /// Announces gold that comes only if a save succeeds: it takes its place under <paramref name="max"/> but cannot be
    /// spent yet. Credited at once, it could be moved elsewhere (a storage, another trade) before the save fails and
    /// takes it back. Ends with <see cref="ReceiveExpectedGold"/> or <see cref="ForgetExpectedGold"/>.
    /// </summary>
    public bool TryExpectGold(long amount, long max)
    {
        lock (GoldLock)
        {
            if (_progressClosed || amount < 0 || _characterGold + _expectedGold > max - amount)
            {
                return false;
            }

            _expectedGold += amount;
            return true;
        }
    }

    /// <summary>The save succeeded: the gold is there. Returns the balance.</summary>
    public long ReceiveExpectedGold(long amount)
    {
        lock (GoldLock)
        {
            _expectedGold -= amount;
            return _characterGold += amount;
        }
    }

    public void ForgetExpectedGold(long amount)
    {
        lock (GoldLock) _expectedGold -= amount;
    }

    /// <summary>
    /// Set while a booth purchase or sale of this session is between its checks and its database write:
    /// a second request in the meantime is dropped, like <see cref="CommercialTakeoutInProgress"/>.
    /// </summary>
    public int BoothTradeInProgress;
    public int CharacterChaos { get; set; }

    private int _huntaholicPoint;
    private int _huntaholicEnterCount;

    /// <summary>
    /// HuntaHolic points (<c>Characters.HuntaholicPoint</c>), seeded at world entry and saved with the
    /// progress. A market purchase and a hunt reward change it from two threads, so it moves under
    /// <see cref="GoldLock"/> like the gold it is paid next to.
    /// </summary>
    public int HuntaholicPoint
    {
        get { lock (GoldLock) { return _huntaholicPoint; } }
        set { lock (GoldLock) { _huntaholicPoint = value; } }
    }

    /// <summary>The HuntaHolic entries left today (<c>Characters.HuntaholicEnterCount</c>), never below 0.</summary>
    public int HuntaholicEnterCount
    {
        get { lock (GoldLock) { return _huntaholicEnterCount; } }
        set { lock (GoldLock) { _huntaholicEnterCount = Math.Max(0, value); } }
    }

    /// <summary>
    /// The HP and MP the player entered HuntaHolic with (<c>StoreCurrentStatesOnEnterInstanceGame</c>'s
    /// <c>hhp</c>/<c>hmp</c>), given back when it leaves (<c>RestoreStatesOnLeaveInstanceGame</c>). -1 when none is
    /// kept. Session only: the reference keeps them as flags across a relog.
    /// </summary>
    public int HuntaholicEnterHp { get; set; } = -1;
    public int HuntaholicEnterMp { get; set; } = -1;

    /// <summary>Persistent Deathmatch kill/death counts (<c>Characters.FlagList</c>, served in 4253).</summary>
    public int DeathmatchKills { get; set; }
    public int DeathmatchDeaths { get; set; }

    /// <summary>The Deathmatch mode entered (1 ranked, 2 free), 0 outside Deathmatch.</summary>
    public int DeathmatchType { get; set; }

    /// <summary>Vitals saved on entering Deathmatch (<c>RestoreStatesOnLeaveInstanceGame</c>), -1 when none is kept.</summary>
    public int DeathmatchEnterHp { get; set; } = -1;
    public int DeathmatchEnterMp { get; set; } = -1;

    /// <summary>Where the entry spell was cast (<c>hx</c>/<c>hy</c>), null when the arena was reached another way.</summary>
    public Navislamia.Game.Services.ReturnPoints.ReturnPoint? DeathmatchEntry { get; set; }

    /// <summary>
    /// <c>m_tNextAuctionUsableTime</c>: the ar_time before which an auction request answers <c>CoolTime</c> (3 s after
    /// a search, 1 s after a list).
    /// </summary>
    public uint NextAuctionUsableTime { get; set; }

    /// <summary>When the entries are refilled next (local time), set at world entry.</summary>
    public DateTime NextHuntaholicRefill { get; set; } = DateTime.MaxValue;

    /// <summary>Adds points, capped at <c>HUNTAHOLIC_MAX_OWNABLE_POINT</c> and floored at 0; returns the balance.</summary>
    public int AddHuntaholicPoint(long amount)
    {
        lock (GoldLock)
        {
            _huntaholicPoint = (int)Math.Clamp(_huntaholicPoint + amount, 0L,
                Navislamia.Game.Services.Huntaholic.HuntaholicEntryRefill.MaxOwnablePoint);
            return _huntaholicPoint;
        }
    }

    /// <summary>
    /// Takes <paramref name="gold"/> and <paramref name="points"/> together, or neither: a HuntaHolic market
    /// line is paid in both (official <c>onBuyItem</c>). Returns the code the purchase is refused with.
    /// </summary>
    public Navislamia.Game.Network.Packets.ResultCode TryDebitGoldAndHuntaholicPoint(long gold, long points)
    {
        lock (GoldLock)
        {
            if (_progressClosed || gold < 0 || _characterGold < gold)
            {
                return Navislamia.Game.Network.Packets.ResultCode.NotEnoughMoney;
            }

            if (points < 0 || _huntaholicPoint < points)
            {
                return Navislamia.Game.Network.Packets.ResultCode.NotEnoughHuntaholicPoint;
            }

            _characterGold -= gold;
            _huntaholicPoint -= (int)points;
            return Navislamia.Game.Network.Packets.ResultCode.Success;
        }
    }

    /// <summary>Adds <paramref name="amount"/> entries (negative removes), never below 0; returns what is left.</summary>
    public int AddHuntaholicEnterCount(int amount)
    {
        lock (GoldLock)
        {
            _huntaholicEnterCount = Math.Max(0, _huntaholicEnterCount + amount);
            return _huntaholicEnterCount;
        }
    }

    public Navislamia.Game.Services.Huntaholic.HuntaholicProgress GetHuntaholicProgress()
    {
        lock (GoldLock) return new(_huntaholicPoint, _huntaholicEnterCount);
    }

    /// <summary>
    /// The creature formation as stored on the character (six item handles at most), read once at world
    /// entry. Both the login TM_EQUIP_SUMMON (303) and the answer to TM_CS_GET_SUMMON_SETUP_INFO (324)
    /// are built from it, so the two cannot disagree. One source only: sending the two frames from two
    /// different reads would make the window depend on which one the player opened.
    /// </summary>
    public long[] SummonSlots { get; set; } = Array.Empty<long>();

    /// <summary>
    /// The creature cards of the bag, by item id, with their summons, loaded at world entry and kept in step by taming and
    /// formation. Guarded by <see cref="SummonLock"/>.
    /// </summary>
    public Dictionary<long, Navislamia.Game.Services.Creatures.CreatureCard> CreatureCards { get; } = new();

    /// <summary>What the creatures of the session hold now, for the file kept when the database refuses it.</summary>
    public IReadOnlyList<Navislamia.Game.Services.SummonProgress> CreatureProgress()
    {
        lock (SummonLock) return CreatureCards.Values.Where(card => card.HasSummon).Select(card => card.Progress()).ToList();
    }

    /// <summary>The card item id of the summon <c>m_pMainSummon</c> names (in the world or to re-enter at login), 0 for none.</summary>
    public long MainSummonCardId { get; set; }

    /// <summary>
    /// The card item id of the second summon out (<c>m_pSubSummon</c>, the double summon), 0 for none. It goes back at <see
    /// cref="NextUnsummonTick"/> unless an infinite-summon state holds it.
    /// </summary>
    public long SubSummonCardId { get; set; }

    /// <summary><c>m_nNextUnSummonTime</c>: the ar_time tick the second summon goes back at.</summary>
    public uint NextUnsummonTick { get; set; }

    /// <summary>Whether an <c>EF_INFINITE_SUMMON_TIME</c> state was seen on the last check, to notice its changes.</summary>
    public bool InfiniteSummonTime { get; set; }

    /// <summary>The ticks the infinite-summon state leaves the second summon when it ends (its <c>value_0</c> × 100).</summary>
    public uint InfiniteSummonGrace { get; set; }

    /// <summary>The creature cards were loaded at world entry: inventory changes may be diffed against them.</summary>
    public bool CreatureCardsLoaded { get; set; }

    /// <summary>The reads of the creature cards that follow the changes of the bag.</summary>
    public RefreshTurn CreatureCardRefresh { get; } = new();

    /// <summary>The card a taming in progress marked (<c>ITEM_FLAG_TAMING</c>, kept in memory), 0 for none.</summary>
    public long TamingCardItemId { get; set; }

    /// <summary>The monster being tamed (<c>StructPlayer::GetTamingTarget</c>), -1 for none.</summary>
    public long TamingTargetInstanceId { get; set; } = -1;

    /// <summary>The handle of the summon the character rides (<c>m_nRideIdx</c>), 0 when on foot.</summary>
    public uint RideHandle { get; set; }

    /// <summary>
    /// The riding state a ride item put on (<c>m_nRidingStateCode</c>) and its values, null when not riding one.
    /// Read through <see cref="Navislamia.Game.Services.Riding.ItemRiding.Current"/>, which drops it once the state
    /// is no longer among <see cref="ActiveBuffs"/>.
    /// </summary>
    public Navislamia.Game.Services.Riding.ItemRide ItemRide { get; set; }

    /// <summary>
    /// <c>m_nTurnOnPkModeTime</c>/<c>m_nTurnOffPkModeTime</c>: the ar_time ticks at which a requested PK switch takes
    /// effect, 0 when none is pending, both under <see cref="PkModeLock"/>.
    /// </summary>
    public uint TurnOnPkAt { get; set; }
    public uint TurnOffPkAt { get; set; }
    public System.Threading.Lock PkModeLock { get; } = new();

    /// <summary><c>GetLastLogoutRequestedTime</c>: when the player last asked to leave (25 or 26), null if it did not.</summary>
    public uint? LogoutRequestedAt { get; set; }

    /// <summary>When the character entered the world or was last warped, null once it has acted (<c>ArrivalProtection</c>).</summary>
    public uint? ArrivedAt { get; set; }

    /// <summary>What the player said lately on the channels everybody hears (<c>GlobalChatRules</c>).</summary>
    public Navislamia.Game.Services.Chat.GlobalChatHistory GlobalChat { get; private set; } = new();

    /// <summary>
    /// The pet the character has out, called by its cage (<c>PetSummonService</c>), or null. Guarded by
    /// <see cref="PetLock"/>: an item use and a warp can both move it. The player visibility reads the
    /// reference <b>without</b> that lock (a reference read is atomic): it holds an observer's visibility lock
    /// at that point, and the pet path takes the two in the other order.
    /// </summary>
    public Navislamia.Game.Services.Pets.ActivePet ActivePet { get; set; }

    public System.Threading.Lock PetLock { get; } = new();

    /// <summary>
    /// The pet handle of each cage, given with its <c>TS_SC_ADD_PET_INFO</c> (351) at world entry or on the first call:
    /// the client registers the pet under it, and the <c>TS_SC_ENTER</c> of a call must carry the same one. Under
    /// <see cref="PetLock"/>.
    /// </summary>
    public Dictionary<long, uint> PetHandles { get; } = new();

    /// <summary>The pets a 353 offered to name, by pet handle, with their cage: only those may be named (354). Under <see cref="PetLock"/>.</summary>
    public Dictionary<uint, uint> PetNameOffers { get; } = new();

    /// <summary>
    /// The summons this character has in the world (<c>SummonWorldService</c>), replaced whole on every change
    /// under <see cref="SummonLock"/> so that a reader — the player visibility, under an observer's lock —
    /// takes a consistent snapshot without it.
    /// </summary>
    public Navislamia.Game.Services.SummonPresence[] Summons { get; set; } =
        Array.Empty<Navislamia.Game.Services.SummonPresence>();

    public System.Threading.Lock SummonLock { get; } = new();

    /// <summary>
    /// The value of the last <c>TM_CS_SET_PET_FILTER</c> (355): the item types the pet collects
    /// (<see cref="Navislamia.Game.Services.Pets.PetPickupFilter"/>), the client's own default until one arrives.
    /// </summary>
    public uint PetPickupFilter { get; set; } = Navislamia.Game.Services.Pets.PetPickupFilter.Default;

    /// <summary>
    /// Where the character is heading: the last waypoint of its last move request, or its position after
    /// a world entry or a warp. <see cref="X"/>/<see cref="Y"/> is where it started, the destination is
    /// where a follower should go (the pet).
    /// </summary>
    public float DestinationX { get; set; }
    public float DestinationY { get; set; }

    /// <summary>
    /// The <c>TS_SC_MOVE</c> speed of a character with no stats known: the default move speed of 120 on the
    /// wire. The official <c>onMoveRequest</c> echoes <c>GetRealMoveSpeed()</c>, the move speed divided by 7;
    /// this used to be 100, which the peers saw as a run six times too fast.
    /// </summary>
    public const byte EchoedMoveSpeed = 17;

    /// <summary>The cast between its <c>ST_Casting</c> and its fire, under <see cref="CastLock"/>.</summary>
    public Navislamia.Game.Services.Casting.PendingCast PendingCast { get; set; }

    /// <summary>The common delay of the last spell, under <see cref="CastLock"/>; null once it is over.</summary>
    public Navislamia.Game.Services.Casting.SkillRecovery SkillRecovery { get; set; }

    /// <summary><c>IsUsingSkill</c>: a spell is being cast, or its common delay is not over.</summary>
    public bool IsUsingSkill
    {
        get
        {
            lock (CastLock) return PendingCast is not null || SkillRecovery is not null;
        }
    }

    public readonly System.Threading.Lock CastLock = new();

    private uint? _heldUntil;

    /// <summary>The tick the fear the player runs from began, null when it is not running.</summary>
    public uint? FleeingSince { get; set; }

    /// <summary>A push or a rush keeps the player where it put it until a tick; of two, the later one holds.</summary>
    public void HoldUntil(uint tick, uint now)
    {
        lock (CastLock)
        {
            if (unchecked((int)(tick - now)) <= 0) return;
            if (_heldUntil is not { } held || unchecked((int)(tick - held)) > 0) _heldUntil = tick;
        }
    }

    public bool IsHeld(uint now)
    {
        lock (CastLock)
        {
            if (_heldUntil is not { } held) return false;
            if (unchecked((int)(held - now)) > 0) return true;
            _heldUntil = null;
            return false;
        }
    }

    /// <summary>
    /// The experience the last death took (<c>StructPlayer</c> <c>+0x1d0</c>): a resurrection gives a share of it
    /// back, a respawn in town forfeits it.
    /// </summary>
    public long DeathExpLoss { get; set; }

    /// <summary>
    /// The speed of the character's current walk: <see cref="EchoedMoveSpeed"/> slowed by its load
    /// (<see cref="Navislamia.Game.Services.Weight.WeightRules.MoveSpeed"/>), set at each move request and used
    /// for the echo, the peers' copy and the position estimate alike.
    /// </summary>
    public byte MoveSpeed { get; set; } = EchoedMoveSpeed;

    /// <summary>
    /// What the bag weighs, worn items excluded. Kept in step by
    /// <see cref="Navislamia.Game.Services.Weight.CarriedWeightService"/>.
    /// </summary>
    public float CarriedWeight { get; set; }

    /// <summary>When the next item of the bag runs out (<c>Ticks</c>, UTC), 0 for none; read with the weight.</summary>
    public long NextItemExpiry;

    /// <summary>An item of the bag only runs out while its owner plays: its clock is saved with the character.</summary>
    public bool HasItemClocks { get; set; }

    /// <summary>1 while the items that ran out are being removed.</summary>
    public int ItemExpiryInProgress;

    /// <summary>The weighings that follow the changes of the bag.</summary>
    public RefreshTurn WeightRefresh { get; } = new();

    /// <summary>
    /// The server tick at which the character was last known at (<see cref="X"/>, <see cref="Y"/>) while
    /// heading for its destination: a move request, a region update, a world entry or a warp.
    /// </summary>
    public uint MoveStartTick { get; set; }

    /// <summary>
    /// Where the character is at <paramref name="nowTick"/>, estimated from its last known position and its
    /// destination at <see cref="EchoedMoveSpeed"/> with the monsters' interpolation. The client does not
    /// report its position continuously; each region update corrects the estimate.
    /// </summary>
    public (float X, float Y) PositionAt(uint nowTick)
    {
        if (CurrentPath is { } walk)
        {
            // The whole accepted path, leg by leg (ArMoveVector), as long as nothing moved the character since.
            return Navislamia.Game.Services.MonsterMovement.PositionAlong(X, Y, walk.Points, walk.Ends, walk.StartTick,
                nowTick);
        }

        var length = MathF.Sqrt((DestinationX - X) * (DestinationX - X) + (DestinationY - Y) * (DestinationY - Y));
        var endTick = Navislamia.Game.Services.MonsterMovement.EndTick(MoveStartTick, length, MoveSpeed);
        return Navislamia.Game.Services.MonsterMovement.PositionAt(X, Y, DestinationX, DestinationY, MoveStartTick,
            endTick, nowTick);
    }

    /// <summary>The accepted path, as long as nothing moved the character since.</summary>
    private MovePath CurrentPath => _movePath is { } walk && walk.StartTick == MoveStartTick && walk.Points.Length > 0
        && walk.Points[^1].X == DestinationX && walk.Points[^1].Y == DestinationY ? walk : null;

    /// <summary>The tick at which the character's walk is over.</summary>
    public uint WalkEndTick => CurrentPath is { } walk
        ? walk.Ends[^1]
        : Navislamia.Game.Services.MonsterMovement.EndTick(MoveStartTick,
            MathF.Sqrt((DestinationX - X) * (DestinationX - X) + (DestinationY - Y) * (DestinationY - Y)), MoveSpeed);

    /// <summary>How far ahead of the server's estimate the client has claimed to be lately.</summary>
    public Navislamia.Game.Services.Movement.WalkLead WalkLead { get; } = new();

    private sealed record MovePath((float X, float Y)[] Points, uint[] Ends, uint StartTick);

    private volatile MovePath _movePath;

    /// <summary>
    /// <c>SetMultipleMove</c> of an accepted walk: from (<paramref name="x"/>, <paramref name="y"/>) along
    /// <paramref name="path"/> at <see cref="MoveSpeed"/>, from <paramref name="nowTick"/>. An empty path is a stop there.
    /// </summary>
    public void BeginWalk(float x, float y, (float X, float Y)[] path, uint nowTick)
    {
        X = x;
        Y = y;
        MoveStartTick = nowTick;
        (DestinationX, DestinationY) = path.Length > 0 ? path[^1] : (x, y);
        _movePath = path.Length > 0
            ? new MovePath(path, Navislamia.Game.Services.MonsterMovement.PathEndTicks(x, y, path, nowTick, MoveSpeed),
                nowTick)
            : null;
    }

    /// <summary>
    /// Moves the walk's origin to (<paramref name="x"/>, <paramref name="y"/>) at <paramref name="nowTick"/> without
    /// changing where it goes: the legs already walked are dropped, the rest is timed again from there.
    /// </summary>
    /// <returns>The legs left.</returns>
    public (float X, float Y)[] Rebase(float x, float y, uint nowTick)
    {
        var remaining = Array.Empty<(float X, float Y)>();
        if (_movePath is { } walk && walk.StartTick == MoveStartTick)
        {
            var next = Array.FindIndex(walk.Ends, end => unchecked((int)(nowTick - end)) < 0);
            if (next >= 0) remaining = walk.Points[next..];
        }
        else if (DestinationX != X || DestinationY != Y)
        {
            remaining = new[] { (DestinationX, DestinationY) };
        }

        BeginWalk(x, y, remaining, nowTick);
        return remaining;
    }

    /// <summary>
    /// The PK mode, loaded from <c>Characters.PkMode</c> on world entry and persisted again by the
    /// session save. It reaches the client only through the actor status mask
    /// (<see cref="Navislamia.Game.Network.Packets.Game.ActorStatus.ForPlayer"/>): the protocol has
    /// no PK packet of its own.
    /// </summary>
    public bool PkMode { get; set; }

    /// <summary>
    /// <c>StructPlayer::GetLocationId</c>: the <c>WorldLocation</c> id of the place the character stands in, 0 when
    /// unknown, set by <c>PlayerLocationService</c> under <see cref="LocationLock"/>.
    /// </summary>
    public int LocationId { get; set; }

    /// <summary>The tick of the last location check, for the periodic one.</summary>
    public uint LastLocationCheck { get; set; }

    public System.Threading.Lock LocationLock { get; } = new();
    public decimal ImmoralPoint { get; set; }

    /// <summary>The guild commands that only read (<c>/ginfo</c>…). The client asks for the icon of every guild around.</summary>
    public Navislamia.Game.Services.BoundedTurn GuildReads { get; } = new(64);

    /// <summary>The ethereal stone's durability (<c>Characters.EtherealStoneDurability</c>), seeded at world entry.</summary>
    public long EtherealStone { get; set; }
    public int PkCount { get; set; }
    public int DkCount { get; set; }
    public Navislamia.Game.Services.PvpProgress GetPvpProgress()
    {
        lock (ProgressLock) return new(ImmoralPoint, PkCount, DkCount);
    }

    /// <summary>
    /// <c>Characters.Permission</c>, read on world entry and changed by <c>/setrole</c>. Its staff tier
    /// (<see cref="Navislamia.Game.Services.GmCommands.StaffRoles.Of"/>) decides which commands it may run and
    /// which players they may act on.
    /// </summary>
    public int CharacterPermission { get; set; }
    public bool AutoUsed { get; set; }

    /// <summary>
    /// The three actor states the GM commands toggle. They reach the client only through the status
    /// mask (<see cref="Navislamia.Game.Network.Packets.Game.ActorStatus.ForPlayer"/>), which is a
    /// snapshot: every send passes all of them, together with <see cref="PkMode"/>.
    /// </summary>
    public bool IsSitting { get; set; }

    /// <summary>
    /// The rest of a sitting player, as the last regeneration tick left it; null when standing. Only
    /// <see cref="Navislamia.Game.Services.PlayerRegenerationService"/> reads and writes it.
    /// </summary>
    public Navislamia.Game.Services.RestProgress Rest { get; set; }
    public bool IsBattleMode { get; set; }

    /// <summary>
    /// In a duel, its countdown included; set by <see cref="Navislamia.Game.Services.Compete.CompeteService"/> and carried
    /// by the status mask, without which the client refuses to attack the opponent.
    /// </summary>
    public bool IsCompeting { get; set; }
    public bool IsWalking { get; set; }

    /// <summary>
    /// Set by the GM command <c>/immortal</c>: monsters still swing but deal no damage
    /// (<see cref="Navislamia.Game.Services.ICombatService.RollMonsterHit"/>). Session only.
    /// </summary>
    public bool IsImmortal { get; set; }

    /// <summary>
    /// Set by the GM command <c>/speed</c>: the stat move speed replaced by this value (120 is the base), so the
    /// client's own walk, the echo and the peers' copy all follow. Null = the computed speed. Session only.
    /// </summary>
    public int? MoveSpeedOverride { get; set; }

    /// <summary>
    /// 1 while an item resurrection is between its check and its effect. That path waits on the database
    /// to consume the item, and the character is still at 0 HP meanwhile: without this, two requests sent
    /// together would both pass the dead check and consume two items for one resurrection.
    /// </summary>
    public int ResurrectionInProgress;

    /// <summary>
    /// 1 while a commercial storage takeout (10005) is between resolving its row and consuming it. The goods
    /// are delivered in between, and the requests are fired without awaiting each other: without this, two
    /// takeouts sent together would both resolve the full row and both deliver it.
    /// </summary>
    public int CommercialTakeoutInProgress;

    /// <summary>
    /// 1 while a job change is being committed (validation, database, packets): a second confirmation sent in the
    /// meantime would otherwise change the job twice. Taken with <c>Interlocked.CompareExchange</c>.
    /// </summary>
    public int JobChangeInProgress;

    /// <summary>The clock handshake: once it is over, the client reads every time field on the server's clock.</summary>
    public Navislamia.Game.Services.ClockSync Clock { get; private init; } = new();
    public DateTime NextInventoryArrangeAt { get; set; }
    public DateTime NextStorageArrangeAt { get; set; }
    public string CharacterName { get; set; }
    public byte Layer { get; set; }

    /// <summary>
    /// The event area this session is currently inside, or 0 for none. Written only by
    /// <c>EventAreaService</c>, from a claim the server verified against its own position, or from
    /// its own position detection. There is no server answer for either packet.
    /// </summary>
    public int CurrentEventAreaId { get; set; }

    /// <summary>
    /// The <c>WorldLocation.id</c> the character currently stands in, shared by the whole 902/903 family
    /// and, later, by the 901. It stays 0 until the position → location mapping exists: neither rzu
    /// (which always sends 0) nor Navislamia can resolve a position to a location id today.
    /// </summary>
    public int CurrentLocationId { get; set; }
    public readonly System.Threading.Lock NpcVisibilityLock = new();
    public readonly System.Threading.Lock MonsterVisibilityLock = new();
    public readonly System.Threading.Lock PropVisibilityLock = new();
    public Dictionary<long, uint> SpawnedNpcs { get; } = new();
    public Dictionary<uint, long> SpawnedNpcIdsByHandle { get; } = new();
    public Dictionary<long, uint> SpawnedMonsters { get; } = new();

    /// <summary>
    /// Visible field props, both ways: a prop is activated by casting at its handle, so resolution
    /// must be O(1) and must never reach a prop outside this client's visible set.
    /// </summary>
    public Dictionary<long, uint> SpawnedProps { get; } = new();

    public Dictionary<uint, long> SpawnedPropInstancesByHandle { get; } = new();

    /// <summary>
    /// The players this client was told about: the object id of the pair to the handle it is presented
    /// with. For a player the id <b>is</b> the handle — <c>character.Id</c> — and unlike NPCs,
    /// monsters and props it is the same for every observer, because <c>TS_SC_MOVE</c> and
    /// <c>TS_SC_LEAVE</c> carry a single handle. Guarded by <see cref="PlayerVisibilityLock"/>; the
    /// visibility socle keeps both sides of a pair in step.
    /// </summary>
    public Dictionary<long, uint> SpawnedPlayers { get; } = new();

    public readonly System.Threading.Lock GroundItemVisibilityLock = new();
    public HashSet<uint> SpawnedGroundItems { get; } = new();

    public readonly System.Threading.Lock PlayerVisibilityLock = new();

    /// <summary>
    /// The fixed physical traits of this character, captured at world entry from the entity the local
    /// <c>TS_SC_ENTER</c> is built from: the session has no <c>CharacterEntity</c>, and a peer cannot be
    /// presented without them. Null until the character enters the world.
    /// </summary>
    public PlayerAppearance Appearance { get; set; }

    /// <summary>
    /// Resolves a client-visible monster handle back to its instance id, so nothing can act on an object
    /// the client cannot see. The scan is over this client's visible set only — a handful of monsters —
    /// and only ever runs on a player action, which is why monsters keep no reverse dictionary the way
    /// NPCs do.
    /// </summary>
    public bool TryResolveMonster(uint handle, out long instanceId)
    {
        instanceId = -1;
        if (handle == 0)
        {
            return false;
        }

        lock (MonsterVisibilityLock)
        {
            foreach (var (id, spawnedHandle) in SpawnedMonsters)
            {
                if (spawnedHandle != handle)
                {
                    continue;
                }

                instanceId = id;
                return true;
            }
        }

        return false;
    }

    /// <summary>The handle this client knows a monster by, or 0 if it cannot see it.</summary>
    public uint GetMonsterHandle(long instanceId)
    {
        lock (MonsterVisibilityLock)
        {
            return SpawnedMonsters.TryGetValue(instanceId, out var handle) ? handle : 0;
        }
    }
    public uint NpcDialogHandle { get; set; }
    public long NpcDialogRevision { get; set; }
    public int NpcQuestCode { get; set; }

    /// <summary>The title of the page shown, the NPC's name: the pages of its quests bear it too.</summary>
    public string NpcDialogTitle { get; set; } = string.Empty;

    /// <summary>
    /// The market whose window <c>MarketService.Open</c> just opened for <see cref="NpcDialogHandle"/>, or
    /// an empty string. <c>TM_CS_BUY_ITEM</c> (251) carries no market name, and the reference resolves a
    /// purchase through the market its last contact named (<c>GetLastContactStr("market")</c>,
    /// <c>WorldSession.cpp:733</c>): this is that memory, dropped with the dialog it belongs to (<see
    /// cref="ClearNpcDialog"/>), which is also what a purchase reads to know a counter is open.
    /// </summary>
    public string OpenMarketName { get; set; } = string.Empty;

    /// <summary>The open market was opened by an item of the bag: it sells without an NPC in front of the player.</summary>
    public bool CarriesMarket { get; set; }

    public HashSet<string> NpcDialogTriggers { get; } = new();

    /// <summary>
    /// The quest mark of each quest NPC for this player, by NPC id (<see cref="QuestMarkRules"/>): read by every NPC
    /// <c>TS_SC_ENTER</c>, replaced whole by <c>QuestService.RefreshNpcMarksAsync</c> at the official moments.
    /// </summary>
    public volatile IReadOnlyDictionary<int, uint> NpcQuestMarks = EmptyQuestMarks;

    public static readonly IReadOnlyDictionary<int, uint> EmptyQuestMarks = new Dictionary<int, uint>();

    /// <summary>
    /// The items the player's unfinished collection quests ask for: what decides whether a quest item on the ground may be
    /// taken. Replaced whole by <c>QuestService.RefreshAsync</c>, which every change of the quests or of the bag goes through.
    /// </summary>
    public volatile IReadOnlySet<int> QuestItemsNeeded = NoQuestItems;

    private static readonly IReadOnlySet<int> NoQuestItems = new HashSet<int>();

    /// <summary>
    /// The handle of the character known to carry no quest, 0 otherwise: its kills and its bag then ask the database
    /// nothing. Written by <c>QuestService</c> only, under the character's gate, which every new quest goes through.
    /// </summary>
    public volatile uint QuestlessHandle;

    /// <summary>
    /// The quests in progress, for what a monster's death says or leaves to its killer: 600 monsters ask, at every kill.
    /// Null while unknown. Written with <see cref="QuestItemsNeeded"/>.
    /// </summary>
    public volatile IReadOnlySet<int> QuestsInProgress;

    /// <summary>Mark refreshes asked and not yet done: one runs at a time, a request during it runs it once more.</summary>
    public int NpcQuestMarkRequests;
    public Navislamia.Game.Services.LearnedSkills LearnedSkills { get; } = new();

    /// <summary>Bound skill cards by item handle → (skill id, card enhance).</summary>
    public Dictionary<uint, (int SkillId, int Enhance)> BoundSkillCards { get; } = new();

    /// <summary>Highest bound skill card enhance for <paramref name="skillId"/>, or 0 when none is bound.</summary>
    public int BoundSkillCardEnhance(int skillId)
    {
        lock (BoundSkillCards)
        {
            var best = 0;
            foreach (var entry in BoundSkillCards.Values)
            {
                if (entry.SkillId == skillId && entry.Enhance > best) best = entry.Enhance;
            }

            return best;
        }
    }

    /// <summary>The title evaluations asked together make one or two: see <c>TitleService.RefreshAsync</c>.</summary>
    public RefreshTurn TitleRefresh { get; } = new();

    /// <summary>
    /// What the last title evaluation read from the session (<c>TitleService.Signature</c>): a kill that counts no title
    /// condition skips the evaluation while the session still says the same. Null until the first evaluation.
    /// </summary>
    public volatile long[] TitleSignature;

    /// <summary>
    /// The count of each item an item-held title condition watches (<c>TitleCatalog.HeldItemIds</c>), as the last title
    /// evaluation read the bag: an inventory change that moves none of them evaluates nothing. Null until then.
    /// </summary>
    public volatile long[] TitleHeldItems;
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }

    /// <summary>
    /// The position the character reappears at after death: the position persisted with the character
    /// at world entry, captured by <c>GameActions.OnLogin</c>. No new column, no migration.
    /// </summary>
    public float RespawnX { get; set; }
    public float RespawnY { get; set; }
    public byte RespawnLayer { get; set; }
    public int AccountId { get; set; }
    public bool AuthVerified { get; set; }
    public byte PcBangMode { get; set; }
    public int EventCode { get; set; }
    public int Age { get; set; }
    public float ContinuousPlayTime { get; set; }
    public float ContinuousLogoutTime { get; set; }
    public string NameToDelete { get; set; }
    public bool StorageSecurityCheck { get; set; } = false;

    /// <summary>Whether a trade window is open with another player (<c>PlayerTradeService</c>).</summary>
    public bool IsTrading { get; set; }

    /// <summary>Guards <see cref="Booth"/>: the receiving thread writes it, readers may not race it.</summary>
    public readonly System.Threading.Lock BoothLock = new();

    private StartBoothRequest _booth;

    /// <summary>
    /// The booth this character declared with <c>TM_CS_START_BOOTH</c> (700), or null when none is open.
    /// Nothing is persisted and nothing is broadcast: a booth does not survive a disconnection and is
    /// visible to no client.
    /// </summary>
    public StartBoothRequest Booth
    {
        get { lock (BoothLock) { return _booth; } }
    }

    /// <summary>Whether a booth is open, i.e. whether the action lock of <c>BoothRules</c> applies.</summary>
    public bool IsBoothOpen
    {
        get { lock (BoothLock) { return _booth != null; } }
    }

    /// <summary>
    /// Opens the booth, replacing a declaration already held: the client's creation window cannot send
    /// a second <c>700</c> without closing the exchange window first, and no source describes a
    /// cumulative form.
    /// </summary>
    public void OpenBooth(StartBoothRequest booth)
    {
        lock (BoothLock)
        {
            _booth = booth;
        }
    }

    /// <summary>
    /// The booth type the status mask publishes: 1 (sell) or 2 (buy) while a booth is open, 0 otherwise.
    /// </summary>
    public byte BoothType
    {
        get { lock (BoothLock) { return _booth?.Type ?? 0; } }
    }

    /// <summary>
    /// Reads and replaces the booth in one step under <see cref="BoothLock"/>: a trade reserves the
    /// quantities it takes, so two customers can never buy the same unit. <paramref name="update"/> is
    /// pure and receives null when no booth is open; returning null closes it.
    /// </summary>
    public T UpdateBooth<T>(Func<StartBoothRequest, (StartBoothRequest Next, T Result)> update)
    {
        lock (BoothLock)
        {
            var (next, result) = update(_booth);
            _booth = next;
            return result;
        }
    }

    /// <summary>Closes the booth and forgets its declared items. Returns whether one was open.</summary>
    public bool CloseBooth()
    {
        lock (BoothLock)
        {
            var wasOpen = _booth != null;
            _booth = null;
            return wasOpen;
        }
    }

    /// <summary>
    /// Guards <see cref="WatchedBoothHandle"/>: the receiving thread writes it on a 702 or a 704, and
    /// the same regime as <see cref="BoothLock"/> applies — no reader may race a writer.
    /// </summary>
    public readonly System.Threading.Lock BoothWatchLock = new();

    private uint? _watchedBoothHandle;

    /// <summary>
    /// The booth handle this session last asked to watch with <c>TM_CS_WATCH_BOOTH</c> (702), or null
    /// when it watches nothing. It is what <c>TM_CS_STOP_WATCH_BOOTH</c> (704) closes, and it is
    /// forgotten with the character session. Nothing else in the repository reads it: the booth is not
    /// broadcast and a 703 is built on demand only.
    /// </summary>
    public uint? WatchedBoothHandle
    {
        get { lock (BoothWatchLock) { return _watchedBoothHandle; } }
    }

    /// <summary>
    /// Records the observed booth, replacing a handle already held: the client sends one 702 per
    /// observation and the latest one is the truth it expects to be looking at.
    /// </summary>
    public void BeginWatchingBooth(uint boothHandle)
    {
        lock (BoothWatchLock)
        {
            _watchedBoothHandle = boothHandle;
        }
    }

    /// <summary>Forgets the observed booth. Returns whether one was being watched.</summary>
    public bool StopWatchingBooth()
    {
        lock (BoothWatchLock)
        {
            var wasWatching = _watchedBoothHandle != null;
            _watchedBoothHandle = null;
            return wasWatching;
        }
    }

    public void ClearVisibleObjects()
    {
        lock (NpcVisibilityLock)
        {
            SpawnedNpcs.Clear();
            SpawnedNpcIdsByHandle.Clear();
            ClearNpcDialog();
        }

        lock (MonsterVisibilityLock)
        {
            SpawnedMonsters.Clear();
        }

        lock (PropVisibilityLock)
        {
            SpawnedProps.Clear();
            SpawnedPropInstancesByHandle.Clear();
        }

        lock (PlayerVisibilityLock)
        {
            SpawnedPlayers.Clear();
        }

        lock (GroundItemVisibilityLock)
        {
            SpawnedGroundItems.Clear();
        }
    }

    /// <summary>
    /// Resolves a client-visible prop handle back to its instance id.
    /// </summary>
    public bool TryResolveProp(uint handle, out long instanceId)
    {
        lock (PropVisibilityLock)
        {
            return SpawnedPropInstancesByHandle.TryGetValue(handle, out instanceId);
        }
    }

    public uint SummonNameChangeTarget { get; set; }
    public string ScriptWindowTrigger { get; set; } = string.Empty;
    public Navislamia.Game.Services.ScriptWindow ScriptWindow { get; set; }
    public System.Threading.Lock NameChangeLock { get; } = new();
    public System.Threading.Tasks.Task NameChangeCompletion { get; set; } = System.Threading.Tasks.Task.CompletedTask;
    public bool IsInvisible { get; set; }
    public uint ChatBlockUntil { get; set; }
    public int ChatBlockRemaining(uint now) => ChatBlockUntil == 0 ? 0 : Math.Max(0, unchecked((int)(ChatBlockUntil - now)) / 100);

    public Navislamia.Game.Services.EnergyCounter Energy { get; } = new();

    /// <summary>The tick of the last periodic save (<c>m_nLastSaveTime</c>); 0 until the save loop first sees the character.</summary>
    public uint LastSaveTick { get; set; }

    /// <summary>
    /// The player is back in the lobby: the session of its next character, new but for what belongs to the account and the
    /// connection. This one is left behind, and whoever still holds it sees that its character is gone.
    /// </summary>
    public ConnectionInfo ForNextCharacter()
    {
        CharacterHandle = 0;
        CharacterName = string.Empty;
        CloseBooth();
        StopWatchingBooth();
        ClearVisibleObjects();

        return new ConnectionInfo
        {
            AccountName = AccountName,
            AccountId = AccountId,
            AuthVerified = AuthVerified,
            CharacterList = CharacterList,
            PcBangMode = PcBangMode,
            EventCode = EventCode,
            Age = Age,
            ContinuousPlayTime = ContinuousPlayTime,
            ContinuousLogoutTime = ContinuousLogoutTime,
            Clock = Clock
        };
    }

    public void ClearNpcDialog()
    {
        NpcDialogRevision++;
        NpcQuestCode = 0;
        NpcDialogTitle = string.Empty;
        NpcDialogHandle = 0;
        NpcDialogTriggers.Clear();

        // The trade window is bound to the dialog that opened it: a dialog that ended (or moved to
        // another NPC) no longer sells. TM_CS_BUY_ITEM (251) reads this to refuse with 7.
        OpenMarketName = string.Empty;
        CarriesMarket = false;
    }
}
