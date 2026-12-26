using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services;

/// <summary>What a hit takes from a player: the damage on its HP, the one its mana shield pays, and what is left of both.</summary>
public readonly record struct BlowTaken(int Damage, int MpDamage, int Hp, int Mp);

public interface ICombatService
{
    void NotifyHit(Combat.CombatActor attacker, Combat.CombatActor target, HitResult hit,
        uint attackType = Combat.EnergyProcs.NormalAttack, int element = 0, bool attackProcs = true, int skillId = 0) { }
    void NotifyDeath(Combat.CombatActor killer, Combat.CombatActor victim) { }

    /// <summary>What the states and the passives of both sides do to one hit.</summary>
    Stats.HitModifiers ModifiersOf(Combat.CombatActor attacker, Combat.CombatActor target, Stats.HitNature nature,
        bool ranged = false) => Stats.HitModifiers.None;

    /// <summary>Whether a state puts this unit out of the reach of any hit (<c>STATUS_MORTAL</c> off).</summary>
    bool IsUntouchable(Combat.CombatActor unit) => false;

    /// <summary>Whether a state hides this unit; no monster sees it then.</summary>
    bool IsHidden(Combat.CombatActor unit) => false;

    /// <summary>Whether a player sees another one, hidden or not (<c>IsVisible</c>).</summary>
    bool Sees(GameClient observer, GameClient target) => true;

    /// <summary>The arrows a spell shoots (<c>EraseBullet</c>), taken from the ones the player wears.</summary>
    void SpendArrows(GameClient client, int count) { }

    /// <summary>The extra damage the attacker's states add to a skill hit that landed.</summary>
    int AdditionalSkillDamage(Combat.CombatActor attacker, Combat.CombatActor target, HitResult hit, Stats.HitNature nature,
        int element) => 0;

    /// <summary>The extra damage the attacker's states add to a hit that landed, shared out by element.</summary>
    int AdditionalDamageOf(Combat.CombatActor attacker, Combat.CombatActor target, HitResult hit, Stats.HitNature nature,
        int element, bool ranged, ref int[] elemental) => 0;

    /// <summary>A skill hit that skips some of the rolls or the defence (a drain, an execution).</summary>
    HitResult RollHit(GameClient client, long instanceId, float baseDamage, DamageKind kind, int accuracyBonus,
        int criticalBonus, int element, HitIgnore ignore) =>
        RollHit(client, instanceId, baseDamage, kind, accuracyBonus, criticalBonus, element);

    /// <inheritdoc cref="RollHit(GameClient,long,float,DamageKind,int,int,int,HitIgnore)"/>
    HitResult RollPlayerHit(GameClient attacker, GameClient target, float damage, DamageKind kind, int accuracy, int critical,
        int element, HitIgnore ignore) => RollPlayerHit(attacker, target, damage, kind, accuracy, critical, element);

    /// <summary><c>RemoveMonsterFromWorld</c>: a corpse a skill consumed leaves at once instead of after its animation.</summary>
    bool RemoveCorpse(long instanceId) => false;

    /// <summary>The duel/PK relation used to exclude hostile players from beneficial skills.</summary>
    bool ArePlayerEnemies(GameClient attacker, GameClient target) => false;
    void OnPkEnabled(GameClient client) { }
    HitResult RollPlayerHit(GameClient attacker, GameClient target, float damage, DamageKind kind,
        int accuracy, int critical, int element = 0);
    HitResult RollSummonHitOnPlayer(GameClient master, GameClient target, Stats.StatBlock stats, int level,
        float damage, DamageKind kind, int accuracy, int critical, int element = 0) => new(0, HitFlags.Miss);

    /// <inheritdoc cref="RollHit(GameClient,long,float,DamageKind,int,int,int,HitIgnore)"/>
    HitResult RollSummonHitOnPlayer(GameClient master, GameClient target, Stats.StatBlock stats, int level, float damage,
        DamageKind kind, int accuracy, int critical, int element, HitIgnore ignore) =>
        RollSummonHitOnPlayer(master, target, stats, level, damage, kind, accuracy, critical, element);
    int DamagePlayerByPlayer(GameClient attacker, GameClient target, int damage, bool magical = false);
    int DamagePlayerBySummon(GameClient master, GameClient target, uint summonHandle, int damage, bool magical = false) =>
        DamagePlayerByPlayer(master, target, damage, magical);
    void StartAttack(GameClient client, uint targetHandle);
    void StopAttack(GameClient client);

    /// <summary>
    /// What a death stops (<c>StructCreature::onDead</c>): the attack, the cast, and the walk, for the player and its
    /// observers. Every path that brings a player to 0 HP goes through it.
    /// </summary>
    void HaltOnDeath(GameClient target) => StopAttack(target);

    /// <summary>
    /// Drops every monster's aggro on a leaving player, so a disconnect or a warp leaves nothing
    /// chasing a ghost. The monsters return home on the next AI tick.
    /// </summary>
    void DropAggro(GameClient client);

