using System.Diagnostics;

namespace Navislamia.LoadTest;

/// <summary>
/// What a bot does with its hands, on top of walking, talking and swinging: spells in a fight and between two, then the
/// small gestures every player makes — equipment, potions, bag, loot, emotions, whispers, NPCs, trades. A bot behaves:
/// it casts what it has learned, once cooled down and within range, stands still while it casts, and asks one thing at a
/// time, so what the server refuses is worth reading. The caller of every method here holds the state lock.
/// </summary>
public sealed partial class Bot
{
    /// <summary>A trade the other player turned down: no <c>ResultCode</c> says it, the frame 280 does.</summary>
    public const int Declined = -1;

    private const int TooFar = 2, NotEnoughMp = 21, CoolTime = 22;

    /// <summary>An item on the ground is taken from its feet: the server's reach is 26 units.</summary>
    private const float TakeReach = 8f;
    private const float RegionSize = 180f;

    private readonly Dictionary<uint, ItemRecord> _bag = new();
    private readonly Dictionary<int, (byte Level, long ReadyAt)> _skills = new();
    private readonly Dictionary<uint, (float X, float Y)> _ground = new();
    private readonly Dictionary<uint, (float X, float Y)> _npcs = new();
    private readonly Dictionary<uint, (float X, float Y)> _players = new();
    private readonly Dictionary<int, long> _potionReadyAt = new();

    /// <summary>Corpses in view whose killing spell has not been read yet.</summary>
    private readonly HashSet<uint> _fallen = new();
    private readonly long[] _pending = new long[Enum.GetValues<BotAction>().Length];
    private readonly List<(long At, Action<long> Run)> _next = new();

    private Kit _kit = Kit.All[0];
    private long _mp, _maxMp;
    private int _casting;
    private long _castSince, _nextCast, _nextSupport, _nextGesture, _nextSort;
    private float _reach = 10;
    private bool _melee = true;
    private bool _closeIn;
    private long _fightAt, _busyUntil, _restUntil, _killedAt, _lootUntil, _arriveAt, _battleUntil;
    private int _lootLeft;
    private bool _battleStance;
    private (int X, int Y) _region;

    private uint _tradeWith;
    private bool _tradeAsked, _tradeFrozen, _tradePartnerFrozen;
    private long _tradeDeadline;

    // ---- requests and their answers ----

    private bool IsPending(BotAction action) => _pending[(int)action] != 0;

    /// <summary>Sends the frame of a gesture and starts its clock.</summary>
    private void Ask(BotAction action, byte[] frame, long now)
    {
        _game!.Send(frame);
        _metrics.Of(action).Sent.Increment();
        _pending[(int)action] = now;
    }

    private bool Answer(BotAction action, int code = 0)
    {
        var since = _pending[(int)action];
        if (since == 0) return false;
        _pending[(int)action] = 0;
        var stats = _metrics.Of(action);
        stats.Latency.Record(Stopwatch.GetElapsedTime(since).TotalMilliseconds);
        if (code != 0) stats.Refused.AddOrUpdate(code, 1, (_, n) => n + 1);
        return true;
    }

    private static BotAction? ActionOf(ushort request) => request switch
    {
        Frames.PutOn or Frames.PutOff => BotAction.Equip,
        Frames.SwapSet => BotAction.SwapSet,
        Frames.UseItem => BotAction.UseItem,
        Frames.Drop => BotAction.Drop,
        Frames.Take => BotAction.Take,
        Frames.Erase => BotAction.Destroy,
        Frames.SortBag => BotAction.SortBag,
        Frames.MoveItem => BotAction.MoveItem,
        Frames.ChatRequest => BotAction.Whisper,
        Frames.Contact => BotAction.Talk,
        Frames.Trade => BotAction.Trade,
        Frames.Skill => BotAction.Cast,
        _ => null
    };

    /// <summary>A <c>TS_SC_RESULT</c> for a gesture. False when it answers something else.</summary>
    private bool OnActionResult(ushort request, ushort code)
    {
        if (ActionOf(request) is not { } action || !Answer(action, code)) return false;
        if (code != 0)
        {
            if (action == BotAction.UseItem) foreach (var potion in _potionReadyAt.Keys.ToList()) _potionReadyAt[potion] = Stopwatch.GetTimestamp() + Seconds(60);
            if (action == BotAction.Trade) EndTrade();
            if (action == BotAction.Cast) _casting = 0;
        }

        return true;
    }

