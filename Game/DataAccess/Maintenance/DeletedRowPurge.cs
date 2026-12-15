using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Navislamia.Game.DataAccess.Entities;

namespace Navislamia.Game.DataAccess.Maintenance;

/// <summary>
/// Removes for good the rows a <see cref="Contexts.SoftDeletionContext"/> only marked deleted (<c>DeletedOn</c>) longer
/// than the retention ago: dissolved parties, destroyed items, reset skills, deleted characters and what they own.
/// Run at startup, before the network opens (docs/database-maintenance.md).
/// </summary>
/// <remarks>
/// The statements come from the EF model, so a new soft-deletable table is covered without touching this file. A row
/// goes only if the database can delete it without touching a live row: a foreign key that cascades takes what the row
/// owns (a deleted character's items), any other one (<c>Guilds.LeaderId</c>, <c>Characters.PartyId</c>) keeps the
/// row while something still points at it. Each statement stands alone: one that fails leaves the others done.
/// </remarks>
public static class DeletedRowPurge
{
    /// <summary>Tables whose deleted rows still mean something: the quest history (repeat delays, titles).</summary>
    public static readonly IReadOnlySet<string> KeptTables = new HashSet<string>(StringComparer.Ordinal)
    {
        "CharacterQuests", "CharacterQuestCompletions",
    };

    /// <summary>Tables whose next id is read from the rows (<c>PartyStore.LoadAsync</c>): the highest row stays.</summary>
    public static readonly IReadOnlySet<string> KeepHighestId = new HashSet<string>(StringComparer.Ordinal) { "Parties" };

    public sealed record Statement(string Table, string Sql);

    public sealed record Result(string Table, int Rows);

    /// <summary>One <c>DELETE</c> per soft-deletable table, the cutoff as parameter <c>{0}</c>.</summary>
    public static IReadOnlyList<Statement> Plan(IModel model)
    {
        var statements = new List<Statement>();
        foreach (var entity in model.GetEntityTypes().Where(e => !e.IsOwned()
                     && typeof(ISoftDeletableEntity).IsAssignableFrom(e.ClrType) && e.GetTableName() is not null)
                     .OrderBy(e => e.GetTableName(), StringComparer.Ordinal))
        {
            var table = entity.GetTableName();
            if (KeptTables.Contains(table)) continue;
            var store = StoreObjectIdentifier.Table(table, entity.GetSchema());
            var key = entity.FindPrimaryKey();
            if (key is null || key.Properties.Count != 1) continue;
            var id = Q(key.Properties[0].GetColumnName(store));
            var deletedOn = Q(entity.FindProperty(nameof(ISoftDeletableEntity.DeletedOn)).GetColumnName(store));

            string Purgeable(string alias) => $"{alias}.{deletedOn} IS NOT NULL AND {alias}.{deletedOn} < {{0}}"
                + (KeepHighestId.Contains(table) ? $" AND {alias}.{id} < (SELECT max(h.{id}) FROM {Q(table)} h)" : string.Empty);

            var conditions = new List<string> { Purgeable("t") };
            foreach (var foreignKey in entity.GetReferencingForeignKeys())
            {
                if (foreignKey.DeleteBehavior is DeleteBehavior.Cascade or DeleteBehavior.SetNull) continue;
                var dependent = foreignKey.DeclaringEntityType;
                var dependentTable = dependent.GetTableName();
                if (dependentTable is null || foreignKey.Properties.Count != 1) continue;
                var dependentStore = StoreObjectIdentifier.Table(dependentTable, dependent.GetSchema());
                var column = Q(foreignKey.Properties[0].GetColumnName(dependentStore));
                var principal = Q(foreignKey.PrincipalKey.Properties[0].GetColumnName(store));
                // A row pointing at itself (a lead party's LeadPartyId) or going in the same statement does not hold.
                var selfReference = dependentTable == table ? $" AND c.{id} <> t.{id} AND NOT ({Purgeable("c")})" : string.Empty;
                conditions.Add($"NOT EXISTS (SELECT 1 FROM {Q(dependentTable)} c WHERE c.{column} = t.{principal}{selfReference})");
            }

            statements.Add(new Statement(table, $"DELETE FROM {Q(table)} t WHERE {string.Join(" AND ", conditions)}"));
        }

        return statements;
    }

    /// <summary>
    /// Runs <see cref="Plan"/> until a pass removes nothing (a deleted guild frees its deleted leader on the next pass).
    /// </summary>
    public static async Task<IReadOnlyList<Result>> RunAsync(DbContext context, DateTime cutoffUtc,
        Action<string, Exception> onError = null, CancellationToken cancellationToken = default)
    {
        var cutoff = DateTime.SpecifyKind(cutoffUtc, DateTimeKind.Utc);
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        var plan = Plan(context.Model);
        for (var pass = 0; pass < 5; pass++)
        {
            var removed = 0;
            foreach (var statement in plan)
            {
                try
                {
                    var rows = await context.Database.ExecuteSqlRawAsync(statement.Sql, new object[] { cutoff }, cancellationToken);
                    if (rows == 0) continue;
                    totals[statement.Table] = totals.GetValueOrDefault(statement.Table) + rows;
                    removed += rows;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    onError?.Invoke(statement.Table, exception);
                }
            }

            if (removed == 0) break;
        }

        return totals.Select(t => new Result(t.Key, t.Value)).OrderBy(r => r.Table, StringComparer.Ordinal).ToList();
    }

    private static string Q(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
}
