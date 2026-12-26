using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Interfaces;

namespace Navislamia.Game.Network.Interfaces
{
    public interface IActions
    {
        void Execute(Client client, IPacket packet);
    }
}
