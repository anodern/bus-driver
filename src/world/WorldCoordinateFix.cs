using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.World;

/// <summary>
/// Unity port flips MBD/PDD/PMG Z when loading; Godot world uses raw file coordinates for roads/nodes.
/// Prefab placement must conjugate Unity rotations through a Z reflection to avoid mirrored junctions.
/// </summary>
public static class WorldCoordinateFix {
    static readonly Basis ReflectZ = Basis.FromScale(new Vector3(1f, 1f, -1f));

    /// <summary>Unity <c>Quaternion.Euler(0, rotY, rotZ)</c> mapped into Godot world basis.</summary>
    public static Basis UnityPrefabRotationBasis(float rotYDeg, float rotZDeg) {
        var unityRot = Basis.FromEuler(
            new Vector3(0f, Mathf.DegToRad(rotYDeg), Mathf.DegToRad(rotZDeg)),
            EulerOrder.Zxy);
        return ReflectZ * unityRot * ReflectZ;
    }

    /// <summary>Unity <c>-pdd.node[nodeIndex].pos</c> in Godot local space (raw PDD coordinates).</summary>
    public static Vector3 UnityPrefabLocalOffset(Vec3 pddNodePos) => -FsVec.ToGodot(pddNodePos);
}
