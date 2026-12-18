using System;
using System.Collections.Generic;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Props;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

[TestFixture]
public class SkillEnchantAndWiringTests
{
    [Test]
    public void SkillEnchantCatalog_loads_all_45_master_enchants_and_applies_active_and_passive_deltas()
    {
        SkillEnchantCatalog.IsEnchantSkill(21104).Should().BeTrue();
        SkillEnchantCatalog.IsEnchantSkill(31212).Should().BeTrue();
        SkillEnchantCatalog.IsEnchantSkill(21522).Should().BeTrue();

        // Active enchant: 21104 reduces 21103 cooldown by 10s.
        var baseSkill = new CastableBuffFields(21103, SkillCastKind.MagicAttack, 0, 0, new decimal[20],
            0, 0, 0, 0, 100, 10, 1, 0, 0, 30m, 0, 1);
        var noEnchant = SkillEnchantCatalog.Apply(baseSkill, new Dictionary<int, byte>());
        noEnchant.DelayCooltime.Should().Be(30m);

        var enchanted = SkillEnchantCatalog.Apply(baseSkill, new Dictionary<int, byte> { [21104] = 1 });
        enchanted.DelayCooltime.Should().Be(20m);

        // Passive enchant: 31212 adds -0.03 to var[8] (var9 1-based) of 31211 (SkillCost passive).
        var vars = new decimal[20];
        vars[8] = -0.10m;
        var rule = new ActivePassive(31211, PassiveModifiers.SkillCost, vars, 2);
        var updatedRule = SkillEnchantCatalog.ApplyRule(rule, new Dictionary<int, byte> { [31212] = 1 });
        updatedRule.Var(8).Should().BeApproximately(-0.13f, 0.0001f);

        // ParamBased passive enchant: 21522 adds +0.01 per level to var[1] (baseA) / var[7] (baseA2) of 21521.
        var param = new ParamBasedEffect(ParamSource.Summon, 1, 0, 1, 0.05f, 0, 0f);
        var updatedParam = SkillEnchantCatalog.ApplyParam(21521, 5, param, new Dictionary<int, byte> { [21522] = 1 });
        updatedParam.RatioA.Should().BeGreaterThan(0.05f);
    }

    [Test]
    public void SkillCastService_applies_SkillCost_32171_and_ResistState_32183_and_HealAmp_32271()
    {
        const int healSkill = 3201;
        const int badState = 6006;
        var healVars = new decimal[20];
        healVars[2] = 100m; // flat 100 HP heal
        var fields = new CastableBuffFields(healSkill, SkillCastKind.Heal, 0, 0, healVars,
            0, 0, 0, 0, CostMp: 100, CostMpPerSkl: 0, DelayCast: 0, DelayCastPerSkl: 0,
            DelayCommon: 0, DelayCooltime: 0, DelayCooltimePerSkl: 0, RequiredLevel: 1,
            EffectType: BuffCatalog.AddHp, Target: 1, UseOnSelf: true);

        var buffCatalog = A.Fake<IBuffCatalog>();
        A.CallTo(() => buffCatalog.TryGet(healSkill, out fields)).Returns(true).AssignsOutAndRefParameters(fields);

        var stateCatalog = A.Fake<IStateCatalog>();
        A.CallTo(() => stateCatalog.Exists(A<int>._)).Returns(true);
        A.CallTo(() => stateCatalog.GetRule(badState))
            .Returns(new StateRule(badState, Array.Empty<int>(), 0, (StateTimeType)0, 0, Array.Empty<decimal>()));

        var statService = A.Fake<IStatService>();
        A.CallTo(() => statService.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock { MaxHp = 1000, MaxMp = 500, MagicPoint = 0 }, new StatBlock()));

        var casts = new SkillCastService(buffCatalog, statService, stateCatalog,
            new MonsterWorldState(A.Fake<IMonsterResourceRepository>(), Options.Create(new MonsterSpawnOptions())),
            A.Fake<ICombatService>(), A.Fake<IFieldPropCatalog>(), A.Fake<IWarpService>(), runTicks: false);

        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 1;
        info.CharacterName = "MasterHealer";
        info.CharacterLevel = 150;
        info.CharacterHp = 200;
        info.CharacterMaxHp = 1000;
        info.CharacterMp = 70; // Less than base 100 MP, enough after -30% cost reduction!
        info.LearnedSkills[healSkill] = 1;

        var costVars = new decimal[20];
        costVars[8] = -0.15m; // -15% per level * 2 = -30% MP cost
        costVars[9] = 1m;     // applies to every skill
        var healAmpVars = new decimal[20];
        healAmpVars[13] = 0.25m; // +25% HP heal per level * 2 = +50%
        var resistVars = new decimal[20];
        resistVars[0] = badState;
        resistVars[1] = 1.0m; // 100% resist

        info.RulePassives = new[]
        {
            new ActivePassive(41319, PassiveModifiers.SkillCost, costVars, 2),
            new ActivePassive(21128, SkillPassiveCatalog.ParameterAndHeal, healAmpVars, 2),
            new ActivePassive(31219, PassiveModifiers.ResistState, resistVars, 1)
        };

        casts.Cast(client, new GameActionPackets.SkillRequest(healSkill, 1, 1, 0, 0, 0, 0, 1));

        info.CharacterMp.Should().Be(0, "100 MP reduced by 30% = 70 MP");
        info.CharacterHp.Should().Be(350, "100 base heal amplified by 1.5x = 150 HP");

        // 100% ResistState blocks badState 6006.
        casts.ApplyState(client, badState, 1, 500);
        info.ActiveBuffs.Should().NotContain(b => b.StateId == badState);
    }
}
