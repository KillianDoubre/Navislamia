using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Weight;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>NPC offers, persistent objectives and atomic quest rewards.</summary>
public sealed class QuestService : IQuestService, IDisposable
{
    private readonly ILogger _logger = Log.ForContext<QuestService>();
    private readonly ICharacterService _characters;
    private readonly DbContextOptions<TelecasterContext> _options;
    private readonly CharacterGate _gate;
    private readonly ILevelingService _leveling;
    private readonly IPlayerVisibilityService _players;
    private readonly IInventoryChangeFeed _feed;
    private readonly IGroundItemService _ground;
    private readonly IMonsterDropCatalog _drops;
    private readonly Dictionary<int, QuestResourceEntity> _resources;
    private readonly Dictionary<int, QuestLinkResourceEntity[]> _links;
    private readonly Dictionary<int, JobResourceEntity> _jobs;
    private readonly bool _depthFlags;
    private readonly Dictionary<int, RandomPoolResourceEntity[]> _pools;
    private readonly ConcurrentDictionary<uint, DateTime> _lastTick = new();
    private readonly PeriodicLoop _loop;
    private readonly TimeProvider _time;
    private readonly Progression.ITitleService _titles;
    private readonly Navislamia.Game.Scripting.IScriptService _scripts;

    private Func<GameClient, int, int, string, Task> _runScript;
    private Func<GameClient, int, float, float, float, Task> _runDeathScript;

    private readonly IItemUseCatalog _itemUse;
    private readonly IItemMatchCatalog _items;

    public QuestService(ICharacterService characters, IQuestCatalogueRepository catalogue = null,
        DbContextOptions<TelecasterContext> options = null, CharacterGate gate = null,
        ILevelingService leveling = null, IPlayerVisibilityService players = null,
        IInventoryChangeFeed feed = null, IGroundItemService ground = null, IMonsterDropCatalog drops = null,
        TimeProvider timeProvider = null, Progression.ITitleService titles = null,
        Navislamia.Game.Scripting.IScriptService scripts = null, IItemUseCatalog itemUse = null,
        IItemMatchCatalog items = null, IOptions<GameRuleOptions> rules = null)
    {
        var explorations = rules?.Value.ExplorationQuests == true;
        _itemUse = itemUse;
        _items = items;
        _characters = characters; _options = options; _gate = gate ?? new CharacterGate();
        _leveling = leveling; _players = players; _feed = feed; _ground = ground; _drops = drops;
        _time = timeProvider ?? TimeProvider.System;
        _titles = titles; _scripts = scripts;
        // A quest the 7.3 client marks as a later epic is neither offered nor taken (ClientLaterContent).
        _resources = (catalogue?.GetResources() ?? Array.Empty<QuestResourceEntity>())
            .Where(q => !ClientLaterContent.Quests.Contains(q.Id)).ToDictionary(q => q.Id);
        _jobs = (catalogue?.GetJobs() ?? Array.Empty<JobResourceEntity>()).ToDictionary(j => (int)j.Id);
        _depthFlags = JobDepths.AreFlags(_jobs.Values.Select(j => j.JobDepth));
        _pools = (catalogue?.GetRandomPools() ?? Array.Empty<RandomPoolResourceEntity>()).GroupBy(p => p.GroupId).ToDictionary(g => g.Key, g => g.ToArray());
        _links = (catalogue?.GetLinks() ?? Array.Empty<QuestLinkResourceEntity>())
            .Where(l => !ClientLaterContent.Quests.Contains(l.QuestId))
            .GroupBy(l => (NpcId: explorations && l.NpcId == 0 ? ExplorationQuests.KeeperOf(l.QuestId) : l.NpcId, l.QuestId)).Select(g => new QuestLinkResourceEntity
            {
                NpcId = g.Key.NpcId, QuestId = g.Key.QuestId,
                FlagStart = g.Any(l => l.FlagStart == "1") ? "1" : "0",
                FlagProgress = g.Any(l => l.FlagProgress == "1") ? "1" : "0",
                FlagEnd = g.Any(l => l.FlagEnd == "1") ? "1" : "0",
                TextIdStart = g.Select(l => l.TextIdStart).FirstOrDefault(i => i != 0),
                TextIdInProgress = g.Select(l => l.TextIdInProgress).FirstOrDefault(i => i != 0),
                TextIdEnd = g.Select(l => l.TextIdEnd).FirstOrDefault(i => i != 0)
            }).GroupBy(l => l.NpcId).ToDictionary(g => g.Key, g => g.OrderBy(l => l.QuestId).ToArray());
        if (_feed is not null) _feed.Changed += InventoryChanged;
        // StructPlayer::onExpChange: a level gained (or lost) can show a quest the level hid.
        if (_leveling is not null) _leveling.LevelChanged += LevelChanged;
        if (_players is not null && _options is not null) _loop = PeriodicLoop.Start("quests", TimeSpan.FromSeconds(1), TickAsync);
    }

    public bool HasNpcQuests(int npcId) => _options is not null && _links.ContainsKey(npcId);

    /// <summary>Stage a server Lua objective in its caller's unit of work; caller already holds CharacterGate.</summary>
    public async Task<CharacterQuestEntity> StageScriptStatusAsync(GameClient client, ICharacterRepository repository,
        int code, int index, int value)
    {
        if (_options is null || index is < 1 or > 6 || value < 0 || !_resources.TryGetValue(code, out var resource)
            || resource.Type != 701) return null;
        var quest = await repository.GetQuestAsync(client.ConnectionInfo.CharacterName, code);
        if (quest is null || quest.Progress is not (QuestRules.InProgress or QuestRules.Finishable)) return null;
        var status = QuestRules.Slots(quest.Status); status[index - 1] = value; quest.Status = status;
        quest.Progress = QuestRules.FinishableNow(resource, quest) ? QuestRules.Finishable : QuestRules.InProgress;
        return quest;
    }
    public void PublishScriptStatus(GameClient client, CharacterQuestEntity quest) => SendStatus(client, quest);

    /// <summary>Official set_quest_status: a 1-based objective of an accepted external-control quest.</summary>
    public async Task<bool> SetQuestStatusAsync(GameClient client, int code, int index, int value)
    {
        if (!CanSetStatus(code, index, value)) return false;
        var resource = _resources[code];
        await RefreshAsync(client);
        return await _gate.RunAsync(client.ConnectionInfo.CharacterName, async () =>
        {
            await using var db = new TelecasterContext(_options);
            var quest = await db.CharacterQuests.SingleOrDefaultAsync(q => q.Code == code
                && q.Character.CharacterName == client.ConnectionInfo.CharacterName);
            if (quest is null || quest.Progress != QuestRules.InProgress) return false;
            var status = QuestRules.Slots(quest.Status);
            status[index - 1] = value;
            quest.Status = status;
            quest.Progress = QuestRules.FinishableNow(resource, quest) ? QuestRules.Finishable : QuestRules.InProgress;
            await db.SaveChangesAsync();
            SendStatus(client, quest);
            return true;
        });
    }
    public async Task<QuestLog> GetQuestLogAsync(GameClient client)
    {
        if (_options is null) return QuestLog.None;
        await using var db = new TelecasterContext(_options);
        var name = client.ConnectionInfo.CharacterName;
        var active = await db.CharacterQuests.AsNoTracking().Where(q => q.Character.CharacterName == name)
            .Select(q => new { q.Code, q.Progress, q.Status }).ToArrayAsync();
        var completed = await db.CharacterQuestCompletions.AsNoTracking()
            .Where(q => db.Characters.Any(c => c.Id == q.CharacterId && c.CharacterName == name))
            .Select(q => q.Code).ToArrayAsync();
        var done = completed.Where(_resources.ContainsKey).ToHashSet();
        return new QuestLog(active.Where(q => _resources.ContainsKey(q.Code)).DistinctBy(q => q.Code).ToDictionary(q => q.Code, q => (q.Progress, q.Status)), done,
            code => _resources.TryGetValue(code, out var quest) && QuestRules.IsNext(quest, done.Contains));
    }

