using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using FluentAssertions;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>The stats of the states whose columns are not plain <c>(mask, base, per level)</c> triplets.</summary>
[TestFixture]
public class StateMechanicsTests
{
    private static IReadOnlyList<StateEffectTemplate> Templates(int state, int effect, string values)
    {
        var array = new decimal[20];
        foreach (var pair in values.Split(' ', System.StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split(':')))
            array[int.Parse(pair[0])] = decimal.Parse(pair[1], CultureInfo.InvariantCulture);
        return StateCatalog.BuildTemplates(new StateEffectFields(state, effect, array));
    }

    [Test]
    public void Shield_and_synced_amplifiers_decode_like_the_plain_ones()
    {
        Templates(12611, StateCatalog.ShieldParamAmp, "0:131072 2:0.018").Should().NotBeEmpty();
        Templates(147013, StateCatalog.SyncedParamAmp, "0:384 1:0.92 2:0.03").Should().HaveCount(2);
    }

    // The nightmare, both stone curses, both ices, hiding, the congestion, the card hunter, the squall.
    [TestCase(13601, 0, "0:-5 1:-2", "MagicDefence:-9")]
    [TestCase(6012, 0, "0:-0.5 2:0.1 3:0.1", "HpRegenStop:1 MpRegenStop:1 Defence%:-0.5 MagicDefence%:0.3")]
    [TestCase(6019, 0, "", "HpRegenStop:1 MpRegenStop:1")]
    [TestCase(6009, 0, "0:0.2 2:0.4", "Defence%:0.2 MagicDefence%:0.4")]
    [TestCase(314113, 0, "0:0.2", "Defence%:0.2")]
    [TestCase(6016, 0, "0:-0.7 1:0.05", "MoveSpeed%:-0.6")] [TestCase(201084, 0, "0:0.1", "MoveSpeed%:0.1")]
    [TestCase(163420, 0, "0:0.1 3:0.1", "AttackPointRight%:0.1 AttackSpeed%:0.2")]
    [TestCase(2051, 0, "0:3", "CreatureCardChance:3")] [TestCase(12678, 0, "2:0.5", "AttackSpeed%:0.5")]
    [TestCase(6006, 0, "0:1 1:1", "")]
    // The drains that stop the regeneration, the control states, the forms.
    [TestCase(1, 40, "12:1", "HpRegenStop:1")] [TestCase(1, 40, "13:1", "MpRegenStop:1")] [TestCase(1, 40, "0:9", "")]
    [TestCase(1, 82, "6:100 9:0.1 10:20 12:0.3", "MaxHp:-100 MaxHp%:-0.2 MaxMp:-20 MaxMp%:-0.3")]
    [TestCase(1, 114, "0:140 4:0.2 5:0.05 6:0.4", "FixedMoveSpeed:140 MaxHp%:0.3 MaxMp%:0.4")]
    public void Every_coded_state_moves_the_stats_its_code_names(int state, int effect, string values, string expected)
    {
        const int level = 2;
        string.Join(' ', Templates(state, effect, values).Select(t => t.Target + (t.IsPercent ? "%" : "") + ":"
            + System.Math.Round(t.Base + t.PerLevel * level, 3).ToString(CultureInfo.InvariantCulture))).Should().Be(expected);
    }

    [Test]
    public void A_transformation_reads_two_triplets_over_the_second_mask() =>
        Templates(1, 104, "6:1 7:10 8:2 9:2 10:5").Should().HaveCount(2);
}
