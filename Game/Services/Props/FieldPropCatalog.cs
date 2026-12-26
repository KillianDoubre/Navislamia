using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Serilog;

namespace Navislamia.Game.Services.Props;

public readonly record struct PropActivation(int Condition, int Value1, int Value2);

/// <summary>A drop slot of a prop (<c>drop_info</c>): a negative item is a drop group.</summary>
public readonly record struct PropDrop(int ItemId, int Ratio, int CountMin, int CountMax, int LevelMin, int LevelMax);

/// <summary>
/// What the official <c>StructFieldProp</c> and <c>FieldPropManager</c> do with a prop beyond its activation: how many
/// uses, how long until it returns, how long it stays, what it gives and the Lua it runs.
/// </summary>
public sealed record PropRules(int UseCount, uint RegenTicks, uint LifeTicks, PropDrop[] Drops, string LuaScript)
{
    public static readonly PropRules None = new(0, 0, 0, Array.Empty<PropDrop>(), string.Empty);

    /// <summary>Whether the prop comes and goes, which only a tracked state can tell.</summary>
    public bool IsTracked => UseCount > 0 || RegenTicks > 0 || LifeTicks > 0;
}

public readonly record struct FieldPropTemplate(
    int Id,
    int ActivateSkillId,
    int CastingTime,
    int MinLevel,
    int MaxLevel,
    int Limit,
    int LimitJobId,
    PropAction Action,
    PropActivation[] Activations,
    PropRules Rules = null)
{
    public PropRules RulesOrNone => Rules ?? PropRules.None;
}

public readonly record struct FieldPropInstance(
    long InstanceId,
    int PropId,
    float X,
    float Y,
    float ZOffset,
    float RotateX,
    float RotateY,
    float RotateZ,
    float ScaleX,
    float ScaleY,
    float ScaleZ);

public interface IFieldPropCatalog
{
    /// <summary>
    /// Every prop in the world. A prop's <c>InstanceId</c> is its index here, which is what lets
    /// <c>FieldPropService</c> resolve one in O(1) without a second dictionary.
    /// </summary>
    IReadOnlyList<FieldPropInstance> Instances { get; }
    bool TryGetInstance(long instanceId, out FieldPropInstance instance);
    bool TryGetTemplate(int propId, out FieldPropTemplate template);
    bool TryGetDungeonStart(int dungeonId, out int x, out int y);
}

/// <summary>
/// The field props of the world, frozen at startup like the monster drop catalog. Positions come
/// from the Epic 7.3 client's own map files through tools/Export-FieldProps; the database has none.
/// </summary>
public class FieldPropCatalog : IFieldPropCatalog
{
    private static readonly PropActivation[] NoActivations = Array.Empty<PropActivation>();

    private readonly ILogger _logger = Log.ForContext<FieldPropCatalog>();
    private readonly FrozenDictionary<int, FieldPropTemplate> _templates;
    private readonly FrozenDictionary<int, (int X, int Y)> _dungeons;
    private readonly int _localFlag;

    public IReadOnlyList<FieldPropInstance> Instances { get; }

    public FieldPropCatalog(IOptions<FieldPropOptions> options, IOptions<GameRuleOptions> rules = null)
        : this(options.Value, rules?.Value?.LocalFlag ?? new GameRuleOptions().LocalFlag)
    {
    }

    /// <param name="localFlag">The server's country bit: a prop whose template excludes it is not placed.</param>
    public FieldPropCatalog(FieldPropOptions options, int localFlag = 1)
    {
        _localFlag = localFlag;
        _templates = options.Templates.ToFrozenDictionary(
            template => template.Id,
            template => Resolve(template));

        _dungeons = options.Dungeons.ToFrozenDictionary(
            dungeon => dungeon.Id,
            dungeon => (dungeon.X, dungeon.Y));

        Instances = BuildInstances(options);
        var usable = Instances.Count(instance =>
            _templates[instance.PropId].Action.Kind != PropActionKind.None);

        _logger.Debug("Loaded {props} field props over {templates} templates, {usable} teleporting",
            Instances.Count, _templates.Count, usable);
    }

    /// <summary>
    /// The template, with its action from the 9.4 script — or from the Epic 7 one when only that one names an action
    /// this server carries out; any other Epic 7 script is Lua, run by <c>UseProp</c>. Never both: the Vulcanus gate
    /// opened two confirmation windows, and the second one cancelled the first.
    /// </summary>
    private static FieldPropTemplate Resolve(FieldPropTemplateOptions template)
    {
        var action = PropScript.Parse(template.Script);
        var lua = template.LuaScript ?? string.Empty;
        if (action.Kind == PropActionKind.None && lua.Length > 0) action = PropScript.Parse(lua);
        if (action.Kind != PropActionKind.None) lua = string.Empty;

        return new FieldPropTemplate(
                template.Id,
                template.ActivateSkillId,
                template.CastingTime,
                template.MinLevel,
                template.MaxLevel,
                template.Limit,
                template.LimitJobId,
                action,
                template.Activations.Count == 0
                    ? NoActivations
                    : template.Activations
                        .Select(activation => new PropActivation(
                            activation.Condition, activation.Value1, activation.Value2))
                        .ToArray(),
                new PropRules(template.UseCount, (uint)Math.Max(0, template.RegenTime), (uint)Math.Max(0, template.LifeTime),
                    template.Drops.Select(drop => new PropDrop(drop.ItemId, drop.Ratio, drop.CountMin, drop.CountMax,
                        drop.LevelMin, drop.LevelMax)).ToArray(),
                    lua));
    }

    // FieldPropManager::RegisterFieldProp: a prop whose local_flag excludes this country is not placed. Filtered before the
    // numbering, since an instance id is its position (TryGetInstance).
    private FieldPropInstance[] BuildInstances(FieldPropOptions options)
    {
        var excluded = options.Templates.Where(t => (t.LocalFlag & _localFlag) != 0).Select(t => t.Id).ToHashSet();
        return options.Spawns
            .Where(spawn => _templates.ContainsKey(spawn.PropId) && !excluded.Contains(spawn.PropId))
            .Select((spawn, index) => new FieldPropInstance(
            index,
            spawn.PropId,
            spawn.X,
            spawn.Y,
            spawn.ZOffset,
            spawn.RotateX,
            spawn.RotateY,
            spawn.RotateZ,
            spawn.ScaleX,
            spawn.ScaleY,
            spawn.ScaleZ))
            .ToArray();
    }

    public bool TryGetInstance(long instanceId, out FieldPropInstance instance)
    {
        if (instanceId >= 0 && instanceId < Instances.Count)
        {
            instance = Instances[(int)instanceId];
            return true;
        }

        instance = default;
        return false;
    }

    public bool TryGetTemplate(int propId, out FieldPropTemplate template) =>
        _templates.TryGetValue(propId, out template);

    public bool TryGetDungeonStart(int dungeonId, out int x, out int y)
    {
        if (_dungeons.TryGetValue(dungeonId, out var position))
        {
            (x, y) = position;
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }
}