    /// <summary>What the frames say of the bag, the skills, the mana, the neighbours and the pending gestures.</summary>
    private void OnActionFrame(ushort id, byte[] f)
    {
        switch (id)
        {
            case Frames.Inventory when f.Length >= 9:
                foreach (var item in Frames.ItemsOf(f)) _bag[item.Handle] = item;
                break;

            case Frames.DestroyItem when f.Length >= 11:
                _bag.Remove(Frames.U32(f, 7));
                break;

            case Frames.ItemCount when f.Length >= 19:
                if (_bag.TryGetValue(Frames.U32(f, 7), out var pile)) _bag[pile.Handle] = pile with { Count = Frames.I64(f, 11) };
                break;

            case Frames.EraseResult when f.Length >= 8:
                Answer(BotAction.Destroy);
                break;

            case Frames.ItemWear when f.Length >= 13:
                if (_bag.TryGetValue(Frames.U32(f, 7), out var worn)) _bag[worn.Handle] = worn with { Wear = Frames.I16(f, 11) };
                Answer(BotAction.SwapSet);
                break;

            case Frames.DropResult when f.Length >= 12:
                Answer(BotAction.Drop, f[11] == 0 ? 5 : 0);
                break;

            case Frames.SkillList when f.Length >= 14 && Frames.U32(f, 7) == _handle:
            {
                var now = Stopwatch.GetTimestamp();
                foreach (var (skill, level, remaining) in Frames.SkillsOf(f))
                    _skills[skill] = (level, now + Seconds(remaining / 100.0));
                break;
            }

            case Frames.SkillAnswer when f.Length >= 57:
                OnSkill(Frames.SkillEventOf(f));
                break;

            case Frames.Regeneration when f.Length >= 27 && Frames.U32(f, 7) == _handle:
                _mp = Frames.I32(f, 23);
                break;

            case Frames.Property when f.Length >= 36:
            {
                var (who, name, value) = Frames.PropertyOf(f);
                if (who != _handle) break;
                if (name == "mp") _mp = value;
                else if (name == "max_mp") _maxMp = value;
                break;
            }

            case Frames.Enter when f.Length >= 26:
            {
                var at = (Frames.F32(f, 12), Frames.F32(f, 16));
                if (f[25] == Frames.ItemKind) _ground[Frames.U32(f, 8)] = at;
                else if (f[25] == Frames.NpcKind) _npcs[Frames.U32(f, 8)] = at;
                else if (f[25] == Frames.PlayerKind && Frames.U32(f, 8) != _handle) _players[Frames.U32(f, 8)] = at;
                break;
            }

            case Frames.Move when f.Length >= 19:
                if (_players.ContainsKey(Frames.U32(f, 11)) && Frames.MoveDestination(f) is { } to) _players[Frames.U32(f, 11)] = to;
                break;

            case Frames.Leave when f.Length >= 11:
                _ground.Remove(Frames.U32(f, 7));
                _npcs.Remove(Frames.U32(f, 7));
                _players.Remove(Frames.U32(f, 7));
                break;

            case Frames.Warp:
                _fallen.Clear();
                _ground.Clear();
                _npcs.Clear();
                _players.Clear();
                DropPlans();
                break;

            case Frames.EmotionAnswer when f.Length >= 15 && Frames.U32(f, 7) == _handle:
                Answer(BotAction.Emotion);
                break;

            case Frames.Dialog:
                Answer(BotAction.Talk);
                break;

            case Frames.RegionInfoAnswer:
                Answer(BotAction.Region);
                break;

            case Frames.Trade when f.Length >= 97:
                OnTrade(Frames.U32(f, 7), f[11]);
                break;
        }
    }

    /// <summary>What was planned is off: a death, a warp.</summary>
    private void DropPlans()
    {
        _casting = 0;
        _next.Clear();
        _busyUntil = _restUntil = _arriveAt = _lootUntil = 0;
        EndTrade();
    }

    // ---- spells ----

