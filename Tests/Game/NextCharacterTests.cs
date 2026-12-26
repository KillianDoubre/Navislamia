using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using Navislamia.Game.Network.Clients;

namespace Tests.Game;

/// <summary>Back in the lobby, nothing of a character may reach the next one of the same connection.</summary>
[TestFixture]
public class NextCharacterTests
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly string[] OfTheAccount =
    {
        nameof(ConnectionInfo.AccountName), nameof(ConnectionInfo.AccountId), nameof(ConnectionInfo.AuthVerified),
        nameof(ConnectionInfo.CharacterList), nameof(ConnectionInfo.PcBangMode), nameof(ConnectionInfo.EventCode),
        nameof(ConnectionInfo.Age), nameof(ConnectionInfo.ContinuousPlayTime), nameof(ConnectionInfo.ContinuousLogoutTime),
        nameof(ConnectionInfo.Clock)
    };

    [Test]
    public void Only_the_account_follows_the_player_back_to_the_lobby()
    {
        var info = new ConnectionInfo();
        var filled = Fields().Where(field => Fill(info, field)).Select(Name).ToArray();
        filled.Should().HaveCountGreaterThan(100, "the session is mostly plain values");

        var next = info.ForNextCharacter();
        var fresh = new ConnectionInfo();

        next.Should().NotBeSameAs(info);
        Fields().Where(field => !OfTheAccount.Contains(Name(field)) && !Same(field.GetValue(next), field.GetValue(fresh)))
            .Select(Name).Should().BeEmpty("a new character starts from nothing");
        foreach (var field in Fields().Where(field => OfTheAccount.Contains(Name(field))))
            field.GetValue(next).Should().Be(field.GetValue(info), Name(field));
    }

    [Test]
    public void Whoever_still_holds_the_old_session_sees_its_character_gone()
    {
        var info = new ConnectionInfo { CharacterHandle = 100, CharacterName = "Left" };
        info.SpawnedMonsters[2] = 20;

        info.ForNextCharacter();

        info.CharacterHandle.Should().Be(0);
        info.CharacterName.Should().BeEmpty();
        info.SpawnedMonsters.Should().BeEmpty();
    }

    private static IEnumerable<FieldInfo> Fields() => typeof(ConnectionInfo).GetFields(Any);

    private static string Name(FieldInfo field) => field.Name.StartsWith('<') ? field.Name[1..field.Name.IndexOf('>')] : field.Name;

    /// <summary>Writes a value no new session has. False for the types it cannot make: they are compared all the same.</summary>
    private static bool Fill(ConnectionInfo info, FieldInfo field)
    {
        var type = Nullable.GetUnderlyingType(field.FieldType) ?? field.FieldType;
        object? value = type switch
        {
            _ when type == typeof(string) => "x",
            _ when type == typeof(bool) => !(bool)(field.GetValue(info) ?? false),
            _ when type == typeof(DateTime) => new DateTime(2020, 1, 1),
            _ when type.IsEnum => Enum.ToObject(type, 7),
            _ when type.IsPrimitive || type == typeof(decimal) => Convert.ChangeType(77, type),
            _ when type.IsArray => Array.CreateInstance(type.GetElementType()!, 9),
            _ => null
        };
        if (value is null) return false;
        field.SetValue(info, value);
        return true;
    }

    /// <summary>The same value; for an object of its own (a list, a lock), an empty one of the same type.</summary>
    private static bool Same(object? left, object? right) => (left, right) switch
    {
        (null, null) => true,
        (null, _) or (_, null) => false,
        (string a, string b) => a == b,
        (IEnumerable a, IEnumerable b) => a.Cast<object>().SequenceEqual(b.Cast<object>()),
        _ when left!.GetType().IsValueType => Equals(left, right),
        _ => left.GetType() == right!.GetType()
    };
}
