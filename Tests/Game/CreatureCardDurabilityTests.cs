using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Interfaces;

namespace Tests.Game;

/// <summary>An enhanced creature card has a durability of its own, and the deaths of its creature spend it.</summary>
[TestFixture]
public class CreatureCardDurabilityTests
{
    private const int Card = 540014, Weapon = 103101, Summon = 2101;
    private const uint Worn = 1u << (int)ItemFlag.SummonDurability;

    private sealed class Catalog : IItemMatchCatalog
    {
        public bool TryGetFields(long code, out ItemMatchFields fields)
        {
            fields = code == Card
                ? new ItemMatchFields(Card, ItemGroup.Summoncard, default, 1, ItemWearType.None) { Mix = ItemMixFields.Empty }
                : new ItemMatchFields((int)code, ItemGroup.Weapon, ItemType.OnehandSword, 1, ItemWearType.Weapon)
                    { Mix = ItemMixFields.Empty with { Grade = 1, MaxEtherealDurability = 5_000 } };
            return code is Card or Weapon;
        }

        public int CardDurability(int enhance) => enhance switch { 0 => 0, 1 => 15, 2 => 10, 3 => 6, 4 => 5, _ => 3 };
    }

    private sealed class Harness
    {
        public readonly ItemEntity Row, Held;
        public readonly CreatureCard Creature;
        public readonly CreatureService Service;
        public readonly CharacterService Characters;
        public readonly GameClient Client;
        public readonly ConnectionInfo Info;

        public Harness(uint enhance, int durability)
        {
            Row = new ItemEntity { Id = 60, ItemResourceId = Card, Amount = 1, Enhance = enhance, EtherealDurability = durability,
                Flag = CreatureRules.WithSummonFlag(ItemFlag.None), WearInfo = ItemWearType.None };
            Held = new ItemEntity { Id = 61, ItemResourceId = Weapon, Amount = 1, EtherealDurability = 700,
                WearInfo = ItemWearType.Weapon, EquippedBySummonId = 9 };
            var character = new CharacterEntity { CharacterName = "Ana", Items = new List<ItemEntity> { Row, Held } };
            var repository = A.Fake<ICharacterRepository>();
            repository.Holds("Ana", character);
            var factory = A.Fake<ICharacterRepositoryFactory>();
            A.CallTo(() => factory.Create()).Returns(repository);
            Characters = new CharacterService(A.Fake<IStarterItemsRepository>(), factory, new CharacterGate(),
                A.Fake<ILogger<CharacterService>>(), itemTemplates: new Catalog());

            var players = A.Fake<IPlayerVisibilityService>();
            A.CallTo(() => players.Registry).Returns(new PlayerRegistry());
            A.CallTo(() => players.Observers(A<GameClient>._)).Returns(Array.Empty<GameClient>());
            var monsters = A.Fake<IMonsterResourceRepository>();
            A.CallTo(() => monsters.GetAll()).Returns(Array.Empty<MonsterResourceEntity>());
            var creatures = new CreatureCatalog(Options.Create(new CreatureCatalogOptions
            {
                Summons = { new SummonResourceOptions { Id = Summon, Form = 1, CardId = Card, StatId = Summon, RunSpeed = 100,
                    Size = 1, Scale = 1, Stats = new float[] { 14, 7, 16, 5, 10, 8, 10 } } }
            }));
            Service = new CreatureService(creatures, Characters,
                new MonsterWorldState(monsters, Options.Create(new MonsterSpawnOptions())), A.Fake<ICombatService>(),
                new SummonWorldService(players), players, runTicks: false, itemMatch: new Catalog());
            Client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
            Info = StorageTestHarness.Session(Client);
            Info.CharacterHandle = 7;
            Info.CharacterName = "Ana";
            Info.CharacterLevel = 60;
            Info.CharacterHp = Info.CharacterMaxHp = 1000;
            Creature = new CreatureCard
            {
                ItemId = 60, Code = Card, Amount = 1, Flag = Row.Flag, Enhance = (int)enhance, SummonId = 9, SummonCode = Summon,
                SummonName = "RossParr", Level = 10, MaxReachedLevel = 10, SummonHandle = 0x50000001, InfoSent = true
            };
            Creature.Equipment.Add(SummonWornItem.From(Held, false));
            Info.CreatureCards[60] = Creature;
            Info.SummonSlots = new long[] { 60, 0, 0, 0, 0, 0 };
        }

        public void Die(bool byMonster = true)
        {
            Service.Summon(Client, 60).Should().BeTrue();
            Service.DamageSummon(Client, Creature.SummonHandle, 1_000_000, byMonster);
        }

