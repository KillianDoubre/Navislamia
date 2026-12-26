namespace Navislamia.LoadTest;

public enum SpellUse
{
    /// <summary>Damage or a debuff on the monster fought.</summary>
    Strike,

    /// <summary>An area skill of effect 271: the target is the ground under the monster.</summary>
    Ground,

    /// <summary>A buff or a heal of the caster alone, or of its party around it.</summary>
    Self,

    /// <summary>A buff or a heal cast on any player in view.</summary>
    Friend
}

/// <summary>A skill a bot casts. <paramref name="Range"/> is in units: <c>cast_range</c> × 12, 0 = the weapon's.</summary>
public readonly record struct Spell(int Id, SpellUse Use, float Range = 0);

/// <summary>
/// What a load-test character is made of: a second job of its race, with the skills that job really casts, and the
/// equipment and consumables it handles. Everything is in the 7.3 client's own tables, so a real player standing among
/// the bots sees nothing it cannot draw. Two kits per race, a fighter and a caster.
/// </summary>
public sealed class Kit
{
    public const int Level = 60;
    public const int JobLevel = 50;

    /// <summary>Joinable, tradable, weighs 0.1: what the bots drop, pick up and trade.</summary>
    public const int Token = 601001;
    public const int HpPotion = 602003;
    public const int MpPotion = 602203;

    /// <summary>The spare weapon of the swap (223), whatever the job.</summary>
    public const int Dagger = 103301;

    public const short WeaponSlot = 0;
    public const short ArmorSlot = 2;
    public const short SpareWeaponSlot = 24;

    private Kit(string name, int race, int job, bool caster, int weapon, int[] armors, params Spell[] spells)
    {
        Name = name;
        Race = race;
        Job = job;
        Caster = caster;
        Weapon = weapon;
        Armors = armors;
        Spells = spells;
    }

    public string Name { get; }
    public int Race { get; }
    public int Job { get; }

    /// <summary>Stays at its spells' range and only swings when it runs out of mana.</summary>
    public bool Caster { get; }
    public int Weapon { get; }

    /// <summary>Two armours of its race: one worn, the other put on over it.</summary>
    public int[] Armors { get; }
    public Spell[] Spells { get; }

    /// <summary>Everything the character owns before the run, with the amounts.</summary>
    public IEnumerable<(int Code, int Count)> Items => new[]
    {
        (Weapon, 1), (Dagger, 1), (Armors[0], 1), (Armors[1], 1), (Token, 200), (HpPotion, 100), (MpPotion, 100)
    };

    public static readonly Kit[] All =
    {
        new("Holy Warrior", 4, 201, false, 101301, new[] { 220100, 220101 },
            new(2011, SpellUse.Strike), new(2014, SpellUse.Strike), new(2020, SpellUse.Strike), new(3001, SpellUse.Strike, 120),
            new(3201, SpellUse.Self), new(3401, SpellUse.Self), new(2611, SpellUse.Self)),
        new("Cleric", 4, 202, true, 101301, new[] { 220100, 220101 },
            new(3011, SpellUse.Strike, 192), new(3002, SpellUse.Strike, 192), new(3004, SpellUse.Strike, 192),
            new(63003, SpellUse.Strike, 192), new(63004, SpellUse.Strike, 192), new(3003, SpellUse.Strike, 192),
            new(63601, SpellUse.Strike, 192), new(3202, SpellUse.Friend, 192), new(63404, SpellUse.Self),
            new(63405, SpellUse.Self), new(63406, SpellUse.Self), new(63407, SpellUse.Self)),
        new("Fighter", 3, 101, false, 112301, new[] { 240100, 240101 },
            new(2044, SpellUse.Strike), new(2045, SpellUse.Strike), new(2602, SpellUse.Self)),
        new("Kahuna", 3, 102, true, 101301, new[] { 240100, 240101 },
            new(3022, SpellUse.Strike, 192), new(3024, SpellUse.Strike, 192), new(3025, SpellUse.Strike, 192),
            new(3021, SpellUse.Strike, 192), new(3023, SpellUse.Strike, 192), new(3222, SpellUse.Friend, 192),
            new(3423, SpellUse.Self), new(3424, SpellUse.Self), new(3425, SpellUse.Self), new(3426, SpellUse.Self)),
        new("Strider", 5, 301, false, 101301, new[] { 230100, 230101 },
            new(2031, SpellUse.Strike), new(2032, SpellUse.Strike), new(2034, SpellUse.Strike),
            new(2621, SpellUse.Self), new(2601, SpellUse.Self), new(2624, SpellUse.Self)),
        new("Magician", 5, 302, true, 101301, new[] { 230100, 230101 },
            new(63007, SpellUse.Strike, 192), new(3012, SpellUse.Strike, 192), new(3013, SpellUse.Strike, 192),
            new(3015, SpellUse.Strike, 192), new(3185, SpellUse.Ground, 192), new(3601, SpellUse.Strike, 192),
            new(3411, SpellUse.Self), new(3412, SpellUse.Self)),
    };

    /// <summary>The kit of a bot: fighters and casters alternate, so every party of eight holds both.</summary>
    public static Kit For(int race, int index) =>
        All.FirstOrDefault(k => k.Race == race && k.Caster == (index % 2 == 0)) ?? All[index % All.Length];
}
