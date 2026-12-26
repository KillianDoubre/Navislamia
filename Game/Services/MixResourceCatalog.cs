using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Serilog;

namespace Navislamia.Game.Services;

public class MixResourceCatalog : IMixResourceCatalog
{
    private readonly ILogger _logger = Log.ForContext<MixResourceCatalog>();
    private readonly IReadOnlyList<MixResourceEntity> _rules;

    public MixResourceCatalog(IMixResourceRepository repository)
    {
        _rules = repository.GetAll();
        _logger.Debug("Loaded {count} mix resources", _rules.Count);
    }

    public IReadOnlyList<MixResourceEntity> Rules => _rules;
}
