using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Rates;
using Navislamia.Game.Services.Stats;
using Serilog;

namespace Navislamia.Game.Services.GmCommands;

/// <summary>
/// Runs the GM commands typed in chat. Parsing, permissions and argument bounds live in <see
/// cref="GmCommandParser"/>, <see cref="GmCommandCatalog"/> and <see cref="GmCommandRules"/>; this class
/// only reuses what the server already does — <see cref="IWarpService"/> for a warp, <see
/// cref="ICombatService"/> for a kill, <see cref="ILevelingService"/> for a level-up, <see
/// cref="ICharacterService"/> for an item — so a command can never take a path the game itself does not
/// take. Every answer is a system chat line from <c>@SYSTEM</c>, NGemity's convention.
/// </summary>
public partial class GmCommandService : IGmCommandService
{
    public const string SystemSender = "@SYSTEM";

    /// <summary>The swing timing <c>CombatService</c> uses, so a <c>/doit</c> kill animates like a swing.</summary>
    private const ushort KillAttackDelayMs = 1200;

    private readonly ILogger _logger = Log.ForContext<GmCommandService>();

    /// <summary>The audit trail of staff commands, under the <c>StaffAudit</c> source context.</summary>
    private readonly ILogger _auditLog = Log.ForContext("SourceContext", "StaffAudit");
    private readonly IWarpService _warpService;
    private readonly ICombatService _combatService;
    private readonly ILevelingService _levelingService;
    private readonly IStatService _statService;
    private readonly ICharacterService _characterService;
    private readonly IItemSortCatalog _itemCatalog;
    private readonly MonsterWorldState _monsterState;
    private readonly SkillCatalog _skillCatalog;
    private readonly ISkillCastService _skillCastService;
    private readonly IStateCatalog _stateCatalog;
    private readonly IRateService _rateService;
    private readonly Progression.ITitleService _titles;

    private readonly Creatures.ICreatureService _creatures;
    private readonly Party.IPartyService _parties;
    private readonly IResurrectionService _resurrection;
    private readonly Friends.IFriendService _friends;
    private readonly Guilds.IGuildService _guildService;
    private readonly Auction.IAuctionService _auctions;
    private readonly ItemShop.IItemShopService _itemShop;
    private readonly ICommercialStorageService _commercialStorage;
    private readonly IQuestService _quests;
    private readonly IItemMatchCatalog _itemMatch;
    private readonly Maintenance.IDatabaseBackupService _backup;
    private readonly WorldEvents.IWorldEventService _worldEvents;
    private readonly AntiBot.IBotJailService _jail;

    public GmCommandService(IWarpService warpService, ICombatService combatService,
        ILevelingService levelingService, IStatService statService, ICharacterService characterService,
        IItemSortCatalog itemCatalog, MonsterWorldState monsterState, SkillCatalog skillCatalog,
        ISkillCastService skillCastService, IStateCatalog stateCatalog, IRateService rateService,
        Progression.ITitleService titles = null, Creatures.ICreatureService creatures = null, Party.IPartyService parties = null,
        IResurrectionService resurrection = null, Friends.IFriendService friends = null,
        Jobs.IJobChangeService jobChange = null, Guilds.IGuildService guildService = null, Auction.IAuctionService auctions = null,
        ItemShop.IItemShopService itemShop = null, ICommercialStorageService commercialStorage = null,
        IQuestService quests = null, IItemMatchCatalog itemMatch = null,
        Maintenance.IDatabaseBackupService backup = null, WorldEvents.IWorldEventService worldEvents = null,
        AntiBot.IBotJailService jail = null)
    {
        _worldEvents = worldEvents;
        _jail = jail;
        _backup = backup;
        _itemMatch = itemMatch;
        _quests = quests;
        _itemShop = itemShop;
        _commercialStorage = commercialStorage;
        _jobChange = jobChange;
        _guildService = guildService; _auctions = auctions;
        _friends = friends;
        _creatures = creatures;
        _parties = parties; _resurrection = resurrection;
        _rateService = rateService;
        _titles = titles;
        _warpService = warpService;
        _combatService = combatService;
        _levelingService = levelingService;
        _statService = statService;
        _characterService = characterService;
        _itemCatalog = itemCatalog;
        _monsterState = monsterState;
        _skillCatalog = skillCatalog;
        _skillCastService = skillCastService;
        _stateCatalog = stateCatalog;
    }

