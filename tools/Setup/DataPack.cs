using System.IO.Compression;

namespace Navislamia.Setup;

/// <summary>
/// The data of the game git does not hold: the dump of the resource database (<c>Arcadia*.dump</c>) and the maps
/// (<c>Maps</c>). A folder, or the zip of a release.
/// </summary>
public sealed record DataPack(string? Dump, string? Maps)
{
    public const string FileName = "navislamia-data.zip";

    private const string ReleaseUrl = $"https://github.com/KillianDoubre/Navislamia/releases/latest/download/{FileName}";

    /// <summary>Finds the pack: the one named, else the zip beside the setup, else the latest release's. Null without any.</summary>
    public static async Task<DataPack?> LocateAsync(Repository repository, string? source, CancellationToken cancellation)
    {
        if (source is null)
        {
            var beside = Path.Combine(repository.Root, FileName);
            source = File.Exists(beside) ? beside : ReleaseUrl;
        }

        if (source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            Ui.Step("Downloading the game data");
            var isDump = new Uri(source).AbsolutePath.EndsWith(".dump", StringComparison.OrdinalIgnoreCase);
            var file = Path.Combine(repository.Downloads, isDump ? "Arcadia.dump" : FileName);
            if (!await Download.TryFetchAsync(source, file, null, cancellation))
                return source == ReleaseUrl ? null : throw new SetupException($"Nothing at {source}.");
            source = file;
        }

        if (Directory.Exists(source)) return Read(source);
        if (!File.Exists(source)) throw new SetupException($"{source} does not exist.");
        if (source.EndsWith(".dump", StringComparison.OrdinalIgnoreCase)) return new DataPack(Path.GetFullPath(source), null);

        var folder = Path.Combine(repository.Downloads, "data");
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        try
        {
            await ZipFile.ExtractToDirectoryAsync(source, folder, cancellation);
        }
        catch (InvalidDataException exception)
        {
            throw new SetupException($"{source} is not a zip file.", exception);
        }

        return Read(folder);
    }

    /// <summary>Reads a folder; several dumps are dated by their name, the last one wins.</summary>
    public static DataPack Read(string folder)
    {
        var dump = Directory.GetFiles(folder, "Arcadia*.dump").Order(StringComparer.OrdinalIgnoreCase).LastOrDefault();
        var maps = GameMaps.Holds(folder) ? folder
            : Directory.GetDirectories(folder).FirstOrDefault(GameMaps.Holds);
        return dump is null && maps is null
            ? throw new SetupException($"{folder} holds neither an Arcadia*.dump nor the maps.")
            : new DataPack(dump is null ? null : Path.GetFullPath(dump), maps);
    }

    /// <summary>Builds the zip of a release from this machine: it only reads the database.</summary>
    public static async Task CreateAsync(Repository repository, SetupOptions options, CancellationToken cancellation)
    {
        var settings = ServerSettings.Load(repository);
        if (!settings.Exist) throw new SetupException("This server is not configured: run the setup first.");
        if (!GameMaps.Holds(repository.Maps)) throw new SetupException($"{repository.Maps} holds no map.");
        var privateServer = new PrivatePostgres(repository);
        var started = await privateServer.StartIfNeededAsync(settings.Database, cancellation);
        var output = Path.GetFullPath(options.Output ?? Path.Combine(repository.Root, "artifacts", FileName));
        var folder = Directory.CreateTempSubdirectory("navislamia-pack").FullName;
        try
        {
            var (major, problem) = await settings.Database.ProbeAsync(cancellation);
            if (major == 0) throw new SetupException($"Could not reach the database: {problem}.");
            var tools = await PostgresTools.FindAsync(repository, major, settings.PostgresBin, cancellation)
                        ?? await PostgresTools.InstallAsync(repository, cancellation);

            Ui.Step($"Dumping {settings.ArcadiaCatalog}");
            var dump = Path.Combine(folder, "Arcadia.dump");
            await Shell.RunAsync(tools.Program("pg_dump"),
                [.. settings.Database.Arguments, "--format=custom", "--no-owner", "--no-privileges", "--file", dump, settings.ArcadiaCatalog],
                cancellation, settings.Database.Environment);

            Ui.Step("Writing the pack");
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var partial = output + ".partial";
            File.Delete(partial);
            await using (var zip = await ZipFile.OpenAsync(partial, ZipArchiveMode.Create, cancellation))
            {
                await zip.CreateEntryFromFileAsync(dump, "Arcadia.dump", cancellation);
                foreach (var map in GameMaps.Files(repository.Maps))
                    await zip.CreateEntryFromFileAsync(map, "Maps/" + Path.GetFileName(map), cancellation);
            }

            File.Move(partial, output, overwrite: true);
            Ui.Done($"{output} ({new FileInfo(output).Length / 1_000_000.0:0.0} MB)");
            Ui.Info($"SHA-256 {await Download.DigestAsync(output, cancellation)}");
            Ui.Info($"Attach it to a GitHub release under the name {FileName}: the setup finds it there.");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            if (started) await privateServer.StopAsync();
        }
    }
}
