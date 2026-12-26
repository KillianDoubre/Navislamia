using System.Buffers.Binary;
using System.Linq;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.LoadTest;
using NUnit.Framework;

namespace Tests.Tools;

/// <summary>
/// The spells and gestures of the load test bots: what they send is read back with the server's own readers, and what
/// they read is written with the server's own builders.
/// </summary>
[TestFixture]
public class LoadTestActionsTests
{
    [Test]
    public void The_server_reads_the_spell_a_bot_casts()
    {
        GameActionPackets.TryReadSkill(Frames.SkillFrame(3011, 5, 9, 100, 200, 4), out var skill).Should().BeTrue();
        skill.Should().Be(new GameActionPackets.SkillRequest(3011, 5, 9, 100, 200, 0, 0, 4));
    }

    [Test]
    public void The_bags_of_two_bots_differ_and_come_back_the_same()
    {
        var categories = Enumerable.Range(0, 40).Select(c => Enumerable.Range(1, 100)
            .Select(i => new BagFiller.Candidate(c * 1000 + i, c % 4 == 0 ? 60 : 1, ItemBaseType.Etc, ItemType.Etc, c % 2 == 0, 0)).ToArray()).ToList();

        var bags = Enumerable.Range(1, 50).Select(bot => BagFiller.Compose(bot, 7300, 200, categories)).ToList();

        bags.Should().OnlyContain(bag => bag.Count >= 100 && bag.Count <= 300);
        bags.Average(bag => bag.Count).Should().BeInRange(170, 230);
        bags.Should().OnlyContain(bag => bag.Select(i => i.Item.Code).Distinct().Count() == bag.Count);
        bags.Should().OnlyContain(bag => bag.Sum(i => i.Item.Weight * i.Count) <= 400, "a heavier bag would slow the walk");
        bags.Should().OnlyContain(bag => bag.Where(i => i.Item.Single).All(i => i.Count == 1));
        bags[0].Select(i => i.Item.Code).Intersect(bags[1].Select(i => i.Item.Code)).Count().Should().BeLessThan(50);
        BagFiller.Compose(1, 7300, 200, categories).Should().Equal(bags[0]);
        BagFiller.Compose(1, 7300, 1000, categories, double.PositiveInfinity).Count.Should().BeInRange(500, 1500,
            "the loading test asks for a bag nobody could walk with");
    }

    [TestCase("entry-bare", false, 0)]
    [TestCase("entry-worn", true, 0)]
    [TestCase("entry-heavy", true, 500)]
    public void The_loading_presets_only_differ_by_what_the_characters_own(string preset, bool worn, int bag)
    {
        var options = LoadOptions.Parse(new[] { preset });
        (options.Command, options.Reload, options.Actions, options.Prefix).Should().Be(("run", true, false, "entry"));
        (options.Worn, options.Bag).Should().Be((worn, bag));
        LoadOptions.Parse(new[] { "entry-heavy", "--bag", "1500" }).Bag.Should().Be(1500);
    }

    [Test]
    public void The_server_reads_what_a_bot_does_with_its_items()
    {
        GameActionPackets.TryReadPutonItem(Frames.PutOnFrame(24, 77), out var on).Should().BeTrue();
        ((int)on.Position, on.ItemHandle, on.TargetHandle).Should().Be((24, 77u, 0u));
        GameActionPackets.TryReadPutoffItem(Frames.PutOffFrame(2), out var off).Should().BeTrue();
        ((int)off.Position, off.TargetHandle).Should().Be((2, 0u));
        GameActionPackets.TryReadUseItem(Frames.UseItemFrame(77, 5), out var use).Should().BeTrue();
        (use.ItemHandle, use.TargetHandle).Should().Be((77u, 5u));
        GameActionPackets.TryReadDropItem(Frames.DropFrame(77, 3), out var drop).Should().BeTrue();
        (drop.ItemHandle, (long)drop.Count).Should().Be((77u, 3L));
        GameActionPackets.TryReadTakeItem(Frames.TakeFrame(5, 78), out var taker, out var taken).Should().BeTrue();
        (taker, taken).Should().Be((5u, 78u));
        GameActionPackets.TryReadArrangeItem(Frames.SortBagFrame(), out var storage).Should().BeTrue();
        storage.Should().BeFalse();
        GameActionPackets.TryReadChangeItemPosition(Frames.MoveItemFrame(77, 78), out var move).Should().BeTrue();
        (move.IsStorage, move.ItemHandle1, move.ItemHandle2).Should().Be((false, 77u, 78u));
        GameActionPackets.TryReadEraseItem(Frames.EraseFrame(new[] { (77u, 1L), (78u, 20L) }), out var erased).Should().BeTrue();
        erased.Select(e => (e.ItemHandle, e.Count)).Should().Equal((77u, 1L), (78u, 20L));
        Frames.SwapSetFrame().Should().HaveCount(7);
    }

    [Test]
    public void The_server_reads_the_other_gestures_of_a_bot()
    {
        GameActionPackets.TryReadEmotion(Frames.EmotionFrame(6), out var emotion).Should().BeTrue();
        emotion.Should().Be(6);
        GameActionPackets.TryReadGetRegionInfo(Frames.RegionInfoFrame(10, 20), out var region).Should().BeTrue();
        (region.X, region.Y).Should().Be((10f, 20f));
        GameActionPackets.ReadTargetHandle(Frames.TargetFrame(9)).Should().Be(9);
        GameNpcDialogPackets.TryReadContact(Frames.ContactFrame(9), out var npc).Should().BeTrue();
        npc.Should().Be(9);

        // HandleRegionUpdate reads x, y and z at 11, 15 and 19.
        var update = Frames.RegionUpdateFrame(1, 10, 20, true);
        update.Should().HaveCount(24);
        (Frames.F32(update, 11), Frames.F32(update, 15)).Should().Be((10f, 20f));

        // HandleChatRequest: target[21] @7, count @29, type @30, message @31.
        var whisper = Frames.WhisperFrame("Heavy002", "psst");
        Frames.ReadAscii(whisper.AsSpan(7, 21)).Should().Be("Heavy002");
        (whisper[29], whisper[30], Frames.ReadAscii(whisper.AsSpan(31))).Should().Be(((byte)5, Frames.WhisperChatType, "psst"));
    }

