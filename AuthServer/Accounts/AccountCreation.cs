using System.Text;

namespace Navislamia.AuthServer.Accounts;

/// <summary><c>--create-account &lt;name&gt;</c>: the console tool that makes a game account.</summary>
public static class AccountCreation
{
    public const string Option = "--create-account";

    public const int AlreadyExists = 3;

    /// <summary>
    /// Why the client could not log in with them, null when it can: <c>TS_CA_ACCOUNT</c> has 61 bytes for the name, its
    /// final zero included, and 61 for the password in blocks of 8.
    /// </summary>
    public static string? Problem(string name, string password) =>
        !IsPlain(name) || name.Length > 60 ? "An account name has 1 to 60 plain characters, without space."
        : !IsPlain(password) || password.Length > 55 ? "A password has 1 to 55 plain characters, without space."
        : null;

    private static bool IsPlain(string text) => text.Length > 0 && text.All(letter => letter is > ' ' and <= '~');

    /// <summary>The password typed without echo, or the first line of a redirected input. Never an argument: those are public.</summary>
    public static string ReadPassword()
    {
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
        Console.Write("Password (hidden): ");
        var typed = new StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace) typed.Length = Math.Max(0, typed.Length - 1);
            else if (!char.IsControl(key.KeyChar)) typed.Append(key.KeyChar);
        }

        Console.WriteLine();
        return typed.ToString();
    }

    /// <summary>Creates it and says so; the exit code of the process.</summary>
    public static async Task<int> RunAsync(IAccountService accounts, Func<string, Task<bool>> exists, string name, string password)
    {
        if (Problem(name, password) is { } problem)
        {
            Console.Error.WriteLine(problem);
            return 2;
        }

        if (await exists(name))
        {
            Console.Error.WriteLine($"The account {name} already exists.");
            return AlreadyExists;
        }

        await accounts.CreateAccountAsync(name, password);
        Console.WriteLine($"Account {name} created.");
        return 0;
    }
}
