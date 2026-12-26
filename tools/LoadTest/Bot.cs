using System.Diagnostics;

namespace Navislamia.LoadTest;

public sealed class BotFailure : Exception
{
    public BotFailure(string kind) : base(kind) { }
}

/// <summary>
/// One headless player: the client's own login sequence (auth, server list, one-time key, game login, lobby,
/// world entry), then a life of walking near its spawn, local chat and, unless disabled, fighting the monsters
/// it sees. It answers the time sync, follows its own position from the server's echoes and resurrects in town
/// when it dies. Its spells, equipment, items and trades are in <c>Bot.Actions.cs</c>. Every answer it waits for is timed into <see cref="RunMetrics"/>.
/// </summary>
public sealed partial class Bot
{
    /// <summary>Walking pace the bot assumes, a little under the server's estimate (17 × 100 / 30 ≈ 57 units/s).</summary>
    private const float UnitsPerSecond = 50f;

    private static readonly TimeSpan LoginTimeout = TimeSpan.FromSeconds(30);

    private readonly int _index;
    private readonly LoadOptions _options;
    private readonly CharacterTemplates _templates;
    private readonly RunMetrics _metrics;
    private readonly Random _random;
    private readonly System.Threading.Lock _state = new();
    private readonly Dictionary<uint, (float X, float Y)> _monsters = new();

    private PacketLink? _game;
    private uint _handle;

    /// <summary>Where the bot stands, or where its walk ends: see <see cref="Here"/>.</summary>
    private float _x, _y;
    private float _homeX, _homeY;
    private (float X, float Y) _walkFrom;
    private long _walkStart;
    private double _walkSeconds;
    private bool _dead;
    private long _deadSince;
    private long _pendingMove, _pendingChat, _pendingAttack;
    private uint _target;
    private long _attackAt;
    private bool _attacking;
    private int _chatSequence;

    // Parties (--parties): the first bot of each group of PartySize creates the party and invites the others, who
    // join on the INVITE line, through the chat commands the party window sends.
    private readonly bool _partyLeader;
    private readonly HashSet<string> _partyJoined = new(StringComparer.OrdinalIgnoreCase);
    private string _partyName;
    private bool _inParty;
    private long _pendingPartyChat;
    private string _characterName = "";

    private readonly HuntingGrounds? _grounds;
    private (float X, float Y)? _chaseTo;

    public Bot(int index, LoadOptions options, CharacterTemplates templates, RunMetrics metrics,
        HuntingGrounds? grounds = null)
    {
        _grounds = grounds;
        _index = index;
        _options = options;
        _templates = templates;
        _metrics = metrics;
        _random = new Random(options.Seed + index);
        _partyLeader = options.PartySize > 1 && (index - 1) % options.PartySize == 0;
        _partyName = $"{options.Prefix}P{(index - 1) / Math.Max(1, options.PartySize) + 1:000}";
    }

    public string Account => LoadOptions.AccountName(_options.Prefix, _index);

