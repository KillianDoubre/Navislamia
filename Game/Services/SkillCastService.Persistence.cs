using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;

namespace Navislamia.Game.Services;

public partial class SkillCastService
{
    public async Task RestoreBuffsAsync(GameClient client)
    {
        if (_buffPersistence is null) return;
        var info = client.ConnectionInfo;
        var rows = await _buffPersistence.LoadAsync(info.CharacterHandle);
        var now = ServerClock.Now; var utc = DateTime.UtcNow;
        lock (info.BuffLock)
        {
            info.ActiveBuffs.Clear(); info.ActiveAuras.Clear(); info.StoredSummonBuffs.Clear();
            foreach (var row in rows)
            {
                if (row.SummonCardId == 0 && row.StateId == 0 && row.Infinite
                    && _catalog.TryGet(row.SkillId, out var aura) && aura.Kind == SkillCastKind.Aura
                    && (_stateCatalog.GetRule(aura.StateId).TimeType
                        & DataAccess.Entities.Enums.StateTimeType.EraseOnLogout) == 0)
                { info.ActiveAuras[AuraToggle.Group(aura)] = row.SkillId; continue; }
                var state = BuffPersistenceRules.Restore(row, _stateCatalog, now, utc, ++info.NextStateHandle);
                if (state is null) continue;
                if (row.SummonCardId == 0)
                {
                    info.ActiveBuffs.Add(state.Value);
                    if (row.Infinite && _catalog.TryGet(row.SkillId, out var skill) && skill.Kind == SkillCastKind.Aura)
                        info.ActiveAuras[AuraToggle.Group(skill)] = row.SkillId;
                }
                else if (row.SummonCardId is > 0 and <= uint.MaxValue)
                {
                    var card = (uint)row.SummonCardId;
                    if (!info.StoredSummonBuffs.TryGetValue(card, out var states))
                        info.StoredSummonBuffs[card] = states = new List<ActiveBuff>();
                    states.Add(state.Value);
                }
            }
        }
        _statService.RefreshBuffs(info);
        RestoreCoolTimes(info, await _buffPersistence.LoadCoolTimesAsync(info.CharacterHandle));
    }

    /// <summary>
    /// <c>DB_Login</c>: a cool time saved in ticks runs on from the login. Leaving for the lobby would otherwise make every
    /// spell and potion ready again.
    /// </summary>
    private static void RestoreCoolTimes(ConnectionInfo info, CharacterCoolTimeEntity[] rows)
    {
        var now = ServerClock.Now;
        lock (info.CastLock) info.SkillCooldowns.Clear();
        lock (info.ItemCooldowns) info.ItemCooldowns.Clear();
        lock (info.SummonLock) info.StoredCardCooldowns.Clear();
        info.Energy.Restore((rows ?? Array.Empty<CharacterCoolTimeEntity>()).Where(row => row.Kind == CoolTimeKind.Energy)
            .Select(row => row.RemainingTicks), now);
        foreach (var row in rows ?? Array.Empty<CharacterCoolTimeEntity>())
        {
            if (row.Kind == CoolTimeKind.Energy) continue;
            var remaining = Math.Clamp(row.RemainingTicks, 0, int.MaxValue);
            if (remaining == 0) continue;
            var readyAt = unchecked(now + (uint)remaining);
            if (row.Kind == CoolTimeKind.ItemGroup)
            {
                lock (info.ItemCooldowns) info.ItemCooldowns[-row.Code] = readyAt;
            }
            else if (row.SummonCardId == 0)
            {
                lock (info.CastLock) info.SkillCooldowns[row.Code] = readyAt;
            }
            else
            {
                lock (info.SummonLock)
                {
                    if (!info.StoredCardCooldowns.TryGetValue(row.SummonCardId, out var stored))
                    {
                        info.StoredCardCooldowns[row.SummonCardId] = stored = new List<SavedCoolTime>();
                    }

                    stored.Add(new SavedCoolTime(row.Code, readyAt, (uint)Math.Clamp(row.TotalTicks, 0, uint.MaxValue)));
                }
            }
        }
    }

