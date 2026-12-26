using System.Text;

namespace Navislamia.Setup;

/// <summary>Files that hold a password.</summary>
public static class Private
{
    /// <summary>Writes a whole file, readable by its owner alone where the system knows such rights.</summary>
    public static void WriteAllText(string path, string text)
    {
        var temporary = path + ".partial";
        File.Delete(temporary);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(temporary, new UTF8Encoding(false), options)) writer.Write(text);
        File.Move(temporary, path, overwrite: true);
    }
}
