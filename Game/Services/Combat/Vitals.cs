using System;
using System.Threading;

namespace Navislamia.Game.Services.Combat;

/// <summary>What one change of the vitals did, seen by the only thread that made it.</summary>
public readonly record struct VitalChange(int OldHp, int OldMp, int Hp, int Mp)
{
    public int HpGain => Hp - OldHp;
    public int MpGain => Mp - OldMp;
    public bool Any => HpGain != 0 || MpGain != 0;
    public bool WasAlive => OldHp > 0;

    /// <summary>True for exactly one of the blows that land together: the one that killed.</summary>
    public bool Died => OldHp > 0 && Hp <= 0;
    public bool Revived => OldHp <= 0 && Hp > 0;
}

/// <summary>
/// The HP and MP of a player or of a creature. The combat loop, the periodic states, the regeneration, the potions and the
/// skills all write them, each from its own thread: a new value is always worked out from the current one under this lock,
/// otherwise two of them read the same value and one is lost. It is a leaf: nothing is locked, sent or asked under it.
/// </summary>
public sealed class Vitals
{
    private readonly Lock _lock = new();
    private int _hp;
    private int _mp;

    public Vitals(int hp = 0, int mp = 0) => (_hp, _mp) = (hp, mp);

    /// <summary>Assigning replaces the value whatever it was: never assign one computed from the current value.</summary>
    public int Hp
    {
        get => Volatile.Read(ref _hp);
        set { lock (_lock) _hp = value; }
    }

    /// <inheritdoc cref="Hp"/>
    public int Mp
    {
        get => Volatile.Read(ref _mp);
        set { lock (_lock) _mp = value; }
    }

    /// <summary>The new values, from the current HP and MP. <paramref name="next"/> runs under the lock: arithmetic only.</summary>
    public VitalChange Change(Func<int, int, (int Hp, int Mp)> next)
    {
        lock (_lock)
        {
            var (hp, mp) = (_hp, _mp);
            (_hp, _mp) = next(hp, mp);
            return new VitalChange(hp, mp, _hp, _mp);
        }
    }

    public VitalChange Set(int hp, int mp) => Change((_, _) => (hp, mp));

    /// <summary>
    /// Adds to a living unit (nothing to a dead one), up to its maxima. What already stands above a maximum is not taken
    /// down, a negative amount takes MP down to 0 and HP down to 1.
    /// </summary>
    public VitalChange Give(long hp, long mp, int maxHp, int maxMp) => Change((oldHp, oldMp) => oldHp <= 0
        ? (oldHp, oldMp)
        : ((int)Math.Clamp(oldHp + hp, 1L, Math.Max(oldHp, maxHp)), (int)Math.Clamp(oldMp + mp, 0L, Math.Max(oldMp, maxMp))));

    /// <summary>Down to the maxima, when they shrank.</summary>
    public VitalChange Cap(int maxHp, int maxMp) => Change((hp, mp) => (Math.Min(hp, maxHp), Math.Min(mp, maxMp)));

    /// <summary>Takes as much of <paramref name="mp"/> as there is, and answers what it took.</summary>
    public int TakeMp(int mp) => -Change((oldHp, oldMp) => (oldHp, oldMp - Math.Clamp(mp, 0, Math.Max(0, oldMp)))).MpGain;

    /// <summary>Takes the whole cost, or nothing.</summary>
    public bool TrySpendMp(int mp)
    {
        lock (_lock)
        {
            if (_mp < mp) return false;
            _mp -= mp;
            return true;
        }
    }

    /// <summary>Back to life: false when somebody else already did it. The new values come from the MP left.</summary>
    public bool TryRevive(Func<int, (int Hp, int Mp)> vitals) =>
        Change((hp, mp) => hp > 0 ? (hp, mp) : vitals(mp)).Revived;
}
