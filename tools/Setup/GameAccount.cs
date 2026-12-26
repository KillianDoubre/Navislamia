using System.Security.Cryptography;

namespace Navislamia.Setup;

/// <summary>The first game account, created by the AuthServer itself (<c>--create-account</c>).</summary>
public static class GameAccount
{
    /// <summary>The exit code of the AuthServer for a name already taken.</summary>
    private const int AlreadyExists = 3;

    public static string CheckName(string text) =>
        text.Length is >= 1 and <= 60 && text.All(letter => letter is > ' ' and <= '~')
            ? text
            : throw new SetupException("An account name has 1 to 60 plain letters, digits or signs, without space.");

    public static async Task CreateAsync(Repository repository, SetupOptions options, CancellationToken cancellation)
    {
        var name = options.Account ?? Ui.Ask("First game account to create (empty for none)", "", CheckName);
        if (name.Length == 0)
        {
            Ui.Info("No account created");
            return;
        }

        var password = Environment.GetEnvironmentVariable(SetupOptions.AccountPasswordVariable);
        var generated = false;
        while (string.IsNullOrEmpty(password))
        {
            if (Ui.Silent)
            {
                password = RandomNumberGenerator.GetString("abcdefghjkmnpqrstuvwxyz23456789", 12);
                generated = true;
                break;
            }

            password = Ui.AskPassword($"Password of {name}");
            if (password == Ui.AskPassword("Again")) continue;
            Ui.Warn("They differ.");
            password = null;
        }

        // Through the standard input: an argument would show in the list of processes.
        var result = await Shell.CaptureAsync("dotnet", [repository.Output("AuthServer"), "--create-account", name], cancellation,
            input: password, folder: Path.Combine(repository.Root, "AuthServer"));
        if (result.ExitCode == AlreadyExists) Ui.Info($"The account {name} already exists, its password is unchanged.");
        else if (result.ExitCode != 0)
            throw new SetupException($"The account was not created.{Environment.NewLine}{(result.Error + result.Output).Trim()}");
        else Ui.Done(generated ? $"Account {name} created, password: {password}" : $"Account {name} created");
    }
}
