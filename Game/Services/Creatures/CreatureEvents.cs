using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services.Creatures;

/// <summary>
/// What the combat path tells the creatures, without depending on them: <see cref="CreatureService"/> depends on
/// <see cref="Interfaces.ICombatService"/>, so the reverse would be a DI cycle that only fails at runtime. The service
/// attaches itself, like <see cref="Casting.CastInterrupts"/>.
/// </summary>
public interface ICreatureEvents
{
    void EquipmentDurabilityChanged(GameClient player, System.Collections.Generic.IReadOnlyList<Navislamia.Game.DataAccess.Entities.Telecaster.ItemEntity> items) { }
    void CreatureCardEnhanced(GameClient player, uint cardHandle, int enhance, bool succeeded) { }
    /// <summary>A player (or its summon) hit a monster: a tamer's hit renews the taming window.</summary>
    void MonsterDamaged(GameClient attacker, long instanceId);

    /// <summary>
    /// A monster died. True when a taming succeeded on it, which takes the loot away
    /// (<c>StructMonster::onDead</c>, <c>if( !m_bTamedSuccess )</c> around gold, chaos and items).
    /// </summary>
    bool MonsterKilled(long instanceId);

    /// <summary>
    /// <c>StructPlayer::applyLimitBySummonLevel</c>: a player whose summon out in the world is above them gets at most
    /// <c>GetPlayerEXPLimit(level)</c> from one gain.
    /// </summary>
    long LimitPlayerExperience(GameClient player, long exp);

    /// <summary><c>StructPlayer::distributeExpToSummons</c>: the master gained hunting exp; its summons get their share.</summary>
    bool ExperienceGained(GameClient player, long exp, long staminaSaveBonus = 0,
        Progression.SummonStaminaSave save = Progression.SummonStaminaSave.None);

    /// <summary>A player took damage (and may have died): a rider can fall.</summary>
    void PlayerDamaged(GameClient player, int damage, bool died);
    void SummonReflected(GameClient master, uint handle, int damage) { }
}

public interface ICreatureEventListener
{
    void OnEquipmentDurabilityChanged(GameClient player, System.Collections.Generic.IReadOnlyList<Navislamia.Game.DataAccess.Entities.Telecaster.ItemEntity> items) { }
    void OnCreatureCardEnhanced(GameClient player, uint cardHandle, int enhance, bool succeeded) { }
    void OnMonsterDamaged(GameClient attacker, long instanceId);

    bool OnMonsterKilled(long instanceId);

    long OnLimitPlayerExperience(GameClient player, long exp);

    bool OnExperienceGained(GameClient player, long exp, long staminaSaveBonus, Progression.SummonStaminaSave save);

    void OnPlayerDamaged(GameClient player, int damage, bool died);
    void OnSummonReflected(GameClient master, uint handle, int damage) { }
}

public sealed class CreatureEvents : ICreatureEvents
{
    public void EquipmentDurabilityChanged(GameClient player, System.Collections.Generic.IReadOnlyList<Navislamia.Game.DataAccess.Entities.Telecaster.ItemEntity> items) =>
        _listener?.OnEquipmentDurabilityChanged(player, items);
    public void CreatureCardEnhanced(GameClient player, uint cardHandle, int enhance, bool succeeded) =>
        _listener?.OnCreatureCardEnhanced(player, cardHandle, enhance, succeeded);
    private volatile ICreatureEventListener _listener;

    public void Attach(ICreatureEventListener listener) => _listener = listener;

    public void MonsterDamaged(GameClient attacker, long instanceId) => _listener?.OnMonsterDamaged(attacker, instanceId);

    public bool MonsterKilled(long instanceId) => _listener?.OnMonsterKilled(instanceId) == true;

    public long LimitPlayerExperience(GameClient player, long exp) =>
        _listener?.OnLimitPlayerExperience(player, exp) ?? exp;

    public bool ExperienceGained(GameClient player, long exp, long staminaSaveBonus = 0,
        Progression.SummonStaminaSave save = Progression.SummonStaminaSave.None) =>
        _listener?.OnExperienceGained(player, exp, staminaSaveBonus, save) == true;

    public void PlayerDamaged(GameClient player, int damage, bool died) =>
        _listener?.OnPlayerDamaged(player, damage, died);
    public void SummonReflected(GameClient master, uint handle, int damage) => _listener?.OnSummonReflected(master, handle, damage);
}
