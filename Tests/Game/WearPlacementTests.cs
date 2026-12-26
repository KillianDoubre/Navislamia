using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Weight;
using NUnit.Framework;
using Slot = Navislamia.Game.DataAccess.Entities.Enums.ItemWearType;

namespace Tests.Game;

/// <summary>The slot an item takes and what it empties, whatever the client asks for.</summary>
public class WearPlacementTests
{
    private static readonly WornPiece Sword = new(Slot.Weapon, ItemType.OnehandSword);
    private static readonly WornPiece Dagger = new(Slot.Weapon, ItemType.Dagger);
    private static readonly WornPiece Axe = new(Slot.Weapon, ItemType.OnehandAxe);
    private static readonly WornPiece Mace = new(Slot.Weapon, ItemType.OnehandMace);
    private static readonly WornPiece Claymore = new(Slot.Twohand, ItemType.TwohandSword);
    private static readonly WornPiece Bow = new(Slot.Twohand, ItemType.LightBow);
    private static readonly WornPiece Shield = new(Slot.Shield, ItemType.Shield);
    private static readonly WornPiece Arrow = new(Slot.Shield, ItemType.Etc);
    private static readonly WornPiece Ring = new(Slot.Ring, ItemType.Ring);
    private static readonly WornPiece WideRing = new(Slot.TwofingerRing, ItemType.Ring);
    private static readonly WornPiece DecoSword = new(Slot.DecoWeapon, ItemType.DecoOnehandSword);
    private static readonly WornPiece DecoAny = new(Slot.DecoWeapon, (ItemType)600);
    private static readonly WornPiece DecoShield = new(Slot.DecoShield, ItemType.DecoShield);

    private static (Slot? Slot, Slot[] Cleared) Place(WornPiece item, Slot requested, int[] skills = null,
        params (Slot Slot, WornPiece Piece)[] worn)
    {
        var at = worn.ToDictionary(entry => entry.Slot, entry => entry.Piece);
        return WearPlacement.TryPlace(item, requested, slot => at.TryGetValue(slot, out var piece) ? piece : null,
            id => skills?.Contains(id) == true ? 1 : 0, out var place, out var cleared)
            ? (place, cleared.ToArray()) : (null, Array.Empty<Slot>());
    }

    private static IEnumerable<TestCaseData> EveryPieceEverywhere()
    {
        var home = new Dictionary<Slot, Slot[]>
        {
            [Slot.Weapon] = new[] { Slot.Weapon }, [Slot.Twohand] = new[] { Slot.Weapon },
            [Slot.Armor] = new[] { Slot.Armor }, [Slot.Helm] = new[] { Slot.Helm }, [Slot.Glove] = new[] { Slot.Glove },
            [Slot.Boots] = new[] { Slot.Boots }, [Slot.Belt] = new[] { Slot.Belt }, [Slot.Mantle] = new[] { Slot.Mantle },
            [Slot.Armulet] = new[] { Slot.Armulet }, [Slot.Ear] = new[] { Slot.Ear }, [Slot.Face] = new[] { Slot.Face },
            [Slot.Ring] = new[] { Slot.Ring, Slot.SecondRing }, [Slot.TwofingerRing] = new[] { Slot.Ring },
            [Slot.BagSlot] = new[] { Slot.BagSlot }, [Slot.RideItem] = new[] { Slot.RideItem },
            [Slot.DecoArmor] = new[] { Slot.DecoArmor }, [Slot.None] = Array.Empty<Slot>(), [Slot.Skill] = Array.Empty<Slot>(),
            [Slot.SummonOnly] = Array.Empty<Slot>()
        };
        return home.Select(entry => new TestCaseData(entry.Key, entry.Value).SetName($"{entry.Key} only goes home"));
    }

    [TestCaseSource(nameof(EveryPieceEverywhere))]
    public void An_item_never_goes_to_a_slot_of_another_kind(Slot wearType, Slot[] home)
    {
        var item = new WornPiece(wearType, wearType is Slot.Weapon or Slot.Twohand ? ItemType.TwohandSword : ItemType.Etc);
        for (var requested = -128; requested <= 127; requested++)
        {
            var place = Place(item, (Slot)requested).Slot;
            if (place is { } slot)
            {
                home.Should().Contain(slot, "a request for {0}", requested);
            }
        }

        foreach (var slot in home) Place(item, slot, null).Slot.Should().Be(slot);
    }

