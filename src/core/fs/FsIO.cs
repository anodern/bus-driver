namespace BusDriver.Core.fs;

internal static class FsIO {
    public static bool Exists(string gameRelativePath) =>
        GamePaths.Vfs.Exists(gameRelativePath);

    public static Stream OpenRead(string gameRelativePath) =>
        GamePaths.Vfs.OpenRead(gameRelativePath);

    public static BinaryReader OpenBinaryReader(string gameRelativePath) =>
        new(OpenRead(gameRelativePath), System.Text.Encoding.UTF8, leaveOpen: false);
}
