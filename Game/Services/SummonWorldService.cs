using System;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// The caller the summon socle was missing: it turns one <see cref="SummonWorldEntry"/> into the frames
/// that make an invocation <b>exist in the world, sit somewhere, and leave again</b> —
/// <c>TS_SC_ADD_SUMMON_INFO</c> (301) then <c>TS_SC_ENTER</c> (3) to bring it in
/// (<c>BuildEnterSummon</c>), and <c>TS_SC_UNSUMMON</c> (305) then <c>TS_SC_LEAVE</c> (9) to take it out.
/// <para>
/// It decides nothing about the game: every value no reference settles — maximum health and mana, the
/// <c>z</c>, the enhancement, the first-entry flag, the jitter palier — is carried by the entry, and the
/// placement comes from the master's own session (position, layer, handle). What it does <b>not</b> do is
/// stated with its reason in the specification: it does not broadcast to the region (nothing in NavisLamia
/// knows which other players see a session, so only the master's direct copy of the 305 exists here), it
/// does not emit the 306, 307, 320 and 321 (no trigger or scale is established for them) and it does not
/// touch the summon tables (no service reads or writes them yet).
/// </para>
/// </summary>
public sealed class SummonWorldService
{
    /// <summary>
    /// Jitter applied to the master's position when a summoning skill places the summon
    /// (<c>Skill.cpp:640</c>): ±35 game units.
    /// </summary>
    public const int SummonNoiseRange = 70;

    /// <summary>Jitter applied when a summon re-enters the world at login (<c>Player.cpp:820</c>).</summary>
    public const int LoginNoiseRange = 50;

    /// <summary>Jitter applied when warp re-places a summon (<c>World.cpp:468</c>).</summary>
    public const int WarpNoiseRange = 35;

    private readonly ILogger _logger = Log.ForContext<SummonWorldService>();
    private readonly IPlayerVisibilityService _players;
    private readonly Stats.IStateCatalog _states;

    /// <param name="players">
    /// The players who see the master get the summon's <c>TS_SC_ENTER</c> and <c>TS_SC_LEAVE</c> through
    /// it; without it, only the master does.
    /// </param>
    public SummonWorldService(IPlayerVisibilityService players = null, Stats.IStateCatalog states = null)
    {
        _players = players;
        _states = states;
    }

    /// <summary>
    /// Brings one summon into the world and returns the handle it was given, or 0 when the session or the
    /// connection is missing and nothing was sent. The frame order is the reference's: the creature window
    /// first (<c>TS_SC_ADD_SUMMON_INFO</c>, which carries the same handle), then the object
    /// (<c>TS_SC_ENTER</c>), placed at the master's position plus the caller's jitter palier.
    /// <para>
    /// The <c>z</c> is left to the caller, so the summon is placed at the master's
    /// <c>x</c>/<c>y</c> and layer only.
    /// </para>
    /// </summary>
    /// <param name="handle">
    /// The summon object's handle when it already has one — the official summon is an object from login (301 names
    /// it) and keeps its handle across summonings; 0 allocates a new one.
    /// </param>
    /// <param name="sendInfo">
    /// False when the creature window already got its 301 (login or formation): <c>Player::DoSummon</c> only adds the
    /// object to the world.
    /// </param>
    public uint Enter(ConnectionInfo session, string clientTag, Connection connection, SummonWorldEntry entry,
        GameClient master = null, uint handle = 0, bool sendInfo = true, System.Action<SummonPresence> ready = null)
    {
        if (session is null || connection is null || entry is null)
        {
            return 0;
        }

        if (handle == 0)
        {
            handle = WorldObjectHandle.Next();
        }

        var x = session.X + Jitter(entry.NoiseRange, NextRaw());
        var y = session.Y + Jitter(entry.NoiseRange, NextRaw());

        if (sendInfo)
        {
            connection.Send(GameSummonPackets.BuildAddSummonInfo(entry.CardHandle, handle, entry.Name, entry.Code,
                entry.Level, entry.Sp));
        }

        var presence = new SummonPresence(handle, entry, x, y, session.Layer);
        lock (session.BuffLock)
            if (session.StoredSummonBuffs.Remove(entry.CardHandle, out var saved))
                presence.ActiveBuffs.AddRange(saved.FindAll(s => s.EndTick == uint.MaxValue
                    || unchecked((int)(s.EndTick - ServerClock.Now)) > 0));
        if (_states is not null) SummonBuffStats.Refresh(presence, _states);
        foreach (var state in presence.ActiveBuffs)
            presence.NextStateHandle = System.Math.Max(presence.NextStateHandle, state.StateHandle);

        // Recorded before anyone is told: the master may order it about as soon as the ENTER arrives, and a player who
        // comes into view meanwhile is shown it by the visibility instead of missing it.
        lock (session.SummonLock)
        {
            session.Summons = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Append(session.Summons, presence));
        }

