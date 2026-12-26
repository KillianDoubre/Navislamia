using System.Globalization;
using Microsoft.Extensions.Configuration;
using Navislamia.Game.Maps.Collision;
using Npgsql;

namespace Navislamia.LoadTest;

/// <summary>
/// The run's settings. Addresses and XRC4 keys default to what the repository's own servers read
/// (<c>AuthServer/appsettings.json</c>, <c>DevConsole/appsettings.json</c>), found by walking up to
/// <c>Navislamia.sln</c>; every one can be given on the command line instead.
/// </summary>
public sealed class LoadOptions
{
    public string Command { get; private set; } = "help";

    public string AuthIp { get; private set; } = "127.0.0.1";
    public int AuthPort { get; private set; } = 4601;
    public string AuthKey { get; private set; } = "t@`o{i`n`TQ;<pPsPD";
    public string GameKey { get; private set; } = "t@`o{i`n`TQ;<pPsPD";
    public string? GameIp { get; private set; }
    public int? GamePort { get; private set; }
    public ushort? ServerIndex { get; private set; }

    public string Prefix { get; private set; } = "load";
    public string Password { get; private set; } = "load";
    public int Count { get; private set; } = 100;

    public int[] Stages { get; private set; } = { 50, 100 };
    public int HoldSeconds { get; private set; } = 120;
    public double RampPerSecond { get; private set; } = 5;
    public int Seed { get; private set; } = 7300;

    public bool Combat { get; private set; } = true;
    public double MoveInterval { get; private set; } = 3;
    public double ChatInterval { get; private set; } = 20;
    public float WalkRadius { get; private set; } = 120;
    public float HuntRange { get; private set; } = 250;
    public double AttackSeconds { get; private set; } = 15;

    /// <summary>
    /// Spells, equipment, items, trades and the other gestures (<c>Bot.Actions.cs</c>); <c>--no-actions</c> leaves the
    /// walks, the chat and the swings, as the runs before them. They need Telecaster: see <see cref="Outfitter"/>.
    /// </summary>
    public bool Actions { get; internal set; } = true;

    /// <summary>How many different items each bag holds on average besides the kit (<see cref="BagFiller"/>); 0 = the kit alone.</summary>
    public int Bag { get; private set; }

    /// <summary>
    /// The loading test: every bot loads its character over and over, lobby, world, lobby, instead of playing
    /// (<see cref="LoadedCharacters"/>).
    /// </summary>
    public bool Reload { get; private set; }

    /// <summary>What the loading test loads, null in the others.</summary>
    public LoadedCharacters? Characters { get; internal set; }

    /// <summary>
    /// Seconds played before the hold, once every bot is in. A server just started needs some twenty: its first loads
    /// compile its code (<c>bench.py</c> plays them apart).
    /// </summary>
    public int WarmSeconds { get; private set; }

    /// <summary>The characters of the loading test wear a full set of equipment.</summary>
    public bool Worn { get; private set; }

    /// <summary>What the filler put in the bags, null without <c>--bag</c>.</summary>
    public BagFiller? Bags { get; internal set; }

    /// <summary>Seconds between two spells of a fight, when one is ready.</summary>
    public double CastInterval { get; private set; } = 3;

    /// <summary>Seconds between two of the small gestures of a bot.</summary>
    public double ActionInterval { get; private set; } = 10;

    /// <summary>Every bot created with the first race's look, so they all start on the same point and see each other.</summary>
    public bool Crowd { get; private set; }

    /// <summary>Bots grouped in parties of this size (2 to 8) through the party window's chat commands; 0 = none.</summary>
    public int PartySize { get; private set; }

    /// <summary>Seconds between two party chat lines of a party member (0 = none).</summary>
    public double PartyChatInterval { get; private set; } = 15;

    /// <summary>Combat scenario: the bots are sent (GM <c>/warp</c>, <c>/immortal</c>, <c>/level</c>) to this many hunting grounds; 0 = none.</summary>
    public int Hunt { get; private set; }

    /// <summary>The level the hunters raise themselves to (<c>/level</c>), so they kill what they hit.</summary>
    public int HuntLevel { get; private set; } = 60;

    public int HuntMinLevel { get; private set; } = 1;

    /// <summary>Where the test characters are put back before the run (<c>--place x,y</c>), or null.</summary>
    public (float X, float Y)? Place { get; private set; }
    public int HuntMaxLevel { get; private set; } = 60;

    /// <summary>Full CPU sampling over ETW (kernel samples with native and managed stacks); needs an elevated process.</summary>
    public bool Etw { get; private set; }

    /// <summary>CPU sampling of the server during each stage (EventPipe), analysed into hot lines and paths after the run.</summary>
    public bool Profile { get; private set; }

    /// <summary>Length of the sampled window, centred in each stage's hold.</summary>
    public int ProfileSeconds { get; private set; } = 20;

    public string ServerProcess { get; private set; } = "DevConsole";
    public int? ServerPid { get; private set; }
    public string? ReportPath { get; private set; }

    /// <summary>The figures of the report, one JSON object, for a script that compares several runs.</summary>
    public string? JsonPath { get; private set; }

