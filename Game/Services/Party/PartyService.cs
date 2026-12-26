using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Channels;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;
using Serilog;

namespace Navislamia.Game.Services.Party;

public sealed record DungeonParty(long Id, uint Leader, IReadOnlyList<uint> Members, IReadOnlyList<GameClient> Online,
    string Name = "", int Type = 0, long AttackGuild = 0, int DungeonId = 0, long HeadParty = 0);

/// <summary>
/// Parties, driven entirely by chat commands and <c>@PARTY</c> system lines — the Epic 7.3 client has no
/// party opcode: its party window sends <c>/pcreate</c>, <c>/pinvite</c>, <c>/pjoin %d %d</c>... and
/// parses the answers (<see cref="PartyMessages"/>). The rules are the official server's command handlers
/// (<c>onPartyCreate</c>, <c>onPartyInvite</c>, <c>onPartyJoin</c>, <c>onPartyLeave</c>,
/// <c>onPartyKick</c>, <c>onPartyPromote</c>, <c>onPartyDestroy</c>, <c>onPartyShareMode</c>).
/// </summary>
public interface IPartyService
{
    int CreateAttackParty(GameClient client, string name, long guild, int type) => 0;

    /// <summary><c>onAttackTeamJoin</c>: another party of the head's attack team, named after it (<c>%s_%02d</c>); 0 when refused.</summary>
    int CreateLinkedAttackParty(GameClient client, long head) => 0;
    void LinkAttackParty(long id, int dungeon, long head, int maxParties = 1) { }

    /// <summary>The refusal of an attack team where parties are not made (HuntaHolic, deathmatch), or null.</summary>
    string AttackTeamPlaceError(GameClient client) => null;
    IReadOnlyList<DungeonParty> AttackParties() => Array.Empty<DungeonParty>();
    void DisbandAttackParty(long id) { }
    bool AttackPartyExists(long id) => false;
    DungeonParty DungeonParty(GameClient client) => null;
    /// <summary>Runs a party chat command; false when the line is not one, so it goes on to the GM commands.</summary>
    bool TryHandleCommand(GameClient client, string message);
    void OnNameChanged(GameClient client) { }

    /// <summary>At the end of world entry: back into the party the character belongs to, if any.</summary>
    void OnWorldEntry(GameClient client);

    /// <summary>On the way to the lobby or out: the member stays in the party, offline.</summary>
    void OnWorldExit(GameClient client);

    /// <summary>HP or MP changed: the members see the new percentages when they moved.</summary>
    void OnVitalsChanged(GameClient client);

    /// <summary>A member changed job: its entry is broadcast again.</summary>
    void OnJobChanged(GameClient client) { }

    /// <summary>
    /// A system line to the member's party (<c>PrintfPartyChatMessage(CHAT_PARTY_SYSTEM, …)</c>, sender
    /// <c>@PARTY</c>); false when the client is in no party, so the caller sends it to the player alone.
    /// </summary>
    bool TrySendPartyLine(GameClient member, string text) => false;

    IReadOnlyList<GameClient> RewardMembers(GameClient killer, float x, float y, byte layer);
    int MemberCount(GameClient client) => 1;

    /// <summary>The members of the client's party who are in game, wherever they are; 1 without a party.</summary>
    int OnlineMemberCount(GameClient client) => 1;

    /// <summary>
    /// The members of the picker's party within <see cref="PartyRules.ItemShareRange"/> of the picker, itself included
    /// (<c>GetNearMember( pClient, 400 )</c>); the picker alone without a party.
    /// </summary>
    IReadOnlyList<GameClient> NearMembers(GameClient picker) => new[] { picker };

    /// <summary>
    /// Who receives a monster's item <paramref name="picker"/> takes (<c>procPartyShare</c>): the share mode of the
    /// picker's own party, whatever group the drop belonged to, among the members near the picker that
    /// <paramref name="canReceive"/> accepts. The picker outside a party. A <paramref name="questItem"/> neither reads nor
    /// spends the random mode's turn.
    /// </summary>
    GameClient LootRecipient(GameClient picker, Func<GameClient, bool> canReceive = null, bool questItem = false);

    // The HuntaHolic room's party (PartyManager::TYPE_HUNTAHOLIC_PARTY), driven by HuntaholicService rather than
    // by chat commands, which ignore it.
    int CreateHuntaholicParty(GameClient leader, string baseName) => 0;
    bool JoinHuntaholicParty(int partyId, GameClient member) => false;
    void LeaveHuntaholicParty(GameClient member) { }
    void DestroyHuntaholicParty(int partyId) { }
    IReadOnlyList<GameClient> OnlineMembers(int partyId) => System.Array.Empty<GameClient>();
    int PartyMemberCount(int partyId) => 0;
    bool IsPartyLeader(int partyId, GameClient client) => false;
    string PartyName(int partyId) => string.Empty;
    int PartyIdOf(GameClient client) => 0;

    /// <summary><c>onInstanceGameEnter</c>: the player leaves (or, alone, destroys) the party they are in.</summary>
    void LeaveForInstanceGame(GameClient client) { }

