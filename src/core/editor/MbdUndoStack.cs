using System;
using System.Collections.Generic;

namespace BusDriver.Core.Editor;

/// <summary>
/// 二进制快照撤销环（默认 32 步）。快照只保存序列化字节 + 句柄表元数据，不深拷贝 MBD 对象图；
/// Undo/Redo = 反序列化恢复文档，天然覆盖结构编辑。环满时丢弃最老的撤销步。
/// </summary>
public sealed class MbdUndoStack {
    public const int DefaultCapacity = 32;

    /// <summary>
    /// 一步快照：MBD 字节（含 40 B 尾块）+ 当时的句柄表快照，用于恢复后保持句柄稳定（选择集不失效）。
    /// 句柄数组为空时由 <see cref="MbdDocument"/> 退化为按 index 顺序重建。
    /// </summary>
    public sealed class Snapshot {
        public byte[] Bytes { get; }
        public uint[] OriginHandles { get; }
        public uint[] NodeHandles { get; }
        public uint NextOriginHandle { get; }
        public uint NextNodeHandle { get; }

        public Snapshot(byte[] bytes) : this(bytes, [], [], 0, 0) { }

        public Snapshot(byte[] bytes, uint[] originHandles, uint[] nodeHandles,
            uint nextOriginHandle, uint nextNodeHandle) {
            Bytes = bytes ?? throw new ArgumentNullException(nameof(bytes));
            OriginHandles = originHandles ?? [];
            NodeHandles = nodeHandles ?? [];
            NextOriginHandle = nextOriginHandle;
            NextNodeHandle = nextNodeHandle;
        }
    }

    readonly List<Snapshot> _undo = [];
    readonly List<Snapshot> _redo = [];

    public MbdUndoStack(int capacity = DefaultCapacity) {
        if (capacity < 1) {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "撤销深度必须 ≥ 1");
        }
        Capacity = capacity;
    }

    public int Capacity { get; }
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public void Clear() {
        _undo.Clear();
        _redo.Clear();
    }

    /// <summary>压入"编辑前状态"；任何新编辑都会清空 redo 分支。</summary>
    public void Push(Snapshot snapshot) {
        ArgumentNullException.ThrowIfNull(snapshot);
        _undo.Add(snapshot);
        while (_undo.Count > Capacity) {
            _undo.RemoveAt(0);
        }
        _redo.Clear();
    }

    /// <summary>压入"编辑前状态"（无句柄元数据的便捷重载）。</summary>
    public void Push(byte[] bytes) => Push(new Snapshot(bytes));

    /// <summary>
    /// 撤销：取最近一步"编辑前状态"，并把 <paramref name="currentState"/> 压入 redo。
    /// 返回 false 表示没有可撤销的步骤。
    /// </summary>
    public bool TryUndo(Snapshot currentState, out Snapshot? previousState) {
        ArgumentNullException.ThrowIfNull(currentState);
        if (_undo.Count == 0) {
            previousState = null;
            return false;
        }
        previousState = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        PushRedo(currentState);
        return true;
    }

    /// <summary>重做：取最近一步被撤销的状态，并把 <paramref name="currentState"/> 压回 undo。</summary>
    public bool TryRedo(Snapshot currentState, out Snapshot? nextState) {
        ArgumentNullException.ThrowIfNull(currentState);
        if (_redo.Count == 0) {
            nextState = null;
            return false;
        }
        nextState = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _undo.Add(currentState);
        while (_undo.Count > Capacity) {
            _undo.RemoveAt(0);
        }
        return true;
    }

    void PushRedo(Snapshot snapshot) {
        _redo.Add(snapshot);
        while (_redo.Count > Capacity) {
            _redo.RemoveAt(0);
        }
    }
}
