using FluentAssertions;
using Navislamia.Game;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace Tests.Host;

/// <summary>What a client writes never makes a line of the log of its own.</summary>
[TestFixture]
public sealed class LogLineTests
{
    private const string Template = "[{Timestamp:yyyy-MM-dd HH:mm:ss} {Level:u3} {SourceContext}] {Message:lj} {NewLine}{Exception}";

    [Test]
    public void A_staff_command_cannot_forge_the_line_of_another()
    {
        var written = Write(log => log.Information("{name} ran /{command} {arguments}", "Helper", "check_auto_user",
            "x\n[2026-12-26 12:00:00 INF StaffAudit] Boss ran /addcash 99999 Friend"));

        written.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().ContainSingle()
            .Which.Should().Contain(@"Helper ran /check_auto_user x\n[2026-12-26 12:00:00 INF StaffAudit] Boss ran");
    }

    [TestCase("a\rb", @"a\rb")]
    [TestCase("a\u001b[2Jb", @"a\u001b[2Jb")]
    [TestCase("a\u0085b", @"a\u0085b")]
    [TestCase("a\u2028b", @"a\u2028b")]
    [TestCase("caf\u00e9 <b>", "caf\u00e9 <b>")]
    public void Control_characters_are_written_escaped(string text, string expected) =>
        Write(log => log.Warning("{account}", text)).Should().Contain("] " + expected + " ");

    [Test]
    public void The_texts_of_a_list_too() =>
        Write(log => log.Warning("{names}", (object)new[] { "a\nb", "c" })).Trim().Should().NotContain("\n");

    private static string Write(Action<ILogger> write)
    {
        var text = new StringWriter { NewLine = "\n" };
        using (var logger = new LoggerConfiguration().Enrich.With(new LogLineEnricher()).WriteTo.Sink(new Sink(text)).CreateLogger())
        {
            write(logger);
        }

        return text.ToString();
    }

    private sealed class Sink(TextWriter to) : ILogEventSink
    {
        private readonly MessageTemplateTextFormatter _formatter = new(Template);

        public void Emit(LogEvent logEvent) => _formatter.Format(logEvent, to);
    }
}
