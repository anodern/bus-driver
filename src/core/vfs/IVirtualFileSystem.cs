namespace BusDriver.Core.Vfs;

public interface IVirtualFileSystem {
    bool Exists(string gameRelativePath);
    Stream OpenRead(string gameRelativePath);
    IEnumerable<string> EnumerateFiles(string prefix, string searchPattern = "*");
}