    public async Task<int> RunScriptAsync(GameClient client, string script)
    {
        if (_scripts is null) return 0;
        var quests = script.Contains("get_quest_progress", StringComparison.Ordinal) ? await GetQuestLogAsync(client) : QuestLog.None;
        var writes = new ScriptWrites();
        var ran = _scripts.RunQuestScript(script, Context(client, writes, quests.Progress));
        await writes.Done;
        return ran;
    }

    // No official monster trigger reads a quest. One that did is refused: every monster would wait for the database behind it.
    public Navislamia.Game.Scripting.QuestScriptContext CreateScriptContext(GameClient client) =>
        Context(client, new ScriptWrites(), code => throw new InvalidOperationException($"A monster script cannot read quest {code}"));

    /// <summary>
    /// What a quest or monster script may do to a player. Every one of these scripts shares one Lua engine and its lock:
    /// a write is started and never waited for inside the script, which would hold up the monsters' own.
    /// </summary>
    private Navislamia.Game.Scripting.QuestScriptContext Context(GameClient client, ScriptWrites writes, Func<int, int> progress) => new()
    {
        PlayerHandle = client.ConnectionInfo.CharacterHandle,
        GetProgress = progress,
        SetStatus = (code, index, value) => CanSetStatus(code, index, value)
            && writes.Add(() => SetQuestStatusAsync(client, code, index, value)),
        SetTitleCondition = (code, count) => _titles is not null && writes.Add(() => _titles.SetConditionAsync(client, code, count))
    };

    /// <summary>The writes of one script, one after the other in the order it asked for them.</summary>
    private sealed class ScriptWrites
    {
        public Task Done { get; private set; } = Task.CompletedTask;

        public bool Add(Func<Task> write)
        {
            Done = After(Done, write);
            return true;
        }

        private static async Task After(Task before, Func<Task> write)
        {
            await before;
            await write();
        }
    }

    private bool CanSetStatus(int code, int index, int value) => _options is not null && index is >= 1 and <= 6 && value >= 0
        && _resources.TryGetValue(code, out var resource) && resource.Type == 701;
    private QuestLinkResourceEntity Link(int npcId, int code) => _links.GetValueOrDefault(npcId)?.FirstOrDefault(l => l.QuestId == code);

    /// <summary>
    /// The link a quest is shown with at one stage (taken, in progress, handed in): the NPC's when it serves that stage,
    /// otherwise the quest's own, for what is dealt with away from any NPC (npc_id 0). Juicy hands quest 2001 in, but it is
    /// her script that offers it, with the text of its own link.
    /// </summary>
    private QuestLinkResourceEntity LinkOrOwn(int npcId, int code, Func<QuestLinkResourceEntity, string> stage)
    {
        var link = Link(npcId, code);
        return link is not null && stage(link) == "1" ? link : Link(NoNpc, code) is { } own && stage(own) == "1" ? own : link;
    }
    private const int NoNpc = 0;
    private static readonly IReadOnlySet<int> NoQuests = new HashSet<int>();

    public void AttachScripts(Func<GameClient, int, int, string, Task> run) => _runScript = run;

    private Task RunScriptOfAsync(GameClient client, int npcId, int code, Func<QuestResourceEntity, string> script) =>
        _runScript is not null && _resources.TryGetValue(code, out var resource) && script(resource)?.Trim() is { Length: > 1 } text
            ? _runScript(client, npcId, code, text)
            : Task.CompletedTask;
    private static bool Timed(QuestResourceEntity resource) => resource.TimeLimit > 0 && resource.TimeLimitType?.Trim() is "1" or "2";
    private int JobDepth(ConnectionInfo player)
    {
        var jobId = player.CharacterJob == 0 ? (player.CharacterRace - 2) * 100 : player.CharacterJob;
        return _jobs.TryGetValue(jobId, out var job) ? Math.Max(0, JobDepths.ToIndex(job.JobDepth, _depthFlags)) : 0;
    }
    private bool CanStart(QuestResourceEntity resource, ConnectionInfo player, CharacterQuestEntity[] active,
        Dictionary<int, DateTime> completed, Dictionary<int, DateTime> accepted = null, int favor = 0)
    {
        if (accepted is not null && accepted.TryGetValue(resource.Id, out var last)
            && _time.GetUtcNow().UtcDateTime < last.AddSeconds(Math.Max(0, resource.AcceptCoolTime))) return false;
        if (resource.Type == 901 && !TryRandomTargets(resource, out _, false)) return false;
        var job = _jobs.GetValueOrDefault(player.CharacterJob == 0 ? (player.CharacterRace - 2) * 100 : player.CharacterJob);
        // A job's class comes from JobResource; digits in its id do not encode its class.
        var jobClass = job?.JobClass ?? (resource.LimitFighter == "1" && resource.LimitHunter == "1"
            && resource.LimitMagician == "1" && resource.LimitSummoner == "1" ? 1 : 0);
        var depth = job is null ? 0 : JobDepths.ToIndex(job.JobDepth, _depthFlags);
        return depth >= 0 && QuestRules.CanStart(resource, player, active, completed, _time.GetUtcNow().UtcDateTime, jobClass, depth, favor);
    }