    /// <summary>
    /// <c>PartyManager::Init</c> at startup, before the first login: the stored parties come back with their members,
    /// offline until they enter the world (LOGIN then PINFO).
    /// </summary>
    Task LoadAsync() => Task.CompletedTask;

    /// <summary>At shutdown: the party writes still queued reach the database.</summary>
    Task FlushAsync() => Task.CompletedTask;
}

public sealed partial class PartyService : IPartyService
{
    private readonly Guilds.GuildRuntime _guilds;
    public void LinkAttackParty(long id, int dungeon, long head, int maxParties = 1)
    {
        lock (_gate)
        {
            if (!_parties.TryGetValue((int)id, out var party) || party.Type is not (1 or 2)) return;
            party.DungeonId = dungeon; party.HeadParty = head; party.MaxParties = maxParties; Persist(party);
            RefreshTeam(party);
        }
    }

    public string AttackTeamPlaceError(GameClient client)
    {
        var info = client.ConnectionInfo;
        if (_huntaholics is not null && _huntaholics.GetHuntaholicId(info.X, info.Y) != 0) return "ERROR_IN_HUNTAHOLIC";
        return _deathmatch?.IsInDeathmatch(info.X, info.Y) == true ? "ERROR_IN_DEATHMATCH" : null;
    }

    /// <summary>The other parties of an attack team, the party itself included; one ordinary party is alone.</summary>
    private IEnumerable<PartyState> TeamOf(PartyState party) => party.Type is 1 or 2 && party.HeadParty != 0
        ? _parties.Values.Where(p => p.Type == party.Type && p.HeadParty == party.HeadParty).ToArray()
        : new[] { party };

    /// <summary>
    /// <c>BroadcastLinkedPartyInfo</c>: every member of the attack team receives the other parties, the only thing the
    /// client's team window is filled with.
    /// </summary>
    private void RefreshTeam(PartyState party)
    {
        if (party.Type is not (1 or 2)) return;
        foreach (var linked in TeamOf(party))
            foreach (var member in linked.Members)
                if (Online(member.CharacterId) is { } client) SendTeamInfo(client, linked);
    }

    private void SendTeamInfo(GameClient client, PartyState party)
    {
        if (party.Type is not (1 or 2)) return;
        client.Connection.Send(GameChatPackets.BuildChat("@RAID", (byte)ChatType.RaidSystem,
            PartyMessages.TeamInfo((int)party.HeadParty, party.MaxParties, party.DungeonId, party.Type == 1,
                TeamOf(party).Where(p => p.Id != party.Id).OrderBy(p => p.Id).Select(p =>
                    (p.Id, p.Name, p.Find(p.LeaderId)?.Name ?? string.Empty, p.Members.Select(View).ToArray(),
                        p.Members.FindIndex(m => m.CharacterId == p.LeaderId))))));
    }
    public IReadOnlyList<DungeonParty> AttackParties()
    {
        lock (_gate) return _parties.Values.Where(p => p.Type is 1 or 2).Select(p =>
            new DungeonParty(p.Id, (uint)p.LeaderId, p.Members.Select(m => (uint)m.CharacterId).ToArray(),
                p.Members.Select(m => Online(m.CharacterId)).Where(c => c is not null).ToArray(), p.Name, p.Type,
                p.AttackGuild, p.DungeonId, p.HeadParty)).ToArray();
    }
    public bool AttackPartyExists(long id)
    {
        lock (_gate) return _parties.TryGetValue((int)id, out var party) && party.AttackGuild != 0;
    }
    public int CreateAttackParty(GameClient client, string name, long guild, int type)
    {
        lock (_gate)
        {
            if (type is not (1 or 2) || _partyOf.ContainsKey(client.ConnectionInfo.CharacterHandle)) return 0;
            Create(client, new[] { "/pcreate", name }, guild, type);
            return _partyOf.TryGetValue(client.ConnectionInfo.CharacterHandle, out var id) ? id : 0;
        }
    }

    public int CreateLinkedAttackParty(GameClient client, long head)
    {
        lock (_gate)
        {
            if (!_parties.TryGetValue((int)head, out var leading) || leading.Type is not (1 or 2)
                || _partyOf.ContainsKey(client.ConnectionInfo.CharacterHandle)) return 0;
            var name = Enumerable.Range(0, 100).Select(i => $"{leading.Name}_{i:00}").FirstOrDefault(n => !NameTaken(n));
            return name is null ? 0 : Found(client, name, leading.AttackGuild, leading.Type).Id;
        }
    }
    public void DisbandAttackParty(long id)
    {
        lock (_gate)
        {
            if (!_parties.TryGetValue((int)id, out var party) || party.AttackGuild == 0) return;
            Disband(party);
        }
    }

