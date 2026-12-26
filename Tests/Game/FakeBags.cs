using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using FakeItEasy;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services;

namespace Tests.Game;

/// <summary>A faked repository that holds one character's bag, whichever of its reads an operation uses.</summary>
internal static class FakeBags
{
    /// <remarks>
    /// A partial read returns the whole bag here: that an operation asks for enough of it is what the tests on a context
    /// and the end-to-end suite show.
    /// </remarks>
    public static void Holds(this ICharacterRepository repository, string name, CharacterEntity character)
    {
        A.CallTo(() => repository.GetCharacterByNameWithItemsAsync(name)).Returns(character);
        A.CallTo(() => repository.GetCharacterWithItemsAsync(name, A<Func<CharacterEntity, Expression<Func<ItemEntity, bool>>>>._))
            .Returns(character);
        A.CallTo(() => repository.GetItemAsync(name, A<uint>._)).ReturnsLazily((string _, uint handle) =>
            character.Items.FirstOrDefault(item => (uint)item.Id == handle));
        A.CallTo(() => repository.GetWornItemsAsync(name)).ReturnsLazily(() =>
            character.Items.Where(item => item.WearInfo != ItemWearType.None).ToArray());
        A.CallTo(() => repository.GetBagAsync(name)).ReturnsLazily(() => character.Items.Select(BagItem.Of).ToArray());
        // The context of a real repository closes the gaps an item leaves as it saves.
        var places = Places(character);
        A.CallTo(() => repository.SaveChangesAsync()).Invokes(() =>
        {
            var emptied = places.Where(place => !character.Items.Contains(place.Key)).Select(place => place.Value).ToArray();
            foreach (var item in character.Items) item.Idx -= emptied.Count(gap => gap < item.Idx);
            places = Places(character);
        });
    }

    private static Dictionary<ItemEntity, int> Places(CharacterEntity character) =>
        (character.Items ?? Array.Empty<ItemEntity>()).ToDictionary(item => item, item => item.Idx);
}
