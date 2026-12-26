namespace Navislamia.Setup;

/// <summary>The client's map files the game server reads in <c>DevConsole/Maps</c>.</summary>
public static class GameMaps
{
    private static readonly string[] Extensions = [".cfg", ".nfa", ".nfc", ".nfe", ".nfs"];

    /// <summary>The world layout is the one file no map goes without.</summary>
    public static bool Holds(string folder) => Directory.Exists(folder) && Files(folder)
        .Any(file => Path.GetFileName(file).Equals("terrainseamlessworld.cfg", StringComparison.OrdinalIgnoreCase));

    public static IEnumerable<string> Files(string folder) => Directory.EnumerateFiles(folder)
        .Where(file => Extensions.Contains(Path.GetExtension(file).ToLowerInvariant())).Order(StringComparer.Ordinal);

    public static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Files(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
    }

    /// <summary>Reads them in the archives of a client (<c>tools/Export-FieldProps</c>).</summary>
    public static async Task ExtractAsync(Repository repository, string client, CancellationToken cancellation)
    {
        client = Path.GetFullPath(client);
        if (!File.Exists(Path.Combine(client, "data.000")))
            throw new SetupException($"{client} is not a client folder: it has no data.000.");
        await Shell.RunAsync("dotnet", ["run", "--project", Path.Combine(repository.Root, "tools", "Export-FieldProps"), "-c", "Release",
            "--", "--client", client, "--extract-maps", repository.Maps], cancellation, folder: repository.Root);
        if (!Holds(repository.Maps)) throw new SetupException($"No map was found in {client}: is it an Epic 7.3 client?");
    }
}
