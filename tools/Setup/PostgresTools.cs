using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Navislamia.Setup;

/// <summary>
/// PostgreSQL's programs: those of the machine, else a portable build installed in <c>.runtime/postgres</c>, without
/// administrator rights and without touching any other PostgreSQL.
/// </summary>
public sealed partial class PostgresTools(string bin, int major)
{
    /// <summary>The version the server is developed and tested on.</summary>
    public const int RequiredMajor = 18;

    private const string Version = "18.7.0";

    /// <summary>The builds of github.com/theseus-rs/postgresql-binaries for that version, and their published SHA-256.</summary>
    public static readonly IReadOnlyDictionary<string, string> Builds = new Dictionary<string, string>
    {
        ["x86_64-pc-windows-msvc"] = "6e054adb854dbed1f78f9933a1c65737d85a47d2446ce0e9b5f055fb3794fe5c",
        ["aarch64-pc-windows-msvc"] = "6226f348f07bd6d9b9928aab53ce3c694fde769633ebd805488866949adc562f",
        ["x86_64-unknown-linux-gnu"] = "53ca01952cb581145e4fb16b6b3b675da345a82879f350707b9f65863a0642f4",
        ["aarch64-unknown-linux-gnu"] = "6fcf45163aa044fe58597885b0e27c4b1614c53ad088d4d0ebbbfdf5df510eaf",
        ["x86_64-unknown-linux-musl"] = "d1aa6f1a7bd9b746897562e73e99c0e66a099038faeda69d60c3cb00c157faa1",
        ["aarch64-unknown-linux-musl"] = "5bb1730daec296f2162ab32f7f6ac418920a565ce9110675103c70d1f25d47a0",
        ["x86_64-apple-darwin"] = "9cd649259d6bf4af60a235e772c83853df215b63f4c1967c2eed7f9376aefb89",
        ["aarch64-apple-darwin"] = "86456c0ed99d2466524eaa074db6580cf7d748b91042e252c83eaca9a9d216e7",
    };

    public string Bin { get; } = bin;

    public int Major { get; } = major;

    public string Program(string name) => ProgramIn(Bin, name);

    private static string ProgramIn(string folder, string name) =>
        Path.Combine(folder, OperatingSystem.IsWindows() ? name + ".exe" : name);

    /// <summary>The build for a .NET runtime identifier such as <c>linux-musl-x64</c>; null when there is none.</summary>
    public static string? TargetOf(string runtimeIdentifier)
    {
        var parts = runtimeIdentifier.Split('-');
        var architecture = parts[^1] switch { "x64" => "x86_64", "arm64" => "aarch64", _ => null };
        // "win10-x64", "osx.14-arm64", "ubuntu.22.04-x64": some distributions name themselves.
        var system = parts[0] switch
        {
            var name when name.StartsWith("win") => "pc-windows-msvc",
            var name when name.StartsWith("osx") => "apple-darwin",
            var name when name.StartsWith("alpine") || parts.Contains("musl") => "unknown-linux-musl",
            _ => "unknown-linux-gnu",
        };
        return architecture is null ? null : $"{architecture}-{system}";
    }

    /// <summary>The first set of programs of the machine recent enough to dump or restore; null without any.</summary>
    public static async Task<PostgresTools?> FindAsync(Repository repository, int minimum, string? configured,
        CancellationToken cancellation)
    {
        foreach (var folder in Folders(repository, configured).Distinct())
        {
            if (!File.Exists(ProgramIn(folder, "pg_dump")) || !File.Exists(ProgramIn(folder, "pg_restore"))) continue;
            if (await MajorAsync(ProgramIn(folder, "pg_restore"), cancellation) is { } found && found >= minimum)
                return new PostgresTools(folder, found);
        }

        return null;
    }

    private static IEnumerable<string> Folders(Repository repository, string? configured)
    {
        yield return PrivateBin(repository);
        if (!string.IsNullOrWhiteSpace(configured)) yield return configured;
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            yield return folder.Trim('"');

        var roots = OperatingSystem.IsWindows()
            ? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PostgreSQL") }
            : ["/usr/lib/postgresql", "/opt/homebrew/opt", "/usr/local/opt", "/Library/PostgreSQL"];
        foreach (var root in roots.Where(Directory.Exists))
        foreach (var folder in Directory.GetDirectories(root).OrderByDescending(name => name, StringComparer.Ordinal))
            yield return Path.Combine(folder, "bin");
    }