    [Test]
    public void The_left_hand_takes_the_twin_weapon_once_the_skill_is_learned()
    {
        var sword = (Slot.Weapon, Sword);
        Place(Sword, Slot.Shield).Slot.Should().BeNull("the right hand is empty");
        Place(Sword, Slot.Shield, null, sword).Slot.Should().Be(Slot.Weapon, "it replaces the one held");
        Place(Sword, Slot.Shield, new[] { DualWield.DualSwordExpert }, sword).Slot.Should().Be(Slot.Shield);
        Place(Sword, Slot.Shield, new[] { DualWield.TwinBladeExpert }, sword).Slot.Should().Be(Slot.Shield);
        Place(Dagger, Slot.Shield, new[] { DualWield.DualSwordExpert }, (Slot.Weapon, Dagger)).Slot.Should().Be(Slot.Weapon);
        Place(Dagger, Slot.Shield, new[] { DualWield.TwinBladeExpert }, (Slot.Weapon, Dagger)).Slot.Should().Be(Slot.Shield);
        Place(Axe, Slot.Shield, new[] { DualWield.TwinAxeExpert }, (Slot.Weapon, Axe)).Slot.Should().Be(Slot.Shield);
        Place(Dagger, Slot.Shield, new[] { DualWield.TwinBladeExpert }, sword).Slot.Should().Be(Slot.Weapon, "two different classes");
        Place(Mace, Slot.Shield, new[] { DualWield.DualSwordExpert, DualWield.TwinAxeExpert, DualWield.TwinBladeExpert },
            (Slot.Weapon, Mace)).Slot.Should().Be(Slot.Weapon, "no skill allows two maces");
    }

    [Test]
    public void A_two_handed_weapon_empties_the_left_hand_and_the_other_way_round()
    {
        Place(Claymore, Slot.Twohand, null, (Slot.Weapon, Sword), (Slot.Shield, Shield), (Slot.DecoShield, DecoShield)).Cleared
            .Should().BeEquivalentTo(new[] { Slot.Weapon, Slot.Shield, Slot.DecoShield });
        Place(Shield, Slot.Shield, null, (Slot.Weapon, Claymore)).Cleared.Should().Equal(Slot.Weapon);
        Place(Bow, Slot.Weapon, null, (Slot.Shield, Arrow)).Cleared.Should().BeEmpty("a bow keeps its arrows");
        Place(Claymore, Slot.Weapon, null, (Slot.Shield, Arrow)).Cleared.Should().Equal(Slot.Shield);
        Place(Shield, Slot.Shield, null, (Slot.Weapon, Bow)).Cleared.Should().Equal(Slot.Weapon);
    }

    [Test]
    public void Arrows_need_a_bow()
    {
        Place(Arrow, Slot.Shield).Slot.Should().BeNull();
        Place(Arrow, Slot.Shield, null, (Slot.Weapon, Sword)).Slot.Should().BeNull();
        Place(Arrow, Slot.Shield, null, (Slot.Weapon, Bow)).Should().Be((Slot.Shield, Place(Arrow, Slot.Shield, null, (Slot.Weapon, Bow)).Cleared));
        Place(Arrow, Slot.Weapon, null, (Slot.Weapon, Bow)).Slot.Should().BeNull();
    }

    [Test]
    public void Two_rings_fill_two_fingers_and_a_wide_one_both()
    {
        Place(Ring, Slot.Ring).Slot.Should().Be(Slot.Ring);
        Place(Ring, Slot.Ring, null, (Slot.Ring, Ring)).Should().Match<(Slot? Slot, Slot[] Cleared)>(p => p.Slot == Slot.SecondRing && p.Cleared.Length == 0);
        Place(Ring, Slot.Ring, null, (Slot.Ring, Ring), (Slot.SecondRing, Ring)).Cleared.Should().Equal(Slot.SecondRing);
        Place(WideRing, Slot.TwofingerRing, null, (Slot.Ring, Ring), (Slot.SecondRing, Ring)).Cleared
            .Should().BeEquivalentTo(new[] { Slot.Ring, Slot.SecondRing });
        Place(Ring, Slot.Ring, null, (Slot.Ring, WideRing)).Cleared.Should().Equal(Slot.Ring);
        var second = Place(Ring, Slot.SecondRing, null, (Slot.Ring, WideRing));
        second.Slot.Should().Be(Slot.SecondRing);
        second.Cleared.Should().Equal(Slot.Ring);
    }