        ready?.Invoke(presence);
        connection.Send(CompanionFrames.SummonEnter(session.CharacterHandle, presence, entry.IsFirstEnter));
        foreach (var packet in CompanionFrames.SummonStates(presence)) connection.Send(packet);

        if (master is not null)
        {
            _players?.SendToObservers(master, CompanionFrames.SummonEnter(session.CharacterHandle, presence, false));
            foreach (var packet in CompanionFrames.SummonStates(presence)) _players?.SendToObservers(master, packet);
        }

        _logger.Debug(
            "{ClientTag} summon {Handle} (code {Code}) enters the world at {X}/{Y}/{Z} layer {Layer} of master {MasterHandle} (noise {NoiseRange})",
            clientTag, handle, entry.Code, x, y, entry.Z, session.Layer, session.CharacterHandle, entry.NoiseRange);

        return handle;
    }

    /// <summary>
    /// A summon's base stats changed (a level, an evolution, its master's Creature Mastery): its buffs are folded in
    /// again over the new ones (<see cref="SummonBuffStats"/>).
    /// </summary>
    public void RefreshStats(SummonPresence presence, Stats.StatBlock baseStats)
    {
        presence.Entry.BaseStats = baseStats;
        if (_states is not null)
        {
            SummonBuffStats.Refresh(presence, _states);
            return;
        }

        lock (presence.BuffLock)
        {
            presence.Stats = baseStats.Copy();
        }
    }

    /// <summary>
    /// Takes one summon out of the world: <c>TS_SC_UNSUMMON</c> (305) then <c>TS_SC_LEAVE</c> (9), both to the
    /// master — the direct copy <c>Player::DoUnSummon</c> makes in addition to the regional broadcast
    /// (<c>src/Entities/Player/Player.cpp:1604-1611</c>: the frame is built at:1605, broadcast at:1606-1607,
    /// then sent to the master at:1610), which has no equivalent here. The reference only makes that direct
    /// copy while the master is <b>not</b> in a visible region of the summon (<c>Player.cpp:1608-1610</c>);
    /// nothing here resolves a position to a region, so it always goes out. The <paramref name="session"/> only
    /// labels the log line. Returns false, and sends nothing, on a missing connection or an empty handle.
    /// </summary>
    public bool Leave(ConnectionInfo session, string clientTag, Connection connection, uint summonHandle,
        GameClient master = null, bool unsummon = true)
    {
        if (connection is null || summonHandle == 0)
        {
            return false;
        }

        // Gone here before the client is told: its next request may come at once.
        if (session is not null)
        {
            var presence = System.Array.Find(session.Summons, s => s.Handle == summonHandle);
            if (presence is not null && presence.Entry.CardHandle != 0)
            {
                Buffs.ActiveBuff[] saved;
                lock (presence.BuffLock) saved = System.Linq.Enumerable.ToArray(presence.ActiveBuffs);
                lock (session.BuffLock) session.StoredSummonBuffs[presence.Entry.CardHandle] = new(saved);
            }
            lock (session.SummonLock)
            {
                session.Summons = System.Array.FindAll(session.Summons, summon => summon.Handle != summonHandle);
            }
        }

        if (unsummon)
        {
            connection.Send(GameSummonPackets.BuildUnsummon(summonHandle));
        }

        connection.Send(GameSpawnPackets.BuildLeave(summonHandle));

        if (master is not null)
        {
            _players?.SendToObservers(master, GameSpawnPackets.BuildLeave(summonHandle));
        }

        _logger.Debug("{ClientTag} summon {Handle} leaves the world (master {MasterHandle})", clientTag,
            summonHandle, session?.CharacterHandle);

        return true;
    }

    /// <summary>
    /// The bounded offset <c>AddNoise</c> adds to a master's position: <c>raw % noiseRange - noiseRange / 2</c>
    /// on integers (<c>Skill.cpp:640</c>), so a summon lands inside <c>[−range/2, +range/2)</c> of its master.
    /// A <paramref name="noiseRange"/> of 0 returns 0: the reference would divide by zero there, and a caller
    /// with no palier keeps the master's exact position instead of taking the send down.
    /// </summary>
    public static float Jitter(int noiseRange, uint raw) =>
        noiseRange <= 0 ? 0f : (int)(raw % (uint)noiseRange) - noiseRange / 2;

    private static uint NextRaw() => (uint)Random.Shared.Next();
}
