using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Navislamia.Game.DataAccess.Entities;
using Navislamia.Game.DataAccess.Extensions;

namespace Navislamia.Game.DataAccess.Contexts;

public closed class SoftDeletionContext : DbContext
{
    /// <summary>The named query filter hiding the rows marked deleted: <c>IgnoreQueryFilters(new[] { SoftDeleteFilter })</c>.</summary>
    public const string SoftDeleteFilter = "SoftDelete";

    protected SoftDeletionContext()
    {
    }

    protected SoftDeletionContext(DbContextOptions dbContextOptions) : base(dbContextOptions)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        ConfigureSoftDeletionQueryFilter(modelBuilder);
    }

    public override int SaveChanges()
    {
        SetSoftDeleteStatus();
        return base.SaveChanges();
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default)
    {
        SetSoftDeleteStatus();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private static void ConfigureSoftDeletionQueryFilter(ModelBuilder modelBuilder)
    {
        modelBuilder.SetQueryFilterOnAllEntities<ISoftDeletableEntity>(SoftDeleteFilter, e => e.DeletedOn == null);
    }

    /// <summary>Each tracked entity as it is about to be saved, before a deletion becomes an update.</summary>
    protected virtual void Saving(EntityEntry entry)
    {
    }

    private void SetSoftDeleteStatus()
    {
        // Entries() detects the changes itself: asking for it first compared every tracked entity twice.
        foreach (var entry in ChangeTracker.Entries())
        {
            Saving(entry);
            if (entry.Entity is ISoftDeletableEntity entity)
            {
                switch (entry.State)
                {
                    case EntityState.Added:
                        entity.DeletedOn = null;
                        break;

                    case EntityState.Modified:
                        entity.ModifiedOn = DateTime.UtcNow;
                        break;

                    case EntityState.Deleted:
                        entry.State = EntityState.Modified;
                        entity.DeletedOn = DateTime.UtcNow;
                        break;
                    
                    case EntityState.Detached:
                        break;
                    
                    case EntityState.Unchanged:
                        break;
                    
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }
        }
    }
}