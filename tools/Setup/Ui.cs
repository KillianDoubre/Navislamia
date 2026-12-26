namespace Navislamia.Setup;

/// <summary>What the setup shows and asks.</summary>
public static class Ui
{
    /// <summary>Nobody is there to answer: <c>--yes</c>, or an input that is not a terminal.</summary>
    public static bool Silent { get; set; } = Console.IsInputRedirected;

    public static void Step(string text) => Write(ConsoleColor.Cyan, "==> " + text);

    public static void Info(string text) => Console.WriteLine("    " + text);

    public static void Done(string text) => Write(ConsoleColor.Green, "    " + text);

    public static void Warn(string text) => Write(ConsoleColor.Yellow, "    " + text);

    public static void Error(string text) => Write(ConsoleColor.Red, "ERROR: " + text, Console.Error);

    private static void Write(ConsoleColor color, string text, TextWriter? output = null)
    {
        Console.ForegroundColor = color;
        (output ?? Console.Out).WriteLine(text);
        Console.ResetColor();
    }

    public static bool Confirm(string question, bool defaultAnswer)
    {
        if (Silent) return defaultAnswer;
        while (true)
        {
            Console.Write($"    {question} [{(defaultAnswer ? "Y/n" : "y/N")}] ");
            switch (Console.ReadLine()?.Trim().ToLowerInvariant())
            {
                case null or "": return defaultAnswer;
                case "y" or "yes": return true;
                case "n" or "no": return false;
            }
        }
    }

    /// <summary>A line of text; asks again while <paramref name="check"/> refuses it.</summary>
    public static string Ask(string question, string defaultAnswer, Func<string, string>? check = null)
    {
        if (Silent) return defaultAnswer;
        while (true)
        {
            Console.Write(defaultAnswer.Length > 0 ? $"    {question} [{defaultAnswer}]: " : $"    {question}: ");
            var answer = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(answer)) return defaultAnswer;
            try
            {
                return check is null ? answer : check(answer);
            }
            catch (SetupException exception)
            {
                Warn(exception.Message);
            }
        }
    }

    /// <summary>A password, never echoed.</summary>
    public static string AskPassword(string question)
    {
        Console.Write($"    {question}: ");
        var typed = new System.Text.StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace) typed.Length = Math.Max(0, typed.Length - 1);
            else if (!char.IsControl(key.KeyChar)) typed.Append(key.KeyChar);
        }

        Console.WriteLine();
        return typed.ToString();
    }
}
