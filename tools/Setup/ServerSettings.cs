using System.Net;
using System.Net.Sockets;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Navislamia.Setup;

/// <summary>
/// The <c>appsettings.json</c> of the two servers, made from the <c>appsettings.example.json</c> beside them. Only what the
/// setup decides is written in a file that already exists; the rest of it is kept.
/// </summary>
public sealed class ServerSettings
{
    private readonly string _gamePath;
    private readonly string _authPath;
    private readonly JsonObject _game;
    private readonly JsonObject _auth;

    private ServerSettings(string gamePath, string authPath)
    {
        (_gamePath, _authPath) = (gamePath, authPath);
        Exist = File.Exists(gamePath) && File.Exists(authPath);
        _game = Read(gamePath);
        _auth = Read(authPath);
    }

    /// <summary>Whether both files were there before the setup.</summary>
    public bool Exist { get; private set; }

    public static ServerSettings Load(Repository repository) => new(
        Path.Combine(repository.Root, "DevConsole", "appsettings.json"),
        Path.Combine(repository.Root, "AuthServer", "appsettings.json"));

    private static JsonObject Read(string path)
    {
        var source = File.Exists(path) ? path : Path.ChangeExtension(path, ".example.json");
        try
        {
            return JsonNode.Parse(File.ReadAllText(source), documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
            }) as JsonObject ?? throw new SetupException($"{source} is not a settings file.");
        }
        catch (JsonException exception)
        {
            // The line, never the text: it may hold a password.
            throw new SetupException($"{source} is not valid JSON (line {exception.LineNumber + 1}).");
        }
    }

    public PostgresServer Database => new(
        Text(_game, "Database", "DataSource", "localhost"), Number(_game, "Database", "Port", 5432),
        Text(_game, "Database", "User", "postgres"), Text(_game, "Database", "Password", ""));

    public string ArcadiaCatalog => Text(_game, "Database", "ArcadiaCatalog", "Arcadia");

    public string PostgresBin => Text(_game, "Backup", "PostgresBin", "");

    public string Address => (_game["Network"]?["Game"]?["Ip"])?.GetValue<string>() ?? "127.0.0.1";

    public string ServerName => Text(_game, "Server", "Name", "Navislamia");

    public int GamePort => (_game["Network"]?["Game"]?["Port"])?.GetValue<int>() ?? 4515;

    public int ClientPort => Number(_auth, "Client", "Port", 4601);

    public int[] AuthPorts => [ClientPort, Number(_auth, "Auth", "Port", 4502), Number(_auth, "Upload", "Port", 4616)];

    public void SetDatabase(PostgresServer server, string? postgresBin)
    {
        var game = Section(_game, "Database");
        game["DataSource"] = server.Host;
        var auth = Section(_auth, "Database");
        auth["Host"] = server.Host;
        foreach (var section in new[] { game, auth })
        {
            section["Port"] = server.Port;
            section["User"] = server.User;
            section["Password"] = server.Password;
        }

        // The periodic backups need PostgreSQL's programs, which a private installation puts in no PATH.
        if (postgresBin is not null) Section(_game, "Backup")["PostgresBin"] = postgresBin;
    }

    /// <summary>
    /// The address the game listens on is also the one the server list gives the clients. The line between the servers,
    /// which carries no password, stays on this machine.
    /// </summary>
    public void SetPublic(string address, string serverName)
    {
        Section(_game, "Server")["Name"] = serverName;
        Section(Section(_game, "Network"), "Game")["Ip"] = address;
        Section(_game, "ItemShop")["Url"] = $"http://{address}:4680";
        Section(_auth, "Client")["Ip"] = address;
    }

    public void Save()
    {
        var options = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        Private.WriteAllText(_gamePath, _game.ToJsonString(options) + "\n");
        Private.WriteAllText(_authPath, _auth.ToJsonString(options) + "\n");
        Exist = true;
    }

    /// <summary>The server list has 16 bytes for it: an IPv4 address of this machine, not a host name.</summary>
    public static string CheckAddress(string text) =>
        IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetwork
                                                  && address.ToString() == text && !address.Equals(IPAddress.Any)
            ? text
            : throw new SetupException($"{text} is not the IPv4 address of this machine.");

    public static string CheckServerName(string text) =>
        text.Length is > 0 and <= 20 && text.All(letter => letter is >= ' ' and <= '~')
            ? text
            : throw new SetupException("A server name has 1 to 20 plain letters, digits or signs.");

    private static JsonObject Section(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject section) return section;
        section = new JsonObject();
        parent[name] = section;
        return section;
    }

    private static string Text(JsonObject root, string section, string name, string fallback) =>
        root[section]?[name] is JsonValue value ? value.ToString() : fallback;

    private static int Number(JsonObject root, string section, string name, int fallback) =>
        int.TryParse(Text(root, section, name, ""), out var number) ? number : fallback;
}
