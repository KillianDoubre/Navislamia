using System.Text.Json;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Services.MonsterSkills;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services.Buffs;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>What the server makes of every row of the real skill table: a spell it takes must do something.</summary>
public sealed class SkillTableTests : Scenario
{
    internal static List<CastableBuffFields> Castable()
    {
        return Skills().GetCastableSkills()
            .Where(row => BuffCatalog.TryClassify(row, out _))
            .Select(row => { BuffCatalog.TryClassify(row, out var fields); return fields; }).ToList();
    }

    [Test]
    public void Every_blow_of_the_table_hurts()
    {
        var harmless = Castable()
            .Where(f => f.Kind is SkillCastKind.PhysicalAttack or SkillCastKind.MagicAttack
                || f.Kind == SkillCastKind.Corpse && f.EffectType != BuffCatalog.CorpseAbsorbEffect)
            // Three spells no one casts, left with the columns of an older epic, and a ground that only puts its state.
            .Where(f => f.SkillId is not (9953 or 9985 or 9990 or 31102))
            .Where(f => SkillAreaRules.Damage(f, 10, 1000, 1000) <= 0)
            .Select(f => $"{f.SkillId} ({f.EffectType})").ToList();
        var traps = Castable().Where(f => f.Kind == SkillCastKind.Trap && SkillEffectRules.Trap(f, 10).Damage <= 0)
            .Select(f => $"trap {f.SkillId} ({f.EffectType})");

        ResourceTableTests.Nothing(harmless.Concat(traps));
    }

    [Test]
    public void Every_heal_of_the_table_heals()
    {
        // 50101 and 9585 heal through the state they put; nothing casts 65102.
        ResourceTableTests.Nothing(Castable().Where(f => f.Kind == SkillCastKind.Heal && f.SkillId is not (50101 or 9585 or 65102))
            .Where(f => SkillEffectRules.Heal(f, 10, 1000, 10000, 10000, 1, 1) is { Hp: <= 0, Mp: <= 0 })
            .Select(f => $"{f.SkillId} ({f.EffectType})"));
    }

    [Test]
    public async Task Every_active_skill_of_a_job_can_be_cast()
    {
        using var json = ResourceTableTests.Catalogue("skill-catalog");
        var learned = json.RootElement.GetProperty("SkillCatalog").GetProperty("Jobs").EnumerateArray()
            .SelectMany(job => job.GetProperty("Skills").EnumerateArray().Select(skill => skill.GetProperty("SkillId").GetInt64())).Distinct().ToArray();
        var castable = Castable().Select(f => (long)f.SkillId).ToHashSet();

        await using var arcadia = GameWorld.Arcadia();
        var rows = await arcadia.SkillResources.AsNoTracking().Where(s => learned.Contains(s.Id))
            .Select(s => new { s.Id, Effect = (int)s.EffectType, s.Target, s.IsHarmful }).ToListAsync();

        // The passives of that range: the parameters (3, 4), the weapon and extension training, and those known by their ids;
        // 1891 has no effect on the official server either.
        int[] passives = { 3, 4, 31001, 31003 }, byId = { 1082, 1181, 1201, 1202, 1801, 1811, 1881, 1891, 11001, 47027, 61010, 61015 };
        ResourceTableTests.Nothing(rows.Where(row => row.Effect < 10000 || row.Effect is >= 30000 and < 32000)
            .Where(row => !passives.Contains(row.Effect) && !byId.Contains((int)row.Id)).Where(row => !castable.Contains(row.Id))
            .Select(row => $"{row.Id} (effect {row.Effect}, target {row.Target}{(row.IsHarmful ? ", harmful" : "")})"));
    }

    [Test]
    public void Every_skill_of_a_monster_does_something()
    {
        using var json = ResourceTableTests.Catalogue("monster-skills");
        var options = json.RootElement.GetProperty("MonsterSkillCatalog").Deserialize<MonsterSkillOptions>()!;
        var catalog = new MonsterSkillCatalog(Options.Create(options), Skills());

        var slots = options.Links.Keys.SelectMany(link => catalog.Get(link).Select((skill, slot) => (link, slot, skill))).ToList();
        // 8002 is given at level 0, and the official 9573 (a share of the target's life) only touches monsters.
        ResourceTableTests.Nothing(slots.Where(s => s.skill.Fields.SkillId is not (8002 or 9573)).Where(s => s.skill.Effect == MonsterSkillEffect.Unsupported
                || s.skill.Effect is MonsterSkillEffect.PhysicalFlat or MonsterSkillEffect.PhysicalScaled or MonsterSkillEffect.MagicFlat
                    or MonsterSkillEffect.MagicScaled && s.skill.Fields.StateId == 0 && MonsterSkillRules.BaseDamage(s.skill, 1000, 1000) <= 0
                || s.skill.Effect == MonsterSkillEffect.Reinforcement && !MonsterSkillRules.Reinforcements(s.skill).Any())
            .Select(s => $"{s.link}/{s.slot}: {s.skill.Fields.SkillId} lv{s.skill.Level} p{s.skill.Probability} ({s.skill.Effect})"));
    }

    private static SkillResourceRepository Skills() =>
        new(new DbContextOptionsBuilder<ArcadiaContext>().UseNpgsql(PrivatePostgres.ConnectionString("Arcadia")).Options);
}
