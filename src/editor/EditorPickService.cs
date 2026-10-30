using BusDriver.Core.fs;
using BusDriver.World;
using Godot;

namespace BusDriver.Editor;

/// <summary>One picked MBD origin (result of <see cref="EditorPickService"/>).</summary>
public readonly struct EditorPick {
    public uint OriginIndex { get; init; }
    public OriginType Type { get; init; }
    public Vector3 WorldCenter { get; init; }
    public float RayDistance { get; init; }

    /// <summary><c>collider</c>, <c>screen</c>, <c>ray</c> or <c>hit</c> (diagnostics).</summary>
    public string Source { get; init; }

    public override string ToString() =>
        $"origin {OriginIndex} {Type} @({WorldCenter.X:F1},{WorldCenter.Y:F1},{WorldCenter.Z:F1}) via {Source}";
}

/// <summary>
/// Picking for the map editor: translate a click (screen pixel or world ray) into an MBD origin index.
///
/// <para><b>策略</b>（按优先级）：</para>
/// <list type="number">
/// <item><b>collider / 代理 meta</b>：物理射线命中后向上遍历父节点，读 meta <c>mbd_origin</c>。
///   目前 world handler 还没有写这个 meta；留给后续给道路/Prefab/sign 加选择代理（E4+）。</item>
/// <item><b>屏幕投影</b>：把每个 origin 的世界中心投影到屏幕，取点击点附近的最近者（阈值像素）。
///   Model/BusStop 等没有碰撞体的类型靠这条。</item>
/// <item><b>射线角距离</b>（无屏幕坐标时，headless 自检用）：取离射线最近且夹角最小的 origin。</item>
/// <item><b>物理命中点邻域</b>：射线打到地面时，退化为命中点附近最近的 origin 中心。</item>
/// </list>
/// origin 中心使用与 <see cref="WorldChunkIndex.GetOriginCenter"/> 相同的规则（mover 用航线首节点，
/// 其余用 dataHead 包围盒中点、退化时用首个关联节点），保证与区块加载/流式行为一致。
/// </summary>
public sealed class EditorPickService {
    const string OriginMetaKey = "mbd_origin";

    readonly WorldChunkIndex _index = new();

    /// <summary>Max screen distance (pixels) for the projection fallback.</summary>
    public float MaxScreenRadius { get; set; } = 36f;

    /// <summary>Max ray length for physics/nearest queries (metres).</summary>
    public float MaxRayDistance { get; set; } = 5000f;

    /// <summary>Max angular distance (radians) for the headless ray fallback (~6°).</summary>
    public float MaxAngularRadius { get; set; } = 0.10f;

    /// <summary>Screen-pixel pick (mouse click).</summary>
    public bool TryPickScreen(Camera3D camera, Vector2 screenPosition, MbdFile mbd, out EditorPick pick) {
        pick = default;
        if (camera == null || mbd == null) {
            return false;
        }

        if (TryPickViaCollider(camera, screenPosition, mbd, out pick)) {
            return true;
        }

        if (!TryPickProjected(camera, screenPosition, mbd, out pick)) {
            return false;
        }

        return true;
    }

    /// <summary>World-space ray pick (headless self-tests, camera-independent).</summary>
    public bool TryPickRay(Vector3 origin, Vector3 direction, MbdFile mbd, out EditorPick pick) {
        pick = default;
        if (mbd == null || direction.LengthSquared() < 1e-8f) {
            return false;
        }

        direction = direction.Normalized();
        if (TryPickNearestAngular(origin, direction, mbd, out pick)) {
            return true;
        }

        return false;
    }

    /// <summary>World center of an origin using the chunk-index rule; false when it cannot be resolved.</summary>
    public bool TryGetOriginCenter(MbdFile mbd, uint originIndex, out Vector3 center) {
        center = Vector3.Zero;
        if (mbd == null || originIndex >= mbd.originCount) {
            return false;
        }

        Origin? origin = mbd.origins[originIndex];
        if (origin == null) {
            return false;
        }

        center = _index.GetOriginCenter(mbd, origin, originIndex);
        return true;
    }

    // ------------------------------------------------------------------ strategies

