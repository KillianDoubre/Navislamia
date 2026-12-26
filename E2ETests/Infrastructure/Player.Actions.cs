using System.Diagnostics;
using Navislamia.Game.Network.Packets;
using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Infrastructure;

/// <summary>What a player does with its hands: the client's gestures, each as the frames it sends.</summary>
public sealed partial class Player
{
    /// <summary>The resource id of an NPC, monster, ground item or summon, from its ENTER.</summary>
    public static int ResourceOf(Seen seen)
    {
        var at = seen.Kind switch
        {
            Seen.ItemKind => 26,
            Seen.NpcKind or Seen.MonsterKind => 64,
            Seen.SummonKind or Seen.PetKind => 68,
            Seen.PropKind => 26,
            _ => throw new ArgumentException($"kind {seen.Kind} has no resource")
        };
        if (seen.Kind == Seen.PropKind) return seen.Enter.I32(at);
        var value = ((uint)seen.Enter.U16(at + 2) << 16) | seen.Enter.U16(at + 6);
        return (int)(seen.Kind == Seen.MonsterKind ? ScrambledInt.Decode(value) : value);
    }

    public float DistanceTo(Seen other) => MathF.Sqrt((other.X - X) * (other.X - X) + (other.Y - Y) * (other.Y - Y));

    /// <summary>The nearest monster in view that fights back: never a trap, a dummy or the scenery.</summary>
    public Seen NearestMonster(params uint[] except) => Monsters
        .Where(m => !except.Contains(m.Handle) && !IsDead(m.Handle) && Places.FightsBack(ResourceOf(m)))
        .OrderBy(DistanceTo).FirstOrDefault() ?? throw new AssertionException($"{Name} sees no monster. {Describe()}");

    public Seen Npc(int id) => Npcs.FirstOrDefault(n => ResourceOf(n) == id)
                               ?? throw new AssertionException($"{Name} does not see the NPC {id}, only " +
                                                               $"{string.Join(", ", Npcs.Select(ResourceOf))}. {Describe()}");

    public void Target(uint handle) => Send(511, handle);

    /// <summary>
    /// Kills a monster outright with the GM command: the ordinary death path, without the fight. Every monster in view
    /// falls with it.
    /// </summary>
    public async Task SlayAsync(Seen monster)
    {
        Target(monster.Handle);
        Say("/doit");
        // Not the frame since the command: this monster may have fallen with the one before, its death still on the way.
        await UntilAsync(() => IsDead(monster.Handle), $"the death of {monster.Handle}");
    }

    public Task ExpectDeathAsync(uint monster, TimeSpan? timeout = null) =>
        ExpectAsync(Frames.StatusChange, f => f.U32(7) == monster && (f.U32(11) & (1 << 8)) != 0, timeout,
            $"the death of {monster}");

    /// <summary>Starts the auto attack, as a double-click does. The client also follows its target: <see cref="FightAsync"/>.</summary>
    public Task AttackAsync(uint target)
    {
        Mark();
        Send(Frames.AttackFrame(Handle, target));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Walks to a monster, attacks it and stays on it, until <paramref name="done"/> (by default the first swing): a
    /// monster wanders, and the client is the one that walks after it. The mark stays at the start of the fight.
    /// </summary>
    public async Task FightAsync(Seen monster, Func<bool>? done = null, TimeSpan? timeout = null)
    {
        done ??= () => Received(Frames.AttackEvent).Any(f => f.U32(7) == Handle && f.U32(11) == monster.Handle && f.U8(21) > 0);
        Mark();
        int mark;
        lock (_lock) mark = _mark;
        var watch = Stopwatch.StartNew();
        await WalkToAsync(monster);
        Send(Frames.AttackFrame(Handle, monster.Handle));
        while (!done())
        {
            if (watch.Elapsed > (timeout ?? TimeSpan.FromSeconds(25)))
                throw new AssertionException($"{Name} fought {monster.Handle} in vain. {Describe()}");
            if (World.TryGetValue(monster.Handle, out var now) && DistanceTo(now) > 12)
            {
                await WalkToAsync(now);
                Send(Frames.AttackFrame(Handle, monster.Handle));
            }

            lock (_lock) _mark = mark;
            await Task.Delay(100);
        }
    }

    /// <summary>
    /// Lets a monster wound this player: one blow to anger it, then none. A low monster misses more than half of its swings,
    /// and would otherwise die before it has hurt anybody.
    /// </summary>
    public async Task BeWoundedAsync(Seen monster, int by = 1)
    {
        await FightAsync(monster);
        await AttackAsync(0);
        Send(150, Handle);
        await UntilAsync(() => Hp <= Properties["max_hp"] - by, "a wound", TimeSpan.FromSeconds(60));
    }

    public async Task WalkToAsync(Seen target, float within = 10)
    {
        var distance = DistanceTo(target);
        if (distance <= within) return;
        var part = (distance - within) / distance;
        await WalkAsync(X + (target.X - X) * part, Y + (target.Y - Y) * part);
    }

    /// <summary>The first swing of <paramref name="attacker"/> on <paramref name="target"/> since the mark: (damage, HP left).</summary>
    public async Task<(int Damage, int HpLeft)> ExpectSwingAsync(uint attacker, uint target, TimeSpan? timeout = null)
    {
        var frame = await ExpectAsync(Frames.AttackEvent,
            f => f.U32(7) == attacker && f.U32(11) == target && f.U8(21) > 0, timeout, $"a swing of {attacker} on {target}");
        return (frame.I32(22), frame.I32(22 + 37));
    }

    /// <summary>Casts a skill at the player's own position.</summary>
    public void Cast(int skill, uint target, byte level = 1) => CastBy(Handle, skill, target, level);

    /// <summary>The same request in the name of a creature.</summary>
    public void CastBy(uint caster, int skill, uint target, byte level = 1) =>
        Send(400, (ushort)skill, caster, target, X, Y, 0f, (byte)Layer, level);

    /// <summary>Casts on a monster as the client does: it walks in, and walks in again when the server answers TooFar.</summary>
    /// <param name="times">How many requests leave at once.</param>
    /// <param name="within">How near the player walks first.</param>
    public async Task CastOnAsync(int skill, Seen target, byte level = 1, int times = 1, float within = 10)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            // The player knows where the monster goes, not where it is on its way.
            if (attempt > 0) await Task.Delay(400);
            await WalkToAsync(World.GetValueOrDefault(target.Handle, target), within);
            Mark();
            for (var i = 0; i < times; i++) Cast(skill, target.Handle, level);
            var code = await CastErrorAsync(skill);
            if (code == ResultCode.Success) return;
            if (code != ResultCode.TooFar) throw new AssertionException($"the skill {skill} was refused: {code}. {Describe()}");
        }

