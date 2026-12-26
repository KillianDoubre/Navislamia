using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services.GmCommands;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.ReturnPoints;
using Serilog;

namespace Navislamia.Game.Services.AntiBot;

/// <summary>The Abyss (<c>LOCATION_ID_ABADON</c>, 110900), the map tile the flagged accounts are locked up in.</summary>
public static class BotJailRules
{
    public const float X = 186987f, Y = 160009f;

    /// <summary><c>StructState::NEMESIS_FOR_AUTO</c>.</summary>
    public const int NemesisState = 5997;

    /// <summary>The level and length of the state, as the official server writes them: an account caught earlier, and a forged request.</summary>
    public const int CaughtLevel = 11, ForgedLevel = 12;
    public const uint CaughtTicks = 86_400_000, ForgedTicks = 864_000_000;

    /// <summary>A flagged player in the Abyss walks a fifth of a map tile at a time.</summary>
    public const float LongestWalk = Movement.PlayerMoveRules.MapLength / 5;

    public static bool IsInAbyss(float x, float y) =>
        (int)(x / Movement.PlayerMoveRules.MapLength) == 11 && (int)(y / Movement.PlayerMoveRules.MapLength) == 9;

    /// <summary>
    /// <c>onMix</c>: a material count past 9 or a length that does not match it, which the client cannot send. The header is
    /// 7 bytes, the target 6, the count 2, each material 6.
    /// </summary>
    public static bool IsForgedMix(ReadOnlySpan<byte> packet) =>
        packet.Length < 15 || packet[13] + (packet[14] << 8) is var count && (count > 9 || packet.Length != 15 + 6 * count);
}

public interface IBotJailService
{
    /// <summary>A request the client cannot send: the account is flagged and the state put. False when the jail is off.</summary>
    bool Convict(GameClient client, string reason);

    /// <summary>The state of an account flagged earlier, at its entry.</summary>
    void OnWorldEntry(GameClient client);

    /// <summary><c>set_auto_user</c>: flags a character, or clears its whole account. False when it does not exist.</summary>
    Task<bool> SetAsync(string accountName, string characterName, bool flagged);
}

/// <summary>
/// The automatic jail (<c>GameRule::bUseAutoJail</c>). A player whose account is flagged as a bot's — by an "Auto Trap"
/// monster, a forged request or the staff — is sent to the Abyss at a moment that cannot be foreseen, comes back to it after
/// each death, and only gets out once the staff has cleared the account: its guardians then open their menu
/// (<c>NPC_hell_contact</c>). The staff itself is never locked up.
/// </summary>
public sealed class BotJailService : IBotJailService
{
    /// <summary>
    /// <c>StructPlayer::onProcess</c> draws one chance in 10,000 each time it runs; how often it runs is not established. Here
    /// one in 1,000 each second: a quarter of an hour on average.
    /// </summary>
    private const int Chance = 1000;

    private readonly ILogger _logger = Log.ForContext<BotJailService>();
    private readonly ICharacterService _characters;
    private readonly ISkillCastService _casts;
    private readonly IWarpService _warp;
    private readonly IPlayerVisibilityService _players;
    private readonly IOptionsMonitor<GameRuleOptions> _rules;
    private readonly Random _random;

    public BotJailService(ICharacterService characters, ISkillCastService casts, IWarpService warp,
        IPlayerVisibilityService players, IOptionsMonitor<GameRuleOptions> rules, Random random = null)
    {
        _characters = characters;
        _casts = casts;
        _warp = warp;
        _players = players;
        _rules = rules;
        _random = random ?? Random.Shared;
    }

    private bool IsJailed(ConnectionInfo info) => info.AutoUsed && info.CharacterHandle != 0
        && StaffRoles.Of(info.CharacterPermission) == StaffRole.Player;

    public bool Convict(GameClient client, string reason)
    {
        var info = client.ConnectionInfo;
        if (!_rules.CurrentValue.UseAutoJail || info.CharacterHandle == 0) return false;
        _logger.Warning("{Character} of account {Account} is flagged as a bot: {Reason}", info.CharacterName, info.AccountName, reason);
        info.AutoUsed = true;
        if (info.CharacterHp > 0) _casts.ApplyState(client, BotJailRules.NemesisState, BotJailRules.ForgedLevel, BotJailRules.ForgedTicks);
        _ = SaveAsync(info.AccountName, info.CharacterName, true);
        return true;
    }

    public void OnWorldEntry(GameClient client)
    {
        var info = client.ConnectionInfo;
        if (!_rules.CurrentValue.UseAutoJail || !IsJailed(info)) return;
        lock (info.BuffLock)
        {
            if (info.ActiveBuffs.Any(state => state.StateId == BotJailRules.NemesisState)) return;
        }

        _casts.ApplyState(client, BotJailRules.NemesisState, BotJailRules.CaughtLevel, BotJailRules.CaughtTicks);
    }

    public async Task<bool> SetAsync(string accountName, string characterName, bool flagged)
    {
        if (!await _characters.SetAutoUsedAsync(accountName, characterName, flagged)) return false;
        foreach (var client in _players.Registry.Online.Where(client => client.ConnectionInfo.AccountName == accountName))
        {
            client.ConnectionInfo.AutoUsed = flagged;
            if (!flagged) _casts.RemoveState(client, BotJailRules.NemesisState);
            else OnWorldEntry(client);
        }

        return true;
    }

    private async Task SaveAsync(string account, string character, bool flagged)
    {
        try
        {
            if (!await _characters.SetAutoUsedAsync(account, character, flagged))
                _logger.Error("The auto-user flag of {Character} was not saved: no such character", character);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "The auto-user flag of {Character} was not saved", character);
        }
    }

    public void Start() => PeriodicLoop.Start("bot-jail", TimeSpan.FromSeconds(1), Tick);

    public void Tick()
    {
        if (!_rules.CurrentValue.UseAutoJail) return;
        foreach (var client in _players.Registry.Clients)
        {
            var info = client.ConnectionInfo;
            if (!IsJailed(info) || info.CharacterHp <= 0 || BotJailRules.IsInAbyss(info.X, info.Y) || _random.Next(Chance) != 0) continue;
            try
            {
                LockUp(client);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "{Character} could not be sent to the Abyss", info.CharacterName);
            }
        }
    }

    /// <summary><c>kick_auto_to_another_world</c>: the return point first, so that no death leads out.</summary>
    public void LockUp(GameClient client)
    {
        var info = client.ConnectionInfo;
        var home = new ReturnPoint((int)BotJailRules.X + _random.Next(0, 11), (int)BotJailRules.Y + _random.Next(0, 11));
        (info.RespawnX, info.RespawnY, info.RespawnLayer) = (home.X, home.Y, 0);
        _ = SaveReturnPointAsync(info.CharacterName, home);
        _logger.Information("{Character} of the flagged account {Account} is sent to the Abyss", info.CharacterName, info.AccountName);
        _warp.Warp(client, BotJailRules.X + _random.Next(0, 101), BotJailRules.Y + _random.Next(0, 101), 0);
    }

    private async Task SaveReturnPointAsync(string character, ReturnPoint point)
    {
        try
        {
            await _characters.SaveReturnPointAsync(character, point);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "The return point of {Character} was not saved", character);
        }
    }
}