    private void OnSkill(SkillEvent e)
    {
        if (e.Caster != _handle) return;
        _mp = e.CasterMp;
        foreach (var (type, target, hp) in e.Hits)
        {
            // Damage records only (0, 1, 2, 40, 41): a heal carries the target's life at the same place.
            if (type is not (0 or 1 or 2 or 40 or 41) || hp > 0 || !_monsters.Remove(target) && !_fallen.Remove(target)) continue;
            _metrics.Kills.Increment();
            _metrics.SpellKills.Increment();
            if (target != _target) continue;
            _target = 0;
            _killedAt = Stopwatch.GetTimestamp();
        }

        if (e.Skill != _casting) return;
        if (e.Stage == Frames.Casting) Answer(BotAction.Cast, e.Error);
        if (e.Stage == Frames.Casting && e.Error != 0) CastRefused(e.Skill, e.Error);
        else if (e.Stage is Frames.CastComplete or Frames.CastCancelled)
        {
            _casting = 0;
            // The client takes up its attack again once the skill is over.
            if (_target != 0 && _melee) _attackAt = Stopwatch.GetTimestamp();
        }
    }

    private void CastRefused(int skill, int code)
    {
        var now = Stopwatch.GetTimestamp();
        _casting = 0;
        switch (code)
        {
            case TooFar:
                _closeIn = true;
                break;
            case NotEnoughMp:
                _nextCast = _nextSupport = now + Seconds(10);
                break;
            default:
                // Not from here, not with this weapon, not on this target: this spell waits, the others do not.
                Postpone(skill, code == CoolTime ? 2 : 20);
                break;
        }
    }

    private void Postpone(int skill, double seconds)
    {
        if (_skills.TryGetValue(skill, out var known))
            _skills[skill] = (known.Level, Math.Max(known.ReadyAt, Stopwatch.GetTimestamp() + Seconds(seconds)));
    }

    private bool LowOnMana => _maxMp > 0 && _mp < _maxMp * 0.15;

    private bool TryPickSpell(long now, bool fighting, out Spell spell)
    {
        spell = default;
        var seen = 0;
        foreach (var candidate in _kit.Spells)
        {
            if (candidate.Use is SpellUse.Strike or SpellUse.Ground != fighting) continue;
            if (!_skills.TryGetValue(candidate.Id, out var known) || known.Level == 0 || known.ReadyAt > now) continue;
            if (_random.Next(++seen) == 0) spell = candidate;
        }

        return seen > 0;
    }

    private void Cast(Spell spell, uint target, (float X, float Y) at, long now)
    {
        // A player casts the level its mana allows: the low ones, on a level 60 character with every skill at its maximum.
        var level = (byte)Math.Min(_skills[spell.Id].Level, 1 + _random.Next(5));
        Postpone(spell.Id, 1);
        _casting = spell.Id;
        _castSince = now;
        Ask(BotAction.Cast, Frames.SkillFrame(spell.Id, _handle, target, at.X, at.Y, level), now);
        _nextCast = now + Seconds(_options.CastInterval * (0.6 + _random.NextDouble() * 0.8));
    }

    /// <summary>The monster is chosen: how close to come, and whether the weapon speaks too.</summary>
    private void Engage(long now)
    {
        _melee = !_kit.Caster || LowOnMana || !TryPickSpell(now, true, out _);
        _reach = _melee ? 10 : 130;
        _closeIn = false;
        _killedAt = 0;
        _game!.Send(Frames.TargetFrame(_target));
        if (!_battleStance) _game.Send(Frames.ChatFrame($"/battle {_handle}"));
        _battleStance = true;
    }

    /// <summary>One look at the fight: come closer, or cast what is ready.</summary>
    private void Fight(long now)
    {
        _battleUntil = now + Seconds(10);
        if (_casting != 0 || now < _fightAt || !_monsters.TryGetValue(_target, out var monster)) return;
        if (_closeIn || !_melee && LowOnMana)
        {
            // Too far for the server, or out of mana: a caster ends its fight with its weapon.
            if (!_closeIn) _melee = true;
            _reach = _closeIn && !_melee ? 40 : 10;
            _closeIn = false;
            _fightAt = now + Seconds(WalkTo(_game!, now, monster.X, monster.Y, _reach));
            if (_melee) _attackAt = _fightAt;
            return;
        }

        if (now < _nextCast || LowOnMana || !TryPickSpell(now, true, out var spell)) return;
        Cast(spell, spell.Use == SpellUse.Ground ? 0 : _target, monster, now);
    }