    /// <summary>
    /// The quests of an NPC's menu (<c>ShowQuestMenu</c>, <c>ScriptNPC.cpp:836-945</c>). Its random contracts all bear the
    /// same name: only the one with the highest level is offered, and none while another of them runs or waits to be
    /// handed in.
    /// </summary>
    public async Task<IReadOnlyList<NpcDialogMenuEntry>> GetNpcOffersAsync(GameClient client, int npcId)
    {
        var menu = new List<NpcDialogMenuEntry>();
        if (!HasNpcQuests(npcId)) return menu;
        await RefreshAsync(client);
        await using var db = new TelecasterContext(_options);
        var character = await db.Characters.AsNoTracking().SingleOrDefaultAsync(c => c.CharacterName == client.ConnectionInfo.CharacterName);
        if (character is null) return menu;
        var active = await db.CharacterQuests.AsNoTracking().Where(q => q.CharacterId == character.Id).ToArrayAsync();
        var completed = await Completions(db, character.Id);
        var accepted = await Acceptances(db, character.Id);
        QuestResourceEntity contract = null;
        var contractRuns = false;
        foreach (var link in _links[npcId])
        {
            if (!_resources.TryGetValue(link.QuestId, out var resource) || !QuestRules.Supported(resource)) continue;
            var quest = active.FirstOrDefault(q => q.Code == link.QuestId);
            var offered = quest is null ? link.FlagStart == "1" && CanStart(resource, client.ConnectionInfo, active, completed, accepted,
                    await FavorAsync(db, character.Id, resource, npcId))
                : quest.Progress == QuestRules.Finishable ? link.FlagEnd == "1" : link.FlagProgress == "1";
            if (!offered) continue;
            if (QuestMarkRules.IsRandom(resource.Type))
            {
                if (quest is null)
                {
                    if (contract is null || resource.LimitLevel > contract.LimitLevel) contract = resource;
                    continue;
                }

                contractRuns = true;
            }

            menu.Add(Offer(resource));
        }

        if (contract is not null && !contractRuns) menu.Add(Offer(contract));
        return menu;

        static NpcDialogMenuEntry Offer(QuestResourceEntity quest) =>
            new() { Label = ExplorationQuests.TitleOf(quest.Id) ?? $"@{quest.TextIdQuest}", Trigger = $"quest_info({quest.Id})" };
    }

    public async Task<NpcDialogDefinition> GetQuestDialogAsync(GameClient client, int npcId, int code, string title)
    {
        if (_options is null || !_resources.TryGetValue(code, out var resource) || !QuestRules.Supported(resource)) return null;
        await RefreshAsync(client);
        await using var db = new TelecasterContext(_options);
        var character = await db.Characters.AsNoTracking().SingleOrDefaultAsync(c => c.CharacterName == client.ConnectionInfo.CharacterName);
        if (character is null) return null;
        var active = await db.CharacterQuests.AsNoTracking().Where(q => q.CharacterId == character.Id).ToArrayAsync();
        var quest = active.FirstOrDefault(q => q.Code == code);
        var link = LinkOrOwn(npcId, code,
            quest is null ? l => l.FlagStart : quest.Progress == QuestRules.Finishable ? l => l.FlagEnd : l => l.FlagProgress);
        if (link is null) return null;
        var dialog = new NpcDialogDefinition { Title = title };
        if (quest is null)
        {
            if (link.FlagStart != "1" || !CanStart(resource, client.ConnectionInfo, active,
                await Completions(db, character.Id), await Acceptances(db, character.Id),
                await FavorAsync(db, character.Id, resource, npcId))) return null;
            dialog.Text = $"QUEST|{code}|{link.TextIdStart}";
            // StructPlayer::ShowQuestInfo (StructPlayer.cpp:5474-5477): the official writes "start_quest( %d, %d )".
            dialog.Menu.Add(new NpcDialogMenuEntry { Label = "START", Trigger = QuestTriggers.Start(code, link.TextIdStart) });
            dialog.Menu.Add(new NpcDialogMenuEntry { Label = "REJECT" });
        }
        else if (quest.Progress == QuestRules.Finishable && link.FlagEnd == "1")
        {
            HandInPage(dialog, resource, link.TextIdEnd);
        }
        else
        {
            if (link.FlagProgress != "1") return null;
            dialog.Text = $"QUEST|{code}|{link.TextIdInProgress}";
            dialog.Menu.Add(new NpcDialogMenuEntry { Label = "OK" });
        }
        return dialog;
    }

    private static void HandInPage(NpcDialogDefinition dialog, QuestResourceEntity resource, int textId)
    {
        var code = resource.Id;
        dialog.Text = $"QUEST|{code}|{textId}";
        // StructPlayer::ShowQuestInfo (StructPlayer.cpp:5479-5509): one "end_quest( %d, %d )" per optional reward up to the
        // first empty one, or "end_quest( %d, -1 )" without any, then REWARD whose trigger is the quest code. The 7.3
        // client builds the string it sends itself from that very format (SFrame.exe 0x62db50), so the menu must
        // advertise it to the letter, spaces included.
        var rewards = Rewards(resource);
        for (var i = 0; i < rewards.Length && rewards[i].Id > 0; i++)
            dialog.Menu.Add(new NpcDialogMenuEntry { Label = "NULL", Trigger = QuestTriggers.End(code, i) });
        if (dialog.Menu.Count == 0) dialog.Menu.Add(new NpcDialogMenuEntry { Label = "NULL", Trigger = QuestTriggers.End(code, -1) });
        dialog.Menu.Add(new NpcDialogMenuEntry { Label = "REWARD", Trigger = code.ToString(System.Globalization.CultureInfo.InvariantCulture) });
    }

    public async Task<NpcDialogDefinition> GetQuestInfoAsync(GameClient client, int code)
    {
        if (_options is null || !_resources.TryGetValue(code, out var resource)) return null;
        await RefreshAsync(client);
        await using var db = new TelecasterContext(_options);
        var name = client.ConnectionInfo.CharacterName;
        var quest = await db.CharacterQuests.AsNoTracking().SingleOrDefaultAsync(q => q.Code == code && q.Character.CharacterName == name);
        if (quest is null || quest.Progress is not (QuestRules.InProgress or QuestRules.Finishable)) return null;
        // onQuestInfo names the NPC only when it bears this very text, which a quest taken from the journal never does.
        var dialog = new NpcDialogDefinition { Title = string.Empty };
        if (quest.Progress == QuestRules.Finishable && Link(NoNpc, code) is { FlagEnd: "1" } own)
        {
            HandInPage(dialog, resource, own.TextIdEnd);
            return dialog;
        }

        // The official puts the hand-in triggers on this page too, for a quest its NPC has yet to see: only "OK" here.
        dialog.Text = $"QUEST|{code}|{quest.StartId}";
        dialog.Menu.Add(new NpcDialogMenuEntry { Label = "OK" });
        return dialog;
    }

    public Task StartQuestAsync(GameClient client, int npcId, int code, int textId) => StartAsync(client, npcId, code, textId, forced: false);

    public Task ForceStartQuestAsync(GameClient client, int npcId, int code, int textId) => StartAsync(client, npcId, code, textId, forced: true);

    public async Task ResetFinishedQuestAsync(GameClient client, int code)
    {
        if (_options is null) return;
        var name = client.ConnectionInfo.CharacterName;
        await _gate.RunAsync(name, async () =>
        {
            await using var db = new TelecasterContext(_options);
            var done = await db.CharacterQuestCompletions.SingleOrDefaultAsync(q => q.Code == code
                && db.Characters.Any(c => c.Id == q.CharacterId && c.CharacterName == name));
            if (done is null) return;
            db.CharacterQuestCompletions.Remove(done);
            await db.SaveChangesAsync();
        });
        await RefreshNpcMarksAsync(client);
    }

