using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Navislamia.AuthServer;
using Navislamia.AuthServer.Accounts;
using Navislamia.AuthServer.GameServers;
using Navislamia.AuthServer.Net;
using Navislamia.AuthServer.Sessions;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.Network.Packets.Enums;
using Npgsql;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Debug()
    .WriteTo.Console(outputTemplate:
        "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

var config = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false)
    .Build();

string Get(string key, string fallback) => config[key] ?? fallback;
int GetInt(string key, int fallback) => int.TryParse(config[key], out var v) ? v : fallback;

var cipherKey = Get("Network:CipherKey", "}h79q~B%al;k'y $E");

var registry = new GameServerRegistry();
var keyStore = new OneTimeKeyStore();

IAccountService accountService = new DenyAllAccountService();
SecurityNoStore? securityStore = null;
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

    accountService = new AccountService(accountRepository);
    securityStore = new SecurityNoStore(options, Get("SecurityNo:Salt", "2011"));

    var seedUser = Get("Seed:Username", "test");
    var seedPass = Get("Seed:Password", "test");
    if (await accountRepository.GetByUsernameAsync(seedUser) is null)
    {
        await accountService.CreateAccountAsync(seedUser, seedPass);
        Log.Information("Seeded dev account '{user}'", seedUser);
    }

    Log.Information("Account database ready");
}
catch (Exception ex)
{
    Log.Error(ex, "Account database unavailable — client logins will be denied");
}

// Explicit local provisioning: do not restore the obsolete 9006/9007 auth-password model.
// C++ 2015 GameMessage.cpp:5887-6007 is commented, and these handlers are absent from the 2012 PDB public symbols.
if (args.Length == 2 && args[0] is "--security-no-set" or "--security-no-clear")
{
    if (securityStore is null) { Environment.ExitCode = 1; return; }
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
    Console.Error.WriteLine("Usage: --security-no-set <account> | --security-no-clear <account>");
    Environment.ExitCode = 2;
    Log.CloseAndFlush();
    return;
}
var gameServer = new PacketServer("Game", Get("Auth:Ip", "127.0.0.1"), GetInt("Auth:Port", 4502),
    useCipher: false, cipherKey, () => new GameServerHandler(registry, keyStore,
        Log.ForContext<GameServerHandler>(), securityStore).DispatchAsync, Log.ForContext<PacketServer>());

var clientLogger = Log.ForContext<AuthClientSession>();
var clientServer = new PacketServer("Client", Get("Client:Ip", "127.0.0.1"), GetInt("Client:Port", 4500),
    useCipher: true, cipherKey,
    () => new AuthClientSession(accountService, registry, keyStore, clientLogger).DispatchAsync,
    Log.ForContext<PacketServer>());

var upload = new StubListener("Upload", Get("Upload:Ip", "127.0.0.1"), GetInt("Upload:Port", 4616),
    new Dictionary<ushort, Func<byte[]>>
    {
        [(ushort)UploadPackets.TS_SU_LOGIN] = StubResponses.BuildUploadLoginResult
    },
    Log.ForContext<StubListener>());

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
