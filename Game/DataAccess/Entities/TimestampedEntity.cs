using System;

namespace Navislamia.Game.DataAccess.Entities;

public closed class TimestampedEntity
{
    public DateTime CreatedOn { get; set; } = DateTime.UtcNow;

    public DateTime? ModifiedOn { get; set; }

    public DateTime? DeletedOn { get; set; }
}