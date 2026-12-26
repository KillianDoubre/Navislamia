using System;

namespace Navislamia.Game.DataAccess.Entities.Telecaster;

/// <summary>
/// Until when an account holds the Hidden Village pass, one row per account. The official pass was kept by the billing
/// service (<c>smp_check_premium_user</c>): this table stands in for it, filled by the pass items.
/// </summary>
public class AccountPassEntity : Entity
{
    public long AccountId { get; set; }

    public DateTime ExpiresAt { get; set; }
}