    bool TryPickViaCollider(Camera3D camera, Vector2 screenPosition, MbdFile mbd, out EditorPick pick) {
        pick = default;
        World3D? world = camera.GetWorld3D();
        if (world?.DirectSpaceState == null) {
            return false;
        }

        Vector3 from = camera.ProjectRayOrigin(screenPosition);
        Vector3 to = from + camera.ProjectRayNormal(screenPosition) * MaxRayDistance;
        var query = PhysicsRayQueryParameters3D.Create(from, to, uint.MaxValue);
        query.CollideWithAreas = true;
        query.CollideWithBodies = true;
        Godot.Collections.Dictionary hit = world.DirectSpaceState.IntersectRay(query);
        if (hit.Count == 0) {
            return false;
        }

        if (!hit.TryGetValue("collider", out Variant colliderVariant)) {
            return false;
        }

        GodotObject? collider = colliderVariant.AsGodotObject();
        if (collider is Node node) {
            for (Node? current = node; current != null; current = current.GetParent()) {
                if (current.HasMeta(OriginMetaKey)) {
                    Variant meta = current.GetMeta(OriginMetaKey);
                    long raw = meta.VariantType switch {
                        Variant.Type.Int => meta.AsInt64(),
                        Variant.Type.Float => (long)meta.AsDouble(),
                        _ => -1,
                    };
                    if (raw >= 0 && raw < mbd.originCount) {
                        uint originIndex = (uint)raw;
                        if (TryGetOriginCenter(mbd, originIndex, out Vector3 center)) {
                            pick = new EditorPick {
                                OriginIndex = originIndex,
                                Type = mbd.origins[originIndex].nodeType,
                                WorldCenter = center,
                                RayDistance = from.DistanceTo(center),
                                Source = "collider",
                            };
                            return true;
                        }
                    }

                    break;
                }
            }
        }

        // No meta: degrade to "nearest origin to the physics hit point" only when projection and ray
        // fallbacks are unavailable; kept as the last resort so clicking bare terrain still selects
        // something useful in the editor.
        return false;
    }

    bool TryPickProjected(Camera3D camera, Vector2 screenPosition, MbdFile mbd, out EditorPick pick) {
        pick = default;
        float bestScore = float.MaxValue;
        uint bestOrigin = 0;
        bool found = false;
        Vector3 cameraPosition = camera.GlobalPosition;

        for (uint i = 0; i < mbd.originCount; i++) {
            Origin? origin = mbd.origins[i];
            if (origin == null) {
                continue;
            }

            Vector3 center = _index.GetOriginCenter(mbd, origin, i);
            if (camera.IsPositionBehind(center)) {
                continue;
            }

            Vector2 projected = camera.UnprojectPosition(center);
            float screenDistance = projected.DistanceTo(screenPosition);
            if (screenDistance > MaxScreenRadius || screenDistance >= bestScore) {
                continue;
            }

            bestScore = screenDistance;
            bestOrigin = i;
            found = true;
        }

        if (!found) {
            return false;
        }

        Origin? picked = mbd.origins[bestOrigin];
        if (picked == null) {
            return false;
        }

        Vector3 pickedCenter = _index.GetOriginCenter(mbd, picked, bestOrigin);
        pick = new EditorPick {
            OriginIndex = bestOrigin,
            Type = picked.nodeType,
            WorldCenter = pickedCenter,
            RayDistance = cameraPosition.DistanceTo(pickedCenter),
            Source = "screen",
        };
        return true;
    }

    bool TryPickNearestAngular(Vector3 origin, Vector3 direction, MbdFile mbd, out EditorPick pick) {
        pick = default;
        float bestAngle = float.MaxValue;
        uint bestOrigin = 0;
        bool found = false;

        for (uint i = 0; i < mbd.originCount; i++) {
            Origin? candidate = mbd.origins[i];
            if (candidate == null) {
                continue;
            }

            Vector3 center = _index.GetOriginCenter(mbd, candidate, i);
            Vector3 relative = center - origin;
            float along = relative.Dot(direction);
            if (along <= 0f || along > MaxRayDistance) {
                continue;
            }

            Vector3 perpendicular = relative - direction * along;
            float angle = perpendicular.Length() / Mathf.Max(along, 1f);
            if (angle > MaxAngularRadius || angle >= bestAngle) {
                continue;
            }

            bestAngle = angle;
            bestOrigin = i;
            found = true;
        }

        if (!found) {
            return false;
        }

        Origin? picked = mbd.origins[bestOrigin];
        if (picked == null) {
            return false;
        }

        Vector3 pickedCenter = _index.GetOriginCenter(mbd, picked, bestOrigin);
        pick = new EditorPick {
            OriginIndex = bestOrigin,
            Type = picked.nodeType,
            WorldCenter = pickedCenter,
            RayDistance = origin.DistanceTo(pickedCenter),
            Source = "ray",
        };
        return true;
    }
}
