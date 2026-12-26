namespace Navislamia.Configuration.Options;

public class GameOptions
{
    /// <summary>The address announced to the players.</summary>
    public string Ip { get; set; }

    /// <summary>
    /// The address the server listens on, when the machine does not own <see cref="Ip"/>: behind a router or in a container,
    /// <c>0.0.0.0</c>. Empty listens on <see cref="Ip"/>.
    /// </summary>
    public string ListenIp { get; set; }

    public ushort Port { get; set; }
}