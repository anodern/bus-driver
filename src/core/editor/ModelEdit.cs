using BusDriver.Core;

namespace BusDriver.Core.Editor;

/// <summary>
/// 一个 Model origin 的可编辑字段快照（属性窗口读取用）。
/// Position 来自 <see cref="MbdFile.Model.nodeIndex"/> 指向的节点；Rotation 单位为**度**
/// （<c>MbdModelSpawner</c> 直接把它当 RotationDegrees）；Scale 为模型缩放。
/// </summary>
public readonly struct ModelSnapshot {
    public uint OriginIndex { get; init; }
    public uint NodeIndex { get; init; }
    public Vec3 Position { get; init; }
    public Vec3 RotationDegrees { get; init; }
    public Vec3 Scale { get; init; }
    public uint ModelNum { get; init; }
    public uint MatNum { get; init; }
    public byte Distance { get; init; }
}

/// <summary>
/// Model 属性窗口的一次应用请求（字段语义见 <see cref="ModelSnapshot"/>）。
/// 位置写回节点；其余写回 Model 记录；<see cref="Distance"/> 是 Origin.distance（0..3）。
/// </summary>
public sealed class ModelEdit {
    public Vec3 Position { get; init; }
    public Vec3 RotationDegrees { get; init; }
    public Vec3 Scale { get; init; }
    public uint ModelNum { get; init; }
    public uint MatNum { get; init; }
    public byte Distance { get; init; }

    public static ModelEdit FromSnapshot(ModelSnapshot snapshot) => new() {
        Position = snapshot.Position,
        RotationDegrees = snapshot.RotationDegrees,
        Scale = snapshot.Scale,
        ModelNum = snapshot.ModelNum,
        MatNum = snapshot.MatNum,
        Distance = snapshot.Distance,
    };
}
