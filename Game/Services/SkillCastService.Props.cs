using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Props;

namespace Navislamia.Game.Services;

/// <summary>The cast that uses a prop of the field.</summary>
public partial class SkillCastService
{
    /// <summary>
    /// Carries out a prop's script. Validation has already resolved the prop and proven the action is
    /// supported, so this only has to move the player.
    /// </summary>
    private void ActivateProp(GameClient client, long instanceId)
    {
        if (!TryGetPropTemplate(instanceId, out var template))
        {
            return;
        }

        // UseProp: a use taken first (a prop gone or used up meanwhile does nothing), the drops and the script.
        if (_propUse is not null && _fieldPropCatalog.TryGetInstance(instanceId, out _)
            && !_propUse.Use(client, instanceId, template))
        {
            return;
        }

        var action = template.Action;

        // A Vulcanus floor gate opens its window on the gate's own handle.
        if (action.Kind == PropActionKind.EnterOtherInstanceDungeon)
        {
            _dungeons?.ShowFloorWindow(client, PropHandle(client, instanceId), action);
            return;
        }

        if (_dungeons is not null && Dungeons.DungeonService.Handles(action.Kind))
        {
            _ = ActivateDungeonAsync(client, action);
            return;
        }

        if (action.OpenWorldOnly && client.ConnectionInfo.Layer != 0)
        {
            return;
        }

        switch (action.Kind)
        {
            case PropActionKind.DonationAltar:
                client.Connection.Send(GameNpcDialogPackets.BuildDialog(PropHandle(client, instanceId), "DONATION", string.Empty,
                    Array.Empty<Navislamia.Configuration.Options.NpcDialogMenuEntry>(), DonationAltarDialogType));
                _ = _donationRewards?.GiveAsync(client, PropHandle(client, instanceId));
                break;

            case PropActionKind.DungeonStone:
                _ = _dungeons?.ShowStoneAsync(client, PropHandle(client, instanceId), action.DungeonId);
                break;

            case PropActionKind.TacticalPosition:
                _ = TakePostAsync(client, action);
                break;

            case PropActionKind.StoredPosition:
                _warpService.Warp(client, client.ConnectionInfo.RespawnX, client.ConnectionInfo.RespawnY,
                    client.ConnectionInfo.RespawnLayer);
                break;

            case PropActionKind.CommonWarpGate:
            case PropActionKind.RunTeleport:
                // The reference scatters arrivals so a crowd does not stack on one point.
                _warpService.Warp(client,
                    action.X + Random.Shared.Next(0, 11),
                    action.Y + Random.Shared.Next(0, 11));
                break;

            case PropActionKind.HuntaholicLobby:
                _huntaholic?.ShowLobbyWindow(client, PropHandle(client, instanceId));
                break;

            case PropActionKind.EnterDungeon:
            case PropActionKind.ExitDungeon:
                if (_fieldPropCatalog.TryGetDungeonStart(action.DungeonId, out var x, out var y))
                {
                    _warpService.Warp(client, x, y);
                }

                break;
        }
    }

    /// <summary><c>TS_SC_DIALOG::TYPE_DONATION_PROP</c>.</summary>
    private const int DonationAltarDialogType = 2;

    /// <summary>The handle this client knows a prop by.</summary>
    private static uint PropHandle(GameClient client, long instanceId)
    {
        lock (client.ConnectionInfo.PropVisibilityLock)
        {
            return client.ConnectionInfo.SpawnedProps.GetValueOrDefault(instanceId);
        }
    }

    private async Task TakePostAsync(GameClient client, PropAction action)
    {
        if (_dungeons is null) return;
        var result = await _dungeons.TakePostAsync(client, action.DungeonId, action.X);
        if (result != ResultCode.Success) client.SendResult(400, (ushort)result);
    }

    private async Task ActivateDungeonAsync(GameClient client, PropAction action)
    {
        var result = await _dungeons.ConfirmAsync(client, action);
        if (result != ResultCode.Success) client.SendResult(400, (ushort)result);
    }

    /// <summary>
    /// Resolves the cast target to a prop this client can see, and applies the reference server's
    /// FieldProp::IsUsable checks.
    /// </summary>
    private bool TryValidateProp(ConnectionInfo info, GameActionPackets.SkillRequest request, SkillCastKind kind,
        out long instanceId, out ResultCode error)
    {
        if (!info.TryResolveProp(request.Target, out instanceId)
            || !TryGetPropTemplate(instanceId, out var template))
        {
            error = ResultCode.NotExist;
            return false;
        }

        // A healing prop has no script: its skill is the effect (REGION_HEAL_BY_FIELD_PROP and friends), either a
        // dynamic prop created on this layer (HuntaHolic) or a static world healing prop (Deathmatch 126001 / 64815).
        if (kind == SkillCastKind.PropHeal
            && (_dynamicProps is null || !_dynamicProps.TryGet(instanceId, out _))
            && !_fieldPropCatalog.TryGetInstance(instanceId, out _))
        {
            error = ResultCode.NotActable;
            return false;
        }

        if (template.ActivateSkillId != request.SkillId
            || !FieldPropUsage.IsUsable(template, info, conditionsJudgedElsewhere: _propUse is not null)
            || _propUse is not null && !_propUse.IsPresent(instanceId)
            || (kind != SkillCastKind.PropHeal && !FieldPropUsage.CanAct(template, _fieldPropCatalog)
                && !(_dungeons is not null && Dungeons.DungeonService.Handles(template.Action.Kind))
                && _propUse?.HasEffects(template) != true))
        {
            error = ResultCode.NotActable;
            return false;
        }

        error = ResultCode.Success;
        return true;
    }

    private bool TryGetPropTemplate(long instanceId, out FieldPropTemplate template)
    {
        if (_fieldPropCatalog.TryGetInstance(instanceId, out var instance))
        {
            return _fieldPropCatalog.TryGetTemplate(instance.PropId, out template);
        }

        if (_dynamicProps is not null && _dynamicProps.TryGet(instanceId, out var dynamic))
        {
            template = dynamic.Template;
            return true;
        }

        template = default;
        return false;
    }
}
