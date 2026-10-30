using System;
using BusDriver.Core;

namespace BusDriver.Core.Editor;

/// <summary>
/// 命令式编辑封装：把 <see cref="MbdDocument"/> 的原始操作包装成"一步一条 Undo"，
/// 并提供 <see cref="BeginTransient"/>/<see cref="CommitTransient"/> 把连续拖动合并成一步撤销。
/// 支持嵌套事务：只有最外层 Commit 才真正入栈；任一层 Cancel 回滚整个事务。
/// </summary>
public sealed class MbdEditCommands {
    int _depth;

    public MbdEditCommands(MbdDocument document) {
        Document = document ?? throw new ArgumentNullException(nameof(document));
    }

    public MbdDocument Document { get; }
    public bool IsTransient => _depth > 0;
    public bool CanUndo => Document.CanUndo;
    public bool CanRedo => Document.CanRedo;

    /// <summary>开始事务（首个 Begin 时抓一份"编辑前"快照）。可嵌套。</summary>
    public void BeginTransient() {
        if (_depth == 0) {
            Document.BeginTransient();
        }
        _depth++;
    }

    /// <summary>提交事务；最外层提交时若内容有变化，合并为一条撤销步。</summary>
    public void CommitTransient() {
        if (_depth == 0) {
            throw new InvalidOperationException("没有进行中的编辑事务");
        }
        _depth--;
        if (_depth == 0) {
            Document.CommitTransient();
        }
    }

    /// <summary>取消事务并回滚到 Begin 前状态（不产生撤销步）。</summary>
    public void CancelTransient() {
        if (_depth == 0) {
            return;
        }
        _depth = 0;
        Document.CancelTransient();
    }

    /// <summary>在事务里执行一段操作；异常时自动回滚。</summary>
    public void RunTransient(Action action) {
        ArgumentNullException.ThrowIfNull(action);
        BeginTransient();
        try {
            action();
            CommitTransient();
        } catch {
            CancelTransient();
            throw;
        }
    }

    /// <summary>一条撤销边界内执行批量编辑（等价 Begin/Commit）。</summary>
    public void RunAsOneUndoStep(Action action) => RunTransient(action);

    public bool MoveNode(NodeHandle handle, Vec3 delta) => Document.MoveNode(handle, delta);
    public bool MoveNode(uint nodeIndex, Vec3 delta) => Document.MoveNode(nodeIndex, delta);
    public bool TranslateOrigin(OriginHandle handle, Vec3 delta) => Document.TranslateOrigin(handle, delta);
    public bool TranslateOrigin(uint originIndex, Vec3 delta) => Document.TranslateOrigin(originIndex, delta);
    public bool SetStartPosition(Vec3 position) => Document.SetStartPosition(position);
    public bool SetEditorCamera(Vec3 position) => Document.SetEditorCamera(position);
    public int DeleteOrigin(OriginHandle handle) => Document.DeleteOrigin(handle);
    public int DeleteOrigin(uint originIndex) => Document.DeleteOrigin(originIndex);

    public bool Undo() => Document.Undo();
    public bool Redo() => Document.Redo();
}
