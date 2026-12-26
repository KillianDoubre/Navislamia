using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Navislamia.AuthServer.Accounts;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Services.Creatures;
using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Infrastructure;

/// <summary>An item as the client holds it, from its 85-byte inventory record.</summary>
public sealed record BagItem(uint Handle, int Code, long Uid, long Count, byte Enhance, uint Flag, short Wear, int Index,
    int Durability = 0, byte Level = 0)
{
    public bool InStorage => Wear == -2;
    public bool Worn => Wear >= 0;
}

/// <summary>An object of the world as its ENTER announced it, moved by its 8.</summary>
public sealed record Seen(uint Handle, byte Kind, float X, float Y, byte[] Enter)
{
    public const byte PlayerKind = 0, NpcKind = 1, ItemKind = 2, MonsterKind = 3, SummonKind = 4, PropKind = 6, PetKind = 7;
}

/// <summary>What a scenario prepares in the database between the creation of the character and its world entry.</summary>
public sealed record Setup
{
    /// <summary>Permission 100: the scenario uses the ADMIN commands to set its scene.</summary>
    public bool Admin { get; init; }
    public Race Race { get; init; } = Race.Deva;
    public (int X, int Y)? At { get; init; }

    /// <summary>It does nothing once arrived, so nobody can strike it yet (<c>ArrivalProtection</c>).</summary>
    public bool Idle { get; init; }
    public long Gold { get; init; }

    /// <summary>(resource id, count) added to the bag.</summary>
    public (int Code, long Count)[] Items { get; init; } = Array.Empty<(int, long)>();

    /// <summary>Creatures already bound to their card and formed, with the spells that call them: no taming to play.</summary>
    public Creature[] Creatures { get; init; } = Array.Empty<Creature>();

    /// <summary>Anything else.</summary>
    public Action<CharacterEntity>? Character { get; init; }
}

/// <summary>A creature given ready to a player: its <c>SummonResource</c> id, its card, and what it has reached.</summary>
public sealed record Creature(int Id, int Card, int Level = 1, int Jp = 0, int Hp = 1_000_000, int Enhance = 0,
    params (int Skill, byte Level)[] Skills);

