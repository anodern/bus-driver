using BusDriver.Core;

namespace BusDriver.Core.terrain;

/// <summary>
/// Editor vertex offsets relative to backward node (TruckLib TerrainQuadData.Offsets).
/// Bus Driver MBD does not expose this payload in the current parser; API reserved for future extension.
/// </summary>
public sealed class TerrainQuadVertexOffsets {
    public Vec3[] Offsets { get; init; } = [];

    public Vec3 GetOffset(int row, int col) {
        int index = row * Cols + col;
        if (index < 0 || index >= Offsets.Length) {
            return default;
        }

        return Offsets[index];
    }

    public int Rows { get; init; }
    public int Cols { get; init; }
}
