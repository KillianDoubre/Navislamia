namespace Navislamia.Setup;

/// <summary>The places of the working copy the setup reads and writes.</summary>
public sealed record Repository(string Root)
{
    /// <summary>Everything the setup installs: deleting this folder uninstalls it, the private databases included.</summary>
    public string Runtime => Path.Combine(Root, ".runtime");

    public string Downloads => Path.Combine(Runtime, "downloads");

    public string Logs => Path.Combine(Runtime, "logs");

    public string Maps => Path.Combine(Root, "DevConsole", "Maps");

    public string Project(string name) => Path.Combine(Root, name, name + ".csproj");

    public string Output(string project) => Path.Combine(Root, project, "bin", "Release", "net11.0", project + ".dll");

    /// <summary>How the user runs dotnet: the SDK the setup downloaded is in no PATH.</summary>
    public string DotnetCommand
    {
        get
        {
            var installed = Path.Combine(Runtime, "dotnet");
            return Environment.GetEnvironmentVariable("DOTNET_ROOT") == installed
                ? Path.Combine(".", Path.GetRelativePath(Root, installed), "dotnet")
                : "dotnet";
        }
    }

    public void ClearDownloads()
    {
        if (Directory.Exists(Downloads)) Directory.Delete(Downloads, recursive: true);
    }

    public static Repository Find()
    {
        for (var folder = new DirectoryInfo(Environment.CurrentDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "Navislamia.sln"))) return new Repository(folder.FullName);
        throw new SetupException("Run the setup from the Navislamia folder.");
    }
}
