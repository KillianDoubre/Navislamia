using System;
using System.Buffers.Binary;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using FakeItEasy;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>The pace of the blows belongs to the server: it outlives the attack, and one broken character costs nobody theirs.</summary>
[TestFixture]
public class SwingPaceTests
{
    private const uint Monster = 0x40000001;

    private static StateRule None => new(77, Array.Empty<int>(), 0, 0, 0, new decimal[20]);

    private static StatBlock Stats => new() { AttackPointRight = 1, AttackSpeed = 100, AttackRange = 50 };

    private static void Tick(CombatService combat, DateTime at) => combat.Tick(at);

    private static int Swings(GameClient client) => ((StorageTestHarness.FrameConnection)client.Connection).Sent
        .Count(f => BinaryPrimitives.ReadUInt16LittleEndian(f.AsSpan(4)) == 101 && f.Length > 22);

    private static int SwingsInTwoSeconds(Action<CombatService, GameClient> between)
    {
        var (combat, client, _, _) = CombatMechanicsTests.Defender(None, 0, 0, Stats);
        combat.StartAttack(client, Monster);
        var start = DateTime.UtcNow.AddMilliseconds(1);
        for (var i = 0; i < 20; i++)
        {
            Tick(combat, start.AddMilliseconds(100 * i));
            between(combat, client);
        }
        return Swings(client);
    }

    [Test]
    public void Asking_again_or_stopping_first_does_not_strike_faster()
    {
        var honest = SwingsInTwoSeconds((_, _) => { });
        honest.Should().BeInRange(1, 4);
        SwingsInTwoSeconds((combat, client) => combat.StartAttack(client, Monster)).Should().Be(honest);
        SwingsInTwoSeconds((combat, client) =>
        {
            combat.StopAttack(client);
            combat.StartAttack(client, Monster);
        }).Should().BeLessThanOrEqualTo(honest);
    }

    [Test]
    public void Asking_while_the_blow_is_struck_does_not_bring_another()
    {
        var (combat, client, _, _) = CombatMechanicsTests.Defender(None, 0, 0, Stats);
        var stats = (IStatService)typeof(CombatService).GetField("_stats", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(combat);
        A.CallTo(() => stats!.Compute(StorageTestHarness.Session(client))).Invokes(() => combat.StartAttack(client, Monster)).Returns(new CharacterStatResult(Stats, new StatBlock()));
        combat.StartAttack(client, Monster);
        var start = DateTime.UtcNow.AddMilliseconds(1);
        Tick(combat, start);
        Tick(combat, start.AddMilliseconds(100));
        Swings(client).Should().Be(1);
    }

    [Test]
    public void A_character_that_cannot_be_computed_leaves_the_others_their_blows()
    {
        var (combat, good, _, monster) = CombatMechanicsTests.Defender(None, 0, 0, Stats);
        var stats = (IStatService)typeof(CombatService).GetField("_stats", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(combat);
        var bad = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var badInfo = StorageTestHarness.Session(bad);
        badInfo.CharacterHp = 1000;
        lock (badInfo.MonsterVisibilityLock) badInfo.SpawnedMonsters[monster] = Monster;
        A.CallTo(() => stats!.Compute(badInfo)).Throws(new InvalidOperationException("one broken character"));
        combat.StartAttack(bad, Monster);
        combat.StartAttack(good, Monster);

        var start = DateTime.UtcNow.AddMilliseconds(1);
        for (var i = 0; i < 20; i++) Tick(combat, start.AddMilliseconds(100 * i));

        Swings(good).Should().BeGreaterThan(0);
    }
}
