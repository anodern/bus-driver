using System;
using BusDriver.Core.Vehicle.Powertrain;

namespace BusDriver.Core.Audio;

/// <summary>
/// 一帧电机声学控制量：由步末 <see cref="ElectricMotorAudioFrame"/> 映射而来，传递到具体合成后端。
/// 这是纯控制数据，不允许反向写物理量。转速带符号（倒车为负），基频/载波用幅值。
/// </summary>
public struct MotorSynthControl {
    /// <summary>电机轴转速 rpm，带符号（负 = 倒车）。</summary>
    public float Rpm;
    /// <summary>负载 0..1。</summary>
    public float Load01;
    /// <summary>定子电气频率 Hz（≥0，含转差；不可用时为 0）。</summary>
    public float ElectricalFrequencyHz;
    /// <summary>转差标幺（正=驱动，负=回收）。</summary>
    public float Slip;
    /// <summary>定子电压 V RMS。</summary>
    public float StatorVoltageV;
    /// <summary>磁通标幺。</summary>
    public float FluxPerUnit;
    /// <summary>载波/开关频率 Hz（0 = 无调制模型）。</summary>
    public float CarrierFrequencyHz;
    /// <summary>调制方式。</summary>
    public MotorModulationMode Modulation;
    /// <summary>逆变器使能（HV 闭合且无故障）。</summary>
    public bool Enabled;
    /// <summary>励磁状态（零速时可产生低电平磁化音）。</summary>
    public bool ExcitationEnabled;
    /// <summary>当前驱动。</summary>
    public bool Driving;
    /// <summary>当前回收。</summary>
    public bool Regenerating;
    /// <summary>当前滑行（无驱动/无回收，但有转速）。</summary>
    public bool Coasting;
    /// <summary>极对数（0 = 未知）。</summary>
    public int PolePairs;
    /// <summary>电流来源。</summary>
    public MotorCurrentProvenance CurrentProvenance;
    /// <summary>定子电流估计 A RMS（仅 CurrentProvenance != Unavailable 时使用）。</summary>
    public float StatorCurrentArms;
}

/// <summary>
/// 电机声合成后端的统一接口。实现必须是确定性的、无分配（Render 内）、可 Reset 相位/滤波状态；
/// 控制值可在任意 block 边界更新，跨 block 相位连续。
/// </summary>
public interface IMotorSynth {
    /// <summary>写入本 block 的控制量（采样域内部自行平滑，避免阶跃）。</summary>
    void SetControl(in MotorSynthControl control);

    /// <summary>渲染 2 声道交错样本（长度必须为偶数）。不得分配托管内存。</summary>
    void Render(Span<float> interleavedStereo);

    /// <summary>清空相位/滤波器/噪声状态（重生、传送、恢复播放时用）。</summary>
    void Reset();
}
