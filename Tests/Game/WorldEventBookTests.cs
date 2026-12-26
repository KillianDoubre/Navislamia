using FluentAssertions;
using Navislamia.Game.Services.WorldEvents;

namespace Tests.Game;

/// <summary>The events an operator runs: what is due when, and what a restart keeps.</summary>
[TestFixture]
public class WorldEventBookTests
{
    private DateTime _now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Draws what it is told to: the chance, then the first of what is due.</summary>
    private sealed class Draw(double chance) : Random
    {
        public override double NextDouble() => chance;
        public override long NextInt64(long maxValue) => 0;
        public override int Next(int minValue, int maxValue) => maxValue - 1;
    }

    private WorldEventBook Book(string? path = null) => new(path, () => _now);

    [Test]
    public void An_event_state_only_goes_up()
    {
        var book = Book();
        book.AddState(1001, 2).Should().NotBeNull();
        book.AddState(1001, 2).Should().BeNull();
        book.AddState(1001, 1).Should().BeNull();
        book.AddState(1001, 3).Should().NotBeNull();
        book.States.Should().Equal(new EventState(1001, 3));
        book.IsEventState(1001).Should().BeTrue();
        book.RemoveState(1001).Should().BeTrue();
        book.RemoveState(1001).Should().BeFalse();
        book.IsEventState(1001).Should().BeFalse();
    }

    [Test]
    public void The_items_of_a_drop_are_spread_over_its_period()
    {
        var book = Book();
        book.AddDrop(910000, 10, TimeSpan.FromHours(10));
        var sure = new Draw(0);
        book.TakeDrop(1, sure).Should().Be(0, "nothing is due yet");

        _now += TimeSpan.FromHours(3);
        for (var i = 0; i < 3; i++) book.TakeDrop(1, sure).Should().Be(910000);
        book.TakeDrop(1, sure).Should().Be(0, "three tenths of the period, three tenths of the items");
        book.Drops.Single().Left.Should().Be(7);

        _now += TimeSpan.FromHours(7);
        book.TakeDrop(1, sure).Should().Be(0, "the period is over, whatever is left");
        book.Flush();
        book.Drops.Should().BeEmpty();
    }

    [Test]
    public void A_drop_late_on_its_period_is_likely_and_the_loot_penalty_counts()
    {
        var book = Book();
        book.AddDrop(910000, 10, TimeSpan.FromHours(10));
        _now += TimeSpan.FromHours(4);
        book.TakeDrop(1, new Draw(0)).Should().Be(910000);
        // Three of the four that should have fallen are missing: three chances in four.
        book.TakeDrop(1, new Draw(0.76)).Should().Be(0);
        book.TakeDrop(0.5, new Draw(0.38)).Should().Be(0);
        book.TakeDrop(0, new Draw(0)).Should().Be(0, "a monster far below its killer gives nothing");
        book.TakeDrop(0.5, new Draw(0.37)).Should().Be(910000);
    }

    [Test]
    public void The_gifts_come_at_equal_intervals_and_the_rest_at_the_end()
    {
        var book = Book();
        book.AddSupply(910001, 3, TimeSpan.FromHours(4), 2, 5);
        var random = new Draw(0);
        book.TakeSupply(random).Should().BeNull();
        _now += TimeSpan.FromHours(1);
        book.TakeSupply(random).Should().Be((910001, 5));
        book.TakeSupply(random).Should().BeNull();
        _now += TimeSpan.FromHours(5);
        book.Flush();
        book.TakeSupply(random).Should().NotBeNull();
        book.TakeSupply(random).Should().NotBeNull();
        book.TakeSupply(random).Should().BeNull();
        book.Flush();
        book.Supplies.Should().BeEmpty();
    }

    [Test]
    public void A_dungeon_has_one_rate_until_its_end()
    {
        var book = Book();
        book.SetDungeonRate(130600, 2, TimeSpan.FromHours(1));
        book.SetDungeonRate(130600, 3, TimeSpan.FromHours(1));
        book.DungeonRate(130600).Should().Be(3);
        book.DungeonRate(130700).Should().Be(1);
        book.DungeonRate(0).Should().Be(1);
        _now += TimeSpan.FromHours(1);
        book.DungeonRate(130600).Should().Be(1);
        book.Flush();
        book.DungeonRates.Should().BeEmpty();
        book.SetDungeonRate(130600, 2, TimeSpan.FromHours(1));
        book.SetDungeonRate(130600, 1, TimeSpan.FromHours(1));
        book.DungeonRates.Should().BeEmpty("a rate of 1 ends the event");
    }

    [Test]
    public void A_restart_changes_nothing_and_a_broken_file_starts_empty()
    {
        var path = Path.Combine(Path.GetTempPath(), $"navislamia-events-{Guid.NewGuid():N}.json");
        try
        {
            var book = Book(path);
            book.AddState(1001, 2);
            var drop = book.AddDrop(910000, 10, TimeSpan.FromHours(10));
            book.AddSupply(910001, 3, TimeSpan.FromHours(4), 1, 1);
            book.SetDungeonRate(130600, 2.5, TimeSpan.FromHours(1));
            _now += TimeSpan.FromHours(2);
            book.TakeDrop(1, new Draw(0)).Should().Be(910000);
            book.Flush();

            var again = Book(path);
            again.States.Should().Equal(new EventState(1001, 2));
            again.Drops.Single().Left.Should().Be(9);
            again.Supplies.Should().HaveCount(1);
            again.DungeonRates.Should().BeEmpty("it ended meanwhile");
            again.AddDrop(910000, 1, TimeSpan.FromHours(1)).Id.Should().BeGreaterThan(drop.Id + 1, "the numbers go on");

            File.WriteAllText(path, "{ broken");
            Book(path).States.Should().BeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
