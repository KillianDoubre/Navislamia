using System;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.GmCommands;

namespace Navislamia.Game.Services;

/// <summary>
/// <c>StructPlayer::ChangeName</c> then <c>DB_ChangeCharacterName</c>, for <c>/change_name</c> and for the rename items:
/// the official checks and <c>@NOTICE</c> lines, the saved name, then every register that carries it.
/// </summary>
public sealed class CharacterRenamer
{
    private readonly ICharacterService _characters;
    private readonly Auction.IAuctionService _auctions;
    private readonly Party.IPartyService _parties;
    private readonly Guilds.IGuildService _guilds;
    private readonly Friends.IFriendService _friends;

    public CharacterRenamer(ICharacterService characters, Auction.IAuctionService auctions = null,
        Party.IPartyService parties = null, Guilds.IGuildService guilds = null, Friends.IFriendService friends = null)
    {
        _characters = characters;
        _auctions = auctions;
        _parties = parties;
        _guilds = guilds;
        _friends = friends;
    }

    /// <summary>The refusals known before the database write, told to the player; false when the name cannot be taken.</summary>
    public async Task<bool> CheckAsync(GameClient client, string newName)
    {
        var current = client.ConnectionInfo.CharacterName;
        var refusal = NameChangeRules.Check(current, newName, _characters.NameReformat(newName));
        if (refusal is null && !string.Equals(current, newName, StringComparison.OrdinalIgnoreCase)
            && await _characters.CharacterExistsAsync(newName))
        {
            refusal = NameChangeRules.Taken;
        }

        if (refusal is null) return true;
        Notice(client, refusal);
        return false;
    }

    /// <summary>
    /// Renames the character, one rename at a time. <paramref name="byItem"/> leaves the free change of
    /// <c>/change_name</c> alone; <paramref name="keepListed"/> keeps it on the friend and block lists of the others.
    /// </summary>
    public Task<bool> RenameAsync(GameClient client, string newName, bool byItem = false, bool keepListed = false)
    {
        var info = client.ConnectionInfo;
        lock (info.NameChangeLock)
        {
            var renaming = RenameAsync(client, newName, byItem, keepListed, info.NameChangeCompletion);
            info.NameChangeCompletion = renaming;
            return renaming;
        }
    }

    private async Task<bool> RenameAsync(GameClient client, string newName, bool byItem, bool keepListed, Task previous)
    {
        await previous;
        var info = client.ConnectionInfo;
        var old = info.CharacterName;
        var handle = info.CharacterHandle;
        var refusal = NameChangeRules.Check(old, newName, _characters.NameReformat(newName));
        if (refusal is not null)
        {
            Notice(client, refusal);
            return false;
        }

        Task<ResultCode> Save() => byItem ? _characters.RenameCharacterByItemAsync(old, newName) : _characters.RenameCharacterAsync(old, newName);
        var renamed = _auctions is null ? await Save() : await _auctions.RenameCharacterAsync(handle, newName, Save);
        if (info.CharacterHandle != handle || info.CharacterName != old) return renamed == ResultCode.Success;
        if (renamed != ResultCode.Success)
        {
            Notice(client, NameChangeRules.Refusal(renamed));
            return false;
        }

        info.CharacterName = newName;
        info.CharacterList.Remove(old);
        info.CharacterList.Add(newName);
        client.SendToSelfAndObservers(GamePetPackets.BuildChangeName(handle, newName));
        _parties?.OnNameChanged(client);
        // Official Db/DB_CreateCharacter.cpp:345-358: every community registry follows the committed rename.
        if (_guilds is not null) await _guilds.OnNameChangedAsync(client, old);
        if (keepListed) _friends?.OnRenamedKeepingLists(client);
        else if (_friends is not null) await _friends.OnRenamedAsync(client);
        Notice(client, NameChangeRules.Success);
        return true;
    }

    private static void Notice(GameClient client, string text) =>
        client.Connection.Send(GameChatPackets.BuildChat("@NOTICE", (byte)ChatType.Notice, text));
}