    public async Task RunAsync(CancellationToken stop)
    {
        _metrics.BeginConnecting();
        var connecting = true;
        var inWorld = false;
        try
        {
            var (ip, port, key) = await AuthenticateAsync(stop);
            _game = new PacketLink(ip, port, _options.GameKey, _metrics);
            await IdentifyAsync(key, stop);
            if (_options.Reload)
            {
                await ReloadAsync(() =>
                {
                    if (inWorld) return;
                    _metrics.EndConnecting();
                    connecting = false;
                    _metrics.EnterWorld();
                    inWorld = true;
                }, stop);
                return;
            }

            var (name, race) = await PickCharacterAsync(stop);
            await EnterWorldAsync(name, race, stop);
            _metrics.EndConnecting();
            connecting = false;
            _metrics.EnterWorld();
            inWorld = true;

            var receive = ReceiveAsync(stop);
            if (_grounds is not null) await GoHuntingAsync(stop);
            var act = ActAsync(stop);
            await Task.WhenAny(receive, act);
            if (!stop.IsCancellationRequested) _metrics.Problem("world: disconnected by the server");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (BotFailure failure)
        {
            _metrics.Problem(failure.Message);
        }
        catch (TimeoutException timeout)
        {
            _metrics.Problem($"{(inWorld ? "world" : "login")}: timeout ({timeout.Message})");
        }
        catch (Exception exception) when (exception is IOException or System.Net.Sockets.SocketException)
        {
            _metrics.Problem($"{(inWorld ? "world" : "login")}: {exception.GetType().Name} {exception.Message}");
        }
        finally
        {
            if (connecting) _metrics.EndConnecting();
            if (inWorld) _metrics.LeaveWorld();
            // A party outlives its members' logout and the server's restart: the leader dissolves the test party.
            if (_partyLeader && _inParty && _game?.Connected == true)
            {
                _game.Send(Frames.ChatFrame("/pdestroy"));
                await Task.Delay(200, CancellationToken.None);
            }

            _game?.Dispose();
        }
    }

    private async Task<(string Ip, int Port, long Key)> AuthenticateAsync(CancellationToken stop)
    {
        var start = Stopwatch.GetTimestamp();
        using var auth = new PacketLink(_options.AuthIp, _options.AuthPort, _options.AuthKey, _metrics);
        auth.Send(Frames.AuthVersionFrame());
        auth.Send(Frames.AuthAccountFrame(Account, _options.Password));
        var result = Frames.AuthResultCode(await auth.WaitForAsync(Frames.AuthResult, LoginTimeout, stop));
        if (result != 0) throw new BotFailure($"auth: account refused (code {result}) — run \"seed\"?");

        auth.Send(Frames.AuthServerListFrame());
        var servers = Frames.ServerList(await auth.WaitForAsync(Frames.AuthServerList, LoginTimeout, stop));
        if (servers.Count == 0) throw new BotFailure("auth: no game server registered");
        var server = _options.ServerIndex is { } wanted
            ? servers.FirstOrDefault(s => s.Index == wanted)
            : servers[0];
        if (server.Ip is null) throw new BotFailure($"auth: server {_options.ServerIndex} missing from the list");

        auth.Send(Frames.AuthSelectServerFrame(server.Index));
        var (code, key) = Frames.SelectServer(await auth.WaitForAsync(Frames.AuthSelectServerResult, LoginTimeout, stop));
        if (code != 0) throw new BotFailure($"auth: server selection refused (code {code})");

        _metrics.AuthLogin.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        return (_options.GameIp ?? server.Ip, _options.GamePort ?? server.Port, key);
    }

    private async Task IdentifyAsync(long key, CancellationToken stop)
    {
        var game = _game!;
        game.Send(Frames.VersionFrame());
        game.Send(Frames.AccountWithAuthFrame(Account, key));
        var (_, verified) = Frames.ResultOf(await game.WaitForAsync(Frames.Result, LoginTimeout, stop,
            f => Frames.ResultOf(f).Request == Frames.AccountWithAuth));
        if (verified != 0) throw new BotFailure($"game: key refused (code {verified})");
    }

    /// <summary>The account's character, created the first time.</summary>
    private async Task<(string Name, int Race)> PickCharacterAsync(CancellationToken stop)
    {
        var game = _game!;
        var characters = await CharacterListAsync(game, stop);
        if (characters.Count == 0)
        {
            var name = LoadOptions.CharacterName(_options.Prefix, _index);
            game.Send(Frames.CreateCharacterFrame(_templates.For(_index, name, _options.Crowd)));
            var (_, created) = Frames.ResultOf(await game.WaitForAsync(Frames.Result, LoginTimeout, stop,
                f => Frames.ResultOf(f).Request == Frames.CreateCharacter));
            if (created != 0) throw new BotFailure($"game: creation of {name} refused (code {created})");
            characters = await CharacterListAsync(game, stop);
            if (characters.Count == 0) throw new BotFailure("game: character created but missing from the list");
        }

        return characters[0];
    }

    private async Task EnterWorldAsync(string characterName, int race, CancellationToken stop)
    {
        var game = _game!;
        _characterName = characterName;
        _kit = Kit.For(race, _index);
        var start = Stopwatch.GetTimestamp();
        game.Send(Frames.LoginFrame(characterName, race));
        var login = Frames.LoginResultOf(await game.WaitForAsync(Frames.LoginResult, LoginTimeout, stop, other: f =>
        {
            if (Frames.Id(f) == Frames.Result && Frames.ResultOf(f) is { Request: Frames.Login } refused)
                throw new BotFailure($"game: entry refused (code {refused.Code})");
            Handle(f);
        }));
        if (login.Result != 0) throw new BotFailure($"game: entry refused (code {login.Result})");

        _metrics.WorldEntry.Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        lock (_state)
        {
            _handle = login.Handle;
            (_x, _y) = (login.X, login.Y);
            (_homeX, _homeY) = (login.X, login.Y);
            _dead = login.Hp <= 0;
            _region = ((int)(_x / RegionSize), (int)(_y / RegionSize));
        }
    }

    private async Task<List<(string Name, int Race)>> CharacterListAsync(PacketLink game, CancellationToken stop)
    {
        game.Send(Frames.CharacterListFrame(Account));
        return Frames.Characters(await game.WaitForAsync(Frames.CharacterListResult, LoginTimeout, stop));
    }

    private async Task ReceiveAsync(CancellationToken stop)
    {
        await foreach (var frame in _game!.Inbox.ReadAllAsync(stop))
        {
            Handle(frame);
        }
    }

    private void Handle(byte[] f)
    {
        var id = Frames.Id(f);
        lock (_state)
        {
            OnActionFrame(id, f);
            switch (id)
            {
                case Frames.TimeSync:
                    _game!.Send(Frames.TimeSyncFrame(Frames.U32(f, 7))); // the time it was given, as SFrame.exe does
                    break;

                case Frames.Move when f.Length >= 19:
                {
                    var mover = Frames.U32(f, 11);
                    if (Frames.MoveDestination(f) is not { } to) break;
                    if (mover == _handle)
                    {
                        // The echo of the walk just asked for, or the server putting the character elsewhere.
                        if (Distance(to, (_x, _y)) > 1)
                        {
                            (_x, _y) = to;
                            _walkSeconds = 0;
                        }

                        if (_pendingMove != 0)
                        {
                            _metrics.MoveEcho.Record(Stopwatch.GetElapsedTime(_pendingMove).TotalMilliseconds);
                            _pendingMove = 0;
                        }
                    }
                    else if (_monsters.ContainsKey(mover))
                    {
                        _monsters[mover] = to;
                        // The client chases its target itself: it walks again to where the monster goes.
                        if (mover == _target) _chaseTo = to;
                    }

                    break;
                }

                case Frames.Enter when f.Length >= 26:
                    if (f[25] == 3) _monsters[Frames.U32(f, 8)] = (Frames.F32(f, 12), Frames.F32(f, 16));
                    break;

                case Frames.Leave when f.Length >= 11:
                {
                    var gone = Frames.U32(f, 7);
                    _monsters.Remove(gone);
                    _fallen.Remove(gone);
                    if (gone == _target) _target = 0;
                    break;
                }

                case Frames.StatusChange when f.Length >= 15:
                {
                    var who = Frames.U32(f, 7);
                    if ((Frames.U32(f, 11) & (1u << 8)) == 0 || !_monsters.Remove(who)) break;
                    // A spell's kill is announced here before the spell itself.
                    _fallen.Add(who);
                    if (who != _target) break;
                    _target = 0;
                    _killedAt = Stopwatch.GetTimestamp();
                    break;
                }

                case Frames.AttackEvent when f.Length >= 22:
                {
                    var (attacker, target, hp) = Frames.AttackOf(f);
                    if (attacker == _handle)
                    {
                        if (hp is not null) _metrics.SwingsLanded.Increment();
                        if (_pendingAttack != 0)
                        {
                            _metrics.AttackFirstSwing.Record(Stopwatch.GetElapsedTime(_pendingAttack).TotalMilliseconds);
                            _pendingAttack = 0;
                        }

                        if (hp == 0)
                        {
                            _metrics.Kills.Increment();
                            _monsters.Remove(target);
                            if (target == _target)
                            {
                                _target = 0;
                                _killedAt = Stopwatch.GetTimestamp();
                            }
                        }
                    }
                    else if (target == _handle && hp == 0)
                    {
                        Die();
                    }

                    break;
                }

                case Frames.Property when f.Length >= 36:
                {
                    var (who, name, value) = Frames.PropertyOf(f);
                    if (who != _handle || name != "hp") break;
                    if (value <= 0) Die();
                    else _dead = false;
                    break;
                }

                case Frames.Chat when f.Length >= 31:
                    OnChat(Frames.ChatOf(f));
                    break;

                case Frames.ChatLocal when f.Length >= 11:
                    if (Frames.U32(f, 7) == _handle && _pendingChat != 0)
                    {
                        _metrics.ChatEcho.Record(Stopwatch.GetElapsedTime(_pendingChat).TotalMilliseconds);
                        _pendingChat = 0;
                    }

                    break;

                case Frames.Warp when f.Length >= 15:
                    (_x, _y) = (Frames.F32(f, 7), Frames.F32(f, 11));
                    (_homeX, _homeY) = (_x, _y);
                    _walkSeconds = 0;
                    _monsters.Clear();
                    _target = 0;
                    break;

                case Frames.Result when f.Length >= 11:
                {
                    var (request, code) = Frames.ResultOf(f);
                    if (OnActionResult(request, code)) break;
                    if (code != 0) _metrics.Problem($"refusal: request {request} → code {code}");
                    if (code != 0 && request == Frames.AttackRequest) _target = 0;
                    break;
                }

                case Frames.CantAttack when f.Length >= 19:
                    _metrics.Problem($"refusal: cannot attack (reason {Frames.I32(f, 15)})");
                    _target = 0;
                    break;

                case Frames.Disconnect:
                    _metrics.Problem("world: TS_SC_DISCONNECT_DESC received");
                    break;
            }
        }
    }

    /// <summary>The <c>@PARTY</c> lines a party window parses, and the echo of the bot's own party chat.</summary>
    private void OnChat((string Sender, byte Type, string Message) chat)
    {
        if (chat.Type == Frames.PartyChatType && chat.Sender == _characterName && _pendingPartyChat != 0)
        {
            _metrics.PartyChatEcho.Record(Stopwatch.GetElapsedTime(_pendingPartyChat).TotalMilliseconds);
            _pendingPartyChat = 0;
            return;
        }

        if (chat.Type != Frames.PartySystemChatType || chat.Sender != "@PARTY") return;
        var fields = chat.Message.Split('|');
        switch (fields[0])
        {
            case "INVITE" when fields.Length >= 5 && !_inParty:
                _game!.Send(Frames.ChatFrame($"/pjoin {fields[3]} {fields[4]}"));
                break;
            case "JOIN":
                _inParty = true;
                _metrics.PartyJoins.Increment();
                break;
            case "CREATE":
            case "PINFO":
            case "ERROR_ALREADY_PARTY_MEMBER":
            case "ERROR_YOU_CAN_JOIN_ONLY_ONE_PARTY":
                _inParty = true;
                break;
            case "NEW" when fields.Length >= 2:
                _partyJoined.Add(fields[1]);
                break;
            case "ALREADY_EXIST":
                // A party of that name survives from an earlier run under another leader: take another name.
                _partyName = $"{_options.Prefix}P{_index:000}x{_random.Next(1000):000}";
                break;
            case "DESTROY":
            case "KICK":
                _inParty = false;
                _partyJoined.Clear();
                break;
        }
    }

    private void Die()
    {
        if (_dead) return;
        _dead = true;
        _deadSince = Stopwatch.GetTimestamp();
        _target = 0;
        _attackAt = 0;
        _pendingAttack = 0;
        _walkSeconds = 0;
        DropPlans();
        _metrics.Deaths.Increment();
    }

    private async Task ActAsync(CancellationToken stop)
    {
        var nextMove = Stopwatch.GetTimestamp() + Seconds(_random.NextDouble() * _options.MoveInterval);
        var nextChat = Stopwatch.GetTimestamp() + Seconds(_random.NextDouble() * _options.ChatInterval);
        var nextHunt = Stopwatch.GetTimestamp() + Seconds(2 + _random.NextDouble() * 3);
        long attackUntil = 0, resurrectAt = 0;
        var nextParty = Stopwatch.GetTimestamp() + Seconds(3 + _random.NextDouble() * 2);
        var nextPartyChat = Stopwatch.GetTimestamp() + Seconds(_random.NextDouble() * Math.Max(1, _options.PartyChatInterval));
        _nextSupport = Stopwatch.GetTimestamp() + Seconds(2 + _random.NextDouble() * _options.CastInterval * 3);
        _nextGesture = Stopwatch.GetTimestamp() + Seconds(2 + _random.NextDouble() * _options.ActionInterval);
        var game = _game!;

        while (!stop.IsCancellationRequested && game.Connected)
        {
            await Task.Delay(200, stop);
            var now = Stopwatch.GetTimestamp();
            lock (_state)
            {
                if (_pendingMove != 0 && Stopwatch.GetElapsedTime(_pendingMove).TotalSeconds > 5)
                {
                    _metrics.MovesLost.Increment();
                    _pendingMove = 0;
                }

                if (_pendingChat != 0 && Stopwatch.GetElapsedTime(_pendingChat).TotalSeconds > 5)
                {
                    _metrics.Problem("world: chat without an echo within 5 s");
                    _pendingChat = 0;
                }

                if (_dead)
                {
                    // TM_CS_RESURRECTION type 0: back at the return point, which the server answers with a warp.
                    if (Stopwatch.GetElapsedTime(_deadSince).TotalSeconds > 3 && now > resurrectAt)
                    {
                        game.Send(Frames.ResurrectionFrame(_handle));
                        resurrectAt = now + Seconds(10);
                    }

                    continue;
                }

                if (_options.PartySize > 1)
                {
                    if (_partyLeader && now > nextParty)
                    {
                        if (!_inParty)
                        {
                            game.Send(Frames.ChatFrame($"/pcreate {_partyName}"));
                        }
                        else
                        {
                            var group = (_index - 1) / _options.PartySize * _options.PartySize;
                            for (var member = group + 2; member <= group + _options.PartySize; member++)
                            {
                                var name = LoadOptions.CharacterName(_options.Prefix, member);
                                if (!_partyJoined.Contains(name)) game.Send(Frames.ChatFrame($"/pinvite {name}"));
                            }
                        }

                        nextParty = now + Seconds(_inParty && _partyJoined.Count >= _options.PartySize - 1 ? 60 : 5);
                    }

                    if (_inParty && _options.PartyChatInterval > 0 && now > nextPartyChat)
                    {
                        game.Send(Frames.ChatFrame($"party {_index} {++_chatSequence}", Frames.PartyChatType));
                        _metrics.PartyChatsSent.Increment();
                        if (_pendingPartyChat == 0) _pendingPartyChat = now;
                        nextPartyChat = now + Seconds(_options.PartyChatInterval * (0.75 + _random.NextDouble() * 0.5));
                    }

                    if (_pendingPartyChat != 0 && Stopwatch.GetElapsedTime(_pendingPartyChat).TotalSeconds > 5)
                    {
                        _metrics.Problem("world: party chat without an echo within 5 s");
                        _pendingPartyChat = 0;
                    }
                }

                if (now > nextChat)
                {
                    game.Send(Frames.ChatFrame($"loadtest {_index} {++_chatSequence}"));
                    _metrics.ChatsSent.Increment();
                    _pendingChat = now;
                    nextChat = now + Seconds(_options.ChatInterval * (0.75 + _random.NextDouble() * 0.5));
                }

                var busy = _options.Actions && Tend(now);

                if (_target != 0 && _attackAt != 0 && now >= _attackAt && _casting == 0)
                {
                    // Sent once the walk is over, as the client does: the time measured is the server's, not the walk's.
                    // After a spell, the attack is only taken up again: its next swing waits for the weapon, not for the server.
                    game.Send(Frames.AttackFrame(_handle, _target));
                    if (!_attacking)
                    {
                        _metrics.AttacksSent.Increment();
                        _pendingAttack = now;
                    }

                    _attacking = true;
                    _attackAt = 0;
                }

                if (_target != 0 && _chaseTo is { } chase && _attackAt == 0 && _casting == 0)
                {
                    var travel = WalkTo(game, now, chase.X, chase.Y, _reach);
                    _fightAt = Math.Max(_fightAt, now + Seconds(travel));
                    _chaseTo = null;
                }

                if (_target != 0)
                {
                    if (now > attackUntil)
                    {
                        game.Send(Frames.CancelActionFrame(_handle));
                        _target = 0;
                        nextMove = now;
                    }
                    else if (_options.Actions)
                    {
                        Fight(now);
                    }

                    continue;
                }

                if (_options.Actions)
                {
                    if (_killedAt != 0)
                    {
                        // The monster fell before its time was up: its loot, then the next one.
                        _killedAt = 0;
                        _lootLeft = 2;
                        _lootUntil = now + Seconds(5);
                        nextHunt = now + Seconds(1 + _random.NextDouble() * 2);
                    }

                    if (busy || TryGesture(now)) continue;
                }

                if (_options.Combat && now > nextHunt && TryPickMonster(out var monster, out var at))
                {
                    _target = monster;
                    _attacking = false;
                    _chaseTo = null;
                    if (_options.Actions) Engage(now);
                    var travel = WalkTo(game, now, at.X, at.Y, _reach);
                    _fightAt = now + Seconds(travel);
                    _attackAt = _melee ? _fightAt : 0;
                    attackUntil = now + Seconds(travel + _options.AttackSeconds);
                    nextHunt = attackUntil + Seconds(2 + _random.NextDouble() * 4);
                    continue;
                }

                if (now > nextMove)
                {
                    // A few tries for a spot it can walk to; none, and it stays where it is until the next time.
                    double travel = 0;
                    for (var attempt = 0; attempt < 12; attempt++)
                    {
                        var angle = _random.NextDouble() * Math.PI * 2;
                        var radius = _random.NextDouble() * _options.WalkRadius;
                        var spot = (X: _homeX + (float)(Math.Cos(angle) * radius), Y: _homeY + (float)(Math.Sin(angle) * radius));
                        if (!CanWalk(Here(now), spot)) continue;
                        travel = WalkTo(game, now, spot.X, spot.Y, keepDistance: 0);
                        break;
                    }

                    nextMove = now + Seconds(travel + _options.MoveInterval * (0.5 + _random.NextDouble()));
                }
            }
        }
    }

    /// <summary>
    /// The combat scenario: the bot makes itself immortal and raises its level with the GM commands a tester types,
    /// then warps to its hunting ground, a few dozen units from its party mates. Its home becomes that ground.
    /// </summary>
    private async Task GoHuntingAsync(CancellationToken stop)
    {
        var (x, y) = _grounds!.For(_index, _options.PartySize);
        x += (float)(_random.NextDouble() * 100 - 50);
        y += (float)(_random.NextDouble() * 100 - 50);
        await Task.Delay(TimeSpan.FromSeconds(_random.NextDouble() * 2), stop);
        var game = _game!;
        game.Send(Frames.ChatFrame("/immortal on"));
        game.Send(Frames.ChatFrame($"/level {_options.HuntLevel}"));
        game.Send(Frames.ChatFrame(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"/warp {x:0} {y:0}")));
        _metrics.Warps.Increment();
        await Task.Delay(TimeSpan.FromSeconds(1), stop);
    }