    /// <summary>
    /// <c>onBattleMode</c> / <c>onNormalMode</c> (<c>GameMessage.cpp:1890-1960</c>): the client itself sends
    /// <c>/battle %u</c> and <c>/normal %u</c> (<c>SFrame.exe</c>) with the handle of the character or of one of its
    /// summons when it draws or sheathes. The stance of that creature changes and its status goes to whoever sees
    /// it; anything else — no handle, someone else's — is dropped without a word, as the official does.
    /// </summary>
    private static void SetBattleMode(GameClient client, string[] args, bool on)
    {
        var info = client.ConnectionInfo;
        if (args.Length < 1 || !uint.TryParse(args[0], out var handle) || handle == 0)
        {
            return;
        }

        if (handle == info.CharacterHandle)
        {
            info.IsBattleMode = on;
            client.SendActorStatus();
            return;
        }

        var summon = Array.Find(info.Summons, s => s.Handle == handle);
        if (summon is null)
        {
            return;
        }

        summon.BattleMode = on;
        client.SendToSelfAndObservers(GameCharacterPackets.BuildStatusChange(handle, ActorStatus.ForSummon(on)));
    }

    public async Task HandleAsync(GameClient client, string message, IEnumerable<GameClient> everyone)
    {
        var info = client.ConnectionInfo;
        if (info.CharacterHandle == 0)
        {
            return;
        }

        if (!GmCommandParser.TryParse(message, out var line))
        {
            Reply(client, "Type /help for the list of commands.");
            return;
        }

        if (!GmCommandCatalog.TryResolve(line.Name, info.CharacterPermission, out var definition))
        {
            if (GmCommandCatalog.Exists(line.Name))
            {
                _logger.Warning("{clientTag} ({name}, permission {permission}) tried the privileged /{command}",
                    client.ClientTag, info.CharacterName, info.CharacterPermission, line.Name);
            }

            Reply(client, $"Unknown command: /{line.Name}. Type /help.");
            return;
        }

        // The official logs every command of a caller with a permission (LM_CHEAT, GameMessage.cpp:5682); here
        // every command of a staff member, privileged or not, on its own context so it can have its own file.
        var role = StaffRoles.Of(info.CharacterPermission);
        if (role > StaffRole.Player)
        {
            _auditLog.Information("{account} {name} {role} ({clientTag}) ran /{command} {arguments}", info.AccountName,
                info.CharacterName, StaffRoles.Name(role), client.ClientTag, line.Name, line.Rest);
        }

        try
        {
            await RunAsync(client, definition, line, everyone);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "GM command /{command} failed for {clientTag}", line.Name, client.ClientTag);
            Reply(client, $"/{line.Name} failed, see the server log.");
        }
    }

    private async Task RunAsync(GameClient client, GmCommandDefinition definition, GmCommandLine line,
        IEnumerable<GameClient> everyone)
    {
        var info = client.ConnectionInfo;
        if (await RunOfficialAsync(client, definition, line, everyone)) return;
        if (await RunCharacterAsync(client, definition, line)) return;
        if (await RunEventAsync(client, definition, line.Args, everyone)) return;
        switch (definition.Command)
        {
            case GmCommand.Hold:
                var args = line.Args;
                uint holdHandle = 0;
                var hold = true;
                var switches = args;
                if (args.Length > 0 && uint.TryParse(args[0], out holdHandle)) switches = args.Skip(1).ToArray();
                else if (args.Length > 0 && args[0].ToLowerInvariant() is not ("on" or "off"))
                { Usage(client, definition); break; }
                if (!GmCommandRules.TryParseSwitch(switches, true, out hold) || args.Length > 2)
                { Usage(client, definition); break; }
                var heldCount = 0;
                foreach (var summon in info.Summons.Where(s => holdHandle == 0 || s.Handle == holdHandle))
                    if (_creatures?.HoldSummon(client, summon.Handle, hold) == true) heldCount++;
                Reply(client, heldCount == 0 ? "No available summon." : hold ? "Summon hold enabled." : "Summon hold disabled.");
                break;
            case GmCommand.Titles:
                await ShowTitlesAsync(client, definition, line.Args);
                break;
            case GmCommand.Favor:
                await ShowFavorAsync(client);
                break;
            case GmCommand.Title:
                if (line.Args.Length != 1 || !int.TryParse(line.Args[0], out var titleId) || titleId < 0)
                { Usage(client, definition); break; }
                Reply(client, _titles is null ? "This title is not available."
                    : TitleAnswer(await _titles.ChooseMainAsync(client, titleId), $"Title: {titleId}."));
                break;
            case GmCommand.SubTitle:
                if (line.Args.Length != 2 || !int.TryParse(line.Args[0], out var subSlot) || subSlot is < 1 or > 5
                    || !int.TryParse(line.Args[1], out var subTitleId) || subTitleId < 0)
                { Usage(client, definition); break; }
                Reply(client, _titles is null ? "This title is not available."
                    : TitleAnswer(await _titles.ChooseSubAsync(client, subSlot - 1, subTitleId),
                        $"Secondary title {subSlot}: {subTitleId}."));
                break;
            case GmCommand.Help:
                foreach (var available in GmCommandCatalog.AvailableTo(info.CharacterPermission))
                {
                    Reply(client, available.Usage);
                }

                break;

            case GmCommand.Position:
                Reply(client, GmCommandRules.FormatPosition(info.X, info.Y, info.Z, info.Layer));
                break;

            case GmCommand.Sitdown:
                if (!IsAlive(info))
                {
                    Reply(client, "You cannot sit down while dead.");
                    break;
                }

                // NGemity cancels the attack before sitting down (onCheatSitdown): a seated character does
                // not keep swinging.
                _combatService.StopAttack(client);
                info.IsSitting = true;
                client.SendActorStatus();
                break;

            case GmCommand.Ride:
                // onCheatRide: the summon's handle as the last token (the client's mount button sends it).
                if (line.Args.Length == 0 || !uint.TryParse(line.Args[^1], out var rideHandle) || _creatures is null)
                {
                    Usage(client, definition);
                    break;
                }

                // How the 7.3 client asks to get off is not established (it carries "/ride %u" and no
                // "/unride"): a /ride while riding, on handle 0 or on the mount itself, gets off.
                if (info.RideHandle != 0 && (rideHandle == 0 || rideHandle == info.RideHandle))
                {
                    _creatures.Unmount(client);
                    break;
                }

                _creatures.Mount(client, rideHandle);
                break;

            case GmCommand.Unride:
                _creatures?.Unmount(client);
                // UnMount takes a ride item's riding state away too.
                if (Riding.ItemRiding.Current(info) is { } itemRide)
                {
                    _skillCastService.RemoveState(client, itemRide.StateId);
                }

                break;

            case GmCommand.Standup:
                info.IsSitting = false;
                client.SendActorStatus();
                break;

            case GmCommand.Battle:
            case GmCommand.Normal:
                SetBattleMode(client, line.Args, definition.Command == GmCommand.Battle);
                break;

            case GmCommand.Walk:
                if (!GmCommandRules.TryParseSwitch(line.Args, !info.IsWalking, out var walking))
                {
                    Usage(client, definition);
                    break;
                }

                info.IsWalking = walking;
                client.SendActorStatus();
                break;

            case GmCommand.KillAll:
                Reply(client, $"{KillVisibleMonsters(client)} monster(s) killed.");
                break;

            case GmCommand.Notice:
                if (line.Rest.Length == 0)
                {
                    Usage(client, definition);
                    break;
                }

                SendNotice(info.CharacterName, line.Rest, everyone);
                break;

            case GmCommand.Warp:
                if (!GmCommandRules.TryParseWarp(line.Args, out var x, out var y))
                {
                    Usage(client, definition);
                    break;
                }

                info.IsSitting = false;
                _warpService.Warp(client, x, y);
                Reply(client, string.Create(CultureInfo.InvariantCulture, $"Warped to {x:0.##} {y:0.##}."));
                break;

            case GmCommand.Item:
                await GiveItemAsync(client, definition, line);
                break;

            case GmCommand.Gold:
                if (!GmCommandRules.TryParseGold(line.Args, out var delta))
                {
                    Usage(client, definition);
                    break;
                }

                lock (info.GoldLock)
                {
                    info.CharacterGold = GmCommandRules.ApplyGold(info.CharacterGold, delta);
                }

                client.Connection.Send(GameCharacterPackets.BuildGoldUpdate(info.CharacterGold, info.CharacterChaos));
                Reply(client, $"Gold: {info.CharacterGold}.");
                break;

            case GmCommand.Level:
                RaiseLevel(client, definition, line);
                break;

            case GmCommand.Heal:
                if (!IsAlive(info))
                {
                    Reply(client, "You are dead: resurrect first.");
                    break;
                }

                RestoreVitals(client);
                Reply(client, "HP and MP restored.");
                break;

            case GmCommand.Die:
                if (!IsAlive(info))
                {
                    Reply(client, "You are already dead.");
                    break;
                }

                // Dead is HP 0 and nothing else in this version: the client learns it from the hp property,
                // exactly as from a killing swing.
                info.IsSitting = false;
                info.CharacterHp = 0;
                // A death stops the walk too: without it /die while walking left the client walking a dead body.
                _combatService.HaltOnDeath(client);
                client.Connection.Send(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", 0));
                break;

            case GmCommand.Exp:
                if (!GmCommandRules.TryParseAmount(line.Args, true, out var exp))
                {
                    Usage(client, definition);
                    break;
                }

                // The ordinary kill path: add the experience, publish it, and let the leveling service
                // resolve however many levels it is worth (CombatService.AwardKill does the same).
                info.CharacterExp = GmCommandRules.AddClamped(info.CharacterExp, exp);
                client.Connection.Send(GameCharacterPackets.BuildExpUpdate(info.CharacterHandle,
                    info.CharacterExp, info.CharacterJp));
                _levelingService.ApplyExperience(client);
                Reply(client, $"Exp: {info.CharacterExp} (level {info.CharacterLevel}).");
                break;

            case GmCommand.Jp:
                if (!GmCommandRules.TryParseAmount(line.Args, false, out var jp))
                {
                    Usage(client, definition);
                    break;
                }

                info.CharacterJp = GmCommandRules.AddClamped(info.CharacterJp, jp);
                client.Connection.Send(GameCharacterPackets.BuildExpUpdate(info.CharacterHandle,
                    info.CharacterExp, info.CharacterJp));
                Reply(client, $"JP: {info.CharacterJp}.");
                break;

            case GmCommand.JobLevel:
                RaiseJobLevel(client, definition, line);
                break;

            case GmCommand.Learn:
                await LearnSkillAsync(client, definition, line);
                break;

            case GmCommand.Buff:
                ApplyBuff(client, definition, line);
                break;

            case GmCommand.Immortal:
                if (!GmCommandRules.TryParseSwitch(line.Args, !info.IsImmortal, out var immortal))
                {
                    Usage(client, definition);
                    break;
                }

                info.IsImmortal = immortal;
                Reply(client, immortal ? "Immortal: monsters deal no damage." : "Mortal again.");
                break;

            case GmCommand.Speed:
                if (!GmCommandRules.TryParseSpeed(line.Args, out var speed))
                {
                    Usage(client, definition);
                    break;
                }

                info.MoveSpeedOverride = speed;
                SendStats(client);
                Reply(client, speed is { } set ? $"Move speed: {set}." : "Move speed reset.");
                break;

            case GmCommand.Pk:
                if (!GmCommandRules.TryParseSwitch(line.Args, !info.PkMode, out var pk))
                {
                    Usage(client, definition);
                    break;
                }

                // PkMode reaches the client through the status mask only, and the session save persists it:
                // the client's own packets 800/801 apply the same pair, through the same
                // GameClient.SendActorStatus.
                info.PkMode = pk;
                client.SendActorStatus();
                Reply(client, pk ? "PK mode on." : "PK mode off.");
                break;

            case GmCommand.Home:
                if (info.RespawnX == 0 && info.RespawnY == 0)
                {
                    Reply(client, "No return point is known for this session.");
                    break;
                }

                // The resurrection return point: the position the character entered the world at, on its
                // own layer (ResurrectionService does the same before warping).
                info.IsSitting = false;
                info.Layer = info.RespawnLayer;
                _warpService.Warp(client, info.RespawnX, info.RespawnY);
                Reply(client, "Back at the return point.");
                break;

            case GmCommand.Target:
                DescribeTarget(client);
                break;

            case GmCommand.Save:
                await _skillCastService.SaveBuffsAsync(client);
                await _characterService.SaveProgressAsync(info.CharacterName, info.ReadProgress);
                Reply(client, "Progress saved.");
                break;

            case GmCommand.Backup:
                if (_backup is null)
                {
                    Reply(client, "No backup on this server.");
                    break;
                }

                Reply(client, "Backup started.");
                Reply(client, (await _backup.RunAsync()).Message);
                break;

            case GmCommand.Chaos:
                if (!GmCommandRules.TryParseAmount(line.Args, false, out var chaos))
                {
                    Usage(client, definition);
                    break;
                }

                info.CharacterChaos = GmCommandRules.ApplyChaos(info.CharacterChaos, chaos);
                client.Connection.Send(GameCharacterPackets.BuildGoldUpdate(info.CharacterGold, info.CharacterChaos));
                Reply(client, $"Chaos: {info.CharacterChaos}.");
                break;

            case GmCommand.Rate:
                RunRate(client, definition, line, everyone);
                break;

            case GmCommand.Rates:
                ShowRates(client, detailed: false);
                break;

            case GmCommand.GameTime:
                // Without an argument: the clock as it stands. With one: shift the in-world clock by that many
                // hours for everyone (0 puts it back on real time) and resend TS_SC_GAME_TIME to every player.
                if (line.Args.Length > 0)
                {
                    if (!double.TryParse(line.Args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var hours)
                        || double.IsNaN(hours) || Math.Abs(hours) > 24 * 365)
                    {
                        Usage(client, definition);
                        break;
                    }

                    WorldClock.OffsetSeconds = (long)Math.Round(hours * 3600);
                    foreach (var player in everyone)
                    {
                        player.SendGameTime();
                    }
                }

                var clock = DateTimeOffset.FromUnixTimeSeconds((long)WorldClock.GameTimeNow);
                Reply(client, string.Create(CultureInfo.InvariantCulture,
                    $"Game time {clock:yyyy-MM-dd HH:mm:ss} UTC, offset {WorldClock.OffsetSeconds / 3600.0:0.##} h."));
                break;

            default:
                _logger.Error("GM command {command} has no handler", definition.Command);
                break;
        }
    }

    /// <summary>
    /// <c>/doit</c>: NGemity force-kills every monster in the visible regions (onCheatKillAll). Here the
    /// set is the monsters this client has been streamed, which is the same view. Each kill goes through
    /// <see cref="ICombatService.ApplyDamage"/> with the monster's remaining HP, so the corpse, the drops,
    /// the reward and the respawn are the ordinary ones; the attack event that follows is what plays the
    /// death on the client, exactly as after a killing swing.
    /// </summary>
    private int KillVisibleMonsters(GameClient client)
    {
        var info = client.ConnectionInfo;
        List<(long InstanceId, uint Handle)> visible;
        lock (info.MonsterVisibilityLock)
        {
            visible = info.SpawnedMonsters.Select(pair => (pair.Key, pair.Value)).ToList();
        }

        var killed = 0;
        foreach (var (instanceId, handle) in visible)
        {
            if (!_monsterState.IsAlive(instanceId))
            {
                continue;
            }

            var hp = _monsterState.GetHp(instanceId);
            if (hp <= 0)
            {
                continue;
            }

            var targetHp = _combatService.ApplyDamage(client, instanceId, handle, hp);
            client.Connection.Send(GameAttackPackets.BuildAttackEvent(info.CharacterHandle, handle,
                KillAttackDelayMs, KillAttackDelayMs, GameAttackPackets.ActionAttack, hp, targetHp,
                _monsterState.GetMp(instanceId), info.CharacterHp, info.CharacterMp));
            killed++;
        }

        return killed;
    }

    private void SendNotice(string sender, string text, IEnumerable<GameClient> everyone) =>
        Broadcast(sender, text, everyone);

    /// <summary>
    /// A notice line (<c>CHAT_NOTICE</c>) to every player in the world — <c>/notice</c>, and the rate event
    /// announcements, which are sent from a timer as well as from a command.
    /// </summary>
    public static void Broadcast(string sender, string text, IEnumerable<GameClient> everyone)
    {
        var packet = GameChatPackets.BuildChat(sender, (byte)ChatType.Notice, text);
        foreach (var recipient in everyone ?? Enumerable.Empty<GameClient>())
        {
            if (recipient?.ConnectionInfo.CharacterHandle is > 0)
            {
                recipient.Connection.Send(packet);
            }
        }
    }

    private async Task GiveItemAsync(GameClient client, GmCommandDefinition definition, GmCommandLine line)
    {
        if (!GmCommandRules.TryParseItem(line.Args, out var code, out var count))
        {
            Usage(client, definition);
            return;
        }

        // An unknown code would persist a row the client cannot render and the stat catalogue cannot read.
        if (!_itemCatalog.Contains(code))
        {
            Reply(client, $"Unknown item code {code}.");
            return;
        }

        var added = await _characterService.AddItemAsync(client.ConnectionInfo.CharacterName, code, count);
        if (added is null)
        {
            Reply(client, "The item could not be added.");
            return;
        }

        foreach (var packet in GameCharacterPackets.BuildInventory(new[] { added }))
        {
            client.Connection.Send(packet);
        }

        Reply(client, $"Item {code} x{Math.Min(count, added.Amount)} added.");
    }

    /// <summary>
    /// <c>/level</c>: raises the cumulative experience to the target's threshold and lets
    /// <see cref="ILevelingService.ApplyExperience"/> run the ordinary level-up — the same packets, stats
    /// and HP refill as a level earned by killing. The level persists through the session save.
    /// </summary>
    private void RaiseLevel(GameClient client, GmCommandDefinition definition, GmCommandLine line)
    {
        var info = client.ConnectionInfo;
        var maxLevel = _levelingService.MaxLevel;
        if (maxLevel == 0)
        {
            Reply(client, "Leveling is disabled: no level threshold is loaded.");
            return;
        }

        if (!GmCommandRules.TryParseLevel(line.Args, info.CharacterLevel, maxLevel, out var target))
        {
            Reply(client, $"Usage: {definition.Usage}, above {info.CharacterLevel} and at most {maxLevel}.");
            return;
        }

        if (!_levelingService.TryGetExperienceFor(target, out var exp))
        {
            Reply(client, $"No experience threshold is loaded for level {target}.");
            return;
        }

        info.CharacterExp = Math.Max(info.CharacterExp, exp);
        client.Connection.Send(GameCharacterPackets.BuildExpUpdate(info.CharacterHandle, info.CharacterExp,
            info.CharacterJp));
        _levelingService.ApplyExperience(client);
        Reply(client, $"Level {info.CharacterLevel}.");
    }

    /// <summary>
    /// <c>/joblevel</c>: each step goes through <see cref="ILevelingService.ApplyJobLevelUp"/>, the path of
    /// the JLv-up button, after crediting exactly the JP that step costs, so the JP balance is unchanged
    /// and the client receives the very sequence it knows (exp update, <c>job_level</c> property, result
    /// 410, stat refresh). The climb stops where the JP curve caps the tier.
    /// </summary>
    private void RaiseJobLevel(GameClient client, GmCommandDefinition definition, GmCommandLine line)
    {
        var info = client.ConnectionInfo;
        var current = Math.Max(1, info.CharacterJobLevel);
        if (!GmCommandRules.TryParseJobLevel(line.Args, current, out var target))
        {
            Reply(client, $"Usage: {definition.Usage}, above {current}.");
            return;
        }

        while (info.CharacterJobLevel < target)
        {
            if (!_levelingService.TryGetNextJobLevelCost(info.PreviousJobs.Count, Math.Max(1, info.CharacterJobLevel), out var cost))
            {
                break;
            }

            var before = info.CharacterJobLevel;
            info.CharacterJp = GmCommandRules.AddClamped(info.CharacterJp, cost);
            _levelingService.ApplyJobLevelUp(client, info.CharacterHandle);
            if (info.CharacterJobLevel <= before)
            {
                // Refused for a reason the cost did not cover: give the credited JP back and stop.
                info.CharacterJp = GmCommandRules.AddClamped(info.CharacterJp, -cost);
                break;
            }
        }

        Reply(client, info.CharacterJobLevel >= target
            ? $"Job level {info.CharacterJobLevel}."
            : $"Job level {info.CharacterJobLevel}: the JP curve caps the tier here.");
    }

    /// <summary>
    /// <c>/learn</c>: writes the skill level through <see cref="ICharacterService.SaveLearnedSkillAsync"/>,
    /// the persistence of the learning window, with the JP left untouched, then sends the one-record
    /// <c>TS_SC_SKILL_LIST</c> and the refreshed stats a learnt passive needs. The job restriction is
    /// ignored on purpose: a GM may learn any skill the catalogue knows.
    /// </summary>
    private async Task LearnSkillAsync(GameClient client, GmCommandDefinition definition, GmCommandLine line)
    {
        var info = client.ConnectionInfo;
        if (!GmCommandRules.TryParseLearn(line.Args, out var skillId, out var level))
        {
            Usage(client, definition);
            return;
        }

        if (!_skillCatalog.TryGetMaxLevel(skillId, out var maxLevel))
        {
            Reply(client, $"Unknown skill {skillId}.");
            return;
        }

        if (level == 0)
        {
            level = maxLevel;
        }

        if (level > maxLevel)
        {
            Reply(client, $"Skill {skillId} stops at level {maxLevel}.");
            return;
        }

        if (!await _characterService.SaveLearnedSkillAsync(info.CharacterName, skillId, level, info.CharacterJp))
        {
            Reply(client, "The skill could not be saved.");
            return;
        }

        info.LearnedSkills[skillId] = level;
        var handle = info.CharacterHandle;
        client.Connection.Send(GameCharacterPackets.BuildSkillList(handle,
            new[] { new KeyValuePair<int, byte>(skillId, level) }));

        _statService.RefreshPassives(info);
        SendStats(client);
        Reply(client, $"Skill {skillId} level {level} learnt.");
    }

    private static string TitleAnswer(Progression.TitleChoice choice, string done) => choice switch
    {
        Progression.TitleChoice.Done => done,
        Progression.TitleChoice.InUse => "This title is already worn.",
        Progression.TitleChoice.CoolingDown => "The main title can only change every 5 minutes.",
        Progression.TitleChoice.RateTooHigh => "Only a title of rate 5 or less can be a secondary title.",
        Progression.TitleChoice.InvalidSlot => "The secondary title slots are 1 to 5.",
        _ => "This title is not available."
    };

    /// <summary>Both stat packets and the max HP/MP properties, as every stat trigger sends them.</summary>
    private void SendStats(GameClient client)
    {
        var handle = client.ConnectionInfo.CharacterHandle;
        var stats = _statService.Compute(client.ConnectionInfo);
        client.Connection.Send(GameStatPackets.BuildStatInfo(handle, stats.Total, StatInfoType.Total));
        client.Connection.Send(GameStatPackets.BuildStatInfo(handle, stats.ByItem, StatInfoType.ByItem));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "max_hp", (int)stats.Total.MaxHp));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "max_mp", (int)stats.Total.MaxMp));
    }

    /// <summary>
    /// <c>/buff</c>: the state goes through <see cref="ISkillCastService.ApplyState"/>, the same path as a
    /// cast buff, so its icon, countdown, expiry and stat contribution are the ordinary ones. An id outside
    /// <c>StateResource</c> is refused: the client would receive a state code nothing describes.
    /// </summary>
    private void ApplyBuff(GameClient client, GmCommandDefinition definition, GmCommandLine line)
    {
        if (!GmCommandRules.TryParseBuff(line.Args, out var stateId, out var level, out var seconds))
        {
            Usage(client, definition);
            return;
        }

        if (!_stateCatalog.Exists(stateId))
        {
            Reply(client, $"Unknown state {stateId}.");
            return;
        }

        _skillCastService.ApplyState(client, stateId, level, (uint)(seconds * ServerClock.TicksPerSecond));
        var iconNote = ClientStateIconCatalog.HasIcon(stateId)
            ? string.Empty
            : " (no icon in client 7.3 db_tenacity.rdb)";
        Reply(client, $"State {stateId} level {level} for {seconds} s.{iconNote}");
    }

    /// <summary>
    /// <c>/favor</c>: displays the character's persisted quest favor counters in system chat.
    /// The official Rappelz client has no packet or UI to display favor (<c>StructPlayer::m_vFavorInfo</c> is server-only).
    /// </summary>
    private async Task ShowFavorAsync(GameClient client)
    {
        if (_quests is null)
        {
            Reply(client, "Favor is not available.");
            return;
        }

        var favors = await _quests.GetFavorsAsync(client.ConnectionInfo.CharacterName);
        if (favors.Count == 0)
        {
            Reply(client, "No favor recorded.");
            return;
        }

        Reply(client, "Favor: " + string.Join(", ", favors.Select(f => $"{f.FavorId}={f.Value}")));
    }

    /// <summary><c>/target</c>: what the server knows of the current target, read without touching it.</summary>
    private void DescribeTarget(GameClient client)
    {
        var info = client.ConnectionInfo;
        var handle = info.TargetHandle;
        if (handle == 0)
        {
            Reply(client, "No target.");
            return;
        }

        if (!info.TryResolveMonster(handle, out var instanceId) ||
            !_monsterState.TryGetInstance(instanceId, out var monster))
        {
            Reply(client, $"Target {handle:X8} is not a visible monster.");
            return;
        }

        var state = _monsterState.IsAlive(instanceId) ? string.Empty : " (dead)";
        Reply(client, $"Monster {monster.MonsterId} lv {monster.Level} HP {_monsterState.GetHp(instanceId)}/" +
                      $"{monster.Hp} handle {handle:X8}{state}");
    }

    private void RestoreVitals(GameClient client)
    {
        var info = client.ConnectionInfo;
        var stats = _statService.Compute(info).Total;
        var maxHp = (int)stats.MaxHp;
        var maxMp = (int)stats.MaxMp;
        info.CharacterHp = maxHp;
        info.CharacterMaxHp = maxHp;
        info.CharacterMp = maxMp;

        var handle = info.CharacterHandle;
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "max_hp", maxHp));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "hp", maxHp));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "max_mp", maxMp));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "mp", maxMp));
    }

    private static bool IsAlive(ConnectionInfo info) => MonsterAiRules.IsAlive(info.CharacterHp);

    /// <summary>
    /// <c>/rate</c>: shows the rates, starts an event (announced to every player) or ends one early. A new
    /// event on a type replaces the one running on it; the running events survive a restart
    /// (<see cref="RateService"/>), and their end is announced by <see cref="RateEventTicker"/>.
    /// </summary>
    private void RunRate(GameClient client, GmCommandDefinition definition, GmCommandLine line,
        IEnumerable<GameClient> everyone)
    {
        if (!GmCommandRules.TryParseRate(line.Args, _rateService.MaxEventMultiplier, out var command))
        {
            Usage(client, definition);
            Reply(client, string.Create(CultureInfo.InvariantCulture,
                $"Multiplier 0..{RateEventBook.FormatMultiplier(_rateService.MaxEventMultiplier)}, duration such as 3600, 30m, 2h, 1d."));
            return;
        }

        var gm = client.ConnectionInfo.CharacterName;
        switch (command.Kind)
        {
            case RateCommandKind.Show:
                ShowRates(client, detailed: true);
                break;

            case RateCommandKind.Start:
                var announcement = _rateService.StartEvent(command.Types, command.Multiplier, command.Duration, gm);
                Broadcast(SystemSender, announcement, everyone);
                break;

            case RateCommandKind.Reset:
                var notices = _rateService.ResetEvents(command.Types, gm);
                if (notices.Count == 0)
                {
                    Reply(client, $"No {RateTypes.Label(command.Types)} event is running.");
                }

                foreach (var notice in notices)
                {
                    Broadcast(SystemSender, notice, everyone);
                }

                break;
        }
    }

    /// <summary>
    /// The effective rates, one line each. <c>/rates</c> shows what a player earns; <c>/rate</c> adds the base,
    /// the event share and the settings that are not multipliers.
    /// </summary>
    private void ShowRates(GameClient client, bool detailed)
    {
        foreach (var status in _rateService.Status())
        {
            var text = $"{RateTypes.Label(status.Type)} x{RateEventBook.FormatMultiplier(status.Effective)}";
            if (status.Remaining is { } remaining)
            {
                text += detailed
                    ? $" (base x{RateEventBook.FormatMultiplier(status.Base)}, event x{RateEventBook.FormatMultiplier(status.Event)}, {RateEventBook.FormatDuration(remaining)} left)"
                    : $" (event, {RateEventBook.FormatDuration(remaining)} left)";
            }

            Reply(client, text);
        }

        if (detailed)
        {
            Reply(client, $"Respawn {RateEventBook.FormatDuration(_rateService.MonsterRespawnDelay)}, " +
                          $"ground items {RateEventBook.FormatDuration(_rateService.GroundItemLifetime)}, " +
                          $"skill JP cost x{RateEventBook.FormatMultiplier(_rateService.SkillJpCost)}, " +
                          $"job level JP cost x{RateEventBook.FormatMultiplier(_rateService.JobLevelJpCost)}.");
        }
    }

    private static void Usage(GameClient client, GmCommandDefinition definition) =>
        Reply(client, $"Usage: {definition.Usage}");

    private static void Reply(GameClient client, string text) =>
        client.Connection.Send(GameChatPackets.BuildChat(SystemSender, (byte)ChatType.System, text));
}
