using System;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services.Chat;

/// <summary>Whether a line may go out on a channel everybody hears, and what it costs.</summary>
public interface IChatLimitService
{
    bool Allows(GameClient client, byte type, string message);
}

public sealed class ChatLimitService : IChatLimitService
{
    private readonly IStatService _stats;
    private readonly IOptionsMonitor<GameRuleOptions> _rules;

    public ChatLimitService(IStatService stats, IOptionsMonitor<GameRuleOptions> rules)
    {
        _stats = stats;
        _rules = rules;
    }

    public bool Allows(GameClient client, byte type, string message)
    {
        var info = client.ConnectionInfo;
        // GetPermission() > 0: the staff speaks as it wants.
        if (!GlobalChatRules.IsLimited(type) || info.CharacterPermission > 0)
        {
            return true;
        }

        var total = _stats.Compute(info).Total;
        var rules = _rules.CurrentValue;
        var verdict = GlobalChatRules.Judge(info.GlobalChat, type, message, new ChatSpeaker(info.CharacterLevel,
                info.CharacterHp, info.CharacterMp, (int)(total?.MaxHp ?? info.CharacterMaxHp), (int)(total?.MaxMp ?? 0f)),
            rules.MinGlobalChatLevel, rules.LimitAdvertisements, ServerClock.Now, DateTime.Now);

        if (verdict.Result is { } result)
        {
            client.Connection.Send(GameChatPackets.BuildChatResult(type, verdict.Percentage, (int)result));
        }

        if (verdict.HpCost > 0)
        {
            info.Vitals.Change((hp, mp) => (hp <= 0 ? hp : Math.Max(1, hp - verdict.HpCost), mp));
            client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", info.CharacterHp));
        }

        if (verdict.MpCost > 0)
        {
            info.Vitals.TakeMp(verdict.MpCost);
            client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", info.CharacterMp));
        }

        return verdict.Allowed;
    }
}
