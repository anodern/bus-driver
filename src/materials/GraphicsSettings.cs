namespace BusDriver;

public enum GraphicsProfile {
    Modern,
    Classic,
}

public static class GraphicsSettings {
    public static GraphicsProfile Profile { get; set; } = GraphicsProfile.Modern;
}
