
namespace Navislamia.Game
{
    public interface IGameModule
    {
        /// <summary>
        /// Loads what the world needs, registers with the AuthServer and opens the port of the players. It throws when one
        /// of them fails: a server nobody can enter must not look alive.
        /// </summary>
        System.Threading.Tasks.Task StartAsync(System.Threading.CancellationToken cancellation = default);

        /// <summary>
        /// No player enters any more and those online leave the world, each one saved; what is not done after
        /// <paramref name="patience"/> is given up and logged.
        /// </summary>
        System.Threading.Tasks.Task StopAsync(System.TimeSpan patience);
    }
}
