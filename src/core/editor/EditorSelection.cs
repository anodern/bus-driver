using System;
using System.Collections.Generic;
using System.Linq;

namespace BusDriver.Core.Editor;

/// <summary>
/// origin 的稳定会话句柄（单调递增、不复用；<see cref="InvalidValue"/> = 无效）。
/// 句柄与 origin 对象身份绑定，索引重排/删除后不变；保存格式里没有句柄，句柄只在会话内有效。
/// </summary>
public readonly struct OriginHandle : IEquatable<OriginHandle> {
    public const uint InvalidValue = 0;
    public static OriginHandle None => default;

    public OriginHandle(uint value) => Value = value;

    public uint Value { get; }
    public bool IsValid => Value != InvalidValue;

    public bool Equals(OriginHandle other) => Value == other.Value;
    public override bool Equals(object? obj) => obj is OriginHandle other && Equals(other);
    public override int GetHashCode() => Value.GetHashCode();
    public static bool operator ==(OriginHandle left, OriginHandle right) => left.Equals(right);
    public static bool operator !=(OriginHandle left, OriginHandle right) => !left.Equals(right);
    public override string ToString() => IsValid ? $"Origin#{Value}" : "Origin#none";
}

/// <summary>节点的稳定会话句柄（语义同 <see cref="OriginHandle"/>，与 origin 句柄是两套独立命名空间）。</summary>
public readonly struct NodeHandle : IEquatable<NodeHandle> {
    public const uint InvalidValue = 0;
    public static NodeHandle None => default;

    public NodeHandle(uint value) => Value = value;

    public uint Value { get; }
    public bool IsValid => Value != InvalidValue;

    public bool Equals(NodeHandle other) => Value == other.Value;
    public override bool Equals(object? obj) => obj is NodeHandle other && Equals(other);
    public override int GetHashCode() => Value.GetHashCode();
    public static bool operator ==(NodeHandle left, NodeHandle right) => left.Equals(right);
    public static bool operator !=(NodeHandle left, NodeHandle right) => !left.Equals(right);
    public override string ToString() => IsValid ? $"Node#{Value}" : "Node#none";
}

/// <summary>
/// 纯数据选择集：只存稳定句柄，不持有 MBD 对象/Godot 对象，也不关心视图。
/// 结构编辑后调用 <see cref="MbdDocument.PruneSelection"/> 清掉已失效句柄。
/// </summary>
public sealed class EditorSelection {
    readonly HashSet<OriginHandle> _origins = [];
    readonly HashSet<NodeHandle> _nodes = [];

    public int OriginCount => _origins.Count;
    public int NodeCount => _nodes.Count;
    public int Count => _origins.Count + _nodes.Count;
    public bool IsEmpty => Count == 0;

    public IReadOnlyCollection<OriginHandle> Origins => _origins;
    public IReadOnlyCollection<NodeHandle> Nodes => _nodes;

    /// <summary>最近一次加入的 origin（属性面板/主要选择用）。</summary>
    public OriginHandle? PrimaryOrigin { get; private set; }
    /// <summary>最近一次加入的节点。</summary>
    public NodeHandle? PrimaryNode { get; private set; }

    public bool Contains(OriginHandle handle) => _origins.Contains(handle);
    public bool Contains(NodeHandle handle) => _nodes.Contains(handle);

    /// <summary>加入 origin；返回是否是新加入（重复加入只更新 PrimaryOrigin）。</summary>
    public bool Add(OriginHandle handle) {
        if (!handle.IsValid) {
            return false;
        }
        PrimaryOrigin = handle;
        return _origins.Add(handle);
    }

    public bool Add(NodeHandle handle) {
        if (!handle.IsValid) {
            return false;
        }
        PrimaryNode = handle;
        return _nodes.Add(handle);
    }

    public bool Remove(OriginHandle handle) {
        bool removed = _origins.Remove(handle);
        if (PrimaryOrigin == handle) {
            PrimaryOrigin = _origins.Count > 0 ? _origins.Last() : null;
        }
        return removed;
    }

    public bool Remove(NodeHandle handle) {
        bool removed = _nodes.Remove(handle);
        if (PrimaryNode == handle) {
            PrimaryNode = _nodes.Count > 0 ? _nodes.Last() : null;
        }
        return removed;
    }

    /// <summary>切换选中状态，返回切换后是否存在。</summary>
    public bool Toggle(OriginHandle handle) {
        if (_origins.Contains(handle)) {
            Remove(handle);
            return false;
        }
        return Add(handle);
    }

    public bool Toggle(NodeHandle handle) {
        if (_nodes.Contains(handle)) {
            Remove(handle);
            return false;
        }
        return Add(handle);
    }

    /// <summary>只保留满足条件的 origin 句柄（例如句柄仍能解析到索引）。</summary>
    public void RetainOrigins(Func<OriginHandle, bool> predicate) {
        ArgumentNullException.ThrowIfNull(predicate);
        _origins.RemoveWhere(handle => !predicate(handle));
        if (PrimaryOrigin is OriginHandle primary && !_origins.Contains(primary)) {
            PrimaryOrigin = _origins.Count > 0 ? _origins.Last() : null;
        }
    }

    public void RetainNodes(Func<NodeHandle, bool> predicate) {
        ArgumentNullException.ThrowIfNull(predicate);
        _nodes.RemoveWhere(handle => !predicate(handle));
        if (PrimaryNode is NodeHandle primary && !_nodes.Contains(primary)) {
            PrimaryNode = _nodes.Count > 0 ? _nodes.Last() : null;
        }
    }

    public void Clear() {
        _origins.Clear();
        _nodes.Clear();
        PrimaryOrigin = null;
        PrimaryNode = null;
    }

    public EditorSelection Clone() {
        var clone = new EditorSelection();
        foreach (OriginHandle handle in _origins) {
            clone._origins.Add(handle);
        }
        foreach (NodeHandle handle in _nodes) {
            clone._nodes.Add(handle);
        }
        clone.PrimaryOrigin = PrimaryOrigin;
        clone.PrimaryNode = PrimaryNode;
        return clone;
    }

    public override string ToString() =>
        $"Selection(origins={_origins.Count}, nodes={_nodes.Count}, primaryOrigin={PrimaryOrigin}, primaryNode={PrimaryNode})";
}
