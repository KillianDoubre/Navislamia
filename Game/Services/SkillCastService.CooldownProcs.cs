using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Combat;

namespace Navislamia.Game.Services;

public partial class SkillCastService
{
    /// <summary>
    /// <c>StructCooldownProc::Proc</c> then <c>StructCreature::AddRemainCoolTime</c> on the proc's owner, a player or a
    /// summon: each targeted skill still cooling gets <c>inc</c> seconds more (or less), and the changed skills go to
    /// the client in one <c>TS_SC_SKILL_LIST</c> (403) with their cool time left.
    /// </summary>
    public void ApplyCooldownProc(CombatActor owner, CooldownProc proc)
    {
        if (owner.Owner is null || owner.IsMonster) return;
        var now = ServerClock.Now;
        var changed = new List<SkillListEntry>();
        var info = owner.Owner.ConnectionInfo;

        if (owner.IsSummon)
        {
            lock (info.SummonLock)
            {
                var card = info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == owner.SummonHandle);
                if (card is null) return;
                Shift(card.SkillCooldowns, card.Skills, ruling: false,
                    (id, level, remain) => new SkillListEntry(id, level, card.SkillCooldownDurations.GetValueOrDefault(id), remain));
            }
        }
        else
        {
            lock (info.CastLock)
            {
                // AddRemainCoolTime leaves out Ruler of Time while it is the skill being cast.
                var ruling = info.PendingCast?.Request.SkillId == CooldownProcs.RulerOfTime;
                Shift(info.SkillCooldowns, info.LearnedSkills, ruling,
                    (id, level, remain) => new SkillListEntry(id, level, TotalCoolTime(info, id, level, remain), remain));
            }
        }

        if (changed.Count > 0)
        {
            owner.Owner.Connection.Send(GameCharacterPackets.BuildSkillList(owner.Handle, changed));
        }

        void Shift(Dictionary<int, uint> cooldowns, IReadOnlyDictionary<int, byte> learned, bool ruling,
            Func<int, byte, uint, SkillListEntry> entry)
        {
            if (proc.AllSkills)
            {
                foreach (var id in cooldowns.Keys.ToArray())
                {
                    if (id == CooldownProcs.Grace || ruling && id == CooldownProcs.RulerOfTime) continue;
                    One(id, proc.Inc);
                }
            }

            // skill_id < 0 is the all-skill call; a named one must be learned (GetSkillUID() > 0) and is never Grace.
            if (proc.SkillId1 > 0) One(proc.SkillId1, proc.Inc1);
            if (proc.SkillId2 > 0) One(proc.SkillId2, proc.Inc2);

            void One(int id, int inc)
            {
                if (id == CooldownProcs.Grace || !learned.TryGetValue(id, out var level) || level == 0
                    || !cooldowns.TryGetValue(id, out var readyAt) || unchecked((int)(readyAt - now)) <= 0) return;
                var shifted = CooldownProcs.Shift(now, readyAt, inc);
                if (shifted is { } ready) cooldowns[id] = ready;
                else cooldowns.Remove(id);
                var remain = shifted is { } r ? (uint)unchecked((int)(r - now)) : 0u;
                changed.RemoveAll(e => e.SkillId == id);
                changed.Add(entry(id, level, remain));
            }
        }
    }

    private uint TotalCoolTime(ConnectionInfo info, int skillId, byte level, uint remain) =>
        TryGetOwn(info, skillId, out var fields) ? Math.Max(BuffCurve.CooldownTicks(fields, level), remain) : remain;

    /// <summary>
    /// Clears every skill cooldown of <paramref name="client"/> and of every creature card they own, and sends
    /// <c>TS_SC_SKILL_LIST</c> (403) updates with <c>remain = 0</c> so the client unlocks them immediately.
    /// </summary>
    public (int PlayerSkills, int PetSkills) ResetCooldowns(GameClient client)
    {
        var info = client.ConnectionInfo;
        var now = ServerClock.Now;

        int[] playerIds;
        var activePlayerCount = 0;
        lock (info.CastLock)
        {
            playerIds = info.SkillCooldowns.Keys.ToArray();
            foreach (var readyAt in info.SkillCooldowns.Values)
            {
                if (unchecked((int)(readyAt - now)) > 0) activePlayerCount++;
            }

            info.SkillCooldowns.Clear();
        }

        if (playerIds.Length > 0 && info.CharacterHandle != 0)
        {
            var playerEntries = new List<SkillListEntry>(playerIds.Length);
            foreach (var id in playerIds)
            {
                var level = info.LearnedSkills.GetValueOrDefault(id);
                if (level == 0) level = Belt.BeltRules.EffectiveSkillLevel(info, id);
                if (level == 0) continue;
                playerEntries.Add(new SkillListEntry(id, level, TotalCoolTime(info, id, level, 0), 0));
            }

            if (playerEntries.Count > 0)
            {
                client.Connection.Send(GameCharacterPackets.BuildSkillList(info.CharacterHandle, playerEntries));
            }
        }

        var petPackets = new List<(uint Handle, SkillListEntry[] Entries)>();
        var activePetCount = 0;
        lock (info.SummonLock)
        {
            foreach (var card in info.CreatureCards.Values)
            {
                var hadCommon = card.CommonSkillReady != 0 && unchecked((int)(card.CommonSkillReady - now)) > 0;
                if (card.SkillCooldowns.Count == 0 && !hadCommon) continue;

                var entries = new List<SkillListEntry>(card.SkillCooldowns.Count);
                foreach (var (id, readyAt) in card.SkillCooldowns)
                {
                    if (unchecked((int)(readyAt - now)) > 0) activePetCount++;
                    if (!card.Skills.TryGetValue(id, out var level) || level == 0) continue;
                    entries.Add(new SkillListEntry(id, level, card.SkillCooldownDurations.GetValueOrDefault(id), 0));
                }

                card.SkillCooldowns.Clear();
                card.SkillCooldownDurations.Clear();
                card.CommonSkillReady = 0;

                if (card.SummonHandle != 0 && entries.Count > 0)
                {
                    petPackets.Add((card.SummonHandle, entries.ToArray()));
                }
            }
        }

        foreach (var (handle, entries) in petPackets)
        {
            client.Connection.Send(GameCharacterPackets.BuildSkillList(handle, entries));
        }

        return (activePlayerCount, activePetCount);
    }
}
