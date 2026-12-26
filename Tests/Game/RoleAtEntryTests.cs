using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients.Actions;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.GmCommands;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>The role of a session is the one stored when it can be found, not the one of the row its entry began with.</summary>
[TestFixture]
public sealed class RoleAtEntryTests
{
    [Test]
    public void A_role_lost_while_the_character_loads_is_not_given_back()
    {
        var characters = A.Fake<ICharacterService>();
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()),
            characterService: characters);
        var info = StorageTestHarness.Session(client);
        info.AccountName = "account";
        A.CallTo(() => StorageTestHarness.Services(client).StatService.Compute(A<CharacterEntity>._))
            .Returns(new CharacterStatResult(new StatBlock(), new StatBlock()));
        A.CallTo(() => characters.GetCharacterForWorldEntryAsync("account", "Helper")).Returns(new CharacterEntity
        {
            Id = 7, CharacterName = "Helper", AccountName = "account", Lv = 1, Race = 4, Position = new[] { 6920, 7550, 0 },
            Permission = StaffRoles.GameMaster, Items = new List<ItemEntity>(), Skills = new List<CharacterSkillEntity>()
        });
        var found = 0u;
        A.CallTo(() => characters.RefreshPermissionAsync("Helper", A<Action<int>>._)).Invokes((string _, Action<int> apply) =>
        {
            found = info.CharacterHandle;
            apply(0);
        });

        new GameActions(StorageTestHarness.Network(client), StorageTestHarness.Services(client)).Execute(client,
            new Packet<TS_CS_LOGIN>((ushort)GamePackets.TM_CS_LOGIN, new TS_CS_LOGIN { Name = "Helper" }));

        StorageTestHarness.WaitFor(() => found != 0);
        found.Should().Be(7, "/setrole finds the session from then on");
        info.CharacterPermission.Should().Be(0);
    }
}
