using FluentAssertions;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Navislamia.Configuration.Options;
using Navislamia.Setup;

namespace Tests.Tools;

/// <summary>The setup (<c>tools/Setup</c>): what it accepts, and what it writes in the settings of a server.</summary>
[TestFixture]
public class SetupTests
{
    private string _root = null!;

    [SetUp]
    public void CreateRoot() => _root = Directory.CreateTempSubdirectory("setup tests").FullName;

    [TearDown]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [Test]
    public void Options_ReadEveryValue()
    {
        var options = SetupOptions.Parse(["--yes", "--data", "my pack.zip", "--address", "192.168.1.10", "--server-name", "My server",
            "--account", "tester", "--pg-host", "db", "--pg-port", "5433", "--pg-user", "me", "--reconfigure", "--skip-check"]);

        options.Should().Be(new SetupOptions
        {
            AssumeYes = true, Data = "my pack.zip", Address = "192.168.1.10", ServerName = "My server", Account = "tester",
            PostgresHost = "db", PostgresPort = 5433, PostgresUser = "me", Reconfigure = true, SkipCheck = true,
        });
    }

    [Test]
    public void Options_KnowTheCommands()
    {
        SetupOptions.Parse([]).Command.Should().Be(SetupCommand.Install);
        SetupOptions.Parse(["install", "--yes"]).Command.Should().Be(SetupCommand.Install);
        SetupOptions.Parse(["pack", "--output", "a.zip"]).Should().Be(new SetupOptions { Command = SetupCommand.Pack, Output = "a.zip" });
        SetupOptions.Parse(["--help", "--nonsense"]).Command.Should().Be(SetupCommand.Help);
    }

    [TestCase("--data")]
    [TestCase("--data", "--yes")]
    [TestCase("--nonsense")]
    [TestCase("--yes", "pack")]
    [TestCase("--pg-port", "0")]
    [TestCase("--pg-port", "65536")]
    [TestCase("--pg-port", "http")]
    [TestCase("--pg-user", "me")]
    [TestCase("--account", "two words")]
    public void Options_RefuseWhatTheyDoNotUnderstand(params string[] arguments)
    {
        var parse = () => SetupOptions.Parse(arguments);

        parse.Should().Throw<SetupException>();
    }

    [TestCase("127.0.0.1", true)]
    [TestCase("192.168.1.10", true)]
    [TestCase("0.0.0.0", false)]
    [TestCase("::1", false)]
    [TestCase("localhost", false)]
    [TestCase("192.168.1", false)]
    [TestCase("010.0.0.1", false)]
    [TestCase("", false)]
    public void Address_IsAnIPv4TheClientCanRead(string text, bool accepted)
    {
        var check = () => ServerSettings.CheckAddress(text);

        if (accepted) check().Should().Be(text);
        else check.Should().Throw<SetupException>();
    }

    [TestCase("Navislamia", true)]
    [TestCase("12345678901234567890", true)]
    [TestCase("123456789012345678901", false)]
    [TestCase("Été", false)]
    [TestCase("", false)]
    public void ServerName_IsShortAndPlain(string text, bool accepted)
    {
        var check = () => ServerSettings.CheckServerName(text);

        if (accepted) check().Should().Be(text);
        else check.Should().Throw<SetupException>();
    }

    [TestCase("win-x64", "x86_64-pc-windows-msvc")]
    [TestCase("win10-x64", "x86_64-pc-windows-msvc")]
    [TestCase("win-arm64", "aarch64-pc-windows-msvc")]
    [TestCase("linux-x64", "x86_64-unknown-linux-gnu")]
    [TestCase("ubuntu.22.04-x64", "x86_64-unknown-linux-gnu")]
    [TestCase("linux-arm64", "aarch64-unknown-linux-gnu")]
    [TestCase("linux-musl-x64", "x86_64-unknown-linux-musl")]
    [TestCase("alpine.3.20-arm64", "aarch64-unknown-linux-musl")]
    [TestCase("osx-x64", "x86_64-apple-darwin")]
    [TestCase("osx.14-arm64", "aarch64-apple-darwin")]
    public void PostgresBuild_ExistsForEachSystem(string runtimeIdentifier, string target)
    {
        PostgresTools.TargetOf(runtimeIdentifier).Should().Be(target);
        PostgresTools.Builds.Should().ContainKey(target);
        PostgresTools.Builds[target].Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Test]
    public void PostgresBuild_IsUnknownForAnotherProcessor() => PostgresTools.TargetOf("linux-x86").Should().BeNull();

