using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Tests.Host;

/// <summary>
/// The catalogues shipped beside the game server, read by its own startup code: every list of every catalogue must
/// reach the options. One forgotten there is a system that stands empty without a word.
/// </summary>
[TestFixture]
public class CatalogLoadingTests
{
    private static readonly Type Reader = typeof(global::DevConsole.Program).Assembly.GetType("DevConsole.Catalogs")!;

    private static IEnumerable<TestCaseData> Options() => Configured("DevConsole").Item2
        .Select(type => new TestCaseData(type).SetArgDisplayNames(type.Name));

    [TestCaseSource(nameof(Options))]
    public void Every_list_of_a_shipped_catalogue_reaches_the_server(Type type)
    {
        using var provider = Configured("DevConsole").Item1.BuildServiceProvider();
        var options = ((IOptions<object>)provider.GetRequiredService(typeof(IOptions<>).MakeGenericType(type))).Value;
        var lists = type.GetProperties().Where(p => p.PropertyType != typeof(string) && typeof(IEnumerable).IsAssignableFrom(p.PropertyType)).ToArray();
        lists.Should().NotBeEmpty();
        lists.Where(p => p.GetValue(options) is not IEnumerable list || !list.Cast<object>().Any())
            .Select(p => p.Name).Should().BeEmpty();
    }

    [Test]
    public void Every_shipped_file_is_read()
    {
        // item-use.73.json is read by its own catalogue.
        Directory.GetFiles(Path.Combine(Shipped.Root(), "DevConsole"), "*.73.json").Should().HaveCount(Options().Count() + 1);
    }

    [Test]
    public void A_missing_file_leaves_the_options_empty_and_says_so()
    {
        var lines = new List<string>();
        var before = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger();
        try
        {
            using var provider = Configured("Tests").Item1.BuildServiceProvider();
            provider.GetRequiredService<IOptions<Navislamia.Configuration.Options.PetCatalogOptions>>().Value.Pets.Should().BeEmpty();
        }
        finally
        {
            Serilog.Log.Logger = before;
        }

        lines.Should().Contain(line => line.Contains("pet-catalog.73.json") && line.Contains("no cage calls a pet"));
    }

    private static (ServiceCollection, Type[]) Configured(string folder)
    {
        var services = new ServiceCollection();
        services.AddOptions();
        var context = new HostBuilderContext(new Dictionary<object, object>())
        {
            Configuration = new ConfigurationBuilder().Build(),
            HostingEnvironment = new Shipped { ContentRootPath = Path.Combine(Shipped.Root(), folder) }
        };
        Reader.GetMethod("Configure")!.Invoke(null, new object[] { services, context });
        return (services, services.Where(s => s.ServiceType.IsGenericType && s.ServiceType.GetGenericTypeDefinition() == typeof(IConfigureOptions<>))
            .Select(s => s.ServiceType.GetGenericArguments()[0]).Distinct().ToArray());
    }

    private sealed class Lines(List<string> lines) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent line) { lock (lines) lines.Add(line.RenderMessage()); }
    }

    private sealed class Shipped : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "DevConsole";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Path.Combine(Root(), "DevConsole");

        public static string Root()
        {
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Navislamia.sln"))) folder = folder.Parent;
            return folder?.FullName ?? throw new DirectoryNotFoundException("The solution folder is not above the tests");
        }
    }
}