    /// <summary>Buffs, heals and auras, on itself, its party or a player standing near.</summary>
    private bool TrySupport(long now)
    {
        if (now < _nextSupport || LowOnMana || !TryPickSpell(now, false, out var spell)) return false;
        _nextSupport = now + Seconds(_options.CastInterval * (2 + _random.NextDouble() * 3));
        var target = _handle;
        var here = Here(now);
        if (spell.Use == SpellUse.Friend && _random.Next(2) == 0 && TryPickPlayer(now, spell.Range * 0.8f, out var friend)) target = friend;
        Cast(spell, target, target == _handle ? here : _players[target], now);
        return true;
    }

    private bool TryPickPlayer(long now, float range, out uint player)
    {
        player = 0;
        var here = Here(now);
        var seen = 0;
        foreach (var (handle, at) in _players)
            if (Distance(here, at) <= range && _random.Next(++seen) == 0) player = handle;
        return player != 0;
    }

    // ---- everything else ----

    /// <summary>
    /// The upkeep of every turn: answers that never came, what was planned for now, the end of a walk. True while the bot
    /// has its hands full (casting out of a fight, trading, resting, walking to a loot).
    /// </summary>
    private bool Tend(long now)
    {
        for (var i = 0; i < _pending.Length; i++)
        {
            if (_pending[i] == 0 || Stopwatch.GetElapsedTime(_pending[i]).TotalSeconds <= 5) continue;
            _pending[i] = 0;
            _metrics.Actions[i].Lost.Increment();
        }

        if (_casting != 0 && Stopwatch.GetElapsedTime(_castSince).TotalSeconds > 10) _casting = 0;

        if (_tradeWith != 0 && now > _tradeDeadline)
        {
            _game!.Send(Frames.TradeFrame(_tradeWith, Frames.TradeCancel));
            EndTrade();
        }

        if (_arriveAt != 0 && now >= _arriveAt)
        {
            _arriveAt = 0;
            _game!.Send(Frames.RegionUpdateFrame(ClientTick(), _x, _y, stopped: true));
            var region = ((int)(_x / RegionSize), (int)(_y / RegionSize));
            if (region != _region && !IsPending(BotAction.Region)) Ask(BotAction.Region, Frames.RegionInfoFrame(_x, _y), now);
            _region = region;
        }

        if (_battleStance && _target == 0 && now > _battleUntil)
        {
            _battleStance = false;
            _game!.Send(Frames.ChatFrame($"/normal {_handle}"));
        }

        if (_restUntil != 0)
        {
            if (now < _restUntil && _target == 0) return true;
            _restUntil = 0;
            _game!.Send(Frames.ChatFrame("/standup"));
        }

        if (_casting == 0)
        {
            for (var i = 0; i < _next.Count; i++)
            {
                if (now < _next[i].At) continue;
                var run = _next[i].Run;
                _next.RemoveAt(i);
                run(now);
                break;
            }
        }

        return _target == 0 && (_casting != 0 || _tradeWith != 0 || _next.Count > 0 || now < _busyUntil);
    }

    /// <summary>Between two fights: loot, buffs, a rest, or one of the small gestures. True when the turn is spent.</summary>
    private bool TryGesture(long now)
    {
        if (now < _lootUntil && _lootLeft > 0 && TryLoot(now)) return true;
        if (TrySupport(now)) return true;
        if (now < _nextGesture || _pending.Any(since => since != 0)) return false;
        _nextGesture = now + Seconds(_options.ActionInterval * (0.5 + _random.NextDouble()));

        if (LowOnMana)
        {
            if (TryDrink(Kit.MpPotion, now)) return true;
            _game!.Send(Frames.ChatFrame("/sitdown"));
            _restUntil = now + Seconds(15);
            return true;
        }

        // Too much loot: thrown away, as a player empties its bag, so the weight never slows the walk.
        var loot = _bag.Values.Where(i => i.Wear < 0 && !IsOwn(i.Code)).ToList();
        if (loot.Count > 25)
        {
            Ask(BotAction.Destroy, Frames.EraseFrame(loot.Take(20).Select(i => (i.Handle, i.Count)).ToList()), now);
            return true;
        }

        return _random.Next(18) switch
        {
            0 or 1 or 2 => TryChangeArmor(now),
            3 => TrySwapSet(now),
            4 or 5 or 6 => TryDrink(_random.Next(2) == 0 ? Kit.HpPotion : Kit.MpPotion, now),
            7 => TryDrop(now),
            8 => TrySortBag(now),
            9 or 10 => TryMoveItem(now),
            11 or 12 => Do(BotAction.Emotion, Frames.EmotionFrame(1 + _random.Next(14)), now),
            13 or 14 => TryWhisper(now),
            15 => TryTalk(now),
            _ => TryTrade(now)
        };
    }