    /// <summary>Sends one straight walk and returns how long it takes, in seconds. The caller holds the state lock.</summary>
    private double WalkTo(PacketLink game, long now, float x, float y, float keepDistance)
    {
        var (fromX, fromY) = Here(now);
        var dx = x - fromX;
        var dy = y - fromY;
        var length = MathF.Sqrt(dx * dx + dy * dy);
        if (length <= keepDistance + 1) return 0;
        var ratio = (length - keepDistance) / length;
        var toX = fromX + dx * ratio;
        var toY = fromY + dy * ratio;
        game.Send(Frames.MoveRequestFrame(_handle, fromX, fromY, ClientTick(), toX, toY));
        (_x, _y) = (toX, toY);
        _walkFrom = (fromX, fromY);
        _walkStart = now;
        _walkSeconds = (length - keepDistance) / UnitsPerSecond;
        _arriveAt = now + Seconds(_walkSeconds);
        _metrics.MovesSent.Increment();
        if (_pendingMove == 0) _pendingMove = now;
        return _walkSeconds;
    }

    /// <summary>Where the bot is on its walk: the position a client gives with its next click.</summary>
    private (float X, float Y) Here(long now)
    {
        var walked = _walkSeconds <= 0 ? 1 : (now - _walkStart) / (_walkSeconds * Stopwatch.Frequency);
        if (walked >= 1) return (_x, _y);
        var part = (float)Math.Max(0, walked);
        return (_walkFrom.X + (_x - _walkFrom.X) * part, _walkFrom.Y + (_y - _walkFrom.Y) * part);
    }

    private bool TryPickMonster(out uint handle, out (float X, float Y) at)
    {
        handle = 0;
        at = default;
        var best = _options.HuntRange * _options.HuntRange;
        var here = Here(Stopwatch.GetTimestamp());
        foreach (var (h, p) in _monsters)
        {
            var d = (p.X - here.X) * (p.X - here.X) + (p.Y - here.Y) * (p.Y - here.Y);
            if (d < best && CanWalk(here, p))
            {
                best = d;
                handle = h;
                at = p;
            }
        }

        return handle != 0;
    }

    private static long Seconds(double seconds) => (long)(seconds * Stopwatch.Frequency);

    /// <summary>The client's own ar_time: a 10 ms tick (Client clock).</summary>
    private static uint ClientTick() => unchecked((uint)(Environment.TickCount64 / 10));
}
