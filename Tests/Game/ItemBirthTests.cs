#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>
/// What an item starts with (<c>StructItem::AllocItem</c>), what a copy keeps, and the skill cards that are bound, split
/// from their pile and freed.
/// </summary>
[TestFixture]
public class ItemBirthTests
{
    private const int Blade = 2010807, Plain = 112101, Creature = 540071, Card = 503201, StrongCard = 5032012, OtherCard = 502001;
    private const int Heal = 3201, Strike = 2001;
    private const uint Ana = 1;

    private sealed class Catalog : IItemMatchCatalog, IItemGroupCatalog
    {
        public bool TryGetFields(long code, out ItemMatchFields fields)
        {
            fields = code switch
            {
                Blade => new ItemMatchFields(Blade, ItemGroup.Weapon, ItemType.OnehandSword, 1, ItemWearType.Weapon)
                    { Birth = new ItemBirthFields(10, 10, 0, Single: true), Mix = ItemMixFields.Empty with { MaxEtherealDurability = 5_000, Endurance = 80 } },
                Plain => new ItemMatchFields(Plain, ItemGroup.Weapon, ItemType.OnehandSword, 1, ItemWearType.Weapon)
                    { Birth = new ItemBirthFields(1, 0, 0) },
                Creature => new ItemMatchFields(Creature, ItemGroup.Summoncard, default, 1, ItemWearType.None)
                    { Birth = new ItemBirthFields(1, 0, int.MinValue) },
                Card => new ItemMatchFields(Card, ItemGroup.Skillcard, default, 1, ItemWearType.None, Heal) { Birth = new ItemBirthFields(1, 0, 0) },
                StrongCard => new ItemMatchFields(StrongCard, ItemGroup.Skillcard, default, 1, ItemWearType.None, Heal) { Birth = new ItemBirthFields(1, 2, 0) },
                OtherCard => new ItemMatchFields(OtherCard, ItemGroup.Skillcard, default, 1, ItemWearType.None, Strike) { Birth = new ItemBirthFields(1, 0, 0) },
                _ => default
            };
            return fields.Id != 0;
        }

        public bool TryGetGroup(long code, out ItemGroup group)
        {
            var known = TryGetFields(code, out var fields);
            group = fields.Group;
            return known;
        }
    }

    private readonly Catalog _catalog = new();
    private DbContextOptions<TelecasterContext> _options;
    private CharacterService _service;

