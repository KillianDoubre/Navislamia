using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using FakeItEasy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Guilds;
using Navislamia.Game.Services.Interfaces;

namespace Tests.Game;

/// <summary>
/// The frame-level harness the storage tests share: an in-memory connection that serves plaintext frames a
/// byte at a time and records what the receive loop pushes back, a game client wired to fakes, and the
/// session reader. Same model as the packet-57 tests, which are the only other tests driving
/// <c>GameClient.OnDataReceived</c> for real.
/// </summary>
internal static class StorageTestHarness
{
    public static byte Checksum(byte[] packet)
    {
        byte checksum = 0;
        for (var index = 0; index < 6; index++)
        {
            checksum += packet[index];
        }

        return checksum;
    }

    public static GameClient NewGameClient(Connection connection, IStorageService storageService = null,
        IGmCommandService gmCommandService = null,
        Navislamia.Game.Services.Pets.IPetSummonService petSummonService = null,
        ICharacterService characterService = null,
        ICommercialStorageService commercialStorageService = null,
        IPlayerVisibilityService playerVisibilityService = null,
        IBoothTradeService boothTradeService = null,
        IMarketTradeService marketTradeService = null,
        IMarketSellService marketSellService = null,
        ICraftingSocleService craftingSocleService = null,
        IItemDonateService itemDonateService = null,
        ISkillCardService skillCardService = null,
        Navislamia.Game.Services.Belt.IBeltService beltService = null,
        Navislamia.Game.Services.Party.IPartyService partyService = null,
        Navislamia.Game.Services.Trade.IPlayerTradeService playerTradeService = null,
        Navislamia.Game.Services.Weight.ICarriedWeightService carriedWeightService = null,
        ICombatService combatService = null,
        Navislamia.Game.Services.Creatures.ICreatureService creatureService = null,
        ISkillCastService skillCastService = null, IDonationRankingService donationRankingService = null,
        Navislamia.Game.Services.Creatures.ICreatureFarmService creatureFarmService = null,
        Navislamia.Game.Services.Creatures.ICreatureFarmDepositService creatureFarmDepositService = null,
        SecurityNoService securityNoService = null,
        Navislamia.Game.Services.Deathmatch.IDeathmatchService deathmatchService = null)
    {
        characterService ??= A.Fake<ICharacterService>();
        playerVisibilityService ??= new PlayerVisibilityService(A.Fake<ILogger<PlayerVisibilityService>>());
        var boothWatchService = new BoothWatchService(characterService);

        var networkService = new NetworkService(A.Fake<ILogger<NetworkService>>(), Options.Create(new NetworkOptions { CipherKey = "storage-test-key" }), Options.Create(new ServerOptions()),
            securityNoService ?? new SecurityNoService(Options.Create(new GameRuleOptions())), new GuildUploadRelay());
        var services = new GameServices
        {
            CharacterService = characterService,
            BannedWordsRepository = A.Fake<IBannedWordsRepository>(),
            StatService = A.Fake<IStatService>(),
            NpcSpawnService = A.Fake<INpcSpawnService>(),
            NpcDialogService = A.Fake<INpcDialogService>(),
            MonsterSpawnService = A.Fake<IMonsterSpawnService>(),
            CombatService = combatService ?? A.Fake<ICombatService>(),
            LevelingService = A.Fake<ILevelingService>(),
            SkillService = A.Fake<ISkillService>(),
            EquipmentService = A.Fake<IEquipmentService>(),
            InventoryService = A.Fake<IInventoryService>(),
            GroundItemService = A.Fake<IGroundItemService>(),
            SkillCastService = skillCastService ?? A.Fake<ISkillCastService>(),
            FieldPropService = A.Fake<IFieldPropService>(),
            ItemUseService = A.Fake<IItemUseService>(),
            MarketSellService = marketSellService ?? A.Fake<IMarketSellService>(),
            WorldLocationService = A.Fake<IWorldLocationService>(),
            ResurrectionService = A.Fake<IResurrectionService>(),
            EventAreaService = A.Fake<IEventAreaService>(),
            CraftingSocleService = craftingSocleService ?? A.Fake<ICraftingSocleService>(),
            StorageService = storageService ?? A.Fake<IStorageService>(),
            QuestService = A.Fake<IQuestService>(),
            GmCommandService = gmCommandService ?? A.Fake<IGmCommandService>(),
            PetSummonService = petSummonService ?? A.Fake<Navislamia.Game.Services.Pets.IPetSummonService>(),
            BoothWatchService = boothWatchService,
            CommercialStorageService = commercialStorageService ?? A.Fake<ICommercialStorageService>(),
            PlayerVisibilityService = playerVisibilityService,
            BoothTradeService = boothTradeService ?? new BoothTradeService(characterService, playerVisibilityService, boothWatchService),
            MarketTradeService = marketTradeService ?? A.Fake<IMarketTradeService>(),
            SoulstoneCraftService = A.Fake<ISoulstoneCraftService>(),
            ItemDonateService = itemDonateService ?? A.Fake<IItemDonateService>(),
            SkillCardService = skillCardService ?? A.Fake<ISkillCardService>(),
            BeltService = beltService ?? A.Fake<Navislamia.Game.Services.Belt.IBeltService>(),
            PartyService = partyService ?? new Navislamia.Game.Services.Party.PartyService(playerVisibilityService, A.Fake<IStatService>(), A.Fake<IBannedWordsRepository>()),
            PlayerTradeService = playerTradeService ?? new Navislamia.Game.Services.Trade.PlayerTradeService(characterService, playerVisibilityService),
            CarriedWeightService = carriedWeightService,
            CreatureService = creatureService,
            DonationRankingService = donationRankingService,
            CreatureFarmService = creatureFarmService,
            CreatureFarmDepositService = creatureFarmDepositService,
            SecurityNoService = securityNoService,
            DeathmatchService = deathmatchService,
        };

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        return new GameClient(socket, networkService, services) { Connection = connection };
    }

