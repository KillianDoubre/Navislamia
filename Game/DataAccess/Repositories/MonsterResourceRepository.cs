using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.DataAccess.Repositories;

public class MonsterResourceRepository(DbContextOptions<ArcadiaContext> options) : ArcadiaReader(options), IMonsterResourceRepository
{
    /// <summary>The columns a monster instance is built from. One it reads and this omits is silently 0 in the world.</summary>
    public static readonly Expression<Func<MonsterResourceEntity, MonsterResourceEntity>> Projection = resource => new MonsterResourceEntity
    {
        Id = resource.Id,
        Level = resource.Level,
        Hp = resource.Hp,
        Race = resource.Race,
        FirstAttack = resource.FirstAttack,
        VisibleRange = resource.VisibleRange,
        ChaseRange = resource.ChaseRange,
        AttackRange = resource.AttackRange,
        RunSpeed = resource.RunSpeed,
        Size = resource.Size,
        Scale = resource.Scale,
        StatId = resource.StatId,
        Mp = resource.Mp,
        AttackPoint = resource.AttackPoint,
        MagicPoint = resource.MagicPoint,
        Defence = resource.Defence,
        MagicDefence = resource.MagicDefence,
        AttackSpeed = resource.AttackSpeed,
        MagicSpeed = resource.MagicSpeed,
        Accuracy = resource.Accuracy,
        Avoid = resource.Avoid,
        MagicAccuracy = resource.MagicAccuracy,
        MagicAvoid = resource.MagicAvoid,
        MonsterSkillLinkId = resource.MonsterSkillLinkId,
        MonsterGroup = resource.MonsterGroup,
        Grp = resource.Grp,
        GroupFirstAttack = resource.GroupFirstAttack,
        ResponseCasting = resource.ResponseCasting,
        ResponseRace = resource.ResponseRace,
        ResponseBattle = resource.ResponseBattle,
        // The score of a HuntaHolic kill and the loot of a raid boss.
        MonsterType = resource.MonsterType,
        FightType = resource.FightType,
        // The reward columns of the death: everything absent from this projection is lost, since a
        // projected entity is not tracked.
        Exp = resource.Exp,
        Jp = resource.Jp,
        GoldDropPercentage = resource.GoldDropPercentage,
        GoldMin = resource.GoldMin,
        GoldMax = resource.GoldMax,
        ChaosDropPercentage = resource.ChaosDropPercentage,
        ChaosMin = resource.ChaosMin,
        ChaosMax = resource.ChaosMax,
        // MonsterSpawns:UseSecondaryRewards (game.change_monster_drop_set) reads the *2 set.
        Exp2 = resource.Exp2,
        Jp2 = resource.Jp2,
        GoldMin2 = resource.GoldMin2,
        GoldMax2 = resource.GoldMax2,
        ChaosMin2 = resource.ChaosMin2,
        ChaosMax2 = resource.ChaosMax2,
        // TamingRules reads them through MonsterInstance; without them every monster is untamable.
        TamingId = resource.TamingId,
        TamingPercentage = resource.TamingPercentage
    };

    public IReadOnlyList<MonsterResourceEntity> GetAll()
    {
        using var context = Open();
        return context.MonsterResources.AsNoTracking().Select(Projection).ToList();
    }
}