    [TestCase("pg_restore (PostgreSQL) 18.7", 18)]
    [TestCase("pg_restore (PostgreSQL) 17.4 (Ubuntu 17.4-1.pgdg22.04+2)", 17)]
    [TestCase("postgres (PostgreSQL) 19beta1", 19)]
    [TestCase("something else 18", null)]
    public void PostgresVersion_IsReadInItsOwnWords(string output, int? major) =>
        PostgresTools.ParseMajor(output).Should().Be(major);

    [Test]
    public void DataPack_TakesTheLastDumpAndFindsTheMaps()
    {
        Write("Arcadia-20250101.dump");
        Write("Arcadia-20260101.dump");
        Write("Maps/TerrainSeamlessWorld.cfg");

        var pack = DataPack.Read(_root);

        Path.GetFileName(pack.Dump).Should().Be("Arcadia-20260101.dump");
        Path.GetFileName(pack.Maps).Should().Be("Maps");
    }

    [Test]
    public void DataPack_RefusesAFolderWithoutData()
    {
        Write("readme.txt");
        var read = () => DataPack.Read(_root);

        read.Should().Throw<SetupException>();
    }

    [Test]
    public void Maps_AreCopiedWithoutTheRest()
    {
        Write("from/terrainseamlessworld.CFG");
        Write("from/m010_003.nfa");
        Write("from/notes.txt");

        GameMaps.Copy(Path.Combine(_root, "from"), Path.Combine(_root, "to"));

        GameMaps.Holds(Path.Combine(_root, "to")).Should().BeTrue("the client's archives do not agree on the case");
        Directory.GetFiles(Path.Combine(_root, "to")).Select(Path.GetFileName)
            .Should().BeEquivalentTo("terrainseamlessworld.CFG", "m010_003.nfa");
        GameMaps.Holds(Path.Combine(_root, "nowhere")).Should().BeFalse();
    }

    [Test]
    public void Settings_AreMadeFromTheExamplesAndReadBack()
    {
        CopyExamples();
        var settings = ServerSettings.Load(new Repository(_root));
        settings.Exist.Should().BeFalse();

        settings.SetDatabase(new PostgresServer("127.0.0.1", 5433, "navislamia", "p@ss\"word<é>"), "/pg/bin");
        settings.SetPublic("192.168.1.10", "Mine");
        settings.Save();

        var again = ServerSettings.Load(new Repository(_root));
        again.Exist.Should().BeTrue();
        again.Database.Should().Be(new PostgresServer("127.0.0.1", 5433, "navislamia", "p@ss\"word<é>"));
        again.PostgresBin.Should().Be("/pg/bin");
        again.Address.Should().Be("192.168.1.10");
        again.ServerName.Should().Be("Mine");
        var auth = Json("AuthServer/appsettings.json");
        auth["Database"]!["Password"]!.GetValue<string>().Should().Be("p@ss\"word<é>");
        auth["Client"]!["Ip"]!.GetValue<string>().Should().Be("192.168.1.10");
        auth["Auth"]!["Ip"]!.GetValue<string>().Should().Be("127.0.0.1", "the line between the servers has no password");
        Json("DevConsole/appsettings.json")["ItemShop"]!["Url"]!.GetValue<string>().Should().Be("http://192.168.1.10:4680");
    }

