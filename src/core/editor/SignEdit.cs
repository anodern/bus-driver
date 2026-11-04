namespace BusDriver.Core.Editor;

/// <summary>sign 的三块牌子数据（对应 <c>SignData.SignSubData</c>；Token 直接以原始 ulong 传递）。</summary>
public readonly struct SignBoardSnapshot {
    public ulong Road { get; init; }
    public ulong Text1 { get; init; }
    public ulong Text2 { get; init; }
}

/// <summary>挂在 Road 上的单个 sign 快照（Signs Properties）。<see cref="Index"/> 为列表内序号。</summary>
public sealed class SignSnapshot {
    public int Index { get; init; }
    public uint SignNum { get; init; }
    public float Offset { get; init; }
    public uint Flag { get; init; }
    public float PosCoef { get; init; }
    public float Height { get; init; }
    public float Rotation { get; init; }
    public SignBoardSnapshot Board1 { get; init; }
    public SignBoardSnapshot Board2 { get; init; }
    public SignBoardSnapshot Board3 { get; init; }
}

/// <summary>sign 编辑输入（整表替换中的一项；无 <see cref="SignSnapshot.Index"/>，序号由列表位置决定）。</summary>
public sealed class SignEdit {
    public uint SignNum { get; init; }
    public float Offset { get; init; }
    public uint Flag { get; init; }
    public float PosCoef { get; init; }
    public float Height { get; init; }
    public float Rotation { get; init; }
    public SignBoardSnapshot Board1 { get; init; }
    public SignBoardSnapshot Board2 { get; init; }
    public SignBoardSnapshot Board3 { get; init; }
}
