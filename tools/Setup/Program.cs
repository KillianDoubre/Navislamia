using System.Globalization;
using Navislamia.Setup;

// The output is in English whatever the machine's language.
CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;

SetupOptions options;
try
{
    options = SetupOptions.Parse(args);
}
catch (SetupException exception)
{
    Ui.Error(exception.Message);
    Console.Error.WriteLine("Run the setup with --help for the options.");
    return 2;
}

if (options.Command == SetupCommand.Help)
{
    Console.WriteLine(SetupOptions.Help);
    return 0;
}

try
{
    var repository = Repository.Find();
    using var cancellation = new CancellationTokenSource();
    // Ctrl+C unwinds: what the setup started is stopped, what it was writing is removed.
    Console.CancelKeyPress += (_, key) => { key.Cancel = true; cancellation.Cancel(); };
    if (options.Command == SetupCommand.Pack) await DataPack.CreateAsync(repository, options, cancellation.Token);
    else await new Installer(repository, options).RunAsync(cancellation.Token);
    return 0;
}
catch (OperationCanceledException)
{
    Ui.Error("Cancelled. Run the setup again to resume: what is already done is kept.");
    return 130;
}
catch (SetupException exception)
{
    Ui.Error(exception.Message);
    return 1;
}