    private async Task StartAsync(GameClient client, int npcId, int code, int textId, bool forced)
    {
        if (_options is null) return;
        try
        {
            var started = await _gate.RunAsync(client.ConnectionInfo.CharacterName, async () =>
            {
                var link = LinkOrOwn(npcId, code, l => l.FlagStart);
                if (!_resources.TryGetValue(code, out var resource)
                    || !forced && (link?.FlagStart != "1" || link.TextIdStart != textId || !AtNpc(client, npcId, code))) return false;
                await using var db = new TelecasterContext(_options);
                var character = await db.Characters.SingleOrDefaultAsync(c => c.CharacterName == client.ConnectionInfo.CharacterName);
                if (character is null) return false;
                var active = await db.CharacterQuests.Where(q => q.CharacterId == character.Id).ToArrayAsync();
                if (forced ? active.Length >= QuestRules.MaxActive || active.Any(q => q.Code == code)
                    : !CanStart(resource, client.ConnectionInfo, active, await Completions(db, character.Id),
                    favor: await FavorAsync(db, character.Id, resource, npcId))) return false;
                var last = await db.CharacterQuests.IgnoreQueryFilters(new[] { Navislamia.Game.DataAccess.Contexts.SoftDeletionContext.SoftDeleteFilter }).Where(q => q.CharacterId == character.Id && q.Code == code)
                    .OrderByDescending(q => q.CreatedOn).FirstOrDefaultAsync();
                if (!forced && last is not null && _time.GetUtcNow().UtcDateTime < last.CreatedOn.AddSeconds(Math.Max(0, resource.AcceptCoolTime))) return false;
                var quest = new CharacterQuestEntity
                {
                    CharacterId = character.Id, Code = code, StartId = textId, Value = new int[6], Status = new int[6],
                    Progress = resource.Type == 401 ? QuestRules.Finishable : QuestRules.InProgress,
                    CreatedOn = _time.GetUtcNow().UtcDateTime,
                    RemainingSeconds = Math.Max(0, resource.TimeLimit),
                    ExpiresAt = resource.TimeLimitType?.Trim() == "2" && resource.TimeLimit > 0 ? _time.GetUtcNow().UtcDateTime.AddSeconds(resource.TimeLimit) : null,
                    TimeLimit = Timed(resource) ? unchecked((int)(ServerClock.Now + (uint)resource.TimeLimit * 100)) : 0
                };
                if (resource.Type == 901)
                {
                    if (!TryRandomTargets(resource, out var targets)) return false;
                    var finished = await db.CharacterQuestCompletions.AsNoTracking().SingleOrDefaultAsync(q => q.CharacterId == character.Id && q.Code == code);
                    // Abandoning and reaccepting keeps the draw until that instance is completed.
                    quest.Value = last?.DeletedOn is not null && (finished is null || finished.CompletedAt < last.CreatedOn)
                        && last.Value?.Length == 6 ? last.Value.ToArray() : targets;
                }
                var items = await ItemsForAsync(db, [quest]);
                QuestRules.ApplyItemCounts(resource, quest, Counts(items));
                QuestRules.ApplyPlayerState(resource, quest, client.ConnectionInfo, items, JobDepth(client.ConnectionInfo));
                quest.Progress = QuestRules.FinishableNow(resource, quest) ? QuestRules.Finishable : QuestRules.InProgress;
                client.ConnectionInfo.QuestlessHandle = 0;
                client.ConnectionInfo.QuestsInProgress = null;
                db.CharacterQuests.Add(quest);
                await db.SaveChangesAsync();
                _lastTick.TryAdd(client.ConnectionInfo.CharacterHandle, _time.GetUtcNow().UtcDateTime);
                return true;
            });
            Chat(client, started ? $"START|SUCCESS|{code}" : $"START|FAIL|NOT_STARTABLE|{textId}");
            if (started)
            {
                await SendQuestListAsync(client);
                await RunScriptOfAsync(client, npcId, code, quest => quest.ScriptStartText);
                if (_titles is not null) await _titles.RefreshAsync(client);
            }
        }
        catch (Exception exception) { _logger.Error(exception, "Could not accept quest {code}", code); Chat(client, $"START|FAIL|NOT_STARTABLE|{textId}"); }
    }

    public async Task<int> GetQuestProgressAsync(GameClient client, int code)
    {
        if (_options is null || !_resources.TryGetValue(code, out var resource)) return -1;
        await using var db = new TelecasterContext(_options);
        var name = client.ConnectionInfo.CharacterName;
        var characterId = await db.Characters.AsNoTracking().Where(c => c.CharacterName == name)
            .Select(c => (long?)c.Id).FirstOrDefaultAsync();
        if (characterId is not { } id) return -1;
        var active = await db.CharacterQuests.AsNoTracking()
            .Where(q => q.CharacterId == id && q.Code == code)
            .Select(q => (int?)q.Progress).FirstOrDefaultAsync();
        if (active is { } progress) return progress == QuestRules.Finishable ? 2 : 1;
        int[] asked = [code, .. QuestRules.ForeQuests(resource)];
        var completed = await db.CharacterQuestCompletions.AsNoTracking()
            .Where(q => q.CharacterId == id && asked.Contains(q.Code)).Select(q => q.Code).ToListAsync();
        return QuestRules.IsNext(resource, completed.Contains) ? 0 : completed.Contains(code) ? 255 : -1;
    }

    public async Task SendQuestListAsync(GameClient client)
    {
        try
        {
            if (_options is not null) { _lastTick.TryAdd(client.ConnectionInfo.CharacterHandle, _time.GetUtcNow().UtcDateTime); await RefreshAsync(client); }
            client.Connection.Send(GameQuestPackets.BuildQuestList(await _characters.GetQuestsAsync(client.ConnectionInfo.CharacterName)));
        }
        catch (Exception exception) { _logger.Error(exception, "Could not read quest list for {clientTag}", client.ClientTag); }

        // World entry, a start (onStartQuest), a drop (onDropQuest) and a hand-in (onEndQuest) all resend the list, and
        // the official server refreshes the marks at each of them.
        await RefreshNpcMarksAsync(client);
    }

    private void LevelChanged(GameClient client) => _ = RefreshNpcMarksAsync(client);

    public async Task RefreshNpcMarksAsync(GameClient client)
    {
        if (_options is null || _links.Count == 0) return;
        var info = client.ConnectionInfo;
        // One refresh at a time per player; a request during it runs it once more, so the last state always wins.
        if (Interlocked.Increment(ref info.NpcQuestMarkRequests) > 1) return;
        try
        {
            do
            {
                Volatile.Write(ref info.NpcQuestMarkRequests, 1);
                await PublishNpcMarksAsync(client);
            } while (Interlocked.CompareExchange(ref info.NpcQuestMarkRequests, 0, 1) != 1);
        }
        catch (Exception exception)
        {
            Volatile.Write(ref info.NpcQuestMarkRequests, 0);
            _logger.Error(exception, "Could not refresh the quest marks of {clientTag}", client.ClientTag);
        }
    }

