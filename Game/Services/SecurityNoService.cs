using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services;

/// <summary>Official GameMessage.cpp:5816-5849,11499-11545; ScriptNPC.cpp:1067-1069.
/// A response resumes exactly the pending operation on its original session, never a new login.</summary>
public sealed class SecurityNoService
{
    private sealed class State
    {
        public readonly System.Threading.Lock Gate = new();
        public int Mode, AccountId;
        public uint Handle;
        public string Account = "", Character = "";
        public bool StorageVerified;
        public DateTimeOffset Expires;
        public Func<Task> Continue;
    }
    private sealed record Flight(GameClient Client, State State, int Mode);
    private readonly ConditionalWeakTable<GameClient, State> _states = new();
    private readonly ConcurrentDictionary<string, Flight> _flights = new(StringComparer.Ordinal);
    private readonly GameRuleOptions _rules;
    private readonly TimeProvider _time;
    // Wire format has no request id: keep an old flight until its reply is drained,
    // preventing a delayed reply from approving a replacement session/operation.
    public Func<byte[], bool> SendToAuth { get; set; } = _ => false;

    public SecurityNoService(IOptions<GameRuleOptions> rules, TimeProvider time = null)
    { _rules = rules.Value; _time = time ?? TimeProvider.System; }

    public bool RequestStorage(GameClient client, Func<Task> resume) =>
        _rules.UseSecurityNo && _rules.UseSecurityNoForStorage && Request(client, 1, resume);
    public bool RequestDelete(GameClient client, Func<Task> resume) =>
        _rules.UseSecurityNo && _rules.UseSecurityNoForDeletingCharacter && Request(client, 2, resume);

    private bool Request(GameClient client, int mode, Func<Task> resume)
    {
        var info = client.ConnectionInfo;
        var state = _states.GetValue(client, _ => new State());
        lock (state.Gate)
        {
            if (client.IsDisposed || !info.AuthVerified || string.IsNullOrEmpty(info.AccountName))
            { Refuse(client, mode, ResultCode.AccessDenied); return true; }
            if (_flights.ContainsKey(info.AccountName))
            { Refuse(client, mode, ResultCode.CoolTime); return true; }
            if (state.Account != info.AccountName || state.AccountId != info.AccountId || state.Handle != info.CharacterHandle)
            { state.Mode = 0; state.StorageVerified = false; state.Continue = null; }
            if (mode == 1 && !_rules.CheckStorageSecurityAlways && state.StorageVerified) return false;
            if (state.Mode != 0 && state.Expires > _time.GetUtcNow())
            { Refuse(client, mode, ResultCode.CoolTime); return true; }
            state.Account = info.AccountName; state.AccountId = info.AccountId;
            state.Character = info.CharacterName; state.Handle = info.CharacterHandle;
            state.Mode = mode; state.Continue = resume;
            state.Expires = _time.GetUtcNow().AddMinutes(1); // Local bounded pending operation, documented deviation.
            client.Connection.Send(GameSecurityPackets.BuildRequest(mode));
            return true;
        }
    }

    public void Submit(GameClient client, int mode, ReadOnlySpan<byte> code)
    {
        if (!_rules.UseSecurityNo || !_states.TryGetValue(client, out var state)) return;
        lock (state.Gate)
        {
            if (state.Mode != mode || mode is not (1 or 2) || !Current(client, state)) return;
            var flight = new Flight(client, state, mode);
            if (!_flights.TryAdd(state.Account, flight)) return;
            var frame = AuthSecurityPackets.BuildCheck(state.Account, mode, code);
            bool queued;
            try { queued = SendToAuth(frame); }
            catch { queued = false; }
            if (queued) return; // Sole ownership passed to Connection.SendSensitive.
            CryptographicOperations.ZeroMemory(frame);
            _flights.TryRemove(state.Account, out _);
            state.Mode = 0; state.Continue = null;
            Refuse(client, mode, ResultCode.DBError);
        }
    }

    public async Task CompleteAsync(string account, int mode, bool success)
    {
        if (!_flights.TryGetValue(account, out var flight) || flight.Mode != mode) return;
        Func<Task> resume;
        lock (flight.State.Gate)
        {
            // Remove this exact flight under its state lock. A competing completion must never
            // remove a newer request, or reuse this mutable state after a new challenge replaces it.
            if (!((ICollection<KeyValuePair<string, Flight>>)_flights).Remove(new(account, flight))) return;
            var state = flight.State;
            resume = state.Continue;
            var current = Current(flight.Client, state) && state.Mode == mode;
            state.Mode = 0; state.Continue = null;
            if (!current) return;
            if (!success) { Refuse(flight.Client, mode, ResultCode.InvalidPassword); return; }
            if (mode == 1) state.StorageVerified = true;
        }
        try { if (resume is not null) await resume(); }
        catch { Refuse(flight.Client, mode, ResultCode.DBError); }
    }

    /// <summary>
    /// Clears all in-flight checks when the AuthServer connection drops so no account stays wedged
    /// waiting on a reply that can never arrive.
    /// </summary>
    public void OnAuthDisconnected()
    {
        foreach (var (account, flight) in _flights)
        {
            lock (flight.State.Gate)
            {
                if (!((ICollection<KeyValuePair<string, Flight>>)_flights).Remove(new(account, flight))) continue;
                var current = Current(flight.Client, flight.State) && flight.State.Mode == flight.Mode;
                flight.State.Mode = 0;
                flight.State.Continue = null;
                if (current) Refuse(flight.Client, flight.Mode, ResultCode.DBError);
            }
        }
    }

    private bool Current(GameClient client, State state) => !client.IsDisposed && state.Expires > _time.GetUtcNow()
        && client.ConnectionInfo.AuthVerified && client.ConnectionInfo.AccountName == state.Account
        && client.ConnectionInfo.AccountId == state.AccountId && client.ConnectionInfo.CharacterName == state.Character
        && client.ConnectionInfo.CharacterHandle == state.Handle;

    private static void Refuse(GameClient client, int mode, ResultCode result) => client.SendResult(
        (ushort)(mode == 2 ? GamePackets.TM_CS_DELETE_CHARACTER : GamePackets.TM_CS_SECURITY_NO), (ushort)result);
}
