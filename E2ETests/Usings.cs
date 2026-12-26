global using Navislamia.Game.DataAccess.Entities.Telecaster;
global using FluentAssertions;
global using Navislamia.E2ETests.Infrastructure;
global using Navislamia.Game.Network.Packets;
global using Navislamia.Game.DataAccess.Entities.Enums;
global using NUnit.Framework;

// Each scenario plays its own characters; the server is the shared part. They mostly wait, hence more of them than cores.
[assembly: LevelOfParallelism(24)]
