using System.Diagnostics;

namespace Navislamia.Setup;

/// <summary>Runs the programs the setup needs.</summary>
public static class Shell
{
    public sealed record Result(int ExitCode, string Output, string Error);

    /// <summary>Runs a program to its end and keeps what it wrote.</summary>
    public static async Task<Result> CaptureAsync(string file, IEnumerable<string> arguments, CancellationToken cancellation,
        IReadOnlyDictionary<string, string>? environment = null, string? input = null, string? folder = null)
    {
        var info = Info(file, arguments, environment, folder);
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.RedirectStandardInput = input is not null;
        using var process = Start(info);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellation);
            var error = process.StandardError.ReadToEndAsync(cancellation);
            if (input is not null)
            {
                await process.StandardInput.WriteLineAsync(input.AsMemory(), cancellation);
                process.StandardInput.Close();
            }

            await process.WaitForExitAsync(cancellation);
            return new Result(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }

    /// <summary>Runs a program and fails with what it said when it does.</summary>
    public static async Task<string> RunAsync(string file, IEnumerable<string> arguments, CancellationToken cancellation,
        IReadOnlyDictionary<string, string>? environment = null, string? folder = null)
    {
        var result = await CaptureAsync(file, arguments, cancellation, environment, folder: folder);
        if (result.ExitCode == 0) return result.Output;
        var said = (result.Error.Trim() + Environment.NewLine + result.Output.Trim()).Trim();
        throw new SetupException($"{Path.GetFileName(file)} failed (code {result.ExitCode}).{Environment.NewLine}{said}");
    }

    /// <summary>
    /// Runs a program that leaves a server behind it. Nothing is captured: the server would inherit the pipe and the
    /// setup wait for its end. On Windows it gets a console of its own, or Ctrl+C here would stop the server too.
    /// </summary>
    public static async Task<int> LaunchAsync(string file, IEnumerable<string> arguments, CancellationToken cancellation)
    {
        using var process = Start(Info(file, arguments, null, null));
        await process.WaitForExitAsync(cancellation);
        return process.ExitCode;
    }

    public static Process Start(ProcessStartInfo info)
    {
        try
        {
            return Process.Start(info) ?? throw new SetupException($"{info.FileName} did not start.");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new SetupException($"Could not run {info.FileName}: {exception.Message}", exception);
        }
    }

    public static ProcessStartInfo Info(string file, IEnumerable<string> arguments,
        IReadOnlyDictionary<string, string>? environment, string? folder)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
        if (folder is not null) info.WorkingDirectory = folder;
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) info.Environment[name] = value;
        return info;
    }
}