        public int Shown => ((StorageTestHarness.FrameConnection)Client.Connection).Sent
            .Count(frame => BitConverter.ToUInt16(frame, 4) == (ushort)GamePackets.TM_SC_INVENTORY);
    }

    [Test]
    public void A_death_by_a_monster_wears_the_card_and_what_the_creature_holds()
    {
        var h = new Harness(2, 10);
        h.Die();
        h.Row.EtherealDurability.Should().Be(9);
        ((uint)h.Row.Flag & Worn).Should().NotBe(0);
        CreatureRules.IsBound(h.Row.Flag).Should().BeTrue("the other bits stay");
        h.Held.EtherealDurability.Should().Be(200, "a tenth of 5 000");
        h.Shown.Should().BeGreaterThan(0, "the client is told");
        h.Creature.WornOut.Should().BeFalse();
    }

    [Test]
    public void A_death_by_somebody_else_spares_the_equipment()
    {
        var h = new Harness(2, 10);
        h.Die(byMonster: false);
        h.Row.EtherealDurability.Should().Be(9);
        h.Held.EtherealDurability.Should().Be(700);
    }

    [Test]
    public void A_card_never_enhanced_has_nothing_to_lose()
    {
        var h = new Harness(0, 0);
        h.Die();
        h.Row.EtherealDurability.Should().Be(0);
        ((uint)h.Row.Flag & Worn).Should().Be(0);
        h.Creature.WornOut.Should().BeFalse();
    }

    [Test]
    public void A_duel_and_a_deathmatch_wear_nothing()
    {
        var duel = new Harness(2, 10) { Info = { IsCompeting = true } };
        duel.Die();
        duel.Row.EtherealDurability.Should().Be(10);
        var arena = new Harness(2, 10) { Info = { DeathmatchEntry = new Navislamia.Game.Services.ReturnPoints.ReturnPoint(1, 1) } };
        arena.Die();
        arena.Row.EtherealDurability.Should().Be(10);
    }

    [Test]
    public async Task A_resurrection_gives_the_point_back_once()
    {
        var h = new Harness(2, 10);
        h.Die();
        await h.Service.OnSummonResurrectedAsync(h.Client, h.Creature);
        h.Row.EtherealDurability.Should().Be(10);
        ((uint)h.Row.Flag & Worn).Should().Be(0);
        CreatureRules.IsBound(h.Row.Flag).Should().BeTrue();

        await h.Service.OnSummonResurrectedAsync(h.Client, h.Creature);
        h.Row.EtherealDurability.Should().Be(10);
    }

    [Test]
    public void A_worn_out_card_calls_nobody_and_can_be_neither_traded_nor_sent_to_the_farm()
    {
        var h = new Harness(5, 1);
        h.Die();
        h.Row.EtherealDurability.Should().Be(0);
        h.Creature.WornOut.Should().BeTrue();
        h.Service.Unsummon(h.Client, 60);
        h.Service.CheckSummon(h.Info, 60, summon: true).Should().Be(ResultCode.NotActable);
        h.Service.Summon(h.Client, 60).Should().BeFalse();
        new ItemRights(null, new Catalog()).IsExhausted(h.Row).Should().BeTrue();
        CreatureFarmRules.IsWornOut(h.Row.EtherealDurability, new Catalog().CardDurability(5)).Should().BeTrue();
    }

    [Test]
    public async Task The_cards_enhanced_before_are_filled_once()
    {
        var options = new DbContextOptionsBuilder<TelecasterContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using (var db = new TelecasterContext(options))
        {
            db.Items.AddRange(
                new ItemEntity { Id = 1, ItemResourceId = Card, Amount = 1, Enhance = 1 },
                new ItemEntity { Id = 2, ItemResourceId = Card, Amount = 1, Enhance = 3, EtherealDurability = 2 },
                new ItemEntity { Id = 3, ItemResourceId = Card, Amount = 1 },
                new ItemEntity { Id = 4, ItemResourceId = Weapon, Amount = 1, Enhance = 4 });
            await db.SaveChangesAsync();
        }

        await using (var db = new TelecasterContext(options))
            (await CreatureCardDurabilityBackfill.RunAsync(db, new Catalog())).Should().Be(1);

        await using (var db = new TelecasterContext(options))
            (await db.Items.OrderBy(i => i.Id).Select(i => i.EtherealDurability).ToListAsync()).Should().Equal(15, 2, 0, 0);
    }
}
