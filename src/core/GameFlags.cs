namespace BusDriver.Core;

public static class GameFlags {
    public static bool GetFlag(uint res, uint flag) => (res & flag) == flag;
}
