using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Serilog.Core;
using Serilog.Events;

namespace Navislamia.Game;

/// <summary>
/// Keeps an event on its line: a name, a chat line or an account comes from the client, and a line break in one of them
/// wrote a second line of the log, with the hour, the author and the staff command its sender liked. Every control
/// character of a logged text is written escaped; the message templates are ours and keep theirs.
/// </summary>
public sealed class LogLineEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        List<LogEventProperty> rewritten = null;
        foreach (var (name, value) in logEvent.Properties)
        {
            var safe = OnOneLine(value);
            if (!ReferenceEquals(safe, value)) (rewritten ??= new()).Add(new LogEventProperty(name, safe));
        }

        if (rewritten is null) return;
        foreach (var property in rewritten) logEvent.AddOrUpdateProperty(property);
    }

    private static LogEventPropertyValue OnOneLine(LogEventPropertyValue value)
    {
        switch (value)
        {
            case ScalarValue { Value: string text } when text.Any(Breaks):
                return new ScalarValue(Escape(text));
            case SequenceValue sequence:
                var elements = sequence.Elements.Select(OnOneLine).ToArray();
                return elements.SequenceEqual(sequence.Elements, ReferenceEqualityComparer.Instance) ? value : new SequenceValue(elements);
            default:
                return value;
        }
    }

    /// <summary>The control characters, and the two line separators of Unicode, which are not among them.</summary>
    private static bool Breaks(char c) => char.IsControl(c) || c is '\u2028' or '\u2029';

    private static string Escape(string text)
    {
        var escaped = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            if (c == '\n') escaped.Append("\\n");
            else if (c == '\r') escaped.Append("\\r");
            else if (c == '\t') escaped.Append("\\t");
            else if (Breaks(c)) escaped.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else escaped.Append(c);
        }

        return escaped.ToString();
    }
}
