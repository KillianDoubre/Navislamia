using System.Collections.Generic;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services;

/// <summary>A summon in the world: its handle, what it was entered with and where.</summary>
public sealed record SummonPresence(uint Handle, SummonWorldEntry Entry, float X, float Y, byte Layer)
{
    public System.Threading.Lock BuffLock { get; } = new();
    public List<Buffs.ActiveBuff> ActiveBuffs { get; } = new();
    public ushort NextStateHandle { get; set; }

    /// <summary><c>StructSummon::GetCreatureGroup</c>: its resource's <c>type</c>.</summary>
    public int CreatureGroup => Entry.CreatureGroup;

    /// <summary>The HP and MP: what is worked out from them goes through its methods, never read here and written back.</summary>
    public Combat.Vitals Vitals { get; } = new(Entry.Hp, Entry.Mp);
    public int Hp { get => Vitals.Hp; set => Vitals.Hp = value; }
    public int Mp { get => Vitals.Mp; set => Vitals.Mp = value; }
    public bool Held { get; set; }

    /// <summary><c>StructSummon::m_bIsBattleMode</c>, set by <c>/battle</c> and <c>/normal</c>.</summary>
    public bool BattleMode { get; set; }
    public Dictionary<int, int> ActiveAuras { get; } = new();

    /// <summary>When each lit aura last took its mana. Guarded by <see cref="BuffLock"/>.</summary>
    public Dictionary<int, uint> AuraPaidAt { get; } = new();
    public System.Func<uint, (float X, float Y)> PositionProvider { get; set; }
    public (float X, float Y) PositionAt(uint tick) => PositionProvider?.Invoke(tick) ?? (X, Y);
    public Stats.StatBlock Stats { get; set; } = Entry.BaseStats?.Copy()
        ?? new Stats.StatBlock { MaxHp = Entry.MaxHp, MaxMp = Entry.MaxMp };
}

/// <summary>
/// The frames that show a player's companions — the pet and the summons — to another player. A companion's
/// handle comes from <see cref="WorldObjectHandle"/> and is the same for every client, unlike a monster's,
/// so one frame serves every observer. They follow the master's own <c>TS_SC_ENTER</c> and precede its
/// <c>TS_SC_LEAVE</c>.
/// </summary>
/// <remarks>
/// Lock-free on purpose: the player visibility calls these under an observer's visibility lock, and the pet
/// and summon paths take their own lock first and the visibility lock second. The pet reference and the
/// summon array are read once each, which is atomic; a pet position read mid-move is at worst a frame old.
/// Observers get the object (<c>TS_SC_ENTER</c>, <c>is_first_enter = 0</c>) and never the creature window
/// (351, 301), which belongs to the master.
/// </remarks>
public static class CompanionFrames
{
    public static List<byte[]> Enter(ConnectionInfo master, uint now)
    {
        var frames = new List<byte[]>();

        if (master.ActivePet is { } pet && pet.Entry is { } entry)
        {
            var (x, y) = pet.PositionAt(now);
            frames.Add(GameSpawnPackets.BuildEnterPet(pet.Handle, x, y, entry.Z, entry.Layer, entry.Hp, entry.MaxHp,
                entry.Mp, entry.MaxMp, entry.Level, entry.Race, entry.FaceDirection, false, master.CharacterHandle,
                entry.PetCode, entry.Name));
        }

        foreach (var summon in master.Summons)
        {
            frames.Add(SummonEnter(master.CharacterHandle, summon, false, now));
        }

        return frames;
    }

    public static List<byte[]> Leave(ConnectionInfo master)
    {
        var frames = new List<byte[]>();

        if (master.ActivePet is { } pet)
        {
            frames.Add(GameSpawnPackets.BuildLeave(pet.Handle));
        }

        foreach (var summon in master.Summons)
        {
            frames.Add(GameSpawnPackets.BuildLeave(summon.Handle));
        }

        return frames;
    }

    /// <summary>
    /// The active states (505) and switched-on auras (407) of a player, for an observer it just came into
    /// view of: without them the icons only appear at the next cast. The state list is copied under
    /// <c>BuffLock</c>, the one lock taken here; no path holding that lock takes a visibility lock.
    /// </summary>
    public static List<byte[]> States(ConnectionInfo player)
    {
        var frames = new List<byte[]>();
        Services.Buffs.ActiveBuff[] states;
        (int Group, int SkillId)[] auras;
        lock (player.BuffLock)
        {
            states = player.ActiveBuffs.ToArray();
            auras = new (int, int)[player.ActiveAuras.Count];
            var i = 0;
            foreach (var (group, skillId) in player.ActiveAuras)
            {
                auras[i++] = (group, skillId);
            }
        }

        foreach (var (_, skillId) in auras)
        {
            frames.Add(GameSkillPackets.BuildAura(player.CharacterHandle, (ushort)skillId, true));
        }

        foreach (var state in states)
        {
            frames.Add(GameSkillPackets.BuildState(player.CharacterHandle, state.StateHandle, (uint)state.StateId,
                (ushort)state.StateLevel, state.EndTick, state.StartTick, state.Value, state.Text));
        }

        foreach (var summon in player.Summons) frames.AddRange(SummonStates(summon));

        return frames;
    }

    public static byte[] SummonEnter(uint masterHandle, SummonPresence summon, bool isFirstEnter, uint? now = null)
    {
        var entry = summon.Entry;
        var position = summon.PositionAt(now ?? ServerClock.Now);
        return GameSpawnPackets.BuildEnterSummon(summon.Handle, position.X, position.Y, entry.Z, summon.Layer,
            summon.Hp, (int)summon.Stats.MaxHp, summon.Mp, (int)summon.Stats.MaxMp, entry.Level, entry.FaceDirection, isFirstEnter,
            masterHandle, (uint)entry.Code, entry.Name, entry.Enhance, summon.BattleMode);
    }

    public static List<byte[]> SummonStates(SummonPresence summon)
    {
        var frames = new List<byte[]>();
        lock (summon.BuffLock)
            foreach (var skill in summon.ActiveAuras.Values)
                frames.Add(GameSkillPackets.BuildAura(summon.Handle, (ushort)skill, true));
        lock (summon.BuffLock)
            foreach (var state in summon.ActiveBuffs)
                frames.Add(GameSkillPackets.BuildState(summon.Handle, state.StateHandle, (uint)state.StateId,
                    (ushort)state.StateLevel, state.EndTick, state.StartTick));
        return frames;
    }
}