/// <summary>
/// A player of the 7.3 client without its window: it logs in through the real AuthServer, creates its character, enters
/// the world and keeps what the client would show (bag, gold, properties, visible objects) from the frames received.
/// Every frame is logged, so a scenario waits for one with <see cref="ExpectAsync(ushort, Func{byte[], bool}?, TimeSpan?)"/>
/// from its last <see cref="Mark"/>.
/// </summary>
public sealed partial class Player : IAsyncDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromSeconds(30);
    private const string Password = "e2e";
    private static int _sequence;
    private static readonly RunMetrics Metrics = new();

    private readonly System.Threading.Lock _lock = new();
    private readonly List<byte[]> _log = new();
    private readonly List<(long At, bool Sent, byte[] Frame)> _trace = new();
    private TaskCompletionSource _arrived = NewSignal();
    private PacketLink _link = null!;
    private Task _receiving = Task.CompletedTask;
    private readonly ConcurrentDictionary<uint, bool> _dead = new();
    private int _mark;

    private Player(string account) => Account = account;

    public string Account { get; }
    public string Name { get; private set; } = "";
    public Race Race { get; private set; }
    public long Id => Handle;
    public uint Handle { get; private set; }
    public float X { get; private set; }
    public float Y { get; private set; }
    public byte Layer { get; private set; }
    public long Gold { get; private set; }
    public int Level { get; private set; }
    public long Exp { get; private set; }
    public long Jp { get; private set; }
    public uint Status { get; private set; }
    public bool Connected => _link.Connected;

    /// <summary>The numeric properties received for the player itself (hp, mp, max_hp, level…).</summary>
    public ConcurrentDictionary<string, long> Properties { get; } = new();

    /// <summary>The bag, worn items and storage, by handle.</summary>
    public ConcurrentDictionary<uint, BagItem> Bag { get; } = new();

    public ConcurrentDictionary<uint, Seen> World { get; } = new();

    public long Hp => Properties.GetValueOrDefault("hp");
    public long Mp => Properties.GetValueOrDefault("mp");

    public IEnumerable<BagItem> ItemsOf(int code) => Bag.Values.Where(i => i.Code == code);

    public BagItem Item(int code) => ItemsOf(code).FirstOrDefault()
                                     ?? throw new AssertionException($"{Name} has no item {code}. {Describe()}");

    public long CountOf(int code) => ItemsOf(code).Where(i => !i.InStorage).Sum(i => i.Count);

    // ---- entering ----

    /// <summary>A new account and a new character in the world, prepared by <paramref name="setup"/>.</summary>
    public static async Task<Player> EnterAsync(Setup? setup = null)
    {
        setup ??= new Setup();
        var player = await LobbyAsync();
        player.Idle = setup.Idle;
        await player.CreateCharacterAsync(setup.Race);
        await player.PrepareAsync(setup);
        await player.EnterWorldAsync();
        return player;
    }

    /// <summary>Several players entering at once, on the same spot unless their setups say otherwise.</summary>
    public static async Task<Player[]> EnterAsync(params Setup[] setups) =>
        await Task.WhenAll(setups.Select(s => EnterAsync(s)));

    /// <summary>A new account at the character selection, without a character.</summary>
    public static async Task<Player> LobbyAsync()
    {
        var number = Interlocked.Increment(ref _sequence);
        var player = new Player($"e2e{number:0000}");
        await using (var auth = GameWorld.Auth())
        {
            var options = new DbContextOptionsBuilder<Navislamia.Game.DataAccess.Contexts.AuthContext>()
                .UseNpgsql(PrivatePostgres.ConnectionString("auth")).Options;
            await new AccountService(new AccountRepository(options)).CreateAccountAsync(player.Account, Password);
        }

        await player.ConnectAsync();
        return player;
    }

    /// <summary>The auth server's answer to a wrong or right password: 0 is accepted.</summary>
    public static async Task<ushort> TryAuthenticateAsync(string account, string password)
    {
        using var auth = new PacketLink("127.0.0.1", GameWorld.AuthPort, GameWorld.CipherKey, Metrics);
        auth.Send(Frames.AuthVersionFrame());
        auth.Send(Frames.AuthAccountFrame(account, password));
        return Frames.AuthResultCode(await auth.WaitForAsync(Frames.AuthResult, LoginTimeout, default));
    }

    private static int _probes;

    /// <summary>Waits until the game server is registered at the AuthServer: the seeded account sees it in its list.</summary>
    internal static async Task WaitForServerListAsync(TimeSpan timeout)
    {
        var probe = new Player($"e2eprobe{Interlocked.Increment(ref _probes)}");
        var options = new DbContextOptionsBuilder<Navislamia.Game.DataAccess.Contexts.AuthContext>()
            .UseNpgsql(PrivatePostgres.ConnectionString("auth")).Options;
        await new AccountService(new AccountRepository(options)).CreateAccountAsync(probe.Account, Password);
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await probe.AuthenticateAsync();
                return;
            }
            catch (InvalidOperationException) when (watch.Elapsed < timeout)
            {
                await Task.Delay(200);
            }
        }
    }

    private async Task<(string Ip, int Port, long Key)> AuthenticateAsync()
    {
        using var auth = new PacketLink("127.0.0.1", GameWorld.AuthPort, GameWorld.CipherKey, Metrics);
        auth.Send(Frames.AuthVersionFrame());
        auth.Send(Frames.AuthAccountFrame(Account, Password));
        var result = Frames.AuthResultCode(await auth.WaitForAsync(Frames.AuthResult, LoginTimeout, default));
        if (result != 0) throw new InvalidOperationException($"account refused ({result})");
        auth.Send(Frames.AuthServerListFrame());
        var servers = Frames.ServerList(await auth.WaitForAsync(Frames.AuthServerList, LoginTimeout, default));
        if (servers.Count == 0) throw new InvalidOperationException("no game server registered");
        auth.Send(Frames.AuthSelectServerFrame(servers[0].Index));
        var (code, key) = Frames.SelectServer(await auth.WaitForAsync(Frames.AuthSelectServerResult, LoginTimeout, default));
        if (code != 0) throw new InvalidOperationException($"server selection refused ({code})");
        return (servers[0].Ip, servers[0].Port, key);
    }

    /// <summary>The auth exchange and the game login, up to the character selection.</summary>
    public async Task ConnectAsync()
    {
        var (ip, port, key) = await AuthenticateAsync();
        _link = new PacketLink(ip, port, GameWorld.CipherKey, Metrics);
        _receiving = Task.Run(ReceiveAsync);
        Mark();
        Send(Frames.VersionFrame());
        Send(Frames.AccountWithAuthFrame(Account, key));
        await ExpectResultAsync(Frames.AccountWithAuth);
    }

    /// <summary>A game login with the right key or, shifted by <paramref name="keyOffset"/>, a wrong one.</summary>
    public async Task<ResultCode> TryConnectAsync(long keyOffset)
    {
        var (ip, port, key) = await AuthenticateAsync();
        _link = new PacketLink(ip, port, GameWorld.CipherKey, Metrics);
        _receiving = Task.Run(ReceiveAsync);
        Mark();
        Send(Frames.VersionFrame());
        Send(Frames.AccountWithAuthFrame(Account, key + keyOffset));
        var code = await ResultAsync(Frames.AccountWithAuth);
        _link.Dispose();
        await _receiving.WaitAsync(TimeSpan.FromSeconds(5));
        return code;
    }

    /// <summary>A second client logging in on the account of <paramref name="other"/>, up to the character selection.</summary>
    public static async Task<Player> SameAccountAsync(Player other)
    {
        var player = new Player(other.Account) { Name = other.Name, Race = other.Race };
        await player.ConnectAsync();
        return player;
    }

    public async Task<List<(string Name, int Race)>> CharacterListAsync()
    {
        Mark();
        Send(Frames.CharacterListFrame(Account));
        return Frames.Characters(await ExpectAsync(Frames.CharacterListResult));
    }

    public async Task CreateCharacterAsync(Race race = Race.Deva, string? name = null)
    {
        await CharacterListAsync();
        Name = name ?? NewName();
        Race = race;
        Mark();
        Send(Frames.CreateCharacterFrame(new LobbyCharacterInfo
        {
            Sex = 2, Race = (int)race, ModelId = new[] { 101, 205, 301, 401, 501 }, Name = Name,
            CreateTime = "", DeleteTime = "",
        }));
        await ExpectResultAsync(Frames.CreateCharacter);
    }

    /// <summary>A name no other character has: letters only, since a character name takes no separator.</summary>
    public static string NewName()
    {
        var number = Interlocked.Increment(ref _sequence);
        var letters = "";
        for (var i = 0; i < 4; i++, number /= 26) letters = (char)('a' + number % 26) + letters;
        return "Qa" + letters;
    }

    private async Task PrepareAsync(Setup setup)
    {
        await using var db = GameWorld.Telecaster();
        var character = await db.Characters.Include(c => c.Items).SingleAsync(c => c.CharacterName == Name);
        if (setup.Admin) character.Permission = 100;
        if (setup.At is { } at) character.Position = new[] { at.X, at.Y, 0 };
        character.Gold = setup.Gold;
        foreach (var (code, count) in setup.Items) character.Items.Add(NewItem(character, code, count));
        setup.Character?.Invoke(character);
        await db.SaveChangesAsync();
        if (setup.Creatures.Length > 0) await GiveAsync(db, character, setup.Creatures);
    }

    /// <summary>What a taming and a formation leave in the database.</summary>
    private static async Task GiveAsync(TelecasterContext db, CharacterEntity character, Creature[] creatures)
    {
        var given = new List<SummonEntity>();
        foreach (var creature in creatures)
        {
            var card = NewItem(character, creature.Card);
            card.Flag = CreatureRules.WithSummonFlag(ItemFlag.None);
            card.Enhance = (uint)creature.Enhance;
            card.Endurance = 0;
            card.EtherealDurability = new[] { 0, 15, 10, 6, 5, 3 }[creature.Enhance];
            character.Items.Add(card);
            await db.SaveChangesAsync();
            var summon = new SummonEntity
            {
                AccountId = character.AccountId, CharacterId = character.Id, SummonResourceId = creature.Id, CardItemId = card.Id,
                Name = "Beast" + card.Id, Lv = creature.Level, MaxLevel = creature.Level, Jlv = 1, Jp = creature.Jp, Sp = 1000,
                Hp = creature.Hp, Mp = 1_000_000, PreviousLevel = new int[2], PreviousSummonResourceIds = new long[2],
            };
            db.Summons.Add(summon);
            await db.SaveChangesAsync();
            db.SummonSkills.AddRange(creature.Skills.Select(s => new SummonSkillEntity { SummonId = summon.Id, SkillId = s.Skill, Level = s.Level }));
            given.Add(summon);
        }

        character.SummonSlotItemIds = given.Select(s => s.Id).Concat(new long[6]).Take(6).ToArray();
        db.CharacterSkills.AddRange(new[] { (1801, creatures.Length), (4001, 1), (4002, 1) }
            .Select(s => new CharacterSkillEntity { CharacterId = character.Id, SkillId = s.Item1, Level = (byte)s.Item2 }));
        await db.SaveChangesAsync();
    }

    public static ItemEntity NewItem(CharacterEntity character, int code, long count = 1) => new()
    {
        ItemResourceId = code, Amount = count, Level = 1, Endurance = 50, WearInfo = ItemWearType.None,
        Idx = character.Items.Count + 1, GenerateBySource = ItemGenerateSource.Basic,
    };

    public async Task EnterWorldAsync()
    {
        Bag.Clear();
        World.Clear();
        Properties.Clear();
        await CharacterListAsync();
        Mark();
        Send(Frames.LoginFrame(Name, (int)Race));
        var login = Frames.LoginResultOf(await ExpectAsync(Frames.LoginResult, timeout: LoginTimeout));
        if (login.Result != 0) throw new AssertionException($"{Name}: world entry refused ({login.Result})");
        // The status closes the bootstrap; the objects in view and the creatures follow it, then the item cool times.
        await ExpectAsync(Frames.StatusChange, f => f.U32(7) == Handle, LoginTimeout);
        await ExpectAsync(217, timeout: LoginTimeout, what: "the end of the world entry");
        if (!Idle) Act();
        await SettleAsync();
    }

    /// <summary>Whether it leaves its arrival protection be; otherwise it plays as soon as it arrives.</summary>
    public bool Idle { get; set; }

    /// <summary>The least act of a player: it picks itself as a target, then nobody.</summary>
    public void Act()
    {
        Send(Wire.Frame(511, Handle));
        Send(Wire.Frame(511, 0u));
    }

    /// <summary>Back to the character selection: 25, its result, then 23 and its own.</summary>
    public async Task ReturnToLobbyAsync()
    {
        Mark();
        Send(Wire.Frame(25));
        await ExpectResultAsync(25);
        Mark();
        Send(Wire.Frame(23));
        await ExpectResultAsync(23);
    }

    /// <summary>Leaves the game for good, then comes back with the same character.</summary>
    public async Task ReconnectAsync()
    {
        await DisconnectAsync();
        await ConnectAsync();
        await EnterWorldAsync();
    }

    public async Task DisconnectAsync()
    {
        _link.Dispose();
        await _receiving.WaitAsync(TimeSpan.FromSeconds(5));
        // The exit save runs behind the disconnection; the lobby reads what it wrote.
        await Task.Delay(700);
    }

    // ---- talking ----

    public void Send(byte[] frame)
    {
        lock (_lock) _trace.Add((Stopwatch.GetTimestamp(), true, frame));
        _link.Send(frame);
    }

    /// <summary>Marks, then sends a frame written field by field.</summary>
    public void Send(ushort id, params object[] fields)
    {
        Mark();
        Send(Wire.Frame(id, fields));
    }

    /// <summary>Marks, sends and returns the code of the answering TS_SC_RESULT.</summary>
    public async Task<ResultCode> AskAsync(ushort id, params object[] fields)
    {
        Send(id, fields);
        return await ResultAsync(id);
    }

    public void Say(string message, byte type = 0)
    {
        Mark();
        Send(Frames.ChatFrame(message, type));
    }

    public void Whisper(string to, string message)
    {
        Mark();
        var bytes = System.Text.Encoding.ASCII.GetBytes(message);
        Send(Wire.Frame(Frames.ChatRequest, new Text(to, 21), (byte)0, (byte)(bytes.Length + 1), (byte)3, bytes, (byte)0));
    }

    /// <summary>A GM command, and the system line that answers it.</summary>
    public async Task<string> CommandAsync(string command)
    {
        Say(command);
        var answer = Frames.ChatOf(await ExpectAsync(Frames.Chat, f => Frames.ChatOf(f) is var chat && chat.Sender == "@SYSTEM"
            && (command.StartsWith("/rate", StringComparison.Ordinal) || !IsAnnouncement(chat.Message))));
        return answer.Message;
    }

    /// <summary>The rate event of another scenario, told to everybody on the line that carries the answers.</summary>
    private static bool IsAnnouncement(string line) => line.StartsWith("Event: ", StringComparison.Ordinal)
        || line.StartsWith("The ", StringComparison.Ordinal) && line.Contains(" event ", StringComparison.Ordinal);

    /// <summary>The next chat line from <paramref name="sender"/> that starts with <paramref name="start"/>, since the mark.</summary>
    public async Task<string> LineAsync(string sender, string start = "", TimeSpan? timeout = null) =>
        Frames.ChatOf(await ExpectAsync(Frames.Chat, f =>
        {
            var chat = Frames.ChatOf(f);
            return chat.Sender == sender && chat.Message.StartsWith(start, StringComparison.Ordinal);
        }, timeout, $"a line of {sender} starting with \"{start}\"")).Message;

    // ---- waiting ----

    /// <summary>What arrives from now on is what the next expectations look at.</summary>
    public void Mark()
    {
        lock (_lock) _mark = _log.Count;
    }

    public static void MarkAll(params Player[] players)
    {
        foreach (var player in players) player.Mark();
    }

    /// <summary>The frames received since the mark.</summary>
    public byte[][] Received(ushort? id = null)
    {
        lock (_lock) return _log.Skip(_mark).Where(f => id is null || f.Id() == id).ToArray();
    }

    /// <summary>The first frame <paramref name="id"/> received since the mark that <paramref name="match"/> accepts.</summary>
    public async Task<byte[]> ExpectAsync(ushort id, Func<byte[], bool>? match = null, TimeSpan? timeout = null,
        string? what = null)
    {
        var watch = Stopwatch.StartNew();
        var limit = timeout ?? DefaultTimeout;
        int next;
        lock (_lock) next = _mark;
        while (true)
        {
            Task arrived;
            lock (_lock)
            {
                for (; next < _log.Count; next++)
                    if (_log[next].Id() == id && (match is null || match(_log[next]))) return _log[next];
                arrived = _arrived.Task;
            }

            var left = limit - watch.Elapsed;
            if (left <= TimeSpan.Zero || (!_link.Connected && arrived.IsCompleted))
                throw new AssertionException($"{Name} waited {limit.TotalSeconds:0.#} s for {what ?? $"a frame {id}"}. {Describe()}");
            await Task.WhenAny(arrived, Task.Delay(left < TimeSpan.FromMilliseconds(250) ? left : TimeSpan.FromMilliseconds(250)));
        }
    }

    /// <summary>The code of the TS_SC_RESULT answering <paramref name="request"/>.</summary>
    public async Task<ResultCode> ResultAsync(ushort request, TimeSpan? timeout = null) =>
        (ResultCode)(await ExpectAsync(Frames.Result, f => f.U16(7) == request, timeout, $"the result of {request}")).U16(9);

    public async Task ExpectResultAsync(ushort request, ResultCode code = ResultCode.Success)
    {
        var got = await ResultAsync(request);
        if (got != code) throw new AssertionException($"{Name}: request {request} answered {got}, {code} expected. {Describe()}");
    }

    /// <summary>Nothing matching arrives within <paramref name="during"/> after the mark.</summary>
    public async Task ExpectNothingAsync(ushort id, Func<byte[], bool>? match = null, TimeSpan? during = null, string? what = null)
    {
        await Task.Delay(during ?? TimeSpan.FromMilliseconds(700));
        if (Received(id).FirstOrDefault(f => match is null || match(f)) is { } frame)
            throw new AssertionException($"{Name} received {what ?? $"a frame {id}"} ({Convert.ToHexString(frame)}). {Describe()}");
    }

    /// <summary>Waits until <paramref name="condition"/> holds on what the client knows.</summary>
    public async Task UntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        var watch = Stopwatch.StartNew();
        var limit = timeout ?? DefaultTimeout;
        while (!condition())
        {
            if (watch.Elapsed > limit)
                throw new AssertionException($"{Name}: {what} did not happen within {limit.TotalSeconds:0.#} s. {Describe()}");
            await Task.Delay(20);
        }
    }

    /// <summary>Waits for a quiet moment: no frame but the periodic ones for 150 ms.</summary>
    public async Task SettleAsync()
    {
        var watch = Stopwatch.StartNew();
        int before;
        do
        {
            lock (_lock) before = _log.Count(f => !IsNoise(f));
            await Task.Delay(150);
        } while (watch.Elapsed < TimeSpan.FromSeconds(3) && CountSignificant() != before);

        int CountSignificant()
        {
            lock (_lock) return _log.Count(f => !IsNoise(f));
        }
    }

    // ---- walking ----

    public async Task WarpAsync(float x, float y)
    {
        Mark();
        Send(Frames.ChatFrame(FormattableString.Invariant($"/warp {x} {y}")));
        await ExpectAsync(Frames.Warp);
        await SettleAsync();
    }

    /// <summary>Walks in a straight line and waits for the walk to be over at the server's speed.</summary>
    public async Task WalkAsync(float x, float y)
    {
        var distance = MathF.Sqrt((x - X) * (x - X) + (y - Y) * (y - Y));
        Mark();
        Send(Frames.MoveRequestFrame(Handle, X, Y, Tick(), x, y));
        var echo = await ExpectAsync(Frames.Move, f => f.U32(11) == Handle);
        var speed = Math.Max(1, (int)echo.U8(16));
        await Task.Delay(TimeSpan.FromSeconds(distance * 30 / speed / 100 + 0.3));
        Send(Wire.Frame(7, Tick(), X, Y, 0f, true));
        await SettleAsync();
    }

    /// <summary>A walk as the client plays it: from a point, through others, at the speed byte of the <c>8</c>.</summary>
    private sealed record Walk((float X, float Y) From, (float X, float Y)[] Path, int Speed, uint StartTime);

    private readonly ConcurrentDictionary<uint, Walk> _walks = new();

    /// <summary>
    /// Where an actor is at a tick of the frames, not at the instant they are read: a busy machine reads them late. Its
    /// entry in <see cref="World"/> holds the end of its walk.
    /// </summary>
    private (float X, float Y) StandingAt(Seen actor, uint tick)
    {
        if (!_walks.TryGetValue(actor.Handle, out var walk)) return (actor.X, actor.Y);
        var left = Math.Max(0, unchecked((int)(tick - walk.StartTime))) * walk.Speed / 30f;
        var (x, y) = walk.From;
        foreach (var (toX, toY) in walk.Path)
        {
            var length = MathF.Sqrt((toX - x) * (toX - x) + (toY - y) * (toY - y));
            if (left < length) return (x + (toX - x) * left / length, y + (toY - y) * left / length);
            left -= length;
            (x, y) = (toX, toY);
        }

        return (x, y);
    }

    public static uint Tick() => (uint)(Environment.TickCount64 / 10);

    public IEnumerable<Seen> Monsters => World.Values.Where(o => o.Kind == Seen.MonsterKind);
    public IEnumerable<Seen> Npcs => World.Values.Where(o => o.Kind == Seen.NpcKind);
    public bool Sees(Player other) => World.ContainsKey(other.Handle);

    // ---- receiving ----

    private async Task ReceiveAsync()
    {
        try
        {
            await foreach (var frame in _link.Inbox.ReadAllAsync())
            {
                // SFrame.exe 0x649cb0: the client sends back the time it was given.
                if (frame.Id() == Frames.TimeSync) _link.Send(Frames.TimeSyncFrame(frame.U32(7)));
                TaskCompletionSource arrived;
                lock (_lock)
                {
                    Follow(frame);
                    _log.Add(frame);
                    _trace.Add((Stopwatch.GetTimestamp(), false, frame));
                    arrived = _arrived;
                    _arrived = NewSignal();
                }

                arrived.TrySetResult();
            }
        }
        finally
        {
            lock (_lock) _arrived.TrySetResult();
        }
    }

    private void Follow(byte[] f)
    {
        switch (f.Id())
        {
            case Frames.LoginResult:
                Handle = f.U32(9);
                (X, Y, Layer) = (f.F32(13), f.F32(17), f.U8(25));
                break;
            case Frames.Enter when f.U32(8) != Handle:
                World[f.U32(8)] = new Seen(f.U32(8), f.U8(25), f.F32(12), f.F32(16), f);
                break;
            case Frames.Leave:
                World.TryRemove(f.U32(7), out _);
                break;
            case Frames.Warp:
                (X, Y, Layer) = (f.F32(7), f.F32(11), f.U8(19));
                if (!Idle) Act();
                break;
            case Frames.Move when Frames.MoveDestination(f) is { } to:
                if (f.U32(11) == Handle) (X, Y) = to;
                else if (World.TryGetValue(f.U32(11), out var mover))
                {
                    _walks[mover.Handle] = new Walk(StandingAt(mover, f.U32(7)), Enumerable.Range(0, f.U16(17))
                        .Select(i => (f.F32(19 + 8 * i), f.F32(23 + 8 * i))).ToArray(), Math.Max(1, (int)f.U8(16)), f.U32(7));
                    World[mover.Handle] = mover with { X = to.X, Y = to.Y };
                }

                break;
            // A stop carries no point: the actor stands where its walk had brought it.
            case Frames.Move when f.U16(17) == 0 && f.U32(11) != Handle && World.TryGetValue(f.U32(11), out var halted):
                var (haltX, haltY) = StandingAt(halted, f.U32(7));
                _walks.TryRemove(halted.Handle, out _);
                World[halted.Handle] = halted with { X = haltX, Y = haltY };
                break;
            case 207:
                for (var i = 0; i < f.U16(7); i++)
                {
                    var at = 9 + 85 * i;
                    Bag[f.U32(at)] = new BagItem(f.U32(at), f.I32(at + 4), f.I64(at + 8), f.I64(at + 16), f.U8(at + 32),
                        f.U32(at + 34), f.I16(at + 75), f.I32(at + 81), f.I32(at + 24), f.U8(at + 33));
                }

                break;
            case 209:
                for (var i = 0; i < f.U8(7); i++) Remove(f.U32(8 + 12 * i), f.I64(12 + 12 * i));
                break;
            case 254:
                Remove(f.U32(7), long.MaxValue);
                break;
            case 255:
                if (Bag.TryGetValue(f.U32(7), out var counted)) Bag[counted.Handle] = counted with { Count = f.I64(11) };
                break;
            case 287:
                if (Bag.TryGetValue(f.U32(7), out var worn)) Bag[worn.Handle] = worn with { Wear = f.I16(11) };
                break;
            case 1001:
                Gold = f.I64(7);
                Properties["chaos"] = f.I32(15);
                break;
            case 1002 when f.U32(7) == Handle:
                Level = f.I32(11);
                break;
            case 1003 when f.U32(7) == Handle:
                (Exp, Jp) = (f.I64(11), f.I64(19));
                break;
            case Frames.StatusChange when f.U32(7) == Handle:
                Status = f.U32(11);
                break;
            case Frames.StatusChange when (f.U32(11) & (1 << 8)) != 0:
                _dead[f.U32(7)] = true;
                break;
            case Frames.Property when f.U32(7) == Handle && f.Length >= 36:
                Properties[Frames.PropertyOf(f).Name] = Frames.PropertyOf(f).Value;
                break;
            // A cast carries the caster's life and mana, which the client's gauges follow.
            case 401 when f.U32(10) == Handle:
                (Properties["hp"], Properties["mp"]) = (f.I32(40), f.I32(44));
                break;
            case 516 when f.U32(7) == Handle:
                (Properties["hp"], Properties["mp"]) = (f.I32(19), f.I32(23));
                break;
            case Frames.AttackEvent:
            {
                var (attacker, target, hp) = Frames.AttackOf(f);
                if (hp is { } left && target == Handle) Properties["hp"] = left;
                break;
            }
        }
    }

    private void Remove(uint handle, long count)
    {
        if (!Bag.TryGetValue(handle, out var item)) return;
        if (item.Count > count)
        {
            Bag[handle] = item with { Count = item.Count - count };
            return;
        }

        Bag.TryRemove(handle, out _);
        // SInventoryMgr and SStorageMgr::_onEraseItem: the client moves the following items up by itself.
        foreach (var behind in Bag.Values.Where(i => i.InStorage == item.InStorage && i.Index > item.Index).ToArray())
            Bag[behind.Handle] = behind with { Index = behind.Index - 1 };
    }

    // ---- telling ----

    private static bool IsNoise(byte[] f) => f.Id() is Frames.Move or 516 or Frames.TimeSync or Frames.ChatLocal;

    /// <summary>The player's last frames, both ways: what a failed scenario shows.</summary>
    public string Describe()
    {
        lock (_lock)
        {
            var last = _trace.Where(t => t.Sent || !IsNoise(t.Frame)).TakeLast(25).ToArray();
            var now = Stopwatch.GetTimestamp();
            return $"{Name} (handle {Handle}, connected {Connected}) at {X:0},{Y:0} layer {Layer}. Last frames:\n" + string.Join("\n", last.Select(t =>
                $"  {-Stopwatch.GetElapsedTime(t.At, now).TotalSeconds,7:0.00} s {(t.Sent ? "->" : "<-")} " +
                $"{t.Frame.Id(),5} {Explain(t.Frame)}"));
        }
    }

    private static string Explain(byte[] f)
    {
        var id = f.Id();
        if (id == Frames.Result && f.Length >= 15) return $"result of {f.U16(7)}: {(ResultCode)f.U16(9)} ({f.I32(11)})";
        if (id == Frames.Chat) return Frames.ChatOf(f).ToString();
        if (id == Frames.ChatRequest) return f.Ascii(31, f.Length - 31);
        if (id == Frames.Property && f.Length >= 36) return Frames.PropertyOf(f).ToString();
        return Convert.ToHexString(f.AsSpan(7, Math.Min(48, f.Length - 7)));
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync()
    {
        _link?.Dispose();
        await Task.WhenAny(_receiving, Task.Delay(2000));
    }
}
