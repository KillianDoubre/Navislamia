namespace Navislamia.Game.Services;

/// <summary>
/// The unit sell price of one item instance, <c>GameRule::GetItemSellPrice</c>: a quarter of what the item is worth, the
/// gold a blacksmith took to raise its level included.
/// <para>
/// The factors are the ones the official server corrected in June 2013. Until then it priced a level 0.4, 0.2, 0.13 and
/// 0.1 from rank 2 on while its blacksmiths charge 0.2, 0.115, 0.092 and 0.085: bought, raised to level 10 and sold back,
/// a rank 2 item paid more than it had cost.
/// </para>
/// </summary>
public static class MarketSellPrice
{
    public const int MinRank = 0;
    public const int MaxRank = 8;

    /// <summary>The blacksmith's price of a level, by <c>rank - 1</c> (rank 0 reads the first).</summary>
    private static readonly float[] RankFactors = { 1.35f, 0.2f, 0.115f, 0.092f, 0.085f, 0.1f, 0.1f, 0.1f };

    private const float SellRatio = 0.25f;

    /// <summary>An item whose ethereal durability is spent sells for a twentieth.</summary>
    private const int ExhaustedDivisor = 20;

    /// <summary>The band of item codes bought back at their full price, bounds included.</summary>
    public const int SamePriceForBuyingFirstCode = 602700;

    public const int SamePriceForBuyingLastCode = 602799;

    public static bool IsSamePriceForBuying(int itemCode) =>
        itemCode is >= SamePriceForBuyingFirstCode and <= SamePriceForBuyingLastCode;

    /// <summary>
    /// What the item is worth: its price, plus for a piece of equipment what each level above the first cost, a share of
    /// the price reached so far rounded down to tens, hundreds or thousands by rank.
    /// </summary>
    public static long Worth(long price, int rank, uint level, bool equipment)
    {
        var worth = price;
        if (!equipment)
        {
            return worth;
        }

        var factor = RankFactors[rank == 0 ? 0 : rank - 1];
        var (share, unit) = rank switch { <= 1 => (0.1f, 10), 2 => (0.01f, 100), _ => (0.001f, 1000) };
        for (uint step = 2; step <= level; step++)
        {
            worth += (long)(worth * factor * share) * unit;
        }

        return worth;
    }

    /// <summary>
    /// The unit price of an item, or <c>false</c> for a rank outside the scale: the official answers 0, which would take the
    /// item for nothing, so the caller refuses the sale instead.
    /// </summary>
    public static bool TryComputeUnitPrice(in ItemSellTemplate template, int itemCode, uint level, bool exhausted,
        out long unitPrice)
    {
        if (template.Rank is < MinRank or > MaxRank)
        {
            unitPrice = 0;
            return false;
        }

        var worth = Worth(template.Price, template.Rank, level, template.Equipment);
        unitPrice = (long)(worth * (IsSamePriceForBuying(itemCode) ? 1.0f : SellRatio) / (exhausted ? ExhaustedDivisor : 1));
        return true;
    }
}