    private static List<CharacterCoolTimeEntity> CaptureCoolTimes(ConnectionInfo info, uint now)
    {
        var rows = new List<CharacterCoolTimeEntity>();
        void Add(CoolTimeKind kind, long card, int code, uint readyAt, uint total)
        {
            var remaining = unchecked((int)(readyAt - now));
            if (remaining <= 0) return;
            rows.Add(new CharacterCoolTimeEntity
            {
                Kind = kind, SummonCardId = card, Code = code, RemainingTicks = remaining, TotalTicks = total
            });
        }

        foreach (var left in info.Energy.Remaining(now)) Add(CoolTimeKind.Energy, 0, rows.Count, unchecked(now + (uint)left), 0);

        lock (info.CastLock)
        {
            foreach (var (skill, readyAt) in info.SkillCooldowns) Add(CoolTimeKind.Skill, 0, skill, readyAt, 0);
        }

        lock (info.ItemCooldowns)
        {
            foreach (var (group, readyAt) in info.ItemCooldowns) Add(CoolTimeKind.ItemGroup, 0, -group, readyAt, 0);
        }

        lock (info.SummonLock)
        {
            foreach (var card in info.CreatureCards.Values)
            {
                foreach (var (skill, readyAt) in card.SkillCooldowns)
                {
                    Add(CoolTimeKind.Skill, card.ItemId, skill, readyAt, card.SkillCooldownDurations.GetValueOrDefault(skill));
                }
            }

            foreach (var (card, stored) in info.StoredCardCooldowns)
            {
                foreach (var coolTime in stored)
                {
                    Add(CoolTimeKind.Skill, card, coolTime.Code, coolTime.ReadyAt, coolTime.TotalTicks);
                }
            }
        }

        return rows;
    }

    public IReadOnlyCollection<SkillListEntry> LearnedSkillEntries(ConnectionInfo info)
    {
        var now = ServerClock.Now;
        lock (info.CastLock)
        {
            return info.LearnedSkills.OrderBy(skill => skill.Key).Select(skill =>
            {
                var remaining = info.SkillCooldowns.TryGetValue(skill.Key, out var readyAt)
                    ? (uint)Math.Max(0, unchecked((int)(readyAt - now))) : 0;
                return new SkillListEntry(skill.Key, skill.Value,
                    remaining == 0 ? 0 : TotalCoolTime(info, skill.Key, skill.Value, remaining), remaining);
            }).ToArray();
        }
    }

    public Task SaveBuffsAsync(GameClient client)
    {
        if (_buffPersistence is null) return Task.CompletedTask;
        var info = client.ConnectionInfo; var now = ServerClock.Now; var utc = DateTime.UtcNow;
        var rows = new List<CharacterStateEntity>();
        void Capture(IEnumerable<ActiveBuff> states, long card)
        {
            foreach (var state in states)
                // An event's state is given at each entry, by the event: kept here, it would outlive it.
                if ((card != 0 || state.EndTick != uint.MaxValue || _worldEvents?.IsEventState(state.StateId) != true)
                    && BuffPersistenceRules.Capture(state, card, _stateCatalog, now, utc) is { } row) rows.Add(row);
        }
        lock (info.BuffLock)
        {
            Capture(info.ActiveBuffs, 0);
            foreach (var skillId in info.ActiveAuras.Values)
                if (!info.ActiveBuffs.Any(s => s.SkillId == skillId && !s.AuraProjection)
                    && _catalog.TryGet(skillId, out var aura)
                    && (_stateCatalog.GetRule(aura.StateId).TimeType
                        & DataAccess.Entities.Enums.StateTimeType.EraseOnLogout) == 0)
                    rows.Add(new CharacterStateEntity { StateId = 0, SkillId = skillId, Infinite = true, SavedAtUtc = utc });
            foreach (var (card, states) in info.StoredSummonBuffs) Capture(states, card);
        }
        foreach (var summon in info.Summons)
            if (summon.Entry.CardHandle != 0)
                lock (summon.BuffLock) Capture(summon.ActiveBuffs, summon.Entry.CardHandle);
        return _buffPersistence.SaveAsync(info.CharacterHandle, rows, CaptureCoolTimes(info, now));
    }

    public void SynchronizeBuffs(GameClient client)
    {
        foreach (var packet in CompanionFrames.States(client.ConnectionInfo)) client.Connection.Send(packet);
        if (client.ConnectionInfo.Energy.Count > 0) EnergyCounter.Publish(client);
    }
}
