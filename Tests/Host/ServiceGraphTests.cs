using System;
using System.Collections.Generic;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Navislamia.Game.Network.Clients;

namespace Tests.Host;

/// <summary>
/// The DevConsole service graph, built with <c>ValidateOnBuild</c>: a constructor cycle (the "DI cycle that only
/// fails at runtime" CLAUDE.md warns about) or a missing registration fails here instead of at startup.
/// </summary>
[TestFixture]
public class ServiceGraphTests
{
    /// <summary>
    /// The container takes the constructor it can fill the most, and any <c>IEnumerable&lt;T&gt;</c> can be filled: with
    /// nothing. A class that also offers a constructor over its data would be built empty, without a word.
    /// </summary>
    [Test]
    public void No_service_is_built_from_a_collection_the_container_does_not_know()
    {
        var services = Registered();
        var known = services.Select(s => s.ServiceType).ToHashSet();

        var silent = services.Where(s => s.ImplementationType is { IsGenericTypeDefinition: false } type
                && type.Namespace?.StartsWith("Navislamia") == true)
            .SelectMany(s => s.ImplementationType.GetConstructors(), (s, c) => (s.ImplementationType, Parameters: c.GetParameters()))
            .Where(c => c.Parameters.Any(p => p.ParameterType.IsGenericType
                && p.ParameterType.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                && !known.Contains(p.ParameterType.GetGenericArguments()[0])))
            .Select(c => c.ImplementationType.Name).Distinct();

        silent.Should().BeEmpty();
    }

    [Test]
    public void The_game_services_resolve_without_a_cycle()
    {
        var services = Registered();

        var build = () => services.BuildServiceProvider(new ServiceProviderOptions
            { ValidateOnBuild = true, ValidateScopes = true });

        build.Should().NotThrow();
    }

    /// <summary><see cref="GameServices"/> is filled by a factory, which the container does not look into.</summary>
    [Test]
    public void The_container_knows_everything_a_client_calls_and_nothing_else_asks_for_it()
    {
        var services = Registered();
        var known = services.Select(s => s.ServiceType).ToHashSet();

        typeof(GameServices).GetProperties().Select(p => p.PropertyType).Where(t => !known.Contains(t)).Should().BeEmpty();
        services.Where(s => s.ImplementationType is { } type
                && type.GetConstructors().Any(c => c.GetParameters().Any(p => p.ParameterType == typeof(GameServices))))
            .Select(s => s.ImplementationType).Should().Equal(typeof(Navislamia.Game.GameModule));
    }

    /// <summary>An optional dependency the container does not know stays null: the system behind it is off, without a word.</summary>
    [Test]
    public void Every_optional_dependency_of_a_service_is_registered()
    {
        var services = Registered();
        var known = services.Select(s => s.ServiceType).ToHashSet();

        var missing = services.Where(s => s.ImplementationType is { IsGenericTypeDefinition: false } type
                && type.Namespace?.StartsWith("Navislamia") == true)
            .SelectMany(s => s.ImplementationType.GetConstructors(), (s, c) => (s.ImplementationType, Parameters: c.GetParameters()))
            .GroupBy(c => c.ImplementationType)
            .Select(g => g.MaxBy(c => c.Parameters.Count(p => known.Contains(p.ParameterType))))
            .SelectMany(c => c.Parameters, (c, p) => (c.ImplementationType, Parameter: p))
            .Where(x => x.Parameter.HasDefaultValue && !known.Contains(x.Parameter.ParameterType)
                && x.Parameter.ParameterType.Namespace?.StartsWith("Navislamia") == true && !(x.Parameter.ParameterType.IsGenericType && known.Contains(x.Parameter.ParameterType.GetGenericTypeDefinition())))
            .Select(x => $"{x.ImplementationType.Name}({x.Parameter.ParameterType.Name} {x.Parameter.Name})").Distinct().Order();

        // These build their own when none is given.
        string.Join("; ", missing.Where(m => !m.Contains("(ICombatRandom ") && !m.Contains("(ItemShopSessions ") && !m.Contains("(ProgressionResources "))).Should().BeEmpty();
    }

    private static ServiceCollection Registered()
    {
        var program = typeof(global::DevConsole.Program);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>()).Build());
        foreach (var name in new[] { "ConfigureServices", "ConfigureDataAccess" })
        {
            program.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, new object[] { services });
        }

        return services;
    }
}
