using Godot;

namespace BusDriver.Traffic.Dev.P0;

/// <summary>单 lane 直线参数（P0 不依赖车道图模块）：原点 + 前方向 + 目标速度。</summary>
public readonly struct StraightLane
{
    public readonly Vector3 Origin;
    public readonly Vector3 Forward;
    public readonly float Speed;

    public StraightLane(Vector3 origin, Vector3 forward, float speed)
    {
        Origin = origin;
        Forward = forward.Normalized();
        Speed = speed;
    }

    /// <summary>车道目标线速度（+Z 前）。</summary>
    public Vector3 LinearVelocity => Forward * Speed;

    /// <summary>t 秒后应处的车道位置（无碰撞、无起步延迟时）。</summary>
    public Vector3 PositionAfter(float seconds) => Origin + Forward * (Speed * seconds);

    public static StraightLane AlongPositiveZ(Vector3 origin, float speed) =>
        new(origin, new Vector3(0f, 0f, 1f), speed);
}
