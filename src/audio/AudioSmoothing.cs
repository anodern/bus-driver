using System;

namespace BusDriver.Audio;

/// <summary>
/// 播放层的无分配一阶平滑/数值保护工具。纯数值，不引用任何 Godot 类型；采样域公式与
/// <c>EngineAudioModel</c> 相同，但这里用于“播放器音量/音高/包络”，可独立于核心模型工作。
/// </summary>
internal static class AudioSmoothing {
    /// <summary>线性幅度趋近目标值；<paramref name="timeConstantSeconds"/> ≤ 0 时立即到位。</summary>
    public static float Toward(float current, float target, float dt, float timeConstantSeconds) {
        if (!float.IsFinite(target)) {
            target = 0f;
        }
        if (!float.IsFinite(current) || timeConstantSeconds <= 1e-4f || dt <= 0f) {
            return target;
        }
        float alpha = 1f - MathF.Exp(-dt / timeConstantSeconds);
        if (alpha < 0f) {
            alpha = 0f;
        } else if (alpha > 1f) {
            alpha = 1f;
        }
        return current + (target - current) * alpha;
    }

    /// <summary>有限值保护（NaN/Inf → fallback）。</summary>
    public static float Finite(float value, float fallback = 0f) =>
        float.IsFinite(value) ? value : fallback;

    /// <summary>把音高倍率限制在可听/可解释范围，避免坏配置把采样拉成噪声。</summary>
    public static float ClampPitch(float pitch) {
        if (!float.IsFinite(pitch)) {
            return 1f;
        }
        return pitch < 0.1f ? 0.1f : pitch > 8f ? 8f : pitch;
    }

    /// <summary>把线性增益映射为 dB 并夹在 [floorDb, maxDb]；静音返回 floorDb 而不是 -inf。</summary>
    public static float LinearToDbClamped(float gain, float floorDb = -80f, float maxDb = 6f) {
        if (!float.IsFinite(gain) || gain <= 1e-4f) {
            return floorDb;
        }
        float db = 20f * MathF.Log10(gain);
        if (!float.IsFinite(db)) {
            return floorDb;
        }
        return db < floorDb ? floorDb : db > maxDb ? maxDb : db;
    }
}
