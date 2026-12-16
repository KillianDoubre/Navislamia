using System.Collections.Generic;

namespace Navislamia.Configuration.Options;

/// <summary>
/// The server's game rules (section <c>GameRules</c>), the official server's <c>GameRule</c> globals.
/// </summary>
public class GameRuleOptions
{
    // Official Game/Rule/GameRule.cpp:106-109; declarations GameRule.h:248-251.
    public bool UseSecurityNo { get; set; }
    public bool UseSecurityNoForStorage { get; set; }
    public bool UseSecurityNoForDeletingCharacter { get; set; }
    public bool CheckStorageSecurityAlways { get; set; } = true;

    /// <summary>
    /// <c>GameRule::nMaxLevel</c>: the highest character level. The official 2015 server sets 180
    /// (<c>GameRule.cpp:132</c>); the 7.3 value is not established, and 180 is the decision of 2026-12-15. The level
    /// table holds 300 rows: experience past this level is kept, the level does not rise.
    /// </summary>
    public int MaxLevel { get; set; } = 180;

    /// <summary>
    /// The periodic save of a character in the world, in seconds: <c>StructPlayer::onProcess</c> calls <c>Save()</c>
    /// once <c>m_nLastSaveTime + 30000</c> ticks have passed (official <c>StructPlayer.cpp:3984</c>), 300 s. 0 disables it.
    /// </summary>
    public int AutoSaveSeconds { get; set; } = 300;

    /// <summary>
    /// <c>GameRule::bIsPKServer</c>: a death costs twice the experience and may drop an item. Off
    /// by default, like a regular server.
    /// </summary>
    public bool PkServer { get; set; }

    /// <summary>
    /// Whether every place is a PK field (<c>StructPlayer::IsInPKField</c>), where a player in PK mode may attack
    /// another player. Debug override: normally the .nfl polygons and WorldLocation types decide.
    /// </summary>
    public bool PkFieldsEverywhere { get; set; }

    /// <summary>GameRule::fPVPDamageRateForPlayer (Epic 7 default: 0.05).</summary>
    public decimal PvpDamageRate { get; set; } = 0.05m;

    public int PkPenaltyLevel { get; set; } = 10;
    /// <summary>Retail fStaminaBonusRate: an additive share of monster EXP and JP.</summary>
    public decimal StaminaBonusRate { get; set; } = 1m;

    /// <summary>
    /// GameRule::bApplyStaminaBonusInPremiumPCBang (false): whether a premium PC bang keeps the stamina step of a kill.
    /// Off, a premium player gets no stamina bonus and spends no stamina.
    /// </summary>
    public bool ApplyStaminaBonusInPremiumPcBang { get; set; }

    /// <summary>GameRule::fSuperSaveBonusRate (2.0): the EXP/JP share of a growth potion (states 4102, 4110-4113).</summary>
    public decimal SuperSaveBonusRate { get; set; } = 2m;

    /// <summary>
    /// GameRule::fSummonStatminaSaveBonusRate (0.5): the share of the master's plain gain a creature cracker (states
    /// 9923, 9924) adds to the active creatures.
    /// </summary>
    public decimal SummonStaminaSaveBonusRate { get; set; } = 0.5m;
    /// <summary>Additional monster EXP/JP in imported dungeon cells; configured per server.</summary>
    public decimal DungeonRewardBonusRate { get; set; }

    /// <summary>
    /// The PC bang mode given to every player whose login carries none (0 none, 1 ally, 2 premium): the auth server
    /// of this repository sends no mode, so this is how a server grants the bonus. The higher of the two applies.
    /// </summary>
    public byte DefaultPcBangMode { get; set; }

    /// <summary>GameRule::fAllyPCBangBonusRate: the EXP/JP an ally PC bang adds (0.1).</summary>
    public decimal AllyPcBangBonusRate { get; set; } = 0.1m;

    /// <summary>GameRule::fPremiumPCBangBonusRate: the EXP/JP a premium PC bang adds (1.2).</summary>
    public decimal PremiumPcBangBonusRate { get; set; } = 1.2m;

    /// <summary>GameRule::fAllyPCBangChaosBonusRate / fPremiumPCBangChaosBonusRate: the chaos both add (0.1).</summary>
    public decimal AllyPcBangChaosBonusRate { get; set; } = 0.1m;
    public decimal PremiumPcBangChaosBonusRate { get; set; } = 0.1m;

    /// <summary>
    /// <c>g_nCurrentLocalFlag</c> (<c>game.local_flag</c>): the server's country bit, 1 = Korea, the official default
    /// and the value the crafting, dungeon and HuntaHolic catalogues already use. An NPC whose <c>local_flag</c> has
    /// this bit is not shown.
    /// </summary>
    public int LocalFlag { get; set; } = 1;

    /// <summary>
    /// <c>game.ServiceServer</c>: a live server hides the NPCs flagged "not on a service server" (bit 30: cash shop
    /// merchants, test helpers) and shows those flagged "not on a test server" (bit 29).
    /// </summary>
    public bool ServiceServer { get; set; } = true;

    /// <summary>
    /// The seasonal events this server runs, each with its yearly window. The official Lua knows no date: an event's
    /// NPCs and menu entries were added to the scripts for the event and taken out after it. Here they stay hidden
    /// until an entry opens their event (<c>NpcEvents</c>); none by default.
    /// </summary>
    public List<GameEventWindow> Events { get; set; } = new();
}

/// <summary>
/// One seasonal event and its yearly window: <c>From</c> and <c>To</c> are <c>MM-dd</c>, both included, in the server's
/// local date; a window whose end comes before its start spans the new year (<c>12-20</c> to <c>01-05</c>).
/// </summary>
public class GameEventWindow
{
    /// <summary>The event: Halloween, Christmas, Valentine, Easter, NewYear, or a script function's own name.</summary>
    public string Name { get; set; }

    public string From { get; set; }

    public string To { get; set; }
}
