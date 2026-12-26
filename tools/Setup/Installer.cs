namespace Navislamia.Setup;

/// <summary>
/// The whole installation. Each step looks at what is already there first, so running it again repairs or completes, and
/// never replaces a setting, a database or an account.
/// </summary>
public sealed class Installer(Repository repository, SetupOptions options)
{
    private readonly PrivatePostgres _private = new(repository);
    private bool _started;

    public async Task RunAsync(CancellationToken cancellation)
    {
        Ui.Silent |= options.AssumeYes;
        var settings = ServerSettings.Load(repository);
        var isNew = !settings.Exist;
        try
        {
            var server = await DatabaseServerAsync(settings, cancellation);
            Configure(settings, isNew);
            await GameDataAsync(settings, server, cancellation);
            await BuildAsync(cancellation);
            Ui.Step("Game account");
            await GameAccount.CreateAsync(repository, options, cancellation);
            if (!options.SkipCheck) await new ServerCheck(repository, settings).RunAsync(cancellation);
        }
        finally
        {
            // The start scripts start it again.
            if (_started) await _private.StopAsync();
        }

        repository.ClearDownloads();

        Summary(settings);
    }

    /// <summary>The database server of the settings when they exist, else the one named, else a private one.</summary>
    private async Task<PostgresServer> DatabaseServerAsync(ServerSettings settings, CancellationToken cancellation)
    {
        Ui.Step("PostgreSQL");
        if (settings.Exist && options.PostgresHost is null)
        {
            var current = settings.Database;
            _started = await _private.StartIfNeededAsync(current, cancellation);
            var (major, problem) = await current.ProbeAsync(cancellation);
            if (problem is null)
            {
                Ui.Done($"PostgreSQL {major} on {current.Host}:{current.Port}, from the existing settings");
                return current;
            }

            if (!options.Reconfigure || _private.Exists)
                throw new SetupException($"The settings name a PostgreSQL on {current.Host}:{current.Port} that cannot be used: " +
                                         $"{problem}.{Environment.NewLine}Start or fix it, or choose another one with --reconfigure.");
        }

        if (options.PostgresHost is not null)
        {
            if (settings.Exist && !options.Reconfigure)
                throw new SetupException("The servers are already configured: add --reconfigure to change their database.");
            return await UseExistingAsync(settings, options.PostgresHost, options.PostgresPort ?? 5432, options.PostgresUser, cancellation);
        }

        if (options.PostgresPort is null && !Ui.Silent && PostgresServer.Listens(5432)
            && Ui.Confirm("A PostgreSQL already runs on this machine. Use it? (no: install a private one)", false))
            return await UseExistingAsync(settings, "127.0.0.1", 5432, null, cancellation);

        var server = await _private.CreateAsync(options.PostgresPort, cancellation);
        // Before anything else can fail: these files hold the only copy of its password.
        settings.SetDatabase(server, PostgresTools.PrivateBin(repository));
        settings.Save();
        await _private.StartAsync(cancellation);
        _started = true;
        Ui.Done($"Private PostgreSQL on 127.0.0.1:{server.Port}");
        return server;
    }

    private static async Task<PostgresServer> UseExistingAsync(ServerSettings settings, string host, int port, string? user,
        CancellationToken cancellation)
    {
        user ??= Ui.Ask($"User of the PostgreSQL on {host}:{port}", "postgres");
        var password = Environment.GetEnvironmentVariable(SetupOptions.PostgresPasswordVariable);
        while (true)
        {
            var server = new PostgresServer(host, port, user, password ?? (Ui.Silent ? "" : Ui.AskPassword($"Password of {user}")));
            var (major, problem) = await server.ProbeAsync(cancellation);
            if (problem is null)
            {
                settings.SetDatabase(server, null);
                settings.Save();
                Ui.Done($"PostgreSQL {major} on {host}:{port}");
                return server;
            }

            if (Ui.Silent || password is not null)
                throw new SetupException($"The PostgreSQL on {host}:{port} cannot be used: {problem}. " +
                                         $"Its password is read in {SetupOptions.PostgresPasswordVariable}.");
            Ui.Warn($"It cannot be used: {problem}.");
            if (!Ui.Confirm("Try again?", true)) throw new OperationCanceledException();
        }
    }