    private static async Task<int?> MajorAsync(string program, CancellationToken cancellation)
    {
        try
        {
            var result = await Shell.CaptureAsync(program, ["--version"], cancellation);
            return result.ExitCode == 0 ? ParseMajor(result.Output) : null;
        }
        catch (SetupException)
        {
            return null;
        }
    }

    /// <summary>18 in <c>pg_restore (PostgreSQL) 18.7 (Ubuntu 18.7-1.pgdg22.04+1)</c>.</summary>
    public static int? ParseMajor(string version) =>
        MajorPattern().Match(version) is { Success: true } match ? int.Parse(match.Groups[1].Value) : null;

    [GeneratedRegex(@"\(PostgreSQL\) (\d+)")]
    private static partial Regex MajorPattern();

    private static string PrivateFolder(Repository repository) => Path.Combine(repository.Runtime, "postgres");

    public static string PrivateBin(Repository repository) => Path.Combine(PrivateFolder(repository), "bin");

    /// <summary>The portable build, downloaded once.</summary>
    public static async Task<PostgresTools> InstallAsync(Repository repository, CancellationToken cancellation)
    {
        var folder = PrivateFolder(repository);
        var bin = PrivateBin(repository);
        if (!File.Exists(ProgramIn(bin, "postgres")))
        {
            var target = TargetOf(RuntimeInformation.RuntimeIdentifier);
            if (target is null || !Builds.TryGetValue(target, out var digest))
                throw new SetupException($"There is no portable PostgreSQL for {RuntimeInformation.RuntimeIdentifier}. " +
                                         $"Install PostgreSQL {RequiredMajor} and use --pg-host.");

            var name = $"postgresql-{Version}-{target}";
            Ui.Step($"Downloading PostgreSQL {Version}");
            var archive = Path.Combine(repository.Downloads, name + ".tar.gz");
            var url = $"https://github.com/theseus-rs/postgresql-binaries/releases/download/{Version}/{name}.tar.gz";
            if (!await Download.TryFetchAsync(url, archive, digest, cancellation))
                throw new SetupException($"{url} no longer exists.");
            await ExtractAsync(archive, name, folder, cancellation);
            File.Delete(archive);
        }

        if (OperatingSystem.IsWindows()) await VisualCppRuntime.EnsureAsync(repository, cancellation);
        var major = await MajorAsync(ProgramIn(bin, "postgres"), cancellation);
        if (major is null && OperatingSystem.IsLinux() && DropBundledRuntime(folder))
            major = await MajorAsync(ProgramIn(bin, "postgres"), cancellation);
        return major is not null
            ? new PostgresTools(bin, major.Value)
            : throw new SetupException($"The PostgreSQL of {folder} does not run on this system: on Linux it needs glibc 2.35 " +
                                       $"or later. Install PostgreSQL {RequiredMajor} and use --pg-host.");
    }

    /// <summary>
    /// The C++ library of the build asks for a newer system (glibc 2.36) than the rest of it (2.35, Ubuntu 22.04). The
    /// system has one of its own, .NET does not run without it: PostgreSQL finds that one when the bundled one is gone.
    /// </summary>
    private static bool DropBundledRuntime(string folder)
    {
        var bundled = Directory.GetFiles(Path.Combine(folder, "lib"), "libstdc++.so.6*");
        foreach (var library in bundled) File.Delete(library);
        return bundled.Length > 0;
    }

    /// <summary>Unpacks beside the destination, then renames: a cut extraction never looks installed.</summary>
    private static async Task ExtractAsync(string archive, string root, string folder, CancellationToken cancellation)
    {
        var temporary = folder + ".partial";
        DeleteFolder(temporary);
        Directory.CreateDirectory(temporary);
        await using (var file = File.OpenRead(archive))
        await using (var unzipped = new GZipStream(file, CompressionMode.Decompress))
            await TarFile.ExtractToDirectoryAsync(unzipped, temporary, overwriteFiles: false, cancellation);

        DeleteFolder(folder);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(Path.Combine(temporary, root), folder);
                break;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < 10)
            {
                // An antivirus still reading the new files holds the folder for an instant.
                await Task.Delay(500, cancellation);
            }
        }

        DeleteFolder(temporary);
    }

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }
}