    private async Task PublishNpcMarksAsync(GameClient client)
    {
        var info = client.ConnectionInfo;
        await using var db = new TelecasterContext(_options);
        var characterId = await db.Characters.AsNoTracking().Where(c => c.CharacterName == info.CharacterName)
            .Select(c => (long?)c.Id).FirstOrDefaultAsync();
        if (characterId is not { } id || info.CharacterHandle == 0) return;
        var active = await db.CharacterQuests.AsNoTracking().Where(q => q.CharacterId == id).ToArrayAsync();
        var completed = await Completions(db, id);
        var accepted = await Acceptances(db, id);

        var marks = new Dictionary<int, uint>(_links.Count);
        foreach (var (npcId, links) in _links)
        {
            var states = new List<QuestMarkRules.Link>(links.Length);
            foreach (var link in links)
            {
                if (!_resources.TryGetValue(link.QuestId, out var resource) || !QuestRules.Supported(resource)) continue;
                var quest = active.FirstOrDefault(q => q.Code == link.QuestId);
                var finishable = quest?.Progress == QuestRules.Finishable;
                var startable = quest is null && link.FlagStart == "1"
                    && CanStart(resource, info, active, completed, accepted, await FavorAsync(db, id, resource, npcId));
                states.Add(new QuestMarkRules.Link(resource.Type, link.FlagStart == "1", link.FlagProgress == "1",
                    link.FlagEnd == "1", startable, quest is not null && !finishable, finishable));
            }

            var mark = QuestMarkRules.Mark(states);
            if (mark != 0) marks[npcId] = mark;
        }

        var previous = info.NpcQuestMarks;
        info.NpcQuestMarks = marks;
        // SendNPCStatusInVisibleRange: a 500 per NPC in view, its status as this player sees it; only a changed one
        // tells the client something.
        lock (info.NpcVisibilityLock)
        {
            foreach (var (npcId, handle) in info.SpawnedNpcs)
            {
                var mark = marks.GetValueOrDefault((int)npcId);
                if (mark != previous.GetValueOrDefault((int)npcId))
                    client.Connection.Send(GameCharacterPackets.BuildStatusChange(handle, ActorStatus.ForNpc(mark)));
            }
        }
    }

    public async Task DropQuestAsync(GameClient client, GameActionPackets.DropQuestRequest request)
    {
        var verdict = QuestDropRules.CheckRequest(request.Code);
        try
        {
            // The official runs it before the quest goes: the script asks how far it got.
            if (verdict == ResultCode.Success && await GetQuestProgressAsync(client, request.Code) is 1 or 2)
                await RunScriptOfAsync(client, NoNpc, request.Code, quest => quest.ScriptDropText);
            if (verdict == ResultCode.Success)
                verdict = await _characters.DropQuestAsync(client.ConnectionInfo.CharacterName, request.Code) ? ResultCode.Success : ResultCode.NotActable;
        }
        catch (Exception exception) { _logger.Error(exception, "Could not drop quest {code}", request.Code); verdict = ResultCode.DBError; }
        client.SendResult(603, (ushort)verdict);
        if (verdict == ResultCode.Success) await SendQuestListAsync(client);
    }

    public async Task EndQuestAsync(GameClient client, GameActionPackets.EndQuestRequest request)
    {
        var verdict = QuestEndRules.CheckRequest(request.Code, request.OptionalReward);
        if (verdict != ResultCode.Success) { client.SendResult(605, (ushort)verdict); return; }
        using var settlement = client.ConnectionInfo.Settle();
        if (settlement is null) return;
        var npcId = NoNpc;
        try
        {
            if (_options is null)
            {
                await _characters.GetQuestsAsync(client.ConnectionInfo.CharacterName);
                client.SendResult(605, (ushort)ResultCode.NotActable);
                return;
            }
            await RefreshAsync(client);
            verdict = await _gate.RunAsync(client.ConnectionInfo.CharacterName, async () =>
            {
                var info = client.ConnectionInfo;
                // The page shown is the quest's own: its NPC's, or the journal's for a quest handed in without one.
                lock (info.NpcVisibilityLock)
                {
                    if (info.NpcQuestCode != request.Code) return ResultCode.NotActable;
                    npcId = info.SpawnedNpcIdsByHandle.TryGetValue(info.NpcDialogHandle, out var npc) ? (int)npc : NoNpc;
                }
                if ((Link(npcId, request.Code)?.FlagEnd != "1" && Link(NoNpc, request.Code)?.FlagEnd != "1") || !_resources.TryGetValue(request.Code, out var resource)) return ResultCode.NotActable;
                await using var db = new TelecasterContext(_options);
                var character = await db.Characters.SingleOrDefaultAsync(c => c.CharacterName == info.CharacterName);
                if (character is null) return ResultCode.NotActable;
                var quest = await db.CharacterQuests.SingleOrDefaultAsync(q => q.CharacterId == character.Id && q.Code == request.Code);
                if (quest is null || quest.Progress == 100) return ResultCode.NotActable;
                var optional = Rewards(resource);
                // What it judges and takes, and the piles its rewards may join: never the whole bag.
                var (judged, worn) = QuestRules.ItemsJudged([quest], _resources);
                long[] codes = [.. judged, resource.DefaultRewardId, .. optional.Select(r => (long)r.Id)];
                var bag = await db.Items.Where(i => i.CharacterId == character.Id
                    && (codes.Contains(i.ItemResourceId) || worn && i.WearInfo != ItemWearType.None)).ToListAsync();
                QuestRules.ApplyItemCounts(resource, quest, Counts(bag));
                QuestRules.ApplyPlayerState(resource, quest, info, bag, JobDepth(info));
                if (!QuestRules.FinishableNow(resource, quest)) return ResultCode.NotActable;
                if (request.OptionalReward >= 0 && (optional[request.OptionalReward].Id <= 0 || optional[request.OptionalReward].Count <= 0)) return ResultCode.NotActable;
                var erased = new List<(uint Handle, long Count)>();
                foreach (var requirement in Requirements(resource))
                {
                    var stacks = bag.Where(i => i.ItemResourceId == requirement.Key && i.WearInfo == ItemWearType.None
                        && i.EquippedBySummonId == null && i.StorageId == null && i.AuctionId == null && i.Amount > 0).OrderBy(i => i.Idx).ToArray();
                    if (stacks.Sum(i => i.Amount) < requirement.Value) return ResultCode.NotActable;
                    var remaining = requirement.Value;
                    foreach (var item in stacks)
                    {
                        var consumed = Math.Min(item.Amount, remaining);
                        if (consumed == 0) break;
                        item.Amount -= consumed; remaining -= consumed;
                        erased.Add((unchecked((uint)item.Id), consumed));
                        if (item.Amount == 0) db.Items.Remove(item);
                    }
                }
                var added = new List<ItemEntity>();
                // Bag indices are 1-based: the client treats 0 as unset and pushes that item to the end.
                var nextIndex = Math.Max(InventoryArrange.FirstIndex,
                    (await db.Items.Where(i => i.CharacterId == character.Id).MaxAsync(i => (int?)i.Idx) ?? 0) + 1);
                void AddReward(int id, int level, int count)
                {
                    if (id <= 0 || count <= 0) return;
                    var item = new ItemEntity { CharacterId = character.Id, ItemResourceId = id, Amount = count,
                        WearInfo = ItemWearType.None, GenerateBySource = ItemGenerateSource.Quest,
                        SocketItemIds = new long[4], Idx = nextIndex };
                    ItemBirth.Apply(item, _items, Math.Max(1, level));
                    if (ItemPiles.Join(bag.Concat(added), item, _itemUse) is { } pile) { added.Add(pile); return; }
                    nextIndex++; db.Items.Add(item); added.Add(item);
                }
                AddReward(resource.DefaultRewardId, resource.DefaultRewardLevel, resource.DefaultRewardQuantity);
                if (request.OptionalReward >= 0) { var r = optional[request.OptionalReward]; AddReward(r.Id, r.Level, r.Count); }
                var factor = resource.Type == 901 ? Enumerable.Range(0, 3).Sum(i => (decimal)QuestRules.Values(resource)[i * 4 + 3] * quest.Value[i * 2 + 1] / 100) : 1;
                var exp = checked((long)(Math.Max(0, resource.Exp) * factor));
                var jp = checked((long)(Math.Max(0, resource.Jp) * factor));
                var gold = checked((long)(Math.Max(0, resource.Gold) * factor));
                // StructPlayer::EndQuest refuses a hand-in whose gold would pass the carried ceiling and says
                // so on the quest line; nothing is consumed, since nothing is saved. It judges no weight.
                if (!GoldRules.Fits(info.CharacterGold, gold, GoldRules.MaxCarried))
                {
                    Chat(client, $"END|TOO_MUCH_MONEY|{request.Code}");
                    return ResultCode.TooMuchMoney;
                }
                // StructPlayer::AddFavor: +favor on favor_group_id, -favor on hate_group_id (999 = this NPC).
                await AddFavorAsync(db, character.Id, QuestRules.FavorId(resource.FavorGroupId, npcId), resource.Favor);
                await AddFavorAsync(db, character.Id, QuestRules.FavorId(resource.HateGroupId, npcId), -resource.Favor);
                character.Exp = checked(info.CharacterExp + exp);
                character.Jp = checked(info.CharacterJp + jp);
                character.Gold = checked(info.CharacterGold + gold);
                // The session holds the balance (a market purchase spends it): the row takes the session's
                // value plus the reward, and the session follows once committed.
                character.HuntaholicPoint = (int)Math.Clamp((long)info.HuntaholicPoint + resource.HolicPoint, 0L,
                    Huntaholic.HuntaholicEntryRefill.MaxOwnablePoint);
                var completion = await db.CharacterQuestCompletions.SingleOrDefaultAsync(q => q.CharacterId == character.Id && q.Code == request.Code);
                if (completion is null) db.CharacterQuestCompletions.Add(new CharacterQuestCompletionEntity { CharacterId = character.Id, Code = request.Code, CompletedAt = _time.GetUtcNow().UtcDateTime });
                else completion.CompletedAt = _time.GetUtcNow().UtcDateTime;
                db.CharacterQuests.Remove(quest);
                // The implicit transaction commits consumption, rewards, history and removal together.
                await db.SaveChangesAsync();
                lock (info.ProgressLock) { info.CharacterExp += exp; info.CharacterJp += jp; }
                info.AddGold(gold);
                if (resource.HolicPoint != 0) info.AddHuntaholicPoint(resource.HolicPoint);
                try
                {
                    _leveling?.ApplyExperience(client);
                    if (erased.Count > 0) client.Connection.Send(GameCharacterPackets.BuildEraseItem(erased));
                    if (added.Count > 0) foreach (var packet in GameCharacterPackets.BuildInventory(added.Distinct().ToArray())) client.Connection.Send(packet);
                    client.Connection.Send(GameCharacterPackets.BuildExpUpdate(info.CharacterHandle, info.CharacterExp, info.CharacterJp));
                    client.Connection.Send(GameCharacterPackets.BuildGoldUpdate(info.CharacterGold, info.CharacterChaos));
                    client.Connection.Send(GameStatPackets.BuildProperty(info.CharacterHandle, "huntaholicpoint", info.HuntaholicPoint));
                    Chat(client, $"END|EXP|{request.Code}|{exp}|{jp}|{gold}|{resource.HolicPoint}");
                    foreach (var reward in added) Chat(client, $"END|REWARD|{reward.ItemResourceId}");
                }
                catch (Exception exception)
                {
                    // A broken socket after commit cannot turn a paid quest into a database refusal.
                    _logger.Error(exception, "Quest {code} committed but session notifications failed", request.Code);
                }
                return ResultCode.Success;
            });
        }
        catch (Exception exception) { _logger.Error(exception, "Could not finish quest {code}", request.Code); verdict = ResultCode.DBError; }
        // The official says the full purse on the quest line alone.
        if (verdict != ResultCode.TooMuchMoney) client.SendResult(605, (ushort)verdict);
        if (verdict == ResultCode.Success)
        {
            _feed?.Publish(client.ConnectionInfo.CharacterName); await SendQuestListAsync(client);
            try { await RunScriptOfAsync(client, npcId, request.Code, quest => quest.ScriptEndText); }
            catch (Exception exception) { _logger.Error(exception, "The end script of quest {code} failed", request.Code); }
            if (_titles is not null) await _titles.RefreshAsync(client);
        }
    }