    [Test]
    public void A_decoration_covers_a_piece_of_its_own_class()
    {
        Place(DecoSword, Slot.DecoWeapon).Slot.Should().BeNull("nothing to cover");
        Place(DecoSword, Slot.DecoWeapon, null, (Slot.Weapon, Sword)).Slot.Should().Be(Slot.DecoWeapon);
        Place(DecoSword, Slot.DecoWeapon, null, (Slot.Weapon, Claymore)).Slot.Should().BeNull();
        Place(DecoAny, Slot.DecoWeapon, null, (Slot.Weapon, Claymore)).Slot.Should().Be(Slot.DecoWeapon);
        Place(DecoSword, Slot.DecoShield, null, (Slot.Weapon, Sword)).Slot.Should().Be(Slot.DecoWeapon);
        Place(DecoSword, Slot.DecoShield, null, (Slot.Weapon, Sword), (Slot.Shield, Sword), (Slot.DecoWeapon, DecoSword))
            .Slot.Should().Be(Slot.DecoShield);
        Place(DecoShield, Slot.DecoShield).Slot.Should().BeNull();
        Place(DecoShield, Slot.DecoShield, null, (Slot.Shield, Shield)).Slot.Should().Be(Slot.DecoShield);
        Place(DecoShield, Slot.DecoShield, null, (Slot.Weapon, Bow), (Slot.Shield, Arrow)).Slot.Should().BeNull();
    }

    [Test]
    public void Taking_the_right_weapon_off_takes_the_pair_and_the_decorations()
    {
        var worn = new Dictionary<Slot, WornPiece>
        {
            [Slot.Weapon] = Sword, [Slot.Shield] = Sword, [Slot.DecoWeapon] = DecoSword, [Slot.DecoShield] = DecoSword,
            [Slot.Armor] = new(Slot.Armor, ItemType.Armor)
        };
        WornPiece? At(Slot slot) => worn.TryGetValue(slot, out var piece) ? piece : null;

        WearPlacement.TakenOffWith(Slot.Weapon, At).Should()
            .BeEquivalentTo(new[] { Slot.Weapon, Slot.Shield, Slot.DecoWeapon, Slot.DecoShield });
        WearPlacement.TakenOffWith(Slot.Shield, At).Should().BeEquivalentTo(new[] { Slot.Shield, Slot.DecoShield });
        WearPlacement.TakenOffWith(Slot.DecoWeapon, At).Should().BeEquivalentTo(new[] { Slot.DecoWeapon, Slot.DecoShield });
        WearPlacement.TakenOffWith(Slot.Armor, At).Should().Equal(Slot.Armor);
        WearPlacement.TakenOffWith(Slot.Helm, At).Should().BeEmpty();

        worn[Slot.Shield] = Shield;
        worn[Slot.DecoShield] = DecoShield;
        WearPlacement.TakenOffWith(Slot.Weapon, At).Should().BeEquivalentTo(new[] { Slot.Weapon, Slot.DecoWeapon },
            "a shield stays when the sword goes");
    }

    [TestCase(ItemType.OnehandSword, ItemType.DecoOnehandSword)]
    [TestCase(ItemType.TwohandSword, ItemType.DecoTwohandSword)]
    [TestCase(ItemType.Dagger, ItemType.DecoDagger)]
    [TestCase(ItemType.TwohandSpear, ItemType.DecoTwohandSpear)]
    [TestCase(ItemType.TwohandAxe, ItemType.DecoTwohandAxe)]
    [TestCase(ItemType.OnehandMace, ItemType.DecoOnehandMace)]
    [TestCase(ItemType.TwohandMace, ItemType.DecoTwohandMace)]
    [TestCase(ItemType.HeavyBow, ItemType.DecoHeavyBow)]
    [TestCase(ItemType.LightBow, ItemType.DecoLightBow)]
    [TestCase(ItemType.Crossbow, ItemType.DecoCrossbow)]
    [TestCase(ItemType.OnehandStaff, ItemType.DecoOnehandStaff)]
    [TestCase(ItemType.TwohandStaff, ItemType.DecoTwohandStaff)]
    [TestCase(ItemType.OnehandAxe, ItemType.DecoOnehandAxe)]
    public void Each_weapon_class_has_its_decoration(ItemType weapon, ItemType deco)
    {
        var held = (Slot.Weapon, new WornPiece(Slot.Weapon, weapon));
        Place(new WornPiece(Slot.DecoWeapon, deco), Slot.DecoWeapon, null, held).Slot.Should().Be(Slot.DecoWeapon);
        Place(new WornPiece(Slot.DecoWeapon, ItemType.DecoShield), Slot.DecoWeapon, null, held).Slot.Should().BeNull();
    }

    [TestCase(100, 200, 50, 100, true)]
    [TestCase(180, 200, 50, 20, false)]
    [TestCase(170, 200, 50, 20, true)]
    [TestCase(250, 200, 50, 20, false)]
    [TestCase(250, 200, 50, 50, true)]
    public void A_bag_is_replaced_only_when_the_load_still_fits(float carried, float maximum, float worn, float next, bool allowed) =>
        WeightRules.CanReplaceBag(carried, maximum, worn, next).Should().Be(allowed);
}
