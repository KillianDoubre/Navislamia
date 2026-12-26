namespace Navislamia.Setup;

public enum SetupCommand { Install, Pack, Help }

/// <summary>The command line of the setup. A password is never an argument: other users of the machine can read those.</summary>
public sealed record SetupOptions
{
    public const string PostgresPasswordVariable = "NAVISLAMIA_PG_PASSWORD";
    public const string AccountPasswordVariable = "NAVISLAMIA_ACCOUNT_PASSWORD";

    public const string Help = $"""
        Navislamia setup

        Usage: setup [install] [options]     Install and configure the server. Safe to run again.
               setup pack [--output <zip>]   Build the data pack (Arcadia and maps) of a release from this machine.

        Options
          --yes                  Ask nothing: take the default answers.
          --data <path|url>      Data pack (.zip or folder) or Arcadia dump (.dump). Default: navislamia-data.zip next to
                                 the setup, else the one attached to the latest GitHub release.
          --client <folder>      Extract the maps from an Epic 7.3 client (the folder of data.000).
          --address <ip>         Address the players connect to. Default: 127.0.0.1, this machine only.
          --server-name <name>   Name shown in the server list. Default: Navislamia.
          --account <name>       First game account to create.

          --pg-host <host>       Use an existing PostgreSQL 18+ instead of a private one.
          --pg-port <port>       Its port, or the port of the private one. Default: 5432, else the next free port.
          --pg-user <user>       Its user, allowed to create databases. Default: postgres.

          --reconfigure          Write the settings again when appsettings.json already exists.
          --skip-check           Do not start the servers once at the end to check the installation.
          --help                 Show this help.

        Environment
          {PostgresPasswordVariable}        Password of the existing PostgreSQL.
          {AccountPasswordVariable}   Password of the first game account; generated and shown without it.
        """;

    public SetupCommand Command { get; init; } = SetupCommand.Install;
    public bool AssumeYes { get; init; }
    public string? Data { get; init; }
    public string? Client { get; init; }
    public string? Address { get; init; }
    public string? ServerName { get; init; }
    public string? Account { get; init; }
    public string? PostgresHost { get; init; }
    public int? PostgresPort { get; init; }
    public string? PostgresUser { get; init; }
    public bool Reconfigure { get; init; }
    public bool SkipCheck { get; init; }
    public string? Output { get; init; }

    public static SetupOptions Parse(IReadOnlyList<string> arguments)
    {
        var options = new SetupOptions();
        for (var i = 0; i < arguments.Count; i++)
        {
            var name = arguments[i];
            string Value() => i + 1 < arguments.Count && !arguments[i + 1].StartsWith("--", StringComparison.Ordinal)
                ? arguments[++i]
                : throw new SetupException($"{name} needs a value.");

            options = name switch
            {
                "install" when i == 0 => options,
                "pack" when i == 0 => options with { Command = SetupCommand.Pack },
                "--help" or "-h" or "-?" or "/?" => options with { Command = SetupCommand.Help },
                "--yes" or "-y" => options with { AssumeYes = true },
                "--data" => options with { Data = Value() },
                "--client" => options with { Client = Value() },
                "--address" => options with { Address = ServerSettings.CheckAddress(Value()) },
                "--server-name" => options with { ServerName = ServerSettings.CheckServerName(Value()) },
                "--account" => options with { Account = GameAccount.CheckName(Value()) },
                "--pg-host" => options with { PostgresHost = Value() },
                "--pg-port" => options with { PostgresPort = Port(Value()) },
                "--pg-user" => options with { PostgresUser = Value() },
                "--reconfigure" => options with { Reconfigure = true },
                "--skip-check" => options with { SkipCheck = true },
                "--output" => options with { Output = Value() },
                _ => throw new SetupException($"Unknown option: {name}"),
            };
            if (options.Command == SetupCommand.Help) return options;
        }

        if (options.PostgresUser is not null && options.PostgresHost is null)
            throw new SetupException("--pg-user goes with --pg-host: the private PostgreSQL has its own user.");
        return options;
    }

    private static int Port(string text) => int.TryParse(text, out var port) && port is > 0 and < 65536
        ? port
        : throw new SetupException($"{text} is not a port.");
}
