using System;
using System.IO;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public static class Util {
    public static Vec2 ReadVector2(BinaryReader br) => new(br.ReadSingle(), br.ReadSingle());

    public static Vec3 ReadVector3(BinaryReader br) => new(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

    public static Vec4 ReadVector4(BinaryReader br) => new(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

    public static void WriteVector2(BinaryWriter bw, Vec2 vector) {
        bw.Write(vector.x);
        bw.Write(vector.y);
    }

    public static void WriteVector3(BinaryWriter bw, Vec3 vector) {
        bw.Write(vector.x);
        bw.Write(vector.y);
        bw.Write(vector.z);
    }

    public static void WriteVector4(BinaryWriter bw, Vec4 vector) {
        bw.Write(vector.x);
        bw.Write(vector.y);
        bw.Write(vector.z);
        bw.Write(vector.w);
    }

    public static float HexToFloat(string temp) {
        if (temp.StartsWith("&") && float.TryParse(temp.TrimStart('&'), System.Globalization.NumberStyles.HexNumber, null, out float value)) {
            return value;
        }
        CoreLog.Error("Invalid input format.");
        return float.Parse(temp);
    }

    public static int HexToInt(string temp) {
        if (temp.StartsWith("&") && int.TryParse(temp.TrimStart('&'), System.Globalization.NumberStyles.HexNumber, null, out var value)) {
            return value;
        }
        CoreLog.Error("Invalid input format.");
        return int.Parse(temp);
    }

    public static int HexToFloat2(string temp) {
        if (temp.IndexOf('&') < 0) {
            return int.Parse(temp);
        }
        temp = temp.Replace("&", "");
        byte[] bytes = {
            Convert.ToByte(temp.Substring(0, 2), 16),
            Convert.ToByte(temp.Substring(2, 2), 16),
            Convert.ToByte(temp.Substring(4, 2), 16),
            Convert.ToByte(temp.Substring(6, 2), 16),
        };
        return (int)BitConverter.ToSingle(bytes, 0);
    }
}
