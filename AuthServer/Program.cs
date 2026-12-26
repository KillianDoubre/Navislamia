using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Navislamia.AuthServer;
using Navislamia.AuthServer.Accounts;
using Navislamia.AuthServer.GameServers;
using Navislamia.AuthServer.Net;
using Navislamia.AuthServer.Sessions;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Packets.Enums;
using Npgsql;
using Serilog;
using Serilog.Events;

var config = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false)
    .AddEnvironmentVariables()
    .Build();

string Get(string key, string fallback) => config[key] ?? fallback;
int GetInt(string key, int fallback) => int.TryParse(config[key], out var v) ? v : fallback;

var logger = new LoggerConfiguration()
    .MinimumLevel.Is(Enum.TryParse<LogEventLevel>(Get("Log:Level", ""), true, out var level) ? level : LogEventLevel.Information)
    .Enrich.With(new Navislamia.Game.LogLineEnricher())
    .WriteTo.Console(outputTemplate:
        "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}");
if (Get("Log:File", "") is { Length: > 0 } logFile)
    logger.WriteTo.File(logFile, rollingInterval: RollingInterval.Day,
        outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}");
Log.Logger = logger.CreateLogger();
Navislamia.Game.Services.ForgottenTasks.Watch();

var cipherKey = Get("Network:CipherKey", "}h79q~B%al;k'y $E");

var registry = new GameServerRegistry();
var keyStore = new OneTimeKeyStore();
var playing = new PlayingAccounts(Log.ForContext<PlayingAccounts>());

// A command answers at once; a server waits for a database that is still starting, then gives up: whoever runs it starts
// it again, where one that stayed up without its accounts would refuse everybody until somebody looked.
var deadline = Environment.TickCount64 + (args.Length > 0 ? 0 : GetInt("Database:StartDelaySeconds", 30) * 1000L);
IAccountService accountService;
SecurityNoStore securityStore;
AccountRepository accounts;
while (true)
try
{
    var connectionString = new NpgsqlConnectionStringBuilder
    {
        Host = Get("Database:Host", "localhost"),
        Port = GetInt("Database:Port", 5432),
        Username = Get("Database:User", "postgres"),
        Password = Get("Database:Password", ""),
        Database = Get("Database:Name", "auth")
    }.ConnectionString;

    var options = new DbContextOptionsBuilder<AuthContext>().UseNpgsql(connectionString).Options;
    var accountRepository = new AccountRepository(options);
    accountRepository.EnsureCreated();
    accounts = accountRepository;

    accountService = new AccountService(accountRepository);
    securityStore = new SecurityNoStore(options, Get("SecurityNo:Salt", "2011"));

    // Only when it is asked for: a server without these two settings has no account anybody knows the password of.
    var seedUser = Get("Seed:Username", "");
    var seedPass = Get("Seed:Password", "");
    if (seedUser.Length > 0 && seedPass.Length > 0 && await accountRepository.GetByUsernameAsync(seedUser) is null)
    {
        await accountService.CreateAccountAsync(seedUser, seedPass);
        Log.Information("Seeded dev account '{user}'", seedUser);
    }

    Log.Information("Account database ready");
    break;
}
catch (Exception ex) when (Environment.TickCount64 < deadline)
{
    Log.Warning("Account database unavailable ({Message}), trying again", ex.Message);
    await Task.Delay(2000);
}
catch (Exception ex)
{
    Log.Fatal(ex, "Account database unavailable");
    Environment.ExitCode = 1;
    Log.CloseAndFlush();
    return;
}

if (args is [AccountCreation.Option, var newAccount])
{
    Environment.ExitCode = await AccountCreation.RunAsync(accountService,
        async name => await accounts.GetByUsernameAsync(name) is not null, newAccount, AccountCreation.ReadPassword());
    Log.CloseAndFlush();
    return;
}

// Explicit local provisioning: do not restore the obsolete 9006/9007 auth-password model.
// C++ 2015 GameMessage.cpp:5887-6007 is commented, and these handlers are absent from the 2012 PDB public symbols.
if (args.Length == 2 && args[0] is "--security-no-set" or "--security-no-clear")
{
    bool changed;
    if (args[0] == "--security-no-clear") changed = await securityStore.ClearAsync(args[1]);
    else
    {
        var digits = new byte[6];
        try
        {
            Console.Write("Six-digit security code (hidden; Esc cancels): ");
            var count = 0;
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Escape) { Console.WriteLine(); return; }
                if (key.Key == ConsoleKey.Enter && count == digits.Length) break;
                if (key.Key == ConsoleKey.Backspace && count > 0) digits[--count] = 0;
                else if (key.KeyChar >= '0' && key.KeyChar <= '9' && count < digits.Length)
                    digits[count++] = (byte)key.KeyChar;
            }
            Console.WriteLine();
            changed = await securityStore.SetAsync(args[1], digits);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(digits); }
    }
    Console.WriteLine(changed ? "Security code updated." : "Account not found.");
    Environment.ExitCode = changed ? 0 : 1;
    Log.CloseAndFlush();
    return;
}
if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: --create-account <account> | --security-no-set <account> | --security-no-clear <account>");
    Environment.ExitCode = 2;
    Log.CloseAndFlush();
    return;
}
// The game servers' lines carry no password: this machine, and the addresses named, alone may use them.
var gameServers = ListenerRules.OnlyFrom(Get("Auth:AllowedAddresses", ""));
var gameServer = new PacketServer("Game", Get("Auth:Ip", "127.0.0.1"), GetInt("Auth:Port", 4502),
    useCipher: false, cipherKey, _ => new GameServerHandler(registry, keyStore,
        Log.ForContext<GameServerHandler>(), securityStore, playing), Log.ForContext<PacketServer>(), new ListenerRules(gameServers));

var clientLogger = Log.ForContext<AuthClientSession>();
var throttle = new LoginThrottle(GetInt("Client:MaxFailedLogins", 20), TimeSpan.FromMinutes(10));
var clientRules = new ListenerRules(
    Guard: new ConnectionGuard(GetInt("Client:MaxPendingPerAddress", 10), TimeSpan.FromSeconds(GetInt("Client:LoginDelaySeconds", 60))),
    FramesPerSecond: 20);
var clientServer = new PacketServer("Client", Get("Client:Ip", "127.0.0.1"), GetInt("Client:Port", 4500),
    useCipher: true, cipherKey,
    address => new AuthClientSession(accountService, registry, keyStore, clientLogger, throttle, address, playing),
    Log.ForContext<PacketServer>(), clientRules);

var upload = new StubListener("Upload", Get("Upload:Ip", "127.0.0.1"), GetInt("Upload:Port", 4616),
    new Dictionary<ushort, Func<byte[]>>
    {
        [(ushort)UploadPackets.TS_SU_LOGIN] = StubResponses.BuildUploadLoginResult
    },
    Log.ForContext<StubListener>(), gameServers);

try
{
    gameServer.Start();
    clientServer.Start();
    upload.Start();

    Log.Information("Auth server ready. Press Ctrl-C to stop.");
    await Task.Delay(Timeout.Infinite);
}
catch (Exception ex)
{
    Log.Fatal(ex, "Auth server failed to start");
    Environment.ExitCode = 1;
}
finally
{
    Log.CloseAndFlush();
}