    /// <summary>
    /// Rolls one hit of the player on a monster through <see cref="CombatFormulas.Resolve"/>: the
    /// player's live stats against the monster's, its states included. An auto-attack passes the attack
    /// point; a skill passes its own base damage and bonuses, so both follow the same rule.
    /// </summary>
    HitResult RollHit(GameClient client, long instanceId, float baseDamage, DamageKind kind, int accuracyBonus,
        int criticalBonus);

    /// <summary>A skill hit against a monster, including resistance to its elemental type.</summary>
    HitResult RollHit(GameClient client, long instanceId, float baseDamage, DamageKind kind,
        int accuracyBonus, int criticalBonus, int element);

    /// <summary>A monster skill hit against a player, including resistance to its elemental type.</summary>
    HitResult RollMonsterHit(long instanceId, GameClient target, float baseDamage, DamageKind kind,
        int accuracyBonus, int criticalBonus, int element);

    /// <summary>The same for a skill that goes through part of the player's defences.</summary>
    HitResult RollMonsterHit(long instanceId, GameClient target, float baseDamage, DamageKind kind,
        int accuracyBonus, int criticalBonus, int element, HitIgnore ignore) =>
        RollMonsterHit(instanceId, target, baseDamage, kind, accuracyBonus, criticalBonus, element);

    /// <summary>
    /// Rolls one swing of a monster on a player, and gives the monster's swing interval in ar_time ticks
    /// (its attack speed). A player under <c>/immortal</c> takes 0.
    /// </summary>
    HitResult RollMonsterHit(long instanceId, GameClient target, out uint intervalTicks);

    /// <summary>
    /// Rolls one swing of a monster on a creature that is not a player — a summon —, from that creature's stats and
    /// level, by the same rule as a swing on a player.
    /// </summary>
    /// <summary>The same, the raw damage multiplied by the defender's hunting expertise against the monster's type.</summary>
    HitResult RollMonsterHitOn(long instanceId, Stats.StatBlock defender, int defenderLevel, float damageTaken,
        out uint intervalTicks, Combat.CombatActor defenderActor = default) => RollMonsterHitOn(instanceId, defender, defenderLevel, out intervalTicks);

    HitResult RollMonsterHitOn(long instanceId, Stats.StatBlock defender, int defenderLevel, out uint intervalTicks)
    {
        intervalTicks = CombatFormulas.AttackIntervalTicks(100f);
        return new HitResult(0, HitFlags.Miss);
    }

    /// <summary>
    /// Rolls one hit of a monster's skill on a player: <paramref name="baseDamage"/> and the skill's bonuses
    /// through the same rule as a swing. A player under <c>/immortal</c> takes 0.
    /// </summary>
    HitResult RollMonsterHit(long instanceId, GameClient target, float baseDamage, DamageKind kind,
        int accuracyBonus, int criticalBonus);

    /// <summary>
    /// The one place a monster's damage lands on a player: HP (never below 0), the <c>hp</c> property, and
    /// on the hit that brings it to 0 the end of its attack and the death penalty
    /// (<see cref="ILevelingService.ApplyDeathPenalty"/>). Returns the player's HP.
    /// </summary>
    int DamagePlayer(GameClient target, int damage);

    /// <summary>The monster's current stats, its states included; null for an unknown instance.</summary>
    Navislamia.Game.Services.Stats.StatBlock GetMonsterStats(long instanceId);

    /// <summary>
    /// <see cref="ApplyDamage(GameClient,long,uint,int)"/> with the monster's hate set by the caller (a skill's
    /// <c>GetHatePoint</c>) instead of the damage a swing is worth.
    /// </summary>
    int ApplyDamage(GameClient client, long instanceId, uint targetHandle, int damage, int hate) =>
        ApplyDamage(client, instanceId, targetHandle, damage);

    /// <summary>
    /// <see cref="DamagePlayer(GameClient,int)"/> from a known monster: the player's mana shield absorbs its share
    /// first, and a reflection sends part of the hit back to <paramref name="attackerInstanceId"/>.
    /// </summary>
    int DamagePlayer(GameClient target, int damage, long attackerInstanceId, bool magical) =>
        DamagePlayer(target, damage);

    /// <summary>What the states of a unit that was struck and lives send back to the one that struck it.</summary>
    void Reflect(Combat.CombatActor bearer, Combat.CombatActor attacker, int damage, bool magical) { }

    /// <summary>
    /// What a monster's hit will leave the player with, before it lands: the swing that shows the hit leaves first, and
    /// must not announce the death of a player whose mana, summon or immortality takes the damage.
    /// </summary>
    BlowTaken Foresee(GameClient target, int damage, bool magical);

    /// <summary>The player's total stats, as the hit rolls read them; null when unknown.</summary>
    Navislamia.Game.Services.Stats.StatBlock GetPlayerStats(GameClient client) => null;

    /// <summary>
    /// Applies damage to a monster and owns everything that follows: death, the corpse, its states, the
    /// drops, the reward and the respawn. Returns the monster's remaining HP.
    /// </summary>
    /// <remarks>
    /// The caller sends whatever packet carries the damage — <c>TS_SC_ATTACK_EVENT</c> for an
    /// auto-attack, the <c>ST_Fire</c> hit for a skill — but must not reimplement the death path.
    /// </remarks>
    int ApplyDamage(GameClient client, long instanceId, uint targetHandle, int damage);
}