    private bool Do(BotAction action, byte[] frame, long now)
    {
        Ask(action, frame, now);
        return true;
    }

    private void Later(long now, double seconds, Action<long> run) => _next.Add((now + Seconds(seconds), run));

    /// <summary>What the bot came with, its kit and its <c>--bag</c>; anything else is loot.</summary>
    private bool IsOwn(int code) => _kit.Items.Any(i => i.Code == code) || _options.Bags?.Holds(_index, code) == true;

    private ItemRecord? Item(int code, bool worn = false) =>
        _bag.Values.Where(i => i.Code == code && i.Wear >= 0 == worn && i.Count > 0).Select(i => (ItemRecord?)i).FirstOrDefault();

    /// <summary>Puts the other armour on over the one worn, or takes it off and puts it back a moment later.</summary>
    private bool TryChangeArmor(long now)
    {
        var other = _kit.Armors.Select(code => Item(code)).FirstOrDefault(i => i is not null);
        var worn = _bag.Values.FirstOrDefault(i => i.Wear == Kit.ArmorSlot);
        if (other is { } armor && (worn.Handle == 0 || _random.Next(2) == 0))
            return Do(BotAction.Equip, Frames.PutOnFrame(Kit.ArmorSlot, armor.Handle), now);
        if (worn.Handle == 0) return false;
        Ask(BotAction.Equip, Frames.PutOffFrame(Kit.ArmorSlot), now);
        Later(now, 1 + _random.NextDouble() * 2, at => Ask(BotAction.Equip, Frames.PutOnFrame(Kit.ArmorSlot, worn.Handle), at));
        return true;
    }

    /// <summary>The spare set, then back to the weapon the skills need.</summary>
    private bool TrySwapSet(long now)
    {
        if (_bag.Values.All(i => i.Wear != Kit.SpareWeaponSlot)) return false;
        Ask(BotAction.SwapSet, Frames.SwapSetFrame(), now);
        Later(now, 2 + _random.NextDouble() * 2, at => Ask(BotAction.SwapSet, Frames.SwapSetFrame(), at));
        return true;
    }

    private bool TryDrink(int potion, long now)
    {
        if (_potionReadyAt.GetValueOrDefault(potion) > now || Item(potion) is not { } bottle) return false;
        _potionReadyAt[potion] = now + Seconds(61);
        return Do(BotAction.UseItem, Frames.UseItemFrame(bottle.Handle, _handle), now);
    }

    /// <summary>Drops one token and picks it up again, unless a neighbour is faster.</summary>
    private bool TryDrop(long now)
    {
        if (Item(Kit.Token) is not { } token) return false;
        _lootUntil = now + Seconds(4);
        _lootLeft = 1;
        return Do(BotAction.Drop, Frames.DropFrame(token.Handle, 1), now);
    }

    private bool TryLoot(long now)
    {
        if (IsPending(BotAction.Take) || IsPending(BotAction.Drop)) return false;
        var here = Here(now);
        uint nearest = 0;
        var best = 200f;
        foreach (var (handle, at) in _ground)
        {
            if (Distance(here, at) >= best || !CanWalk(here, at)) continue;
            best = Distance(here, at);
            nearest = handle;
        }

        if (nearest == 0) return false;
        _lootLeft--;
        var spot = _ground[nearest];
        var travel = best <= TakeReach ? 0 : WalkTo(_game!, now, spot.X, spot.Y, 2);
        Later(now, travel + 0.1, at =>
        {
            // Gone meanwhile, taken by another player: nothing left to click.
            if (_ground.Remove(nearest)) Ask(BotAction.Take, Frames.TakeFrame(_handle, nearest), at);
        });
        return true;
    }

    private bool TrySortBag(long now)
    {
        if (now < _nextSort) return false;
        // The client greys its button for 30 seconds.
        _nextSort = now + Seconds(35);
        return Do(BotAction.SortBag, Frames.SortBagFrame(), now);
    }

