using System.Diagnostics;

namespace Navislamia.Setup;

/// <summary>
/// Starts the two servers once, as a player will, until the game accepts connections: it proves the installation, and
/// creates the characters' database.
/// </summary>
public sealed class ServerCheck(Repository repository, ServerSettings settings)
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);

    public async Task RunAsync(CancellationToken cancellation)
    {
        Ui.Step("Checking: starting the servers once");
        var busy = settings.AuthPorts.Append(settings.GamePort)
            .Where(port => !PostgresServer.IsFree(port)).ToArray();
        if (busy.Length > 0)
        {
            Ui.Warn($"Skipped: port {string.Join(", ", busy)} already in use, the servers may be running.");
            return;
        }

        using var auth = new Server(repository, "AuthServer");
        // Its three lines do not listen on the same address, 127.0.0.1 or the players' one.
        foreach (var port in settings.AuthPorts) await auth.WaitAsync(port, settings.Address, cancellation);
        using var game = new Server(repository, "DevConsole");
        await game.WaitAsync(settings.GamePort, settings.Address, cancellation);
        Ui.Done("Both servers start and the game accepts connections");
    }

    private sealed class Server : IDisposable
    {
        private readonly Process _process;
        private readonly StreamWriter _log;
        private readonly string _name;
        private readonly string _path;
        private readonly Queue<string> _last = new();

        public Server(Repository repository, string project)
        {
            _name = project;
            Directory.CreateDirectory(repository.Logs);
            _path = Path.Combine(repository.Logs, $"check-{project}.log");
            _log = new StreamWriter(_path) { AutoFlush = true };
            // The environment of the start scripts, or appsettings.Dev.json is not read.
            var info = Shell.Info("dotnet", [repository.Output(project)],
                new Dictionary<string, string> { ["DOTNET_ENVIRONMENT"] = "Dev" }, Path.Combine(repository.Root, project));
            info.RedirectStandardOutput = info.RedirectStandardError = true;
            _process = Shell.Start(info);
            _process.OutputDataReceived += (_, line) => Write(line.Data);
            _process.ErrorDataReceived += (_, line) => Write(line.Data);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }

        private void Write(string? line)
        {
            if (line is null) return;
            lock (_last)
            {
                if (_log.BaseStream is null) return;
                _log.WriteLine(line);
                _last.Enqueue(line);
                if (_last.Count > 15) _last.Dequeue();
            }
        }

        public async Task WaitAsync(int port, string address, CancellationToken cancellation)
        {
            var clock = Stopwatch.StartNew();
            while (!PostgresServer.Listens(port) && !PostgresServer.Listens(port, address))
            {
                if (_process.HasExited || clock.Elapsed > Limit)
                {
                    string said;
                    lock (_last) said = string.Join(Environment.NewLine, _last);
                    var what = _process.HasExited ? $"stopped (code {_process.ExitCode})" : $"does not listen on port {port}";
                    throw new SetupException($"{_name} {what}, see {_path}.{Environment.NewLine}{said}");
                }

                await Task.Delay(250, cancellation);
            }
        }

        public void Dispose()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit();
            }

            _process.Dispose();
            lock (_last) _log.Dispose();
        }
    }
}
