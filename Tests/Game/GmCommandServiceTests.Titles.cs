using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services.GmCommands;
using Navislamia.Game.Services.Progression;

namespace Tests.Game;

/// <summary>The title commands: what a player reads, and the staff grant and revoke.</summary>
public partial class GmCommandServiceTests
{
    private static TitleCatalog TitleCatalogForCommands() => new(new ProgressionResources
    {
        Titles = new[]
        {
            new TitleResource(1, 500000001, new short[] { 96 }, new decimal[] { 1 }, new decimal[] { 2 }, false, "", "",
                Rate: 1, Name: "Slayer of Vulcanus"),
            new TitleResource(2, 500000002, new short[] { 96 }, new decimal[] { 512 }, new decimal[] { 40 }, false, "", ""),
            new TitleResource(3, 500000003, Array.Empty<short>(), Array.Empty<decimal>(), Array.Empty<decimal>(), false, "", "",
                Name: "Veteran")
        },
        ConditionTypes = new[]
        {
            new TitleConditionType(10, 1001, new[] { 2101, 0, 0 }, false),
            new TitleConditionType(11, 1001, new[] { 2102, 0, 0 }, false)
        },
        Conditions = new[] { new TitleCondition(2, 0, 10, 3, true), new TitleCondition(3, 0, 11, 1, false) }
    });

    private (GmCommandService Service, ITitleService Titles) TitleCommands(TitleSheet sheet)
    {
        var titles = A.Fake<ITitleService>();
        A.CallTo(() => titles.Catalog).Returns(TitleCatalogForCommands());
        A.CallTo(() => titles.GetSheetAsync(A<GameClient>._)).Returns(sheet);
        var service = new GmCommandService(_warp, _combat, _leveling, _stats, _characters, _items, _monsters,
            new Navislamia.Game.Services.SkillCatalog(new Navislamia.Configuration.Options.SkillCatalogOptions()), _skillCast,
            _states, _rates, titles: titles);
        return (service, titles);
    }

    private static TitleSheet Sheet(int[] owned, int[] opened, long kills = 0) =>
        new(owned, opened, new Dictionary<int, long> { [10] = kills });

    [Test]
    public async Task Titles_lists_the_owned_titles_by_name_with_their_effects_and_what_is_worn()
    {
        var (service, _) = TitleCommands(Sheet(new[] { 1, 2 }, new[] { 1, 2 }));
        var (client, connection) = NewClient(permission: 0);
        StorageTestHarness.Session(client).MainTitleId = 1;
        StorageTestHarness.Session(client).SubTitleIds = new[] { 0, 2, 0, 0, 0 };

        await service.HandleAsync(client, "/titles", Array.Empty<GameClient>());

        Replies(connection).Select(r => r.Text).Should().Equal(
            "Titles (2):",
            "Slayer of Vulcanus (1): Strength +2 [main]",
            "Title 2: P.Def +40 [secondary 2]",
            "/title <id> wears one, /subtitle <slot> <id> adds a secondary one, /titles <id> details one.");
    }

    [Test]
    public async Task Titles_without_any_points_to_the_progress()
    {
        var (service, _) = TitleCommands(Sheet(Array.Empty<int>(), Array.Empty<int>()));
        var (client, connection) = NewClient(permission: 0);
        await service.HandleAsync(client, "/titles", Array.Empty<GameClient>());
        Replies(connection).Single().Text.Should().Be("You own no title yet. /titles progress shows the titles under way.");
    }

    [Test]
    public async Task Titles_progress_lists_the_opened_titles_and_their_counters()
    {
        var (service, _) = TitleCommands(Sheet(new[] { 1 }, new[] { 1, 2 }, kills: 1));
        var (client, connection) = NewClient(permission: 0);
        await service.HandleAsync(client, "/titles progress", Array.Empty<GameClient>());
        Replies(connection).Select(r => r.Text).Should().Equal("Under way (1):", "Title 2: kill monster 2101 1/3");

        (service, _) = TitleCommands(Sheet(new[] { 1 }, new[] { 1 }));
        (client, connection) = NewClient(permission: 0);
        await service.HandleAsync(client, "/titles progress", Array.Empty<GameClient>());
        Replies(connection).Single().Text.Should().Be("No title under way.");
    }

    [Test]
    public async Task Titles_with_an_id_details_one()
    {
        var (service, _) = TitleCommands(Sheet(new[] { 1 }, new[] { 1, 2 }, kills: 1));
        var (client, connection) = NewClient(permission: 0);
        StorageTestHarness.Session(client).MainTitleId = 1;
        var everyone = Array.Empty<GameClient>();

        await service.HandleAsync(client, "/titles 1", everyone);
        await service.HandleAsync(client, "/titles 2", everyone);
        await service.HandleAsync(client, "/titles 3", everyone);
        await service.HandleAsync(client, "/titles 999", everyone);

        Replies(connection).Select(r => r.Text).Should().Equal(
            "Slayer of Vulcanus (1), rate 1: Strength +2.", "Owned, worn as main title.",
            "Title 2, rate 0: P.Def +40.", "Under way: kill monster 2101 1/3.",
            "Veteran (3), rate 0: no effect.", "Not opened yet: kill monster 2102 0/1.",
            "Unknown title 999.");
    }

    [Test]
    public async Task An_admin_grants_and_revokes_a_title()
    {
        var (service, titles) = TitleCommands(TitleSheet.Empty);
        var (admin, connection) = NewClient(StaffRoles.Admin);
        var helper = Peer("Helper", 0);
        A.CallTo(() => titles.GrantAsync(helper, 1)).Returns(TitleChoice.Done);
        A.CallTo(() => titles.RevokeAsync(helper, 1)).Returns(TitleChoice.Done);
        A.CallTo(() => titles.RevokeAsync(helper, 2)).Returns(TitleChoice.NotOwned);

        await service.HandleAsync(admin, "/granttitle helper 1", new[] { helper });
        await service.HandleAsync(admin, "/revoketitle Helper 1", new[] { helper });
        await service.HandleAsync(admin, "/revoketitle Helper 2", new[] { helper });
        await service.HandleAsync(admin, "/granttitle Nobody 1", new[] { helper });
        await service.HandleAsync(admin, "/granttitle Helper x", new[] { helper });

        Replies(connection).Select(r => r.Text).Should().Equal(
            "Helper now owns Slayer of Vulcanus (1).",
            "Helper no longer owns Slayer of Vulcanus (1). It comes back if its conditions are still met.",
            "Helper does not own Title 2.",
            "Player not found.",
            "Usage: /granttitle <name> <id>");
    }

    [Test]
    public async Task Granting_is_an_admin_command_that_never_reaches_an_equal()
    {
        var (service, titles) = TitleCommands(TitleSheet.Empty);
        var (gm, gmConnection) = NewClient(StaffRoles.GameMaster);
        await service.HandleAsync(gm, "/granttitle Tester 1", Array.Empty<GameClient>());
        Replies(gmConnection).Single().Text.Should().Be("Unknown command: /granttitle. Type /help.");

        var (admin, connection) = NewClient(StaffRoles.Admin);
        await service.HandleAsync(admin, "/revoketitle Other 1", new[] { Peer("Other", StaffRoles.Admin) });
        Replies(connection).Single().Text.Should().Be("Player not found.");
        A.CallTo(() => titles.GrantAsync(A<GameClient>._, A<int>._)).MustNotHaveHappened();
        A.CallTo(() => titles.RevokeAsync(A<GameClient>._, A<int>._)).MustNotHaveHappened();
    }
}