    public Task OnMonsterKilledAsync(GameClient client, int monsterId, float x, float y, float z) =>
        UpdateAsync(client, new Kill(monsterId, x, y, z));

    public async Task<bool> HasInProgressAsync(GameClient client, IReadOnlyCollection<int> codes)
    {
        if (IsQuestless(client.ConnectionInfo)) return false;
        if (client.ConnectionInfo.QuestsInProgress is null) await RefreshAsync(client);
        return client.ConnectionInfo.QuestsInProgress is { } running && codes.Any(running.Contains);
    }

    public void AttachDeathScripts(Func<GameClient, int, float, float, float, Task> run) => _runDeathScript = run;

    public Task RunDeathScriptAsync(GameClient killer, int monsterId, float x, float y, float z) =>
        _runDeathScript?.Invoke(killer, monsterId, x, y, z) ?? Task.CompletedTask;

    private static bool IsQuestless(ConnectionInfo info) => info.CharacterHandle != 0 && info.QuestlessHandle == info.CharacterHandle;

    public Task RefreshAsync(GameClient client) => UpdateAsync(client, null);

    private sealed record Kill(int MonsterId, float X, float Y, float Z);

    /// <summary>
    /// Brings the quests up to date with the clock, the bag and the character, then counts <paramref name="kill"/>:
    /// one read and one save for both, since every kill of every hunter goes through here.
    /// </summary>
    private async Task UpdateAsync(GameClient client, Kill kill)
    {
        if (_options is null) return;
        if (IsQuestless(client.ConnectionInfo))
        {
            _lastTick.TryRemove(client.ConnectionInfo.CharacterHandle, out _);
            return;
        }

        try
        {
            await _gate.RunAsync(client.ConnectionInfo.CharacterName, async () =>
            {
                var (handle, name) = (client.ConnectionInfo.CharacterHandle, client.ConnectionInfo.CharacterName);
                await using var db = new TelecasterContext(_options);
                var quests = await db.CharacterQuests.Where(q => q.Character.CharacterName == name).ToArrayAsync();
                if (quests.Length == 0)
                {
                    client.ConnectionInfo.QuestItemsNeeded = QuestRules.NeededItems(quests, _resources);
                    client.ConnectionInfo.QuestsInProgress = NoQuests;
                    _lastTick.TryRemove(handle, out _);
                    // Another character may have entered during the read: nothing is known about that one.
                    if (client.ConnectionInfo.CharacterHandle == handle && client.ConnectionInfo.CharacterName == name)
                        client.ConnectionInfo.QuestlessHandle = handle;
                    return;
                }
                var items = await ItemsForAsync(db, quests);
                var counts = Counts(items); var now = _time.GetUtcNow().UtcDateTime;
                var elapsed = _lastTick.TryGetValue(client.ConnectionInfo.CharacterHandle, out var last) ? Math.Max(0, (now - last).TotalSeconds) : 0;
                _lastTick[client.ConnectionInfo.CharacterHandle] = now;
                List<CharacterQuestEntity> changed = [with(capacity: quests.Length)];
                List<int> hunt = [];
                foreach (var quest in quests)
                {
                    if (!_resources.TryGetValue(quest.Code, out var r) || quest.Progress == 100) continue;
                    var update = false;
                    if (Timed(r) && quest.Progress != QuestRules.Finishable)
                    {
                        if (r.TimeLimitType?.Trim() == "1") quest.RemainingSeconds = Math.Max(0, quest.RemainingSeconds - elapsed);
                        else if (quest.ExpiresAt is not null) quest.RemainingSeconds = Math.Max(0, (quest.ExpiresAt.Value - now).TotalSeconds);
                        if (quest.RemainingSeconds <= 0) { quest.Progress = 100; update = true; }
                        quest.TimeLimit = unchecked((int)(ServerClock.Now + (uint)Math.Ceiling(quest.RemainingSeconds * 100)));
                    }
                    if (quest.Progress != 100)
                    {
                        update |= QuestRules.ApplyItemCounts(r, quest, counts);
                        update |= QuestRules.ApplyPlayerState(r, quest, client.ConnectionInfo, items, JobDepth(client.ConnectionInfo));
                        if (kill is not null)
                        {
                            update |= QuestRules.ApplyKill(r, quest, kill.MonsterId, MatchesMonster);
                            if (r.Type is 106 or 107 or 109 && !QuestRules.FinishableNow(r, quest) && r.DropGroupId != 0
                                && (r.Type != 106 || QuestRules.Values(r).Skip(6).Any(key => key != 0 && MatchesMonster(key, kill.MonsterId))))
                                hunt.Add(r.DropGroupId);
                        }
                    }
                    if (update) changed.Add(quest);
                }
                await db.SaveChangesAsync();
                client.ConnectionInfo.QuestItemsNeeded = QuestRules.NeededItems(quests, _resources);
                client.ConnectionInfo.QuestsInProgress = quests.Where(q => q.Progress == QuestRules.InProgress).Select(q => q.Code).ToHashSet();
                foreach (var quest in changed) SendStatus(client, quest);
                foreach (var group in hunt)
                    if (_drops is not null && _ground is not null && DropRoll.TryResolveGroup(group, _drops.Groups, Random.Shared, out var item))
                        _ground.DropQuestItem(client, item, kill.X, kill.Y, kill.Z);
                // Only a running countdown needs the one-second refresh. Skills (201), job level (501) and
                // chaos (601) change on events that already refresh (learning, job-level-up, the inventory
                // feed), and the quest dialog and the hand-in refresh before they judge; polling them read the
                // database every second for nothing.
                if (!quests.Any(q => q.Progress == QuestRules.InProgress && _resources.TryGetValue(q.Code, out var r)
                    && Timed(r)))
                    _lastTick.TryRemove(client.ConnectionInfo.CharacterHandle, out _);
            });
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not refresh quests for {clientTag} (monster killed: {monsterId})", client.ClientTag, kill?.MonsterId);
        }
    }