    [Test]
    public void Settings_KeepWhatTheSetupDoesNotDecide()
    {
        CopyExamples();
        Write("DevConsole/appsettings.json", """
            {
              // A note of the owner.
              "Rates": { "Exp": 3 },
              "Database": { "Port": 5432, "TelecasterCatalog": "Second" },
            }
            """);

        var settings = ServerSettings.Load(new Repository(_root));
        settings.SetDatabase(new PostgresServer("db", 5434, "me", "x"), null);
        settings.Save();

        var game = Json("DevConsole/appsettings.json");
        game["Rates"]!["Exp"]!.GetValue<int>().Should().Be(3);
        game["Database"]!["TelecasterCatalog"]!.GetValue<string>().Should().Be("Second");
        game["Database"]!["Port"]!.GetValue<int>().Should().Be(5434);
    }

    [Test]
    public void Settings_OnABrokenFile_SayTheLineAndNotItsContent()
    {
        CopyExamples();
        Write("DevConsole/appsettings.json", "{\n  \"Database\": { \"Password\": \"hidden\" oops }\n}");
        var load = () => ServerSettings.Load(new Repository(_root));

        load.Should().Throw<SetupException>().Which.Message.Should().Contain("line 2").And.NotContain("hidden");
    }

    [TestCase("AuthServer")]
    [TestCase("DevConsole")]
    public void ExampleSettings_HoldNoPassword(string project)
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(SourceRoot(), project, "appsettings.example.json")))!;

        json["Database"]!["Password"]!.GetValue<string>().Should().BeEmpty("the example is public");
    }

    [Test]
    public void ExampleSettings_AreTheDefaultRules()
    {
        var settings = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(SourceRoot(), "DevConsole", "appsettings.example.json")).Build();

        settings.GetSection("Rates").Get<RatesOptions>().Should().BeEquivalentTo(new RatesOptions());
        settings.GetSection("GameRules").Get<GameRuleOptions>().Should().BeEquivalentTo(new GameRuleOptions());
        settings.GetSection("Backup").Get<BackupOptions>().Should().BeEquivalentTo(new BackupOptions());
    }

    [Test]
    public async Task Download_ChecksTheDigestAndLeavesNothingBehind()
    {
        var content = Encoding.UTF8.GetBytes("a build of PostgreSQL");
        using var server = Serve(content, out var url);
        var path = Path.Combine(_root, "downloads", "file.bin");

        var altered = () => Download.TryFetchAsync(url + "file", path, new string('0', 64), CancellationToken.None);
        await altered.Should().ThrowAsync<SetupException>();
        Directory.GetFiles(Path.GetDirectoryName(path)!).Should().BeEmpty("an altered file is never installed");

        (await Download.TryFetchAsync(url + "file", path, Convert.ToHexStringLower(SHA256.HashData(content)), CancellationToken.None))
            .Should().BeTrue();
        (await File.ReadAllBytesAsync(path)).Should().Equal(content);
        (await Download.TryFetchAsync(url + "missing", path + "2", null, CancellationToken.None)).Should().BeFalse();
    }

    private static HttpListener Serve(byte[] content, out string url)
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();
        var listener = new HttpListener { Prefixes = { url } };
        listener.Start();
        _ = AnswerAsync();
        return listener;

        async Task AnswerAsync()
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException) { return; }

                if (context.Request.Url!.AbsolutePath == "/missing") context.Response.StatusCode = 404;
                else await context.Response.OutputStream.WriteAsync(content);
                context.Response.Close();
            }
        }
    }

    private void Write(string path, string content = "x")
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private JsonNode Json(string path) => JsonNode.Parse(File.ReadAllText(Path.Combine(_root, path)))!;

    private void CopyExamples()
    {
        foreach (var project in new[] { "AuthServer", "DevConsole" })
            Write($"{project}/appsettings.example.json",
                File.ReadAllText(Path.Combine(SourceRoot(), project, "appsettings.example.json")));
    }

    private static string SourceRoot()
    {
        for (var folder = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "Navislamia.sln"))) return folder.FullName;
        throw new InvalidOperationException("Navislamia.sln was not found above the tests.");
    }
}
