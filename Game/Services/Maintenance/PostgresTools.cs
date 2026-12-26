using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Navislamia.Game.Services.Maintenance;

/// <summary>What a PostgreSQL program answered.</summary>
public readonly record struct ToolResult(int ExitCode, string Error);

/// <summary>Runs the programs PostgreSQL ships, <c>pg_dump</c> and <c>pg_restore</c>.</summary>
public interface IPostgresTools
{
    /// <summary>The path of a program; null when it is not on this machine.</summary>
    string Find(string configuredBin, string name);

    /// <summary>Runs it to its end, and stops it when cancelled. The password only goes through its environment.</summary>
    Task<ToolResult> RunAsync(string path, IReadOnlyList<string> arguments, string password, CancellationToken cancellation);
}

public sealed class PostgresTools : IPostgresTools
{
    public string Find(string configuredBin, string name)
    {
        var file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        if (!string.IsNullOrWhiteSpace(configuredBin))
        {
            var configured = Path.Combine(configuredBin, file);
            return File.Exists(configured) ? configured : null;
        }

        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(InstalledBins())
            .Select(folder => Path.Combine(folder.Trim('"'), file))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>The Windows installer adds nothing to the PATH: its folders, newest version first.</summary>
    private static IEnumerable<string> InstalledBins()
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<string>();
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PostgreSQL");
        if (!Directory.Exists(root)) return Array.Empty<string>();
        return Directory.GetDirectories(root)
            .OrderByDescending(folder => int.TryParse(Path.GetFileName(folder), out var version) ? version : 0)
            .Select(folder => Path.Combine(folder, "bin"));
    }

    public async Task<ToolResult> RunAsync(string path, IReadOnlyList<string> arguments, string password,
        CancellationToken cancellation)
    {
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (!string.IsNullOrEmpty(password)) start.Environment["PGPASSWORD"] = password;

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{Path.GetFileName(path)} did not start");
        try
        {
            // The players come first: the dump takes what they leave.
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException) { }

        try
        {
            var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, cancellation);
            var error = await process.StandardError.ReadToEndAsync(cancellation);
            await output;
            await process.WaitForExitAsync(cancellation);
            return new ToolResult(process.ExitCode, error.Trim());
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException) { }

            // Its file stays open until it is gone.
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
    }
}