    /// <summary>
    /// The items the objectives of these quests look at (<see cref="QuestRules.ItemsJudged"/>), with the columns they
    /// read; no query when none does. The whole bag used to be loaded, all columns, whatever the quests.
    /// </summary>
    private async Task<ItemEntity[]> ItemsForAsync(TelecasterContext db, CharacterQuestEntity[] quests)
    {
        var (codes, worn) = QuestRules.ItemsJudged(quests, _resources);
        if (codes.Length == 0 && !worn) return [];
        var characterId = quests[0].CharacterId;
        return await db.Items.AsNoTracking()
            .Where(i => i.CharacterId == characterId && i.StorageId == null && i.AuctionId == null
                && (codes.Contains(i.ItemResourceId) || worn && i.WearInfo != ItemWearType.None))
            .Select(i => new ItemEntity
            {
                Id = i.Id, ItemResourceId = i.ItemResourceId, Amount = i.Amount, WearInfo = i.WearInfo,
                EquippedBySummonId = i.EquippedBySummonId, Level = i.Level, Enhance = i.Enhance
            }).ToArrayAsync();
    }

    private static Dictionary<int, long> Counts(IEnumerable<ItemEntity> items) => items
        .Where(i => i.Amount > 0 && i.DeletedOn == null && i.StorageId == null && i.AuctionId == null && i.WearInfo == ItemWearType.None && i.EquippedBySummonId == null)
        .GroupBy(i => (int)i.ItemResourceId).ToDictionary(g => g.Key, g => g.Sum(i => i.Amount));
    private static async Task<int> FavorAsync(TelecasterContext db, long characterId, QuestResourceEntity resource, int npcId)
    {
        if (resource.LimitFavor <= 0) return 0;
        var id = QuestRules.FavorId(resource.LimitFavorGroupId, npcId);
        return await db.CharacterFavors.AsNoTracking().Where(f => f.CharacterId == characterId && f.FavorId == id)
            .Select(f => f.Value).FirstOrDefaultAsync();
    }
    /// <summary>An unbounded id → value counter; a group id of 0 names nothing.</summary>
    private static async Task AddFavorAsync(TelecasterContext db, long characterId, int favorId, int amount)
    {
        if (favorId == 0 || amount == 0) return;
        var row = db.CharacterFavors.Local.FirstOrDefault(f => f.CharacterId == characterId && f.FavorId == favorId)
                  ?? await db.CharacterFavors.SingleOrDefaultAsync(f => f.CharacterId == characterId && f.FavorId == favorId);
        if (row is null) db.CharacterFavors.Add(new CharacterFavorEntity { CharacterId = characterId, FavorId = favorId, Value = amount });
        else row.Value = (int)Math.Clamp((long)row.Value + amount, int.MinValue, int.MaxValue);
    }
    private static async Task<Dictionary<int, DateTime>> Completions(TelecasterContext db, long id) => await db.CharacterQuestCompletions.AsNoTracking().Where(q => q.CharacterId == id).ToDictionaryAsync(q => q.Code, q => q.CompletedAt);
    private static async Task<Dictionary<int, DateTime>> Acceptances(TelecasterContext db, long id) =>
        await db.CharacterQuests.IgnoreQueryFilters(new[] { Navislamia.Game.DataAccess.Contexts.SoftDeletionContext.SoftDeleteFilter }).AsNoTracking().Where(q => q.CharacterId == id)
            .GroupBy(q => q.Code).Select(g => new { Code = g.Key, Last = g.Max(q => q.CreatedOn) })
            .ToDictionaryAsync(q => q.Code, q => q.Last);
    private static IEnumerable<KeyValuePair<int, long>> Requirements(QuestResourceEntity r)
    {
        if (r.Type is not (103 or 106 or 107 or 109)) return Array.Empty<KeyValuePair<int, long>>();
        var v = QuestRules.Values(r);
        return Enumerable.Range(0, r.Type == 103 ? 6 : 3).Where(i => v[i * 2] > 0 && v[i * 2 + 1] > 0)
            .GroupBy(i => v[i * 2]).Select(g => new KeyValuePair<int, long>(g.Key, g.Sum(i => (long)v[i * 2 + 1])));
    }
    /// <summary>The official quest triggers, written to the letter the way the client formats them back.</summary>
    public static class QuestTriggers
    {
        public static string Start(int code, int textId) => $"start_quest( {code}, {textId} )";
        public static string End(int code, int reward) => $"end_quest( {code}, {reward} )";
    }