    [Test]
    public void The_server_reads_the_trade_of_a_bot()
    {
        var offer = Frames.TradeFrame(9, Frames.TradeAddItem, new ItemRecord(77, 601001, 77, 200, -1, 1), 2);
        PlayerTradePackets.TryRead(offer, out var trade).Should().BeTrue();
        trade.Should().Be(new PlayerTradePackets.TradeRequest(9, TradeMode.AddItem, 77, 2));
        (Frames.TradeRequest, Frames.TradeAccept, Frames.TradeBegin, Frames.TradeCancel, Frames.TradeReject, Frames.TradeFreeze,
                Frames.TradeConfirm, Frames.TradeProcess)
            .Should().Be(((byte)TradeMode.Request, (byte)TradeMode.Accept, (byte)TradeMode.Begin, (byte)TradeMode.Cancel,
                (byte)TradeMode.Reject, (byte)TradeMode.Freeze, (byte)TradeMode.Confirm, (byte)TradeMode.Process));
    }

    [Test]
    public void A_bot_reads_a_cast_its_refusal_and_its_hits()
    {
        var refused = Frames.SkillEventOf(GameSkillPackets.BuildSkill(3011, 1, 5, 9, 0, 0, 0, 0, SkillPacketType.Casting, 0, 0, 100, 40,
            errorCode: (ushort)ResultCode.TooFar));
        (refused.Skill, refused.Caster, refused.Stage, refused.CasterMp, refused.Error)
            .Should().Be((3011, 5u, Frames.Casting, 40, (ushort)2));

        var fired = Frames.SkillEventOf(GameSkillPackets.BuildSkill(63003, 1, 5, 9, 0, 0, 0, 0, SkillPacketType.Fire, 0, 12, 100, 28,
            hits: new[] { new SkillHit(SkillHitType.MagicDamage, 9, 0, 300), new SkillHit(SkillHitType.AddHp, 5, 90, 10) }));
        (fired.Stage, fired.Error).Should().Be((Frames.Fire, (ushort)0));
        fired.Hits.Should().Equal(((byte)1, 9u, 0), ((byte)20, 5u, 90));
    }

    [Test]
    public void A_bot_reads_its_bag_and_its_skills()
    {
        var item = new ItemEntity { Id = 77, ItemResourceId = 601001, Amount = 200, Idx = 4, WearInfo = ItemWearType.None };
        Frames.ItemsOf(GameCharacterPackets.BuildInventory(new[] { item }).Single())
            .Should().Equal(new ItemRecord(77, 601001, 77, 200, -1, 4));
        Frames.ErasedOf(GameCharacterPackets.BuildEraseItem(new[] { (77u, 3L) })).Should().Equal((77u, 3L));

        var skills = GameCharacterPackets.BuildSkillList(5, new[] { new SkillListEntry(3011, 7, 80, 25) });
        Frames.U32(skills, 7).Should().Be(5);
        Frames.SkillsOf(skills).Should().Equal((3011, (byte)7, 25u));

        var regeneration = GameStatPackets.BuildRegenHpMp(5, 1, 2, 90, 40);
        (Frames.Id(regeneration), Frames.I32(regeneration, 23)).Should().Be((Frames.Regeneration, 40));
        Frames.I64(GameCharacterPackets.BuildUpdateItemCount(77, 12), 11).Should().Be(12);
        GameCharacterPackets.BuildDropResult(77, true)[11].Should().Be(1);
    }

    [Test]
    public void Every_race_has_a_fighter_and_a_caster()
    {
        foreach (var race in new[] { 3, 4, 5 })
        {
            var (fighter, caster) = (Kit.For(race, 1), Kit.For(race, 2));
            (fighter.Race, fighter.Caster, caster.Race, caster.Caster).Should().Be((race, false, race, true));
            new[] { fighter, caster }.Should().OnlyContain(k => k.Spells.Any(s => s.Use == SpellUse.Strike) && k.Spells.Any(s => s.Use != SpellUse.Strike));
        }
    }

    [TestCase("System.Threading.LowLevelLifoSemaphore.WaitForSignal(int32)", true)]
    [TestCase("System.Threading.Thread.Sleep(int32)", true)]
    [TestCase("System.Threading.LowLevelLifoSemaphore.MaybeWakeWaiterSlow(value class Counts)", false)]
    [TestCase("System.Threading.Monitor.Enter_Slowpath(class System.Object)", false)]
    [TestCase("Navislamia.Game.Network.Connection.Send(unsigned int8[])", false)]
    public void A_sleeping_thread_is_not_cpu_time(string leaf, bool parked) => CpuProfiler.IsParked(leaf).Should().Be(parked);

    [Test]
    public void The_hold_is_measured_apart_from_the_ramp()
    {
        var recorder = new Recorder();
        recorder.Record(500);
        recorder.MarkHold();
        recorder.Record(1);
        recorder.Record(3);

        recorder.Hold().Should().Be(new Summary(2, 1, 3, 3, 3));
        recorder.Drain().Count.Should().Be(3);
        recorder.Hold().Count.Should().Be(0);
    }
}
