using System.Collections.Frozen;
using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Serilog;

namespace Navislamia.Game.Services;

public class ItemMatchCatalog : IItemMatchCatalog
{
    private readonly ILogger _logger = Log.ForContext<ItemMatchCatalog>();
    private readonly FrozenDictionary<int, ItemMatchFields> _fields;
    private readonly FrozenDictionary<int, int> _skillCards;
    private readonly Creatures.ICreatureCatalog _creatures;

    public ItemMatchCatalog(IItemResourceRepository repository, Creatures.ICreatureCatalog creatures = null)
    {
        _creatures = creatures;
        var rows = repository.GetMatchFields();
        var fields = new Dictionary<int, ItemMatchFields>(rows.Count);
        var skillCards = new Dictionary<int, int>();

        foreach (var row in rows)
        {
            fields[row.Id] = row;
            if (row.Group == ItemGroup.Skillcard && row.SkillId > 0)
            {
                var skillId = (int)row.SkillId;
                // Keep the lowest item code per skill (canonical base card e.g. 504003 over pre-enhanced/event copies).
                if (!skillCards.TryGetValue(skillId, out var existing) || row.Id < existing)
                {
                    skillCards[skillId] = row.Id;
                }
            }
        }

        _fields = fields.ToFrozenDictionary();
        _skillCards = skillCards.ToFrozenDictionary();
        _logger.Debug("Loaded the crafting match fields of {count} item resources", _fields.Count);
    }

    public bool TryGetFields(long resourceId, out ItemMatchFields fields)
    {
        return _fields.TryGetValue((int)resourceId, out fields);
    }

    public int CardDurability(int enhance) => _creatures?.Enhance(enhance).CardDurability ?? 0;

    public bool TryGetSkillCardForSkill(int skillId, out int itemResourceId)
    {
        return _skillCards.TryGetValue(skillId, out itemResourceId);
    }
}
