using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Navislamia.Setup;

/// <summary>
/// The Visual C++ runtime PostgreSQL is linked with. A fresh Windows does not have it, and the programs then end at once
/// without a word.
/// </summary>
[SupportedOSPlatform("windows")]
public static class VisualCppRuntime
{
    private static bool IsInstalled => File.Exists(Path.Combine(Environment.SystemDirectory, "vcruntime140.dll"));

    public static async Task EnsureAsync(Repository repository, CancellationToken cancellation)
    {
        if (IsInstalled) return;
        var architecture = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        var url = $"https://aka.ms/vs/17/release/vc_redist.{architecture}.exe";
        Ui.Step("Installing the Microsoft Visual C++ runtime, which PostgreSQL needs");
        if (!Ui.Confirm("Windows will ask for administrator rights. Continue?", true))
            throw new SetupException($"PostgreSQL needs the Visual C++ runtime: install {url}, then run the setup again.");

        var installer = Path.Combine(repository.Downloads, $"vc_redist.{architecture}.exe");
        if (!await Download.TryFetchAsync(url, installer, null, cancellation))
            throw new SetupException($"{url} no longer exists.");
        await CheckSignatureAsync(installer, cancellation);

        try
        {
            using var process = Shell.Start(new ProcessStartInfo(installer, "/install /passive /norestart")
            {
                UseShellExecute = true, Verb = "runas",
            });
            await process.WaitForExitAsync(cancellation);
            // 3010: installed, a restart is advised.
            if (process.ExitCode is not (0 or 3010) || !IsInstalled)
                throw new SetupException($"The Visual C++ runtime was not installed (code {process.ExitCode}). Install {url} by hand.");
        }
        finally
        {
            File.Delete(installer);
        }
    }

    /// <summary>It will run as administrator and its address always serves the latest one: only Microsoft's signature is accepted.</summary>
    private static async Task CheckSignatureAsync(string installer, CancellationToken cancellation)
    {
        const string script = "$s = Get-AuthenticodeSignature -LiteralPath $env:SETUP_FILE; " +
                              "if ($s.Status -eq 'Valid' -and $s.SignerCertificate.Subject -like '*O=Microsoft Corporation*') { 'ok' }";
        var result = await Shell.CaptureAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", script], cancellation,
            new Dictionary<string, string> { ["SETUP_FILE"] = installer });
        if (result.Output.Trim() == "ok") return;
        File.Delete(installer);
        throw new SetupException("The downloaded Visual C++ runtime is not signed by Microsoft: it was not run.");
    }
}
