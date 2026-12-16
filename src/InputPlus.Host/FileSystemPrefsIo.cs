using InputPlus.Gestures;

namespace InputPlus.Host;

/// <summary>Real file-system implementation of the preference import I/O surface.</summary>
public sealed class FileSystemPrefsIo : IGesturePrefsIo
{
    public bool FileExists(string path) => File.Exists(path);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public long GetFileLength(string path) => new FileInfo(path).Length;

    public string ReadAllText(string path) => File.ReadAllText(path);

    public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);
}