    private void Configure(ServerSettings settings, bool isNew)
    {
        Ui.Step("Server settings");
        if (!isNew && options.Address is null && options.ServerName is null && !options.Reconfigure)
        {
            Ui.Info("Kept as they are");
            return;
        }

        var name = options.ServerName ?? Ui.Ask("Name of the server", settings.ServerName, ServerSettings.CheckServerName);
        var address = options.Address ?? Ui.Ask("Address the players connect to", settings.Address, ServerSettings.CheckAddress);
        settings.SetPublic(address, name);
        settings.Save();
        Ui.Done($"{name}, on {address}");
    }

    private async Task GameDataAsync(ServerSettings settings, PostgresServer server, CancellationToken cancellation)
    {
        Ui.Step("Game data");
        var arcadia = new ArcadiaDatabase(server, settings.ArcadiaCatalog);
        var filled = await arcadia.IsFilledAsync(cancellation);
        if (filled) Ui.Info($"{settings.ArcadiaCatalog} is already there, kept");
        if (options.Client is not null)
        {
            Ui.Info("Extracting the maps of the client");
            await GameMaps.ExtractAsync(repository, options.Client, cancellation);
        }

        var mapped = GameMaps.Holds(repository.Maps);
        if (filled && mapped) return;

        var pack = await DataPack.LocateAsync(repository, options.Data, cancellation);
        if (pack?.Dump is null && !filled && !Ui.Silent && options.Data is null
            && Ui.Ask("Path of the data pack or of an Arcadia dump", "") is { Length: > 0 } path)
            pack = await DataPack.LocateAsync(repository, path, cancellation);

        if (!filled)
        {
            var dump = pack?.Dump ?? throw new SetupException(
                $"The resource database is missing. Put {DataPack.FileName} in {repository.Root}, or name it with --data, " +
                "then run the setup again.");
            var tools = await PostgresTools.FindAsync(repository, PostgresTools.RequiredMajor, settings.PostgresBin, cancellation)
                        ?? await PostgresTools.InstallAsync(repository, cancellation);
            Ui.Info($"Restoring {settings.ArcadiaCatalog}");
            await arcadia.RestoreAsync(tools, dump, cancellation);
            Ui.Done($"{settings.ArcadiaCatalog} restored");
        }

        if (mapped) return;
        if (pack?.Maps is null)
        {
            Ui.Warn("No maps: the game runs without its walls and places. Run the setup again with --client <folder>.");
            return;
        }

        GameMaps.Copy(pack.Maps, repository.Maps);
        Ui.Done("Maps installed");
    }

    private async Task BuildAsync(CancellationToken cancellation)
    {
        Ui.Step("Building the servers");
        foreach (var project in new[] { "AuthServer", "DevConsole" })
        {
            Ui.Info(project);
            await Shell.RunAsync("dotnet", ["build", repository.Project(project), "-c", "Release", "--nologo", "-v", "quiet",
                "-tl:off", "/clp:ErrorsOnly", "-p:UseSharedCompilation=false", "-nodeReuse:false"], cancellation, folder: repository.Root);
        }
    }

    private void Summary(ServerSettings settings)
    {
        Ui.Step("Ready");
        Ui.Info("Start:   " + (OperatingSystem.IsWindows()
            ? @"powershell -ExecutionPolicy Bypass -File start-server.ps1 -Configuration Release" : "./start-server.sh"));
        Ui.Info($"Client:  SFrame.exe /country:US /locale:windows-1252 /notenc /auth_ip:{settings.Address} " +
                $"/auth_port:{settings.ClientPort} /cash /shop.url:http://{settings.Address}:4680/login.aspx");
        Ui.Info("While the server runs:");
        Ui.Info($"  new account    {repository.DotnetCommand} run --project AuthServer -c Release --no-build -- --create-account <name>");
        Ui.Info($"  administrator  {repository.DotnetCommand} run --project DevConsole -c Release --no-build -- --set-role <character> admin");
        if (settings.Address != "127.0.0.1")
            Ui.Info($"Firewall: open the TCP ports {settings.ClientPort}, {settings.GamePort} and 4680.");
        if (!File.Exists(Path.Combine(repository.Root, "Game", "Scripting", "Scripts", "npc_dialogs.json")))
            Ui.Warn("Without the official scripts, some NPCs, guild creation and some quests do less: README.md, Official scripts.");
    }
}
