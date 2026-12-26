namespace Navislamia.Configuration.Options;

public class NetworkOptions
{
    public AuthOptions Auth { get; set; }
    
    public GameOptions Game { get; set; }
    
    public UploadOptions Upload { get; set; }
    
    public int Backlog { get; set; }
    
    public int MaxConnections { get; set; }
    
    public string CipherKey { get; set; }

    /// <summary>Connections one address may hold without having logged in; 0 for no limit.</summary>
    public int MaxPendingPerAddress { get; set; } = 10;

    /// <summary>Seconds a connection may stay without logging in; 0 for no limit.</summary>
    public int LoginDelaySeconds { get; set; } = 30;

    /// <summary>Frames a client may send per second on average, with bursts of five seconds' worth; 0 for no limit.</summary>
    public int MaxFramesPerSecond { get; set; } = 100;

}
