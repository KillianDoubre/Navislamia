using System;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace Navislamia.Game.DataAccess.Extensions;

public static class ModelBuilderExtensions
{
    /// <summary>
    /// Puts <paramref name="filterExpression"/> on every root entity implementing <typeparamref name="TEntityInterface"/>,
    /// as the named query filter <paramref name="filterKey"/> (EF Core 10): a query can then turn off this filter alone
    /// (<c>IgnoreQueryFilters([key])</c>) and keep any other.
    /// </summary>
    public static void SetQueryFilterOnAllEntities<TEntityInterface>(
        this ModelBuilder builder,
        string filterKey,
        Expression<Func<TEntityInterface, bool>> filterExpression)
    {
        foreach (var type in builder.Model.GetEntityTypes()
                     .Where(t => t.BaseType == null)
                     .Select(t => t.ClrType)
                     .Where(t => typeof(TEntityInterface).IsAssignableFrom(t))
                     .ToList())
        {
            var parameter = Expression.Parameter(type);
            var body = ReplacingExpressionVisitor.Replace(filterExpression.Parameters.Single(), parameter, filterExpression.Body);
            builder.Entity(type).HasQueryFilter(filterKey, Expression.Lambda(body, parameter));
        }
    }
}
