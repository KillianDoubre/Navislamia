namespace Navislamia.Game.Network.Packets.Enums;

public enum ChatType : byte
{
    Normal = 0x00,
    Yell = 0x01,

    /// <summary><c>CHAT_ADV</c> (2): an advertisement, heard by everybody, a few a day.</summary>
    Advertisement = 0x02,
    Whisper = 0x03,
    Global = 0x04,

    /// <summary>
    /// <c>CHAT_GM</c> (6): a global line from a game master, as the official server sends it for a permission of 100
    /// (<c>GameMessage.cpp:6607</c>). Only the server writes it: a client asking for it is answered to itself.
    /// </summary>
    Gm = 0x06,

    /// <summary><c>CHAT_GM_WHISPER</c> (7): a whisper from a game master (<c>GameMessage.cpp:6706</c>).</summary>
    GmWhisper = 0x07,
    Party = 0x0A,
    Guild = 0x0B,
    AttackTeam = 12,

    /// <summary><c>CHAT_FRIEND</c> (13): the friend window's printed lines, sender <c>@FRIEND</c>.</summary>
    Friend = 13,

    /// <summary><c>CHAT_FRIEND_SYSTEM</c> (140): the lines the friend window parses (<c>FLIST</c>, <c>DLIST</c>, <c>FSTATUS</c>).</summary>
    FriendSystem = 140,
    GuildSystem = 110,
    RaidSystem = 130,
    AllianceSystem = 150,

    /// <summary><c>CHAT_NOTICE</c>, the server-wide announcement line (<c>/notice</c>).</summary>
    Notice = 0x14,

    /// <summary>
    /// 100: the system line of party events (<c>@PARTY</c>), which the
    /// client parses instead of printing — the official server's <c>SendChatMessage(…, 100, "@PARTY", …)</c>.
    /// </summary>
    PartySystem = 0x64,

    /// <summary>
    /// <c>CHAT_EXP</c> (0x1E) in rzu and NGemity: the system line NGemity answers its commands on,
    /// sender <c>@SYSTEM</c> (<c>AllowedCommandInfo.cpp</c>, <c>onCheatPosition</c>).
    /// </summary>
    System = 0x1E,

    /// <summary><c>CHAT_ITEM</c> (32): the item line, sender <c>@SYSTEM</c> (the official server's item messages).</summary>
    Item = 0x20,
    Summon = 34,
}
