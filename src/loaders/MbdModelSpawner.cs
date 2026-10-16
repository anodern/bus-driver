using System;
using System.Collections.Generic;
using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver;

public static class MbdModelSpawner {
    static readonly Dictionary<string, Node3D> Templates = new();

    public static Node3D? Spawn(MbdFile mbd, MbdFile.Model model, uint originIndex) =>
        Spawn(mbd, model, originIndex, null);

    /// <summary>
    /// Spawns a model. When <paramref name="bones"/> is supplied the visual meshes are split per bone
    /// under a <c>PmaRig</c> (see <see cref="PmgMeshBuilder"/>) so a <c>.pma</c> animation attached
    /// afterwards moves the real geometry.
    /// </summary>
    public static Node3D? Spawn(MbdFile mbd, MbdFile.Model model, uint originIndex, PmgBoneTable? bones) {
        var entry = ModelDefLoader.GetModel(model.modelNum);
        if (entry == null) {
            return null;
        }

        if (model.nodeIndex >= mbd.nodes.Length) {
            CoreLog.Warn($"Model origin {originIndex}: invalid nodeIndex {model.nodeIndex}");
            return null;
        }

        Node3D? instance;
        bool split = bones != null && bones.Count > 0;
        if (split) {
            // An animated model must not share a cached template: every instance needs its own rig with
            // its own bone nodes to hang the split parts from.
            try {
                instance = PmgMeshBuilder.Build(entry.PmdPath, (int)model.matNum, null, false, true, bones);
            } catch (Exception e) {
                CoreLog.Warn($"Model origin {originIndex} pmd={entry.PmdPath}: {e.Message}");
                return null;
            }
        } else {
            string cacheKey = $"{entry.PmdPath}|{model.matNum}";
            if (!Templates.TryGetValue(cacheKey, out var template)) {
                try {
                    template = PmgMeshBuilder.Build(entry.PmdPath, (int)model.matNum);
                    Templates[cacheKey] = template;
                } catch (Exception e) {
                    CoreLog.Warn($"Model origin {originIndex} pmd={entry.PmdPath}: {e.Message}");
                    return null;
                }
            }

            instance = template.Duplicate() as Node3D;
        }

        if (instance == null) {
            return null;
        }

        var node = mbd.nodes[model.nodeIndex];
        instance.Name = $"model_{originIndex}_{model.modelNum}";
        instance.Position = FsVec.ToGodot(node.position);
        instance.RotationDegrees = ToRotationDegrees(model.rotation);
        instance.Scale = FsVec.ToGodot(model.scale);
        return instance;
    }

    /// <summary>MBD euler degrees mapped into Godot (same convention as <see cref="Model"/> origins).</summary>
    public static Vector3 ToRotationDegrees(Vec3 rotation) => FsVec.ToGodot(rotation);

    /// <summary>Yaw aligned to the MBD node direction vector (road tangent).</summary>
    public static Vector3 RotationFromNodeDirection(Vec3 direction) {
        float yaw = Mathf.RadToDeg(Mathf.Atan2(direction.x, direction.z));
        return new Vector3(0f, yaw, 0f);
    }

    /// <summary>Ground sign and stop trigger volume face across the road, not along the tangent.</summary>
    public const float BusStopPlateYawDegrees = 90f;

    public static void ClearTemplateCache() => Templates.Clear();
}