    /// <summary>The client's own obstacles (<c>DevConsole/Maps</c>): a bot does not click inside a wall. Empty without the files.</summary>
    public CollisionMap Obstacles { get; private set; } = CollisionMap.Empty;

    public string? AuthDatabase { get; private set; }
    public string? ArcadiaDatabase { get; private set; }
    public string? RepositoryRoot { get; private set; }
    public string? TelecasterDatabase { get; private set; }

    public static string AccountName(string prefix, int index) => $"{prefix}{index:000}";

    /// <summary>4-18 letters or digits, capitalised like the server's <c>FormatName</c>.</summary>
    public static string CharacterName(string prefix, int index) =>
        char.ToUpperInvariant(prefix[0]) + prefix[1..] + $"{index:000}";

    public static LoadOptions Parse(string[] args)
    {
        var options = new LoadOptions();
        options.ReadRepositoryDefaults();
        if (args.Length == 0) return options;

        options.Command = args[0].ToLowerInvariant();
        if (options.Command is "analyze-etw" or "analyze") return options;
        if (options.Command == "heavy")
        {
            // The heavy preset: a crowd on one point (every bot sees every other one), parties of eight, fast walks and
            // chat, three stages up to 500 clients, and the server's CPU sampled in each. Any option below overrides it.
            options.Command = "run";
            options.Prefix = "heavy";
            options.Stages = new[] { 100, 250, 500 };
            options.HoldSeconds = 90;
            options.RampPerSecond = 20;
            options.MoveInterval = 1.5;
            options.ChatInterval = 8;
            options.WalkRadius = 200;
            options.HuntRange = 500;
            options.Crowd = true;
            // The Gaia starting point of the Island of Trainees, where the first heavy run stood.
            options.Place = (164335, 49510);
            options.PartySize = 8;
            options.PartyChatInterval = 10;
            options.Profile = true;
            options.ProfileSeconds = 20;
        }
        else if (options.Command == "combat")
        {
            // The combat preset: 500 bots spread over 25 hunting grounds by party, immortal, level 60, hunting what
            // they see (combat, monster AI and skills, deaths, drops, rewards, party sharing), CPU sampled.
            options.Command = "run";
            options.Prefix = "heavy";
            options.Stages = new[] { 250, 500 };
            options.HoldSeconds = 120;
            options.RampPerSecond = 20;
            options.MoveInterval = 3;
            options.ChatInterval = 15;
            options.WalkRadius = 150;
            options.HuntRange = 400;
            options.AttackSeconds = 20;
            options.PartySize = 8;
            options.PartyChatInterval = 15;
            options.Hunt = 25;
            options.Profile = true;
            options.ProfileSeconds = 20;
        }

        else if (options.Command is "entry-bare" or "entry-worn" or "entry-heavy")
        {
            // The loading presets: thirty-two players going back and forth between the lobby and the world without a pause,
            // with nothing but consumables, with a full equipment, and with that and a bag of some five hundred items.
            options.Worn = options.Command != "entry-bare";
            options.Bag = options.Command == "entry-heavy" ? 500 : 0;
            options.Command = "run";
            options.Reload = true;
            options.Actions = false;
            options.Prefix = "entry";
            options.Password = "entry";
            options.Stages = new[] { 32 };
            options.HoldSeconds = 20;
            options.WarmSeconds = 2;
            options.RampPerSecond = 32;
        }

        for (var i = 1; i < args.Length; i++)
        {
            var name = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{name} expects a value");
            double Number() => double.Parse(Next(), CultureInfo.InvariantCulture);

            switch (name)
            {
                case "--auth": (options.AuthIp, options.AuthPort) = Endpoint(Next()); break;
                case "--game": { var (ip, port) = Endpoint(Next()); options.GameIp = ip; options.GamePort = port; break; }
                case "--auth-key": options.AuthKey = Next(); break;
                case "--game-key": options.GameKey = Next(); break;
                case "--server-index": options.ServerIndex = ushort.Parse(Next()); break;
                case "--prefix": options.Prefix = Next(); break;
                case "--password": options.Password = Next(); break;
                case "--count": options.Count = int.Parse(Next()); break;
                case "--clients":
                case "--stages":
                    options.Stages = Next().Split(',').Select(int.Parse).ToArray();
                    break;
                case "--hold": options.HoldSeconds = int.Parse(Next()); break;
                case "--warm": options.WarmSeconds = int.Parse(Next()); break;
                case "--ramp": options.RampPerSecond = Number(); break;
                case "--seed": options.Seed = int.Parse(Next()); break;
                case "--no-combat": options.Combat = false; break;
                case "--no-actions": options.Actions = false; break;
                case "--bag": options.Bag = int.Parse(Next()); break;
                case "--cast-interval": options.CastInterval = Number(); break;
                case "--action-interval": options.ActionInterval = Number(); break;
                case "--move-interval": options.MoveInterval = Number(); break;
                case "--chat-interval": options.ChatInterval = Number(); break;
                case "--walk-radius": options.WalkRadius = (float)Number(); break;
                case "--hunt-range": options.HuntRange = (float)Number(); break;
                case "--attack-seconds": options.AttackSeconds = Number(); break;
                case "--crowd": options.Crowd = true; break;
                case "--no-crowd": options.Crowd = false; break;
                case "--parties": options.PartySize = int.Parse(Next()); break;
                case "--party-chat-interval": options.PartyChatInterval = Number(); break;
                case "--hunt": options.Hunt = int.Parse(Next()); break;
                case "--hunt-level": options.HuntLevel = int.Parse(Next()); break;
                case "--hunt-monster-levels":
                {
                    var range = Next().Split('-');
                    options.HuntMinLevel = int.Parse(range[0]);
                    options.HuntMaxLevel = int.Parse(range[^1]);
                    break;
                }
                case "--etw": options.Etw = true; options.Profile = true; break;
                case "--place":
                {
                    var xy = Next().Split(',');
                    options.Place = (float.Parse(xy[0], CultureInfo.InvariantCulture), float.Parse(xy[1], CultureInfo.InvariantCulture));
                    break;
                }
                case "--no-place": options.Place = null; break;
                case "--profile": options.Profile = true; break;
                case "--no-profile": options.Profile = false; break;
                case "--profile-seconds": options.ProfileSeconds = int.Parse(Next()); break;
                case "--server-process": options.ServerProcess = Next(); break;
                case "--server-pid": options.ServerPid = int.Parse(Next()); break;
                case "--report": options.ReportPath = Next(); break;
                case "--json": options.JsonPath = Next(); break;
                default: throw new ArgumentException($"option inconnue : {name}");
            }
        }

        if (options.Prefix.Length == 0 || !options.Prefix.All(char.IsAsciiLetter) || options.Prefix.Length > 15)
            throw new ArgumentException("--prefix: 1 to 15 ASCII letters (the character name is the prefix + 3 digits)");
        if (options.PartySize is 1 or < 0 or > 8)
            throw new ArgumentException("--parties: a party size of 2 to 8 (0 = no party)");
        if (options.Bag is < 0 or > 2000 || (options.Bag > 0 && !options.Actions && !options.Reload))
            throw new ArgumentException("--bag: 1 to 2000 different items per bag, not with --no-actions");
        if (options.CastInterval <= 0 || options.ActionInterval <= 0)
            throw new ArgumentException("--cast-interval, --action-interval: a positive duration");
        if (options.ProfileSeconds <= 0)
            throw new ArgumentException("--profile-seconds: a positive duration");
        if (options.Stages.Length == 0 || options.Stages.Any(n => n <= 0))
            throw new ArgumentException("--stages: a list of positive client counts, for example 50,100");
        return options;
    }

