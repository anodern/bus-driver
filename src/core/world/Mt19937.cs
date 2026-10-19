namespace BusDriver.Core.world;

/// <summary>
/// Bit-exact standard MT19937 (Mersenne Twister), matching the original engine's RNG
/// (init_genrand / genrand_uint32 semantics).
/// The vegetation generator seeds a fresh instance per road origin with 221778 and consumes one
/// draw per accepted instance (high 32 bits of <c>next * range</c>).
/// </summary>
public sealed class Mt19937 {
    const int StateSize = 624;
    const int Period = 397;
    const uint MatrixA = 0x9908B0DFu;
    const uint UpperMask = 0x80000000u;
    const uint LowerMask = 0x7FFFFFFFu;

    readonly uint[] _state = new uint[StateSize];
    int _index = StateSize;

    public Mt19937(uint seed) {
        _state[0] = seed;
        for (uint i = 1; i < StateSize; i++) {
            uint prev = _state[i - 1];
            _state[i] = 1812433253u * (prev ^ (prev >> 30)) + i;
        }
    }

    /// <summary>Next raw 32-bit output (standard tempering applied).</summary>
    public uint NextUInt() {
        if (_index >= StateSize) {
            Twist();
        }

        uint y = _state[_index++];
        y ^= y >> 11;
        y ^= (y << 7) & 0x9D2C5680u;
        y ^= (y << 15) & 0xEFC60000u;
        y ^= y >> 18;
        return y;
    }

    /// <summary>
    /// Uniform integer in [0, range) using the original's high-32 multiply
    /// (<c>high32(next_uint32 * range)</c>). Returns 0 for range 0.
    /// </summary>
    public uint NextBelow(uint range) {
        return (uint)(((ulong)NextUInt() * range) >> 32);
    }

    void Twist() {
        // Standard in-place twist (mt19937ar.c). Note that for i = 623 the (i + 1) % 624 term
        // reads the already-twisted _state[0], exactly as the reference implementation does.
        int i = 0;
        for (; i < StateSize - Period; i++) {
            uint y = (_state[i] & UpperMask) | (_state[i + 1] & LowerMask);
            _state[i] = _state[i + Period] ^ (y >> 1) ^ ((y & 1u) != 0 ? MatrixA : 0u);
        }

        for (; i < StateSize - 1; i++) {
            uint y = (_state[i] & UpperMask) | (_state[i + 1] & LowerMask);
            _state[i] = _state[i + Period - StateSize] ^ (y >> 1) ^ ((y & 1u) != 0 ? MatrixA : 0u);
        }

        uint last = (_state[StateSize - 1] & UpperMask) | (_state[0] & LowerMask);
        _state[StateSize - 1] = _state[Period - 1] ^ (last >> 1) ^ ((last & 1u) != 0 ? MatrixA : 0u);

        _index = 0;
    }
}
