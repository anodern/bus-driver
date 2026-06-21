using System;
using System.Globalization;
using Godot;

namespace BusDriver.Core.fs;

/// <summary>Parsed SCS placement: local position and optional orientation.</summary>
public readonly struct SiiPlacement {
    public Vector3 Position { get; init; }
    public Quaternion Rotation { get; init; }
    public bool HasRotation { get; init; }
}

/// <summary>Parses SCS SII placement strings such as <c>"(x, y, z)"</c> or <c>"(x, y, z) ( qw; qx, qy, qz)"</c>.</summary>
public static class SiiPlacementParser {
    public static bool TryParse(string? value, out SiiPlacement placement) {
        placement = default;
        if (string.IsNullOrWhiteSpace(value)) {
            return false;
        }

        value = value.Trim().Trim('"');
        if (!TryExtractParenthesized(value, 0, out int posStart, out int posEnd)) {
            return false;
        }

        if (!TryParseVector3(value.Substring(posStart + 1, posEnd - posStart - 1), out Vector3 position)) {
            return false;
        }

        placement = new SiiPlacement {
            Position = position,
            Rotation = Quaternion.Identity,
            HasRotation = false,
        };

        if (TryExtractParenthesized(value, posEnd + 1, out int rotStart, out int rotEnd)
            && TryParseQuaternion(value.Substring(rotStart + 1, rotEnd - rotStart - 1), out Quaternion rotation)) {
            placement = new SiiPlacement {
                Position = position,
                Rotation = rotation,
                HasRotation = true,
            };
        }

        return true;
    }

    public static bool TryParseDirection(string? value, out Vector3 direction) {
        direction = Vector3.Forward;
        if (!TryParse(value, out SiiPlacement placement)) {
            return false;
        }

        direction = placement.Position;
        if (direction.LengthSquared() < 1e-8f) {
            return false;
        }

        direction = direction.Normalized();
        return true;
    }

    static bool TryExtractParenthesized(string text, int searchFrom, out int start, out int end) {
        start = text.IndexOf('(', searchFrom);
        if (start < 0) {
            end = -1;
            return false;
        }

        end = text.IndexOf(')', start + 1);
        return end > start;
    }

    static bool TryParseVector3(string text, out Vector3 vector) {
        vector = Vector3.Zero;
        string[] parts = text.Split(',');
        if (parts.Length < 3) {
            return false;
        }

        if (!TryParseFloat(parts[0], out float x)
            || !TryParseFloat(parts[1], out float y)
            || !TryParseFloat(parts[2], out float z)) {
            return false;
        }

        vector = new Vector3(x, y, z);
        return true;
    }

    static bool TryParseQuaternion(string text, out Quaternion rotation) {
        rotation = Quaternion.Identity;
        string[] parts = text.Split(';', ',');
        if (parts.Length < 4) {
            return false;
        }

        if (!TryParseFloat(parts[0], out float w)
            || !TryParseFloat(parts[1], out float x)
            || !TryParseFloat(parts[2], out float y)
            || !TryParseFloat(parts[3], out float z)) {
            return false;
        }

        rotation = new Quaternion(x, y, z, w);
        return true;
    }

    static bool TryParseFloat(string text, out float value) =>
        float.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