    private void Disband(PartyState party)
    {
        SendToParty(party, PartyMessages.Destroy(party.Name));
        foreach (var member in party.Members)
        {
            _partyOf.Remove(member.CharacterId);
            var online = Online(member.CharacterId);
            if (online is not null) online.ConnectionInfo.PartyId = null;
        }

        _parties.Remove(party.Id);
        Persist(party);
    }
    public DungeonParty DungeonParty(GameClient client)
    {
        lock (_gate)
        {
            if (!TryGetParty(client.ConnectionInfo.CharacterHandle, out var party)) return null;
            return new DungeonParty(party.Id, (uint)party.LeaderId,
                party.Members.Select(m => (uint)m.CharacterId).ToArray(),
                party.Members.Select(m => Online(m.CharacterId)).Where(c => c is not null).ToArray(), party.Name, party.Type, party.AttackGuild, party.DungeonId, party.HeadParty);
        }
    }
    public int MemberCount(GameClient client)
    {
        lock (_gate) return TryGetParty(client.ConnectionInfo.CharacterHandle, out var party) ? party.Members.Count : 1;
    }

    public int OnlineMemberCount(GameClient client)
    {
        lock (_gate)
            return TryGetParty(client.ConnectionInfo.CharacterHandle, out var party)
                ? party.Members.Count(member => Online(member.CharacterId) is not null)
                : 1;
    }

    public IReadOnlyList<GameClient> NearMembers(GameClient picker)
    {
        lock (_gate)
        {
            if (!TryGetParty(picker.ConnectionInfo.CharacterHandle, out var party)) return new[] { picker };
            return NearPicker(party, picker).ToArray();
        }
    }

    private IEnumerable<GameClient> NearPicker(PartyState party, GameClient picker)
    {
        var (x, y) = Buffs.SkillCastRangeRules.PlayerPosition(picker.ConnectionInfo, ServerClock.Now);
        return NearbyMembers(party, x, y, picker.ConnectionInfo.Layer, PartyRules.ItemShareRange);
    }
    /// <summary><c>onPartyInvite</c> and <c>onPartyJoin</c> refuse at <c>GetMemberCount &gt;= 8</c>.</summary>
    public const int MaxMembers = 8;

    /// <summary><c>onPartyCreate</c> ignores a longer name and checks <c>IsValidName(name, …, 1, 30)</c>.</summary>
    public const int MaxNameLength = 30;

    private readonly ILogger _logger = Log.ForContext<PartyService>();
    private readonly IPlayerVisibilityService _players;
    private readonly IStatService _stats;
    private readonly IBannedWordsRepository _bannedWords;
    private readonly System.Threading.Lock _gate = new();
    private readonly Dictionary<int, PartyState> _parties = new();
    private readonly Dictionary<long, int> _partyOf = new();
    private int _nextPartyId;

    private readonly IPartyStore _store;
    private readonly Channel<PartySnapshot> _writes = Channel.CreateUnbounded<PartySnapshot>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _writer;

    public PartyService(IPlayerVisibilityService players, IStatService stats, IBannedWordsRepository bannedWords,
        Guilds.GuildRuntime guilds = null, Huntaholic.IHuntaholicCatalog huntaholics = null, IPartyStore store = null,
        Deathmatch.IDeathmatchCatalog deathmatch = null)
    {
        _deathmatch = deathmatch;
        _store = store;
        _writer = store is null ? Task.CompletedTask : Task.Run(WriteAsync);
        _guilds = guilds;
        _huntaholics = huntaholics;
        _players = players;
        _stats = stats;
        _bannedWords = bannedWords;
    }

    public bool TryHandleCommand(GameClient client, string message)
    {
        var tokens = message.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return false;
        }

        Action<GameClient, string[]> handler = tokens[0].ToLowerInvariant() switch
        {
            "/pcreate" => Create,
            "/passist" => Assist,
            "/pinvite" => Invite,
            "/pjoin" => Join,
            "/pleave" => (c, _) => Leave(c),
            "/pkick" => Kick,
            "/ppromote" => Promote,
            "/pdestroy" => (c, _) => Destroy(c),
            "/pshare" => Share,
            "/plist" or "/pinfo" => (c, _) => SendPartyInfo(c),
            _ => null
        };

        if (handler is null)
        {
            return false;
        }

        if (client.ConnectionInfo.CharacterHandle != 0)
        {
            lock (_gate)
            {
                if (!IsRefusedByHuntaholic(client, tokens) && !IsRefusedByDeathmatch(client, tokens))
                {
                    handler(client, tokens);
                }
            }
        }