        throw new AssertionException($"{Name} never came within reach of {target.Handle}. {Describe()}");
    }

    /// <summary>The error of the first announcement of a cast since the mark; Success when it started.</summary>
    public async Task<ResultCode> CastErrorAsync(int skill) =>
        (ResultCode)(await ExpectAsync(401, f => f.U16(7) == skill, what: $"the cast of {skill}")).U16(52);

    public bool IsDead(uint handle) => _dead.ContainsKey(handle);

    /// <summary>Uses an item, with the name its window asks for when it has one.</summary>
    public Task<ResultCode> UseAsync(BagItem item, uint? target = null, string name = "") =>
        AskAsync(253, item.Handle, target ?? Handle, new Text(name, 32));

    public Task<ResultCode> EquipAsync(BagItem item, sbyte position) => AskAsync(200, position, item.Handle, 0u);
    public Task<ResultCode> UnequipAsync(sbyte position) => AskAsync(201, position, 0u);

    /// <summary>Talks to an NPC in view; the dialog it opens.</summary>
    public async Task<Dialog> TalkAsync(int npc)
    {
        Send(3002, Npc(npc).Handle);
        return Dialog.Read(await ExpectAsync(3000, what: $"the dialog of {npc}"));
    }

    /// <summary>Clicks a menu entry by its trigger.</summary>
    public void Choose(string trigger)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(trigger);
        Send(3001, (ushort)bytes.Length, bytes);
    }

    public async Task<Dialog> ChooseForPageAsync(string trigger)
    {
        Choose(trigger);
        return Dialog.Read(await ExpectAsync(3000, what: $"the page of {trigger}"));
    }

    public static async Task FormPartyAsync(Player leader, params Player[] members)
    {
        leader.Say($"/pcreate P{leader.Name}");
        await leader.LineAsync("@PARTY", "PINFO|");
        foreach (var member in members)
        {
            member.Mark();
            leader.Say($"/pinvite {member.Name}");
            var invitation = (await member.LineAsync("@PARTY", "INVITE|")).Split('|');
            member.Say($"/pjoin {invitation[3]} {invitation[4]}");
            await member.LineAsync("@PARTY", "PINFO|");
        }
    }

    /// <summary>A walk claimed from any position, and what the server answers when it refuses it.</summary>
    public Task<ResultCode> AskMoveAsync(float fromX, float fromY, float toX, float toY)
    {
        Mark();
        Send(Frames.MoveRequestFrame(Handle, fromX, fromY, Tick(), toX, toY));
        return ResultAsync(5);
    }

    /// <summary>Every frame of this id received since the connection.</summary>
    public byte[][] Everything(ushort id)
    {
        lock (_lock) return _log.Where(f => f.Id() == id).ToArray();
    }

    public string[] EverythingLines(string sender) =>
        Everything(Frames.Chat).Select(Frames.ChatOf).Where(c => c.Sender == sender).Select(c => c.Message).ToArray();

    /// <summary>Says a line the server is expected to refuse; the code of its result.</summary>
    public async Task<ResultCode> AskChatAsync(string message)
    {
        Say(message);
        return await ResultAsync(Frames.ChatRequest);
    }

    /// <summary>The character's new name, for the next world entry.</summary>
    public void TakeName(string name) => Name = name;

    /// <summary>Takes an item from the ground.</summary>
    public Task<ResultCode> TakeAsync(Seen item) => AskAsync(204, Handle, item.Handle);
}

/// <summary>A dialog of the client: its texts and the menu entries (label, trigger).</summary>
public sealed record Dialog(int Type, uint Npc, string Title, string Text, (string Label, string Trigger)[] Menu)
{
    public static Dialog Read(byte[] f)
    {
        int title = f.U16(15), text = f.U16(17), menu = f.U16(19);
        var parts = f.Ascii(21 + title + text, menu).Split('\t', StringSplitOptions.RemoveEmptyEntries);
        return new Dialog(f.I32(7), f.U32(11), f.Ascii(21, title), f.Ascii(21 + title, text),
            parts.Chunk(2).Where(p => p.Length == 2).Select(p => (p[0], p[1])).ToArray());
    }

    public bool Offers(string trigger) => Menu.Any(m => m.Trigger == trigger);
}
