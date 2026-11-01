using BusDriver.Core;
using BusDriver.Core.fs;
using Godot;

namespace BusDriver.Editor;

/// <summary>
/// Selection visuals for the map editor (E3, no original editor skin yet): a bright wireframe AABB
/// around the picked origin (the official <c>ico_node_sel</c> pin already marks the point itself, so
/// no extra centre marker is drawn). The wireframe uses
/// <see cref="Mesh.PrimitiveType.Lines"/> with <c>NoDepthTest</c>, so the selection stays visible even
/// when the object is large enough to put the camera inside its bounds (test-default's plaza piece is
/// ~80 m wide) and when geometry occludes it.
///
/// <para>Purely an overlay — it never touches world handlers, so it works for every origin type
/// (including data-only ones such as City/QuestPoint that spawn no geometry).</para>
/// </summary>
public partial class SelectionOverlay : Node3D {
    const float MinBoxSize = 1.5f;
    const int EdgeCount = 12;

    ImmediateMesh? _wireMesh;
    MeshInstance3D? _wire;
    static readonly (int A, int B)[] BoxEdges = [
        (0, 1), (1, 3), (3, 2), (2, 0),
        (4, 5), (5, 7), (7, 6), (6, 4),
        (0, 4), (1, 5), (2, 6), (3, 7),
    ];

    public override void _Ready() {
        _wireMesh = new ImmediateMesh();
        _wire = new MeshInstance3D {
            Name = "selection_wire",
            Mesh = _wireMesh,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = new StandardMaterial3D {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                AlbedoColor = new Color(0.25f, 1f, 0.45f),
                NoDepthTest = true,
                CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            },
        };
        AddChild(_wire);

        Visible = false;
    }

    /// <summary>Shows the wireframe box around the origin's authored bounds (min size at its center).</summary>
    public void Show(uint originIndex, Origin origin, Vec3 center, bool hasBounds, Vec3 boundsMin, Vec3 boundsMax) {
        if (_wire == null || _wireMesh == null) {
            return;
        }

        Visible = true;

        Vector3 centerGodot = FsVec.ToGodot(center);
        Vector3 size = new(MinBoxSize, MinBoxSize, MinBoxSize);
        if (hasBounds) {
            Vector3 min = FsVec.ToGodot(boundsMin);
            Vector3 max = FsVec.ToGodot(boundsMax);
            size = (max - min).Abs();
            size = new Vector3(
                Mathf.Max(size.X, MinBoxSize),
                Mathf.Max(size.Y, MinBoxSize),
                Mathf.Max(size.Z, MinBoxSize));
            centerGodot = (min + max) * 0.5f;
        }

        GlobalPosition = centerGodot;
        BuildWireBox(size * 0.5f);

        bool isRoad = origin is MbdFile.Road;
        if (_wire.MaterialOverride is StandardMaterial3D material) {
            material.AlbedoColor = isRoad ? new Color(0.2f, 0.7f, 1f) : new Color(0.25f, 1f, 0.45f);
        }
    }

    void BuildWireBox(Vector3 half) {
        var corners = new Vector3[8];
        int index = 0;
        foreach (float x in new[] { -half.X, half.X }) {
            foreach (float y in new[] { -half.Y, half.Y }) {
                foreach (float z in new[] { -half.Z, half.Z }) {
                    corners[index++] = new Vector3(x, y, z);
                }
            }
        }

        _wireMesh!.ClearSurfaces();
        _wireMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
        for (int i = 0; i < EdgeCount && i < BoxEdges.Length; i++) {
            _wireMesh.SurfaceAddVertex(corners[BoxEdges[i].A]);
            _wireMesh.SurfaceAddVertex(corners[BoxEdges[i].B]);
        }

        _wireMesh.SurfaceEnd();
    }

    /// <summary>Hides the selection overlay.</summary>
    public void Clear() {
        Visible = false;
    }
}