    /// <summary>Stands the character still at (<paramref name="x"/>, <paramref name="y"/>): position and destination alike.</summary>
    public static void StandAt(GameClient client, float x, float y)
    {
        var info = Session(client);
        info.X = info.DestinationX = x;
        info.Y = info.DestinationY = y;
    }

    /// <summary>Stands the character on the object a <c>TM_SC_ENTER</c> announced (x @12, y @16).</summary>
    public static void StandOn(GameClient client, byte[] enterFrame) => StandAt(client,
        System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(enterFrame.AsSpan(12, 4)),
        System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(enterFrame.AsSpan(16, 4)));

    /// <summary>What the client's return to the lobby does to its session.</summary>
    public static void NextCharacter(GameClient client) => client.ConnectionInfo = Session(client).ForNextCharacter();

    public static ConnectionInfo Session(GameClient client) => client.ConnectionInfo;

    /// <summary>The services a game client was built with.</summary>
    public static GameServices Services(GameClient client) => client.Dependencies;

    /// <summary>The <see cref="NetworkService"/> a game client was built with.</summary>
    public static NetworkService Network(GameClient client)
    {
        var field = typeof(Client).GetField("_networkService",
            BindingFlags.Instance | BindingFlags.NonPublic);

        return (NetworkService)field!.GetValue(client)!;
    }

    /// <summary>
    /// The receive loop fires the handler and moves on, so a test that wants to observe what the handler
    /// did has to give the continuation a bounded moment to run.
    /// </summary>
    public static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(5);
        }
    }

    /// <summary>
    /// In-memory replacement for the socket-backed connection: it serves a plaintext frame byte by byte
    /// and records everything the receive loop pushes back, so a test can tell an ignored packet from an
    /// answered one.
    /// </summary>
    internal sealed class FrameConnection : Connection
    {
        private readonly byte[] _frame;
        private int _offset;

        public FrameConnection(byte[] frame)
            : base(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            _frame = frame;
        }

        public List<byte[]> Sent { get; } = new();

        public int BytesAvailable => _frame.Length - _offset;

        public override ReadOnlySpan<byte> Peek(int length) => new(_frame, _offset, length);

        public override byte[] Read(int input)
        {
            var length = Math.Min(BytesAvailable, input);
            var read = _frame.AsSpan(_offset, length).ToArray();
            _offset += length;
            return read;
        }

        public override void Send(byte[] buffer) => Sent.Add(buffer);
    }
}
