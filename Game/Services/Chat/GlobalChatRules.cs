using System;
using Navislamia.Game.Network.Packets.Enums;

namespace Navislamia.Game.Services.Chat;

/// <summary><c>TS_SC_CHAT_RESULT</c>: what the client says of a global line.</summary>
public enum ChatResult
{
    DecreaseHpMp = 0,
    CoolTime = 1,
    NeedMoreHpMp = 2,
    LevelRestrict = 3
}

/// <summary>What a player said lately on the channels everybody hears.</summary>
public sealed class GlobalChatHistory
{
    public uint? LastAt { get; set; }
    public string LastText { get; set; }
    public int Penalty { get; set; }
    public uint DecreaseAt { get; set; }
    public int AdvertisementCount { get; set; }
    public DateTime LastAdvertisement { get; set; }
}

/// <summary>The speaker as the rule sees it.</summary>
public readonly record struct ChatSpeaker(int Level, int Hp, int Mp, int MaxHp, int MaxMp);

/// <param name="Result">The 24 to send, or null when there is nothing to say.</param>
public readonly record struct GlobalChatVerdict(bool Allowed, ChatResult? Result = null, byte Percentage = 0,
    int HpCost = 0, int MpCost = 0);

/// <summary>
/// What keeps the shouts, the global channel and the advertisements readable (official
/// <c>StructPlayer::ProcGlobalChatProcess</c>, the same in the Epic 7 server at <c>0x1400cd9b0</c>): one line every
/// 3 s, then a penalty that grows with each line, twice as fast for a repeated one, and is paid in HP and MP.
/// </summary>
public static class GlobalChatRules
{
    public const uint IntervalTicks = 300;
    public const uint DecreaseTicks = 3000;
    public const int FreePenalty = 5;

    /// <summary>The hour, on the server's clock, the advertisements of the day are given back.</summary>
    public const int RenewalHour = 6;

    public static bool IsLimited(byte type) =>
        type is (byte)ChatType.Global or (byte)ChatType.Yell or (byte)ChatType.Advertisement;

    public static GlobalChatVerdict Judge(GlobalChatHistory history, byte type, string text, ChatSpeaker speaker,
        int minLevel, bool limitAdvertisements, uint now, DateTime clock)
    {
        if (history.LastAt is { } last && unchecked(now - last) < IntervalTicks)
        {
            return new(false, ChatResult.CoolTime);
        }

        if (speaker.Level < minLevel)
        {
            return new(false, ChatResult.LevelRestrict, (byte)Math.Clamp(minLevel, 0, byte.MaxValue));
        }

        if (type == (byte)ChatType.Advertisement)
        {
            if (history.AdvertisementCount > 0 && clock > RenewalAfter(history.LastAdvertisement))
            {
                history.AdvertisementCount = 0;
            }

            if (limitAdvertisements && history.AdvertisementCount > speaker.Level / 10)
            {
                return new(false, ChatResult.CoolTime);
            }

            history.AdvertisementCount++;
            history.LastAdvertisement = clock;
            history.LastAt = now;
            return new(true);
        }

        Forget(history, now);
        var verdict = new GlobalChatVerdict(true);
        if (history.Penalty >= FreePenalty)
        {
            var ratio = MathF.Pow(history.Penalty - 4, 2) / 3f * 0.01f;
            var (hp, mp) = ((int)(ratio * speaker.MaxHp), (int)(ratio * speaker.MaxMp));
            var percentage = (byte)Math.Min(ratio * 100f, byte.MaxValue);
            if (speaker.Hp <= hp || speaker.Mp <= mp)
            {
                return new(false, ChatResult.NeedMoreHpMp, percentage);
            }

            verdict = new(true, ChatResult.DecreaseHpMp, percentage, hp, mp);
        }

        history.Penalty += (type == (byte)ChatType.Global ? 2 : 1) * (history.LastText == text ? 2 : 1);
        history.LastText = text;
        history.DecreaseAt = unchecked(now + DecreaseTicks);
        history.LastAt = now;
        return verdict;
    }

    /// <summary>One point goes away 30 s after the last line, then one every 30 s.</summary>
    private static void Forget(GlobalChatHistory history, uint now)
    {
        while (history.Penalty > 0 && unchecked((int)(now - history.DecreaseAt)) > 0)
        {
            history.Penalty--;
            history.DecreaseAt = unchecked(history.DecreaseAt + DecreaseTicks);
        }
    }

    private static DateTime RenewalAfter(DateTime moment)
    {
        var renewal = moment.Date.AddHours(RenewalHour);
        return moment > renewal ? renewal.AddDays(1) : renewal;
    }
}
