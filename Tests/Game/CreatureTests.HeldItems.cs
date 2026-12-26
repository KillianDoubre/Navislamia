using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Creatures;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>The equipment a creature leaves behind when its card goes to someone else.</summary>
public partial class CreatureTests
{
    /// <summary>
    /// <c>DB_Login::readEquipItemList</c>: an item whose summon is not the character's (<c>GetSummon</c> fails) is
    /// skipped, so it comes back to the bag unworn; the items of the character's own summons stay on them.
    /// </summary>
    [Test]
    public async Task World_entry_unwears_the_items_of_a_summon_that_is_no_longer_the_characters()
    {
        var h = new Harness();
        var card = new ItemEntity { Id = 60, ItemResourceId = CardId, Amount = 1,
            Flag = CreatureRules.WithSummonFlag(ItemFlag.None) };
        A.CallTo(() => h.Characters.GetCreatureStateAsync("Ana", A<IReadOnlyCollection<int>>._))
            .Returns(new CreatureState(new[] { new CreatureCardRecord(card, new SummonEntity
                { Id = 9, SummonResourceId = SummonId, CardItemId = 60, Name = "RossParr", Lv = 1 }) },
                new long[] { 60, 0, 0, 0, 0, 0 }, null));
        A.CallTo(() => h.Characters.GetSummonEquipmentAsync("Ana")).Returns(new List<ItemEntity>
        {
            new() { Id = 70, ItemResourceId = 690001, WearInfo = 0, EquippedBySummonId = 9 },
            new() { Id = 71, ItemResourceId = 690001, WearInfo = (ItemWearType)1, EquippedBySummonId = 77 }
        });
        h.Info.CreatureCards.Clear();

        await h.Service.OnWorldEntryAsync(h.Client);

        A.CallTo(() => h.Characters.UnwearItemsAsync("Ana",
                A<IReadOnlyCollection<long>>.That.Matches(ids => ids.SequenceEqual(new long[] { 71 }))))
            .MustHaveHappenedOnceExactly();
        h.Info.CreatureCards[60].Equipment.Should().ContainSingle(worn => worn.ItemId == 70);
    }

    private static BagItem Held(long id, long amount, ItemFlag flag = ItemFlag.None, long code = CardId) =>
        BagItem.Of(new ItemEntity { Id = id, ItemResourceId = code, Amount = amount, Flag = flag });

    private static void CardReads(Harness h, int count) =>
        A.CallTo(() => h.Characters.GetCreatureStateAsync("Ana", A<IReadOnlyCollection<int>>._))
            .MustHaveHappened(count, Times.Exactly);

    [Test]
    public void The_cards_are_read_only_when_one_leaves_or_comes_with_its_summon()
    {
        var h = new Harness();
        h.Info.CreatureCardsLoaded = true;

        h.Feed.PublishBag(h.Client, new[] { Held(50, 3), Held(7, 1, code: 101221) });
        CardReads(h, 0);

        h.Feed.PublishBag(h.Client, new[] { Held(50, 2), Held(51, 1) });
        h.Info.CreatureCards.ToDictionary(c => c.Key, c => c.Value.Amount).Should()
            .Equal(new Dictionary<long, long> { [50] = 2, [51] = 1 }, "a blank card is there as soon as the bag is read");
        CardReads(h, 0);

        h.Feed.PublishBag(h.Client, new[] { Held(50, 2) });
        CardReads(h, 1);
        h.Feed.PublishBag(h.Client, new[] { Held(50, 2), Held(51, 1), Held(60, 1, CreatureRules.WithSummonFlag(ItemFlag.None)) });
        CardReads(h, 2);
    }

    /// <summary>A card that comes then goes while the cards are being read must not stay with the session.</summary>
    [Test]
    public async Task A_bag_read_during_a_read_of_the_cards_asks_for_another()
    {
        var h = new Harness();
        h.Info.CreatureCardsLoaded = true;
        CreatureState With(params long[] ids) => new(ids.Select(id => new CreatureCardRecord(
            new ItemEntity { Id = id, ItemResourceId = CardId, Amount = 3 }, null)).ToArray(), new long[6], null);
        var first = new TaskCompletionSource<CreatureState>();
        A.CallTo(() => h.Characters.GetCreatureStateAsync("Ana", A<IReadOnlyCollection<int>>._)).Returns(With(50));
        A.CallTo(() => h.Characters.GetCreatureStateAsync("Ana", A<IReadOnlyCollection<int>>._)).Returns(first.Task).Once();

        var reading = h.Service.RefreshCardsAsync(h.Client);
        h.Feed.PublishBag(h.Client, new[] { Held(50, 3) });
        first.SetResult(With(50, 60));
        await reading;
        await h.Service.RefreshCardsAsync(h.Client);

        h.Info.CreatureCards.Keys.Should().Equal(50);
        // The last request may be served by the read the bag asked for: a read answers every request made before it began.
        A.CallTo(() => h.Characters.GetCreatureStateAsync("Ana", A<IReadOnlyCollection<int>>._)).MustHaveHappenedTwiceOrMore();
    }

    /// <summary>The cool times are the creature's: a trade must neither forget them nor leave a copy behind.</summary>
    [TestCase(false)] [TestCase(true)]
    public void A_traded_card_keeps_the_cool_times_of_its_creature(bool theNewMasterReadsFirst)
    {
        var h = new Harness();
        var other = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(System.Array.Empty<byte>()));
        var info = StorageTestHarness.Session(other);
        (info.CharacterHandle, info.CharacterName, info.CharacterHp) = (8, "Bob", 100);
        h.Registry.Register(8, other);
        var held = new[] { new CreatureCardRecord(new ItemEntity { Id = 60, ItemResourceId = CardId, Amount = 1,
                Flag = CreatureRules.WithSummonFlag(ItemFlag.None) },
            new SummonEntity { Id = 9, SummonResourceId = SummonId, CardItemId = 60, Name = "RossParr", Lv = 1 }) };
        var skills = new[] { new SummonSkillRecord(9, 45901, 1) };
        h.Info.CreatureCards.Clear();
        h.Service.ApplyCardChanges(h.Client, held, skills);
        var ready = unchecked(ServerClock.Now + 360_000);
        h.Info.CreatureCards[60].SkillCooldowns[45901] = ready;
        h.Info.CreatureCards[60].SkillCooldownDurations[45901] = 400_000;

        void Leaves() => h.Service.ApplyCardChanges(h.Client, System.Array.Empty<CreatureCardRecord>(), System.Array.Empty<SummonSkillRecord>());
        void Comes() => h.Service.ApplyCardChanges(other, held, skills);
        if (theNewMasterReadsFirst) { Comes(); Leaves(); } else { Leaves(); Comes(); }

        info.CreatureCards[60].SkillCooldowns.Should().Contain(45901, ready);
        info.CreatureCards[60].SkillCooldownDurations.Should().Contain(45901, 400_000u);
        var told = ((StorageTestHarness.FrameConnection)other.Connection).Sent
            .Last(f => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(4)) == 403);
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(told.AsSpan(14 + 10)).Should().BeInRange(350_000, 360_000);
    }
}