    private static (int Id, int Level, int Count)[] Rewards(QuestResourceEntity r) => new[]
    {
        (r.OptionalRewardId1, r.OptionalRewardLevel1, r.OptionalRewardQuantity1), (r.OptionalRewardId2, r.OptionalRewardLevel2, r.OptionalRewardQuantity2),
        (r.OptionalRewardId3, r.OptionalRewardLevel3, r.OptionalRewardQuantity3), (r.OptionalRewardId4, r.OptionalRewardLevel4, r.OptionalRewardQuantity4),
        (r.OptionalRewardId5, r.OptionalRewardLevel5, r.OptionalRewardQuantity5), (r.OptionalRewardId6, r.OptionalRewardLevel6, r.OptionalRewardQuantity6)
    };
    private static bool AtNpc(GameClient client, int npcId, int code)
    {
        var info = client.ConnectionInfo;
        lock (info.NpcVisibilityLock) return info.NpcQuestCode == code
            && (info.SpawnedNpcIdsByHandle.TryGetValue(info.NpcDialogHandle, out var id) ? id == npcId : npcId == NoNpc);
    }
    private bool MatchesMonster(int key, int id) => key == id || key < 0
        && _pools.TryGetValue(key, out var members) && members.Any(p => p.QuestTargetId == id);

    /// <summary>
    /// Official <c>GameContent::GetRandomPoolInfo</c> draws within ±4 of <c>limit_level</c>. Six Epic 7.3 contracts
    /// (9411, 9421, 9431, 9709, 9710, 9711: level 11 on pools 402/403, whose lowest monster is level 15) have only one
    /// monster in ±4 for three distinct slots; when ±4 runs dry, widen to the closest unused level tier up to ±8.
    /// </summary>
    private const int OfficialRandomLevelSpread = 4;
    private const int FallbackRandomLevelSpread = 8;

    private bool TryRandomTargets(QuestResourceEntity resource, out int[] targets, bool randomize = true)
    {
        targets = new int[6];
        var values = QuestRules.Values(resource);
        var used = new HashSet<int>();
        for (var i = 0; i < 3; i++)
        {
            var group = values[i * 4];
            if (group == 0) break;
            var min = values[i * 4 + 1]; var max = values[i * 4 + 2];
            if (min <= 0 || max < min || values[i * 4 + 3] < 0 || !_pools.TryGetValue(group, out var members)) return false;
            var candidates = members.Where(p => Math.Abs((long)p.TargetLevel - resource.LimitLevel) <= OfficialRandomLevelSpread
                && !used.Contains(p.QuestTargetId)).ToArray();
            if (candidates.Length == 0)
            {
                var fallback = members.Where(p => Math.Abs((long)p.TargetLevel - resource.LimitLevel) <= FallbackRandomLevelSpread
                    && !used.Contains(p.QuestTargetId)).ToArray();
                if (fallback.Length == 0) return false;
                var minDistance = fallback.Min(p => Math.Abs((long)p.TargetLevel - resource.LimitLevel));
                candidates = fallback.Where(p => Math.Abs((long)p.TargetLevel - resource.LimitLevel) == minDistance).ToArray();
            }
            var chosen = candidates[randomize ? Random.Shared.Next(candidates.Length) : 0].QuestTargetId;
            used.Add(chosen);
            targets[i * 2] = chosen;
            targets[i * 2 + 1] = randomize ? (int)Random.Shared.NextInt64(min, (long)max + 1) : min;
        }
        return targets[0] > 0;
    }
    private void SendStatus(GameClient client, CharacterQuestEntity quest)
    {
        client.Connection.Send(GameQuestPackets.BuildQuestStatus(GameQuestPackets.ToQuestListEntry(quest)));
        // StructPlayer::onStatusChanged / onProgressChanged: a quest that can be handed in, or that failed, changes the
        // marks; a count that moves on does not.
        if (quest.Progress != QuestRules.InProgress) _ = RefreshNpcMarksAsync(client);
    }
    private static void Chat(GameClient client, string message) => client.Connection.Send(GameChatPackets.BuildChat("@QUEST", 120, message));
    private void InventoryChanged(string name)
    {
        if (_players?.Registry.FindByName(name) is { } client) _ = RefreshAsync(client);
    }
    private async Task TickAsync()
    {
        var clients = _players.Registry.Clients;
        var handles = clients.Select(c => c.ConnectionInfo.CharacterHandle).ToHashSet();
        foreach (var handle in _lastTick.Keys.Where(h => !handles.Contains(h))) _lastTick.TryRemove(handle, out _);
        foreach (var client in clients.Where(c => _lastTick.ContainsKey(c.ConnectionInfo.CharacterHandle) || Explores(c.ConnectionInfo)))
        {
            try
            {
                await RefreshAsync(client);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "The quests of {clientTag} were not refreshed", client.ClientTag);
            }
        }
    }
    /// <summary>An exploration quest runs and its player stands where it leads.</summary>
    private static bool Explores(ConnectionInfo info)
    {
        if (info.QuestsInProgress is not { Count: > 0 } running) return false;
        var (x, y) = Buffs.SkillCastRangeRules.PlayerPosition(info, ServerClock.Now);
        return ExplorationQuests.AnyReached(running, x, y);
    }

    public void Dispose()
    {
        if (_feed is not null) _feed.Changed -= InventoryChanged;
        if (_leveling is not null) _leveling.LevelChanged -= LevelChanged;
        _loop?.Dispose();
    }

    public async Task<IReadOnlyList<CharacterFavorEntry>> GetFavorsAsync(string characterName)
    {
        if (_options is null || string.IsNullOrWhiteSpace(characterName)) return Array.Empty<CharacterFavorEntry>();
        await using var db = new TelecasterContext(_options);
        var characterId = await db.Characters.AsNoTracking()
            .Where(c => c.CharacterName == characterName)
            .Select(c => c.Id)
            .FirstOrDefaultAsync();
        if (characterId == 0) return Array.Empty<CharacterFavorEntry>();
        return await db.CharacterFavors.AsNoTracking()
            .Where(f => f.CharacterId == characterId && f.Value != 0)
            .OrderBy(f => f.FavorId)
            .Select(f => new CharacterFavorEntry(f.FavorId, f.Value))
            .ToArrayAsync();
    }

    public async Task LeaveWorldAsync(GameClient client)
    {
        await RefreshAsync(client);
        _lastTick.TryRemove(client.ConnectionInfo.CharacterHandle, out _);
    }
}
