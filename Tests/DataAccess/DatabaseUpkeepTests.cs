using System.Linq;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Maintenance;
using Navislamia.Game.Services;
using NUnit.Framework;

namespace Tests.DataAccess;

public class DatabaseUpkeepTests
{
    private static TelecasterContext Context() => new(new DbContextOptionsBuilder<TelecasterContext>()
        .UseNpgsql("Host=localhost;Database=telecaster;Username=navislamia;Password=navislamia").Options);

    [Test]
    public void The_purge_covers_every_soft_deletable_table_but_the_quest_history()
    {
        using var db = Context();
        var tables = DeletedRowPurge.Plan(db.Model).Select(s => s.Table).ToList();

        tables.Should().Contain(new[] { "Parties", "Items", "Characters", "CharacterSkills", "AuctionListings" });
        tables.Should().NotContain("CharacterQuests").And.NotContain("CharacterQuestCompletions");
        DeletedRowPurge.Plan(db.Model).Should().OnlyContain(s => s.Sql.Contains("\"DeletedOn\" IS NOT NULL AND t.\"DeletedOn\" < {0}"));
    }

    [Test]
    public void A_deleted_row_stays_while_a_non_cascading_key_points_at_it()
    {
        using var db = Context();
        var plan = DeletedRowPurge.Plan(db.Model).ToDictionary(s => s.Table, s => s.Sql);

        // Guilds.LeaderId restricts: a deleted leader stays while its guild row exists.
        plan["Characters"].Should().Contain("FROM \"Guilds\" c WHERE c.\"LeaderId\" = t.\"Id\"");
        // Characters.PartyId does not cascade; a lead party's own LeadPartyId does not keep it.
        plan["Parties"].Should().Contain("FROM \"Characters\" c WHERE c.\"PartyId\" = t.\"Id\"")
            .And.Contain("FROM \"Parties\" c WHERE c.\"LeadPartyId\" = t.\"Id\" AND c.\"Id\" <> t.\"Id\"");
        // The cascades take what a row owns: an item's summon, a character's items.
        plan["Items"].Should().NotContain("\"Summons\"");
        plan["Characters"].Should().NotContain("\"Items\"");
    }

    [Test]
    public void The_highest_party_stays_since_the_next_party_id_is_read_from_the_rows()
    {
        using var db = Context();
        DeletedRowPurge.Plan(db.Model).Single(s => s.Table == "Parties").Sql
            .Should().Contain("t.\"Id\" < (SELECT max(h.\"Id\") FROM \"Parties\" h)");
    }

    [Test]
    public void The_periodic_save_follows_the_official_thirty_thousand_ticks()
    {
        PeriodicSaveService.IntervalTicks(300).Should().Be(30000u);
        PeriodicSaveService.IntervalTicks(0).Should().Be(0u);
        PeriodicSaveService.IsDue(1000, 31000, 30000).Should().BeFalse("m_nLastSaveTime + 30000 < t is strict");
        PeriodicSaveService.IsDue(1000, 31001, 30000).Should().BeTrue();
        PeriodicSaveService.IsDue(uint.MaxValue - 100, 29901, 30000).Should().BeTrue("the tick wraps");
    }

    [Test]
    public void The_models_match_their_last_migration()
    {
        // EF Core 9+ refuses to migrate at startup while the model differs from the last snapshot.
        using var telecaster = Context();
        using var arcadia = new ArcadiaContext(new DbContextOptionsBuilder<ArcadiaContext>()
            .UseNpgsql("Host=localhost;Database=arcadia;Username=navislamia;Password=navislamia").Options);

        telecaster.Database.HasPendingModelChanges().Should().BeFalse();
        arcadia.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Test]
    public void The_soft_delete_filter_is_named_so_it_can_be_turned_off_alone()
    {
        using var db = Context();
        var party = db.Model.FindEntityType(typeof(Navislamia.Game.DataAccess.Entities.Telecaster.PartyEntity))!;

        party.GetDeclaredQueryFilters().Should().ContainSingle(f => f.Key == SoftDeletionContext.SoftDeleteFilter);
    }
}