    [SetUp]
    public async Task SetUp()
    {
        _options = new DbContextOptionsBuilder<TelecasterContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
        _service = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(_options),
            new CharacterGate(), A.Fake<ILogger<CharacterService>>(), itemTemplates: _catalog,
            itemUse: ItemPileTests.Joinable(Card, StrongCard, OtherCard));
        await using var db = new TelecasterContext(_options);
        db.Characters.Add(new CharacterEntity { Id = Ana, CharacterName = "Ana", AccountId = 7, AccountName = "ana", Race = 4 });
        db.CharacterSkills.Add(new CharacterSkillEntity { CharacterId = Ana, SkillId = Heal, Level = 1 });
        await db.SaveChangesAsync();
    }

    private async Task<ItemEntity[]> BagAsync()
    {
        await using var db = new TelecasterContext(_options);
        return await db.Items.AsNoTracking().OrderBy(i => i.Idx).ToArrayAsync();
    }

    [Test]
    public async Task An_item_starts_at_the_level_and_the_enhancement_of_its_resource()
    {
        var blade = await _service.AddItemAsync("Ana", Blade, 1);
        (blade.Level, blade.Enhance, blade.EtherealDurability, blade.Endurance).Should().Be((10u, 10u, 5_000, 80));

        var plain = await _service.AddItemAsync("Ana", Plain, 1);
        (plain.Level, plain.Enhance).Should().Be((1u, 0u));

        (await _service.AddItemAsync("Ana", Blade, 1, null, 3)).Enhance.Should().Be(3u, "an explicit enhancement wins");
    }

    [Test]
    public async Task A_creature_card_sold_with_its_creature_is_born_bound()
    {
        var card = await _service.AddItemAsync("Ana", Creature, 1);
        Navislamia.Game.Services.Creatures.CreatureRules.IsBound(card.Flag).Should().BeTrue();
    }

    [Test]
    public async Task A_skill_card_starts_at_one()
    {
        (await _service.AddItemAsync("Ana", Card, 1)).Enhance.Should().Be(1u);
        (await _service.AddItemAsync("Ana", StrongCard, 1)).Enhance.Should().Be(2u);
    }

    [Test]
    public async Task An_unknown_resource_starts_at_the_first_level()
    {
        var item = await _service.AddItemAsync("Ana", 99, 1);
        (item.Level, item.Enhance).Should().Be((1u, 0u));
    }

    [Test]
    public async Task A_copy_keeps_everything_that_makes_the_item()
    {
        var source = new ItemEntity
        {
            Id = 50, ItemResourceId = Blade, Amount = 1, Level = 7, Enhance = 12, EtherealDurability = 3, Endurance = 4,
            AppearanceCode = 77, SocketItemIds = new long[] { 1, 2, 3, 4 }, ElementalEffectType = (ElementalType)2, CharacterId = 9, Idx = 44
        };

        var back = await _service.AddCopyAsync("Ana", source, 1);

        (back.Level, back.Enhance, back.EtherealDurability, back.Endurance, back.AppearanceCode)
            .Should().Be((7u, 12u, 3, 4, 77), "a worn piece dropped and taken back is not repaired");
        back.SocketItemIds.Should().Equal(1, 2, 3, 4);
        (back.CharacterId, back.Idx).Should().Be(((long?)Ana, InventoryArrange.FirstIndex));
    }

    [Test]
    public async Task Binding_a_pile_binds_one_card_and_freeing_it_gathers_them_again()
    {
        var pile = await _service.AddItemAsync("Ana", Card, 3);

        var bound = await _service.BindSkillCardAsync("Ana", (uint)pile.Id, Ana, _catalog);

        bound.Outcome.Should().Be(SkillCardBindOutcome.Success);
        (bound.Item.Amount, bound.Rest.Amount).Should().Be((1L, 2L));
        SkillCardBindRules.IsBound(bound.Rest).Should().BeFalse();
        (await BagAsync()).Sum(i => i.Amount).Should().Be(3);

        var freed = await _service.UnbindSkillCardAsync("Ana", (uint)pile.Id, Ana, _catalog);

        (freed.Succeeded, freed.JoinedId, freed.Amount).Should().Be((true, bound.Rest.Id, 3L));
        (await BagAsync()).Should().ContainSingle().Which.Amount.Should().Be(3);
    }

    [Test]
    public async Task A_skill_takes_one_card_and_only_when_it_is_learned()
    {
        var first = await _service.AddItemAsync("Ana", Card, 1);
        var second = await _service.AddItemAsync("Ana", StrongCard, 1);
        var other = await _service.AddItemAsync("Ana", OtherCard, 1);

        (await _service.BindSkillCardAsync("Ana", (uint)other.Id, Ana, _catalog)).Outcome
            .Should().Be(SkillCardBindOutcome.AccessDenied, "the skill is not learned");
        (await _service.BindSkillCardAsync("Ana", (uint)first.Id, Ana, _catalog)).Outcome.Should().Be(SkillCardBindOutcome.Success);
        (await _service.BindSkillCardAsync("Ana", (uint)second.Id, Ana, _catalog)).Outcome
            .Should().Be(SkillCardBindOutcome.AccessDenied, "the skill has its card");
    }

    [Test]
    public async Task An_item_that_does_not_pile_up_comes_one_at_a_time()
    {
        (await _service.AddItemAsync("Ana", Blade, 3)).Amount.Should().Be(1);
        (await _service.AddItemAsync("Ana", Plain, 3)).Amount.Should().Be(3);
    }

    [Test]
    public async Task A_skill_reset_frees_the_cards_of_the_skills_it_takes_away()
    {
        var card = await _service.AddItemAsync("Ana", Card, 1);
        await _service.BindSkillCardAsync("Ana", (uint)card.Id, Ana, _catalog);

        var kept = await _service.ApplySkillResetAsync("Ana", new SkillResetWrite(new Dictionary<int, byte> { [Heal] = 1 }, 0, 0, 1));
        kept.FreedCards.Should().BeEmpty();

        var reset = await _service.ApplySkillResetAsync("Ana", new SkillResetWrite(new Dictionary<int, byte>(), 0, 0, 1));

        reset.FreedCards.Should().Equal(new FreedSkillCard(card.Id, 1, 0));
        SkillCardBindRules.IsBound((await BagAsync()).Single()).Should().BeFalse();
    }

    [Test]
    public async Task The_backfill_corrects_wrong_births_and_nothing_else()
    {
        await using (var db = new TelecasterContext(_options))
        {
            db.Items.AddRange(
                new ItemEntity { Id = 1, ItemResourceId = Blade, Amount = 1, Level = 1, Enhance = 0 },
                new ItemEntity { Id = 2, ItemResourceId = Blade, Amount = 1, Level = 10, Enhance = 7 },
                new ItemEntity { Id = 3, ItemResourceId = Plain, Amount = 1, Level = 1, Enhance = 5 },
                new ItemEntity { Id = 4, ItemResourceId = StrongCard, Amount = 1, Level = 1, Enhance = 0 },
                new ItemEntity { Id = 5, ItemResourceId = Creature, Amount = 1, Level = 1 },
                new ItemEntity { Id = 6, ItemResourceId = 99, Amount = 1, Level = 1 });
            await db.SaveChangesAsync();
        }

        await using (var db = new TelecasterContext(_options)) (await ItemBirthBackfill.RunAsync(db, _catalog)).Should().Be(3);

        await using var after = new TelecasterContext(_options);
        (await after.Items.OrderBy(i => i.Id).Select(i => new { i.Level, i.Enhance }).ToListAsync()).Select(i => (i.Level, i.Enhance))
            .Should().Equal((10u, 10u), (10u, 7u), (1u, 5u), (1u, 2u), (1u, 0u), (1u, 0u));
        Navislamia.Game.Services.Creatures.CreatureRules.IsBound((await after.Items.SingleAsync(i => i.Id == 5)).Flag).Should().BeTrue();
    }
}