    private static (string, int) Endpoint(string value)
    {
        var parts = value.Split(':');
        return (parts[0], int.Parse(parts[1]));
    }

    private void ReadRepositoryDefaults()
    {
        var root = FindRepository();
        RepositoryRoot = root;
        if (root is null) return;
        Obstacles = CollisionMap.Load(Path.Combine(root, "DevConsole", "Maps"));

        var auth = Load(Path.Combine(root, "AuthServer", "appsettings.json"));
        if (auth is not null)
        {
            AuthIp = auth["Client:Ip"] ?? AuthIp;
            AuthPort = int.TryParse(auth["Client:Port"], out var port) ? port : AuthPort;
            AuthKey = auth["Network:CipherKey"] ?? AuthKey;
            AuthDatabase = new NpgsqlConnectionStringBuilder
            {
                Host = auth["Database:Host"] ?? "localhost",
                Port = int.TryParse(auth["Database:Port"], out var dbPort) ? dbPort : 5432,
                Username = auth["Database:User"] ?? "postgres",
                Password = auth["Database:Password"] ?? "",
                Database = auth["Database:Name"] ?? "auth"
            }.ConnectionString;
        }

        var game = Load(Path.Combine(root, "DevConsole", "appsettings.json"));
        if (game is not null)
        {
            GameKey = game["Network:CipherKey"] ?? GameKey;
            TelecasterDatabase = new NpgsqlConnectionStringBuilder
            {
                Host = game["Database:DataSource"] ?? "localhost",
                Port = int.TryParse(game["Database:Port"], out var dbPort) ? dbPort : 5432,
                Username = game["Database:User"] ?? "postgres",
                Password = game["Database:Password"] ?? "",
                Database = game["Database:TelecasterCatalog"] ?? "Telecaster"
            }.ConnectionString;
            ArcadiaDatabase = new NpgsqlConnectionStringBuilder(TelecasterDatabase)
            {
                Database = game["Database:ArcadiaCatalog"] ?? "Arcadia"
            }.ConnectionString;
        }
    }

    /// <summary>As the servers read it: the environment (<c>Database__Port</c>…) wins over the file, so one set of variables points the three at the same databases.</summary>
    private static IConfiguration? Load(string path) =>
        File.Exists(path) ? new ConfigurationBuilder().AddJsonFile(path, optional: true).AddEnvironmentVariables().Build() : null;

    private static string? FindRepository()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Navislamia.sln"))) return dir.FullName;
            }
        }

        return null;
    }
}