        return true;
    }

    public void OnWorldEntry(GameClient client)
    {
        var info = client.ConnectionInfo;
        lock (_gate)
        {
            if (!TryGetParty(info.CharacterHandle, out var party))
            {
                info.PartyId = null;
                return;
            }

            // SendLoginResult: LOGIN to the party (the member is online already, so they get it too), the
            // member's MINFO, then the whole PINFO to them.
            var member = party.Find(info.CharacterHandle);
            Remember(member, info);
            info.PartyId = party.Id;
            SendToParty(party, PartyMessages.Login(party.Name, member.Name));
            BroadcastMemberInfo(party, client);
            SendPartyInfo(client, party);
            RefreshTeam(party);
        }
    }

    private void Assist(GameClient client, string[] tokens)
    {
        if (tokens.Length < 2 || !uint.TryParse(tokens[1], out var handle) || handle == 0
            || !TryGetParty(client.ConnectionInfo.CharacterHandle, out var party)) return;
        var member = Online(handle);
        if (member is null || !TryGetParty(handle, out var other) || other.Id != party.Id) return;
        var target = member.ConnectionInfo.TargetHandle;
        // Monster handles are allocated per viewer; translate the official shared handle here.
        if (member.ConnectionInfo.TryResolveMonster(target, out var instance))
            target = client.ConnectionInfo.GetMonsterHandle(instance);
        // onPartyAssist only prints the line: the client targets from it itself (no TS_SC_TARGET, no server target).
        Reply(client, $"ASSIST|{target}|");
    }

    public void OnNameChanged(GameClient client)
    {
        lock (_gate)
        {
            if (!TryGetParty(client.ConnectionInfo.CharacterHandle, out var party)) return;
            var member = party.Find(client.ConnectionInfo.CharacterHandle);
            if (member is null) return;
            member.Name = client.ConnectionInfo.CharacterName;
            foreach (var player in party.Members.Select(m => Online(m.CharacterId)).Where(c => c is not null)) SendPartyInfo(player);
        }
    }

    public void OnWorldExit(GameClient client)
    {
        var info = client.ConnectionInfo;
        lock (_gate)
        {
            if (!TryGetParty(info.CharacterHandle, out var party))
            {
                return;
            }

            Remember(party.Find(info.CharacterHandle), info);
            SendToParty(party, PartyMessages.Logout(info.CharacterName), except: info.CharacterHandle);
        }
    }

    public void OnVitalsChanged(GameClient client)
    {
        var info = client.ConnectionInfo;
        lock (_gate)
        {
            if (!TryGetParty(info.CharacterHandle, out var party))
            {
                return;
            }

            var member = party.Find(info.CharacterHandle);
            var (hp, mp) = Percentages(info);
            if (hp == member.LastHpPercent && mp == member.LastMpPercent)
            {
                return;
            }

            // BroadcastLinkedPartyMemberInfo: the other parties of the team only see who is down.
            if (party.Type is 1 or 2 && (hp == 0) != (member.LastHpPercent == 0))
                foreach (var linked in TeamOf(party).Where(p => p.Id != party.Id))
                    SendToParty(linked, PartyMessages.TeamMember(info.CharacterHandle, info.CharacterName, info.CharacterJob, hp != 0));

            BroadcastMemberInfo(party, client);
        }
    }

    public bool TrySendPartyLine(GameClient member, string text)
    {
        lock (_gate)
        {
            if (!TryGetParty(member.ConnectionInfo.CharacterHandle, out var party))
            {
                return false;
            }

            SendToParty(party, text);
            return true;
        }
    }

    /// <summary>
    /// A member changed job: <c>PartyManager::OnChangeCharacterJob</c> refreshes the member's entry, whose job
    /// field the party window shows.
    /// </summary>
    public void OnJobChanged(GameClient client)
    {
        lock (_gate)
        {
            if (TryGetParty(client.ConnectionInfo.CharacterHandle, out var party))
            {
                BroadcastMemberInfo(party, client);
            }
        }
    }

    /// <summary>
    /// The online members within <c>RANGE_LIMIT</c> (500) of the corpse, on its layer: they alone share its experience,
    /// JP and chaos, and advance their quests.
    /// </summary>
    public IReadOnlyList<GameClient> RewardMembers(GameClient killer, float x, float y, byte layer)
    {
        lock (_gate)
        {
            if (!TryGetParty(killer.ConnectionInfo.CharacterHandle, out var party))
                return new[] { killer };
            return NearbyMembers(party, x, y, layer, MonsterRewardRules.RewardRange).ToArray();
        }
    }

    public GameClient LootRecipient(GameClient picker, Func<GameClient, bool> canReceive = null, bool questItem = false)
    {
        lock (_gate)
        {
            if (!TryGetParty(picker.ConnectionInfo.CharacterHandle, out var party)
                || party.ShareMode == PartyShareMode.Monopoly)
            {
                return picker;
            }

            var near = NearPicker(party, picker).Where(member => canReceive is null || canReceive(member)).ToList();
            if (near.Count == 0)
            {
                return picker;
            }

            var recipient = party.ShareMode == PartyShareMode.Random
                ? questItem ? near[RandomNumberGenerator.GetInt32(near.Count)] : NextRandomRecipient(party, near)
                : NextLinearRecipient(party, near) ?? picker;

            // procPartyShare releases the priority of whoever was served, in both modes; a quest item has no part in it.
            if (!questItem && party.Find(recipient.ConnectionInfo.CharacterHandle) is { } served)
            {
                served.HasLootPriority = false;
            }

            return recipient;
        }
    }

    /// <summary>
    /// The random mode draws among the members near who have not been served yet, so that nobody receives twice before
    /// the others have received once; when none is left, everybody near is a candidate again.
    /// </summary>
    private static GameClient NextRandomRecipient(PartyState party, List<GameClient> near)
    {
        var waiting = near.Where(client => party.Find(client.ConnectionInfo.CharacterHandle)?.HasLootPriority == true)
            .ToList();
        if (waiting.Count == 0)
        {
            foreach (var client in near)
            {
                if (party.Find(client.ConnectionInfo.CharacterHandle) is { } member)
                {
                    member.HasLootPriority = true;
                }
            }

            waiting = near;
        }

        return waiting[RandomNumberGenerator.GetInt32(waiting.Count)];
    }

    /// <summary>
    /// The linear mode (<c>GetNextItemAcquirer</c>): the first member after the last one served, in the party's order,
    /// who is among the members near; null when only the last one served is, and the picker then keeps the item.
    /// </summary>
    private static GameClient NextLinearRecipient(PartyState party, List<GameClient> near)
    {
        var count = party.Members.Count;
        var last = party.LastLootIndex < 0 ? count - 1 : party.LastLootIndex % count;
        for (var step = 1; step < count; step++)
        {
            var index = (last + step) % count;
            var candidate = near.FirstOrDefault(client =>
                client.ConnectionInfo.CharacterHandle == party.Members[index].CharacterId);
            if (candidate is not null)
            {
                party.LastLootIndex = index;
                return candidate;
            }
        }

        return null;
    }

    private IEnumerable<GameClient> NearbyMembers(PartyState party, float x, float y, byte layer, float range)
    {
        foreach (var member in party.Members)
        {
            var client = Online(member.CharacterId);
            if (client is null) continue;
            var info = client.ConnectionInfo;
            var (memberX, memberY) = Buffs.SkillCastRangeRules.PlayerPosition(info, ServerClock.Now);
            var dx = memberX - x;
            var dy = memberY - y;
            if (info.Layer == layer && dx * dx + dy * dy <= range * range)
                yield return client;
        }
    }

    private void Create(GameClient client, string[] tokens) => Create(client, tokens, 0, 0);
    private void Create(GameClient client, string[] tokens, long guild, int type)
    {
        var info = client.ConnectionInfo;
        if (tokens.Length < 2)
        {
            return;
        }

        var name = tokens[1];
        if (name.Length > MaxNameLength)
        {
            return;
        }

        if (_partyOf.ContainsKey(info.CharacterHandle))
        {
            Reply(client, "ERROR_ALREADY_PARTY_MEMBER");
            return;
        }

        if (!PartyRules.IsValidName(name) || _bannedWords.IsBannedWord(name))
        {
            Reply(client, "INVALID_PARTY_NAME");
            return;
        }

        if (NameTaken(name))
        {
            Reply(client, "ALREADY_EXIST");
            return;
        }

        Found(client, name, guild, type);
    }

    private bool NameTaken(string name) =>
        _parties.Values.Any(party => string.Equals(party.Name, name, StringComparison.OrdinalIgnoreCase));

    private PartyState Found(GameClient client, string name, long guild, int type)
    {
        var info = client.ConnectionInfo;
        var created = new PartyState(++_nextPartyId, name, NewPassword(), info.CharacterHandle);
        created.AttackGuild = guild; created.Type = type; created.HeadParty = type is 1 or 2 ? created.Id : 0;
        var member = new PartyMember(info.CharacterHandle, info.CharacterName);
        Remember(member, info);
        created.Members.Add(member);
        _parties[created.Id] = created;
        _partyOf[info.CharacterHandle] = created.Id;
        info.PartyId = created.Id;

        Reply(client, PartyMessages.Create(name, info.CharacterName, type));
        SendPartyInfo(client, created);
        Persist(created);
        _logger.Debug("{name} created party {party} ({id})", info.CharacterName, name, created.Id);
        return created;
    }

    private void Invite(GameClient client, string[] tokens)
    {
        var info = client.ConnectionInfo;
        if (tokens.Length < 2 || !TryGetParty(info.CharacterHandle, out var party)
            || party.LeaderId != info.CharacterHandle)
        {
            return;
        }

        var target = FindOnline(tokens[1]);
        if (target is null)
        {
            return;
        }
        if (party.AttackGuild != 0 && _guilds?.Effective(target.ConnectionInfo.GuildId) != party.AttackGuild) return;

        if (party.Members.Count >= MaxMembers)
        {
            Reply(client, "ERROR_MAX");
            return;
        }

        if (_partyOf.ContainsKey(target.ConnectionInfo.CharacterHandle))
        {
            Reply(client, "ERROR_TARGET_ANOTHER");
            return;
        }

        Reply(target, PartyMessages.Invite(info.CharacterName, party.Name, party.Id, party.Password));
    }

    private void Join(GameClient client, string[] tokens)
    {
        var info = client.ConnectionInfo;
        if (tokens.Length < 2)
        {
            return;
        }

        if (_partyOf.ContainsKey(info.CharacterHandle))
        {
            Reply(client, "ERROR_YOU_CAN_JOIN_ONLY_ONE_PARTY");
            return;
        }

        if (!int.TryParse(tokens[1], out var partyId) || !_parties.TryGetValue(partyId, out var party))
        {
            Reply(client, "ERROR_INVALID_PARTY");
            return;
        }

        if (tokens.Length < 3 || !int.TryParse(tokens[2], out var password) || password != party.Password)
        {
            Reply(client, "HAS_NO_AUTHORITY");
            return;
        }
        if (party.AttackGuild != 0 && _guilds?.Effective(info.GuildId) != party.AttackGuild) return;

        // The official handler announces NEW before it checks the size and can then refuse: the size is
        // checked first here, so the members are never told about a join that does not happen.
        if (party.Members.Count >= MaxMembers)
        {
            Reply(client, "ERROR_MAX");
            return;
        }

        SendToParty(party, PartyMessages.New(info.CharacterName));

        var member = new PartyMember(info.CharacterHandle, info.CharacterName);
        Remember(member, info);
        party.Members.Add(member);
        _partyOf[info.CharacterHandle] = party.Id;
        info.PartyId = party.Id;

        Reply(client, PartyMessages.Join(party.Name));
        SendPartyInfo(client, party);
        BroadcastMemberInfo(party, client);
        Persist(party);
        RefreshTeam(party);
    }

    private void Leave(GameClient client)
    {
        var info = client.ConnectionInfo;

        // onPartyLeave: the leader cannot leave, they destroy the party or promote someone first.
        if (!TryGetParty(info.CharacterHandle, out var party) || party.LeaderId == info.CharacterHandle)
        {
            return;
        }

        SendToParty(party, PartyMessages.Leave(info.CharacterName));
        RemoveMember(party, info.CharacterHandle);
    }

    private void Kick(GameClient client, string[] tokens)
    {
        var info = client.ConnectionInfo;
        if (tokens.Length < 2 || !TryGetParty(info.CharacterHandle, out var party)
            || party.LeaderId != info.CharacterHandle)
        {
            return;
        }

        // By name, online or not (IsMember), never the leader.
        var member = party.Members.FirstOrDefault(m =>
            string.Equals(m.Name, tokens[1], StringComparison.OrdinalIgnoreCase));
        if (member is null || member.CharacterId == party.LeaderId)
        {
            return;
        }

        SendToParty(party, PartyMessages.Kick(party.Name, member.Name));
        RemoveMember(party, member.CharacterId);
    }

    private void Promote(GameClient client, string[] tokens)
    {
        var info = client.ConnectionInfo;
        if (tokens.Length < 2 || !TryGetParty(info.CharacterHandle, out var party)
            || party.LeaderId != info.CharacterHandle)
        {
            return;
        }

        // The new leader must be online and in this party (FindPlayer, then their party id).
        var target = FindOnline(tokens[1]);
        if (target is null || !_partyOf.TryGetValue(target.ConnectionInfo.CharacterHandle, out var targetParty)
            || targetParty != party.Id)
        {
            return;
        }

        SendToParty(party, PartyMessages.Promote(target.ConnectionInfo.CharacterName));
        party.LeaderId = target.ConnectionInfo.CharacterHandle;
        Persist(party);
        RefreshTeam(party);
    }

    private void Destroy(GameClient client)
    {
        var info = client.ConnectionInfo;
        if (!TryGetParty(info.CharacterHandle, out var party) || party.LeaderId != info.CharacterHandle)
        {
            return;
        }

        // BroadcastPartyDestroy: the head party of an attack team takes the linked ones with it.
        if (party.Type is 1 or 2 && party.HeadParty == party.Id)
        {
            foreach (var linked in TeamOf(party)) Disband(linked);
            return;
        }

        SendToParty(party, PartyMessages.Destroy(party.Name));
        foreach (var member in party.Members.ToArray())
        {
            RemoveMember(party, member.CharacterId);
        }
    }

    private void Share(GameClient client, string[] tokens)
    {
        var info = client.ConnectionInfo;
        if (tokens.Length < 2 || !TryGetParty(info.CharacterHandle, out var party)
            || party.LeaderId != info.CharacterHandle)
        {
            return;
        }

        PartyShareMode? mode = tokens[1].ToLowerInvariant() switch
        {
            "monopoly" => PartyShareMode.Monopoly,
            "random" => PartyShareMode.Random,
            "linear" => PartyShareMode.Linear,
            _ => null
        };
        if (mode is null)
        {
            return;
        }

        party.ShareMode = mode.Value;
        SendToParty(party, PartyMessages.Mode(mode.Value));
        Persist(party);
    }

    private void SendPartyInfo(GameClient client)
    {
        if (TryGetParty(client.ConnectionInfo.CharacterHandle, out var party))
        {
            SendPartyInfo(client, party);
        }
    }

    private void SendPartyInfo(GameClient client, PartyState party)
    {
        var views = party.Members.Select(View).ToList();
        var online = views.Where(view => view.Online).Select(view => view.Level).DefaultIfEmpty(0).ToList();
        var leader = party.Find(party.LeaderId)?.Name ?? string.Empty;
        Reply(client, PartyMessages.PartyInfo(party.Id, party.Name, leader, party.ShareMode, online.Max(),
            online.Min(), views, party.Type));
    }

    private void BroadcastMemberInfo(PartyState party, GameClient subject)
    {
        var member = party.Find(subject.ConnectionInfo.CharacterHandle);
        var view = View(member);
        member.LastHpPercent = view.HpPercent;
        member.LastMpPercent = view.MpPercent;
        SendToParty(party, PartyMessages.MemberInfo(view));
    }

    private PartyMemberView View(PartyMember member)
    {
        var client = Online(member.CharacterId);
        if (client is null)
        {
            return new PartyMemberView(false, 0, member.Name, member.Race, member.Job, member.Level, 0, 0, 0, 0);
        }

        var info = client.ConnectionInfo;
        Remember(member, info);
        var (hp, mp) = Percentages(info);
        return new PartyMemberView(true, info.CharacterHandle, member.Name, info.CharacterRace, info.CharacterJob,
            info.CharacterLevel, hp, mp, (int)info.X, (int)info.Y);
    }

    private (int Hp, int Mp) Percentages(ConnectionInfo info)
    {
        var maxHp = info.CharacterMaxHp;
        var maxMp = info.CharacterMp;
        if (_stats is not null && _stats.Compute(info).Total is { } total)
        {
            maxHp = (int)total.MaxHp;
            maxMp = (int)total.MaxMp;
        }

        return (PartyMessages.Percent(info.CharacterHp, Math.Max(maxHp, info.CharacterHp)),
            PartyMessages.Percent(info.CharacterMp, Math.Max(maxMp, info.CharacterMp)));
    }

    private void RemoveMember(PartyState party, long characterId)
    {
        party.Members.RemoveAll(member => member.CharacterId == characterId);
        _partyOf.Remove(characterId);
        if (Online(characterId) is { } client)
        {
            client.ConnectionInfo.PartyId = null;
        }

        if (party.Members.Count == 0)
        {
            _parties.Remove(party.Id);
        }

        Persist(party);
        RefreshTeam(party);
    }

    // ---- persistence -----------------------------------------------------------

    /// <summary>
    /// Ordinary parties and attack teams are stored; HuntaHolic and arena parties are transient.
    /// Official Community/PartyLoader.cpp:264-359 restores attack team links. Called under
    /// <see cref="_gate"/>, so the snapshots queue in the order the changes happened.
    /// </summary>
    private void Persist(PartyState party)
    {
        if (_store is null || party.Type is not (0 or 1 or 2))
        {
            return;
        }

        var members = _parties.ContainsKey(party.Id)
            ? party.Members.Select(m => m.CharacterId).ToArray()
            : Array.Empty<long>();
        _writes.Writer.TryWrite(new PartySnapshot(party.Id, party.Name, party.LeaderId, party.ShareMode, party.Type,
            members, party.Type is 1 or 2 ? party.HeadParty : null));
    }

    private async Task WriteAsync()
    {
        await foreach (var snapshot in _writes.Reader.ReadAllAsync())
        {
            try
            {
                await _store.SaveAsync(snapshot);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Could not save party {id}", snapshot.Id);
            }
        }
    }

    public async Task FlushAsync()
    {
        _writes.Writer.TryComplete();
        await _writer;
    }

    public async Task LoadAsync()
    {
        if (_store is null)
        {
            return;
        }

        var (stored, maxId) = await _store.LoadAsync();
        lock (_gate)
        {
            _nextPartyId = Math.Max(_nextPartyId, maxId);
            foreach (var row in stored.OrderBy(r => r.Type == 0 || r.LeadPartyId == r.Id ? 0 : 1).ThenBy(r => r.Id))
            {
                // PartyManager::loadPartyList: no member, a leader who is not one of them, a HuntaHolic or arena party
                // is destroyed. Attack teams need a valid guild/dungeon/head, as Community/PartyLoader.cpp:281-359,
                // and so is a party whose members
                // already belong to an earlier one.
                var invalidLink = row.Type is 1 or 2 && (row.AttackGuild <= 0 || row.DungeonId <= 0 || row.MaxParties <= 0
                    || (row.LeadPartyId == row.Id
                        ? _parties.Values.Any(p => p.Type is 1 or 2 && p.AttackGuild == row.AttackGuild)
                        : !_parties.TryGetValue((int)row.LeadPartyId, out var head) || head.HeadParty != head.Id
                            || head.Type != row.Type || head.AttackGuild != row.AttackGuild || head.DungeonId != row.DungeonId
                            || _parties.Values.Count(p => p.HeadParty == head.Id) >= row.MaxParties));
                if (!PartyRules.Restorable(row) || invalidLink || row.Members.Any(m => _partyOf.ContainsKey(m.CharacterId)))
                {
                    _writes.Writer.TryWrite(new PartySnapshot(row.Id, row.Name, row.LeaderId, row.ShareMode, row.Type,
                        Array.Empty<long>()));
                    continue;
                }

                var party = new PartyState(row.Id, row.Name, NewPassword(), row.LeaderId) { ShareMode = row.ShareMode, Type = row.Type, AttackGuild = row.AttackGuild, DungeonId = row.DungeonId, HeadParty = row.LeadPartyId, MaxParties = row.MaxParties };
                foreach (var member in row.Members.Take(MaxMembers))
                {
                    party.Members.Add(new PartyMember(member.CharacterId, member.Name)
                        { Level = member.Level, Job = member.Job, Race = member.Race });
                    _partyOf[member.CharacterId] = party.Id;
                }

                _parties[party.Id] = party;
            }

            _logger.Information("Restored {count} parties", _parties.Count);
        }
    }

    private void SendToParty(PartyState party, string text, long except = 0)
    {
        foreach (var member in party.Members)
        {
            if (member.CharacterId != except && Online(member.CharacterId) is { } client)
            {
                Reply(client, text);
            }
        }
    }

    private GameClient Online(long characterId) =>
        _players.Registry.TryResolveOnline((uint)characterId, out var client)
        && client.ConnectionInfo.CharacterHandle == (uint)characterId
            ? client
            : null;

    private GameClient FindOnline(string name) => _players.Registry.Online.FirstOrDefault(client =>
        client.ConnectionInfo.CharacterHandle != 0
        && string.Equals(client.ConnectionInfo.CharacterName, name, StringComparison.OrdinalIgnoreCase));

    private bool TryGetParty(long characterId, out PartyState party)
    {
        party = null;
        return characterId != 0 && _partyOf.TryGetValue(characterId, out var id) && _parties.TryGetValue(id, out party);
    }

    private static void Remember(PartyMember member, ConnectionInfo info)
    {
        member.Level = info.CharacterLevel;
        member.Job = info.CharacterJob;
        member.Race = info.CharacterRace;
    }

    private static void Reply(GameClient client, string text) =>
        client.Connection.Send(GameChatPackets.BuildChat(PartyMessages.Sender, (byte)ChatType.PartySystem, text));

    /// <summary>The number <c>/pjoin</c> must repeat: what makes an invitation the only way in.</summary>
    private static int NewPassword() => RandomNumberGenerator.GetInt32(1, int.MaxValue);

    private sealed class PartyState
    {
        public int DungeonId { get; set; }
        public long HeadParty { get; set; }
        public int MaxParties { get; set; }
        public long AttackGuild { get; set; }
        public int Type { get; set; }
        public PartyState(int id, string name, int password, long leaderId)
        {
            Id = id;
            Name = name;
            Password = password;
            LeaderId = leaderId;
        }

        public int Id { get; }
        public string Name { get; }
        public int Password { get; }
        public long LeaderId { get; set; }
        public PartyShareMode ShareMode { get; set; }

        /// <summary><c>nLastItemAcquirerIdx</c>: the member the linear mode served last, -1 before the first item.</summary>
        public int LastLootIndex { get; set; } = -1;
        public bool Huntaholic => Type == HuntaholicPartyType;
        public List<PartyMember> Members { get; } = new();

        public PartyMember Find(long characterId) => Members.FirstOrDefault(m => m.CharacterId == characterId);
    }

    private sealed class PartyMember
    {
        public PartyMember(long characterId, string name)
        {
            CharacterId = characterId;
            Name = name;
        }

        public long CharacterId { get; }
        public string Name { get; set; }
        public int Level { get; set; }
        public int Job { get; set; }
        public int Race { get; set; }

        /// <summary>
        /// <c>m_bItemPriority</c>: a member still to be served by the random mode. Released when joining and when an
        /// item is received; given back to everybody near once nobody has it.
        /// </summary>
        public bool HasLootPriority { get; set; }
        public int LastHpPercent { get; set; } = -1;
        public int LastMpPercent { get; set; } = -1;
    }
}

public static class PartyRules
{
    /// <summary><c>PARTY_ITEM_SHARE_RANGE</c>: how far from the picker a member still takes part in the share.</summary>
    public const float ItemShareRange = 400f;

    /// <summary>
    /// 1 to 30 letters or digits. <c>GameRule::IsValidName</c>'s character set is not read; this is the
    /// safe subset, and it can never hold <c>|</c>, the field separator every <c>@PARTY</c> line relies on.
    /// </summary>
    public static bool IsValidName(string name) =>
        !string.IsNullOrEmpty(name) && name.Length <= PartyService.MaxNameLength && name.All(char.IsAsciiLetterOrDigit);

    /// <summary>
    /// <c>PartyManager::loadPartyList</c>'s destruction rule: members, a leader among them, and an ordinary party (the
    /// HuntaHolic and arena parties never survive a restart; attack teams need their guild links).
    /// </summary>
    public static bool Restorable(StoredParty party) =>
        party.Type is 0 or 1 or 2 && party.Members.Count > 0 && party.Members.Any(m => m.CharacterId == party.LeaderId);
}
