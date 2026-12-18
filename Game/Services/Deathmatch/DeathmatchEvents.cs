using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;

namespace Navislamia.Game.Services.Deathmatch;

/// <summary>
/// World hooks into Deathmatch, mirroring <see cref="Huntaholic.IHuntaholicEvents"/> so
/// <see cref="WarpService"/>, <see cref="SkillCastService"/>, <see cref="CombatService"/> and
/// <see cref="ResurrectionService"/> do not form a circular dependency with <see cref="DeathmatchService"/>.
/// </summary>
public interface IDeathmatchEvents
{
    bool IsInDeathmatch(GameClient client);
    bool IsInDeathmatch(float x, float y);
    ResultCode CheckInstanceSkill(GameClient client, int skillId);
    ResultCode FireInstanceSkill(GameClient client, int skillId);
    void BeforeWarp(GameClient client, float targetX, float targetY);
    void AfterWarp(GameClient client, bool wasInDeathmatch, float targetX, float targetY);
    void OnPlayerKilled(GameClient killer, GameClient victim);
    bool TryResurrect(GameClient client);
}

public interface IDeathmatchEventListener
{
    bool OnIsInDeathmatch(GameClient client);
    bool OnIsInDeathmatch(float x, float y);
    ResultCode OnCheckInstanceSkill(GameClient client, int skillId);
    ResultCode OnFireInstanceSkill(GameClient client, int skillId);
    void OnBeforeWarp(GameClient client, float targetX, float targetY);
    void OnAfterWarp(GameClient client, bool wasInDeathmatch, float targetX, float targetY);
    void OnPlayerKilled(GameClient killer, GameClient victim);
    bool OnTryResurrect(GameClient client);
}

public sealed class DeathmatchEvents : IDeathmatchEvents
{
    private IDeathmatchEventListener _listener;

    public void Attach(IDeathmatchEventListener listener) => _listener = listener;

    public bool IsInDeathmatch(GameClient client) => _listener?.OnIsInDeathmatch(client) == true;

    public bool IsInDeathmatch(float x, float y) => _listener?.OnIsInDeathmatch(x, y) == true;

    public ResultCode CheckInstanceSkill(GameClient client, int skillId) =>
        _listener?.OnCheckInstanceSkill(client, skillId) ?? ResultCode.NotExist;

    public ResultCode FireInstanceSkill(GameClient client, int skillId) =>
        _listener?.OnFireInstanceSkill(client, skillId) ?? ResultCode.NotExist;

    public void BeforeWarp(GameClient client, float targetX, float targetY) =>
        _listener?.OnBeforeWarp(client, targetX, targetY);

    public void AfterWarp(GameClient client, bool wasInDeathmatch, float targetX, float targetY) =>
        _listener?.OnAfterWarp(client, wasInDeathmatch, targetX, targetY);

    public void OnPlayerKilled(GameClient killer, GameClient victim) =>
        _listener?.OnPlayerKilled(killer, victim);

    public bool TryResurrect(GameClient client) => _listener?.OnTryResurrect(client) == true;
}