    private bool TryMoveItem(long now)
    {
        if (_bag.Count < 2) return false;
        var items = _bag.Keys.ToArray();
        var first = _random.Next(items.Length);
        var second = (first + 1 + _random.Next(items.Length - 1)) % items.Length;
        return Do(BotAction.MoveItem, Frames.MoveItemFrame(items[first], items[second]), now);
    }

    /// <summary>To a bot that came before it, so one that is in the world already.</summary>
    private bool TryWhisper(long now)
    {
        if (_index == 1) return false;
        var name = LoadOptions.CharacterName(_options.Prefix, 1 + _random.Next(_index - 1));
        return Do(BotAction.Whisper, Frames.WhisperFrame(name, $"psst {_index} {++_chatSequence}"), now);
    }

    private bool TryTalk(long now)
    {
        var here = Here(now);
        var near = _npcs.Where(n => Distance(here, n.Value) < 200 && CanWalk(here, n.Value)).ToList();
        if (near.Count == 0) return false;
        var (npc, at) = near[_random.Next(near.Count)];
        Later(now, WalkTo(_game!, now, at.X, at.Y, 25) + 0.1, then => Ask(BotAction.Talk, Frames.ContactFrame(npc), then));
        return true;
    }

    // ---- trades: one token, from the player who asked ----

    private bool TryTrade(long now)
    {
        if (Item(Kit.Token) is null || !TryPickPlayer(now, 120, out var partner)) return false;
        OpenTrade(partner, asked: true, now);
        return Do(BotAction.Trade, Frames.TradeFrame(partner, Frames.TradeRequest), now);
    }

    private void OpenTrade(uint partner, bool asked, long now)
    {
        _tradeWith = partner;
        _tradeAsked = asked;
        _tradeFrozen = _tradePartnerFrozen = false;
        // The clock of the gesture stops at 5 seconds, so the whole exchange fits in it.
        _tradeDeadline = now + Seconds(asked ? 5 : 6);
    }

    private void EndTrade()
    {
        if (_tradeWith == 0) return;
        _tradeWith = 0;
        _next.Clear();
    }

    private void OnTrade(uint partner, byte mode)
    {
        var now = Stopwatch.GetTimestamp();
        var game = _game!;
        if (mode == Frames.TradeRequest)
        {
            var free = _options.Actions && _tradeWith == 0 && _target == 0 && _casting == 0 && !_dead && _next.Count == 0 && _restUntil == 0;
            game.Send(Frames.TradeFrame(partner, free ? Frames.TradeAccept : Frames.TradeReject));
            if (free) OpenTrade(partner, asked: false, now);
            return;
        }

        // An offer's echo comes back to its author under its own name, and the exchange itself is announced to each under its own.
        if (partner != _tradeWith && !(mode == Frames.TradeProcess && partner == _handle)) return;
        switch (mode)
        {
            case Frames.TradeBegin:
                if (_tradeAsked && Item(Kit.Token) is { } token)
                    Later(now, 0.4, _ => game.Send(Frames.TradeFrame(partner, Frames.TradeAddItem, token, 1)));
                Later(now, _tradeAsked ? 1 : 1.2, at =>
                {
                    game.Send(Frames.TradeFrame(partner, Frames.TradeFreeze));
                    _tradeFrozen = true;
                    ConfirmTrade(at);
                });
                break;
            case Frames.TradeFreeze:
                _tradePartnerFrozen = true;
                ConfirmTrade(now);
                break;
            case Frames.TradeProcess:
                Answer(BotAction.Trade);
                EndTrade();
                break;
            case Frames.TradeCancel or Frames.TradeReject:
                Answer(BotAction.Trade, Declined);
                EndTrade();
                break;
        }
    }

    private void ConfirmTrade(long now)
    {
        if (!_tradeFrozen || !_tradePartnerFrozen) return;
        var partner = _tradeWith;
        Later(now, 0.3, _ => _game!.Send(Frames.TradeFrame(partner, Frames.TradeConfirm)));
    }

    /// <summary>Nothing in the way: the bots walk straight, where a player would go around or not click at all.</summary>
    private bool CanWalk((float X, float Y) from, (float X, float Y) to) =>
        !_options.Obstacles.IsWalkBlocked(from.X, from.Y, to.X, to.Y) && !_options.Obstacles.IsBlocked(to.X, to.Y);

    private static float Distance((float X, float Y) a, (float X, float Y) b) =>
        MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
