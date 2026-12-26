using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Combat;
using NUnit.Framework;

namespace Tests.Game;

/// <summary><c>RemoveAllAura</c> and <c>removeStateByDead</c>, then what each way back does to the states.</summary>
public partial class StateProcsTests
{
    private const int Blessing = 501, Curse = 502, Lasting = 503, Second = 504, AuraState = 505;

    private static Harness Dying(out Navislamia.Game.Network.Clients.GameClient client)
    {
        var h = new Harness();
        StateRule Rule(int id, StateTimeType time, bool harmful = false) => StateRule.None with { StateId = id, TimeType = time, IsHarmful = harmful };
        h.Rules[Blessing] = Rule(Blessing, StateTimeType.EraseOnDead);
        h.Rules[Curse] = Rule(Curse, StateTimeType.EraseOnDead, harmful: true);
        h.Rules[Lasting] = Rule(Lasting, 0);
        h.Rules[Second] = Rule(Second, StateTimeType.EraseOnResurrect);
        h.Rules[AuraState] = Rule(AuraState, StateTimeType.EraseOnDead);
        client = h.Client(1);
        var now = ServerClock.Now;
        var info = Info(client);
        info.ActiveAuras[0] = 700;
        info.ActiveBuffs.AddRange(new[]
        {
            new ActiveBuff(1, Blessing, 0, 3, now - 100, now + 5_000), new ActiveBuff(2, Curse, 0, 1, now, now + 5_000),
            new ActiveBuff(3, Lasting, 0, 1, now, now + 5_000), new ActiveBuff(4, Second, 0, 1, now, now + 5_000),
            new ActiveBuff(5, AuraState, 700, 1, now, uint.MaxValue)
        });
        h.Combat.DamagePlayer(client, 1000, h.Monster, false);
        return h;
    }

    private static int[] States(Navislamia.Game.Network.Clients.GameClient c) => Info(c).ActiveBuffs.Select(b => b.StateId).Order().ToArray();

    [Test]
    public void A_death_takes_the_auras_and_the_states_marked_for_it()
    {
        Dying(out var c);

        States(c).Should().Equal(Lasting, Second);
        Info(c).ActiveAuras.Should().BeEmpty();
    }

    [Test]
    public void A_potion_gives_the_good_states_back_with_the_time_they_had_left_but_no_aura()
    {
        var h = Dying(out var c);
        Info(c).DiedAt -= 1_000; // dead for ten seconds
        for (var i = 0; i < Info(c).StatesLostAtDeath.Length; i++)
            Info(c).StatesLostAtDeath[i] = Info(c).StatesLostAtDeath[i] with { EndTick = Info(c).StatesLostAtDeath[i].EndTick == uint.MaxValue ? uint.MaxValue : Info(c).DiedAt + 4_000 };
        Info(c).CharacterHp = 1;

        h.Casts.SettleStatesAfterResurrection(c, restore: true);

        States(c).Should().Equal(Blessing, Lasting);
        var blessing = Info(c).ActiveBuffs.Single(b => b.StateId == Blessing);
        blessing.StateLevel.Should().Be(3);
        unchecked((int)(blessing.EndTick - ServerClock.Now)).Should().BeInRange(3_900, 4_000);

        h.Casts.SettleStatesAfterResurrection(c, restore: true);
        States(c).Should().Equal(new[] { Blessing, Lasting }, "they are given back once");
    }

    [Test]
    public void The_other_ways_back_lose_them_for_good()
    {
        var h = Dying(out var c);
        Info(c).CharacterHp = 1;

        h.Casts.SettleStatesAfterResurrection(c, restore: false);
        h.Casts.SettleStatesAfterResurrection(c, restore: true);

        States(c).Should().Equal(Lasting);
    }

    [Test]
    public void The_death_trigger_works_from_a_state_the_death_itself_takes()
    {
        var v = Vars(); v[18] = -1;
        var h = new Harness(); var c = h.Client(1);
        h.Rules[77] = new StateRule(77, Array.Empty<int>(), 0, StateTimeType.EraseOnDead, 3311, v);
        Info(c).ActiveBuffs.Add(new ActiveBuff(1, 77, 0, 1, ServerClock.Now, uint.MaxValue));

        h.Combat.DamagePlayer(c, 1000, h.Monster, false);

        States(c).Should().Equal(42);
    }

    [Test]
    public void A_dead_summon_loses_its_states_too()
    {
        var h = new Harness(); var c = h.Client(1); var summon = h.Summon(c, 10);
        h.Rules[Blessing] = StateRule.None with { StateId = Blessing, TimeType = StateTimeType.EraseOnDead };
        summon.ActiveBuffs.Add(new ActiveBuff(1, Blessing, 0, 1, ServerClock.Now, uint.MaxValue));
        summon.ActiveBuffs.Add(new ActiveBuff(2, Lasting, 0, 1, ServerClock.Now, uint.MaxValue));

        h.Combat.NotifyDeath(new CombatActor(c, MonsterId: h.Monster), new CombatActor(c, 10));

        summon.ActiveBuffs.Should().ContainSingle().Which.StateId.Should().Be(Lasting);
    }

    [TestCase(6006, true)] [TestCase(6007, false)] [TestCase(6013, false)]
    public void Only_a_state_that_leaves_no_action_makes_helpless(int state, bool helpless)
    {
        var h = new Harness(); var c = h.Client(1);
        Info(c).ActiveBuffs.Add(new ActiveBuff(1, state, 0, 1, ServerClock.Now, uint.MaxValue));

        h.Casts.IsHelpless(Info(c)).Should().Be(helpless);
        h.Casts.Blocks(Info(c), ActionBlock.Move).Should().Be(state != 6013);
    }
}
