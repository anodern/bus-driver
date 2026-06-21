using System;
using System.IO;
using System.Text;
using BusDriver.Core;

namespace BusDriver.Core.fs;

public class TobjFile {
    public string tobjPath;
    public uint commonHead;
    public byte bias;
    public byte type;
    public byte filterMag;
    public byte filterMin;
    public byte filterMip;
    public byte addrU;
    public byte addrV;
    public byte addrW;
    public uint length;
    public string path = "";
    public DdsImageData? ImageData { get; private set; }

    public TobjFile(string path) {
        tobjPath = GamePaths.NormalizeRelativePath(path);
        try {
            using var br = new BinaryReader(new FileStream(GamePaths.CombineBase(tobjPath), FileMode.Open));
            Read(br);
        } catch (FileNotFoundException e) {
            CoreLog.Warn($"[fs] Unable to open file for reading. ({tobjPath}) |{e.Message}");
        } catch (Exception e) {
            CoreLog.Error($"[tobj] Can not open '{tobjPath}' |{e.Message}");
        }
    }

    void Read(BinaryReader br) {
        commonHead = br.ReadUInt32();
        br.BaseStream.Seek(18, SeekOrigin.Current);
        bias = br.ReadByte();
        br.ReadByte();
        type = br.ReadByte();
        br.ReadByte();
        filterMag = br.ReadByte();
        filterMin = br.ReadByte();
        filterMip = br.ReadByte();
        br.ReadByte();
        addrU = br.ReadByte();
        addrV = br.ReadByte();
        addrW = br.ReadByte();
        br.ReadByte();
        br.BaseStream.Seek(4, SeekOrigin.Current);
        br.ReadByte();
        br.ReadByte();
        length = br.ReadUInt32();
        br.ReadUInt32();
        path = Encoding.ASCII.GetString(br.ReadBytes((int)length)).Replace("\0", "");
        ImageData = LoadImageData();
    }

    DdsImageData? LoadImageData() {
        if (string.IsNullOrEmpty(path)) {
            CoreLog.Warn($"空纹理路径:tobj({tobjPath})");
            return null;
        }

        string texPath = GamePaths.NormalizeRelativePath(path);
        if (texPath.IndexOf('/') < 0) {
            string tobjDir = tobjPath.Contains('/')
                ? tobjPath[..(tobjPath.LastIndexOf('/') + 1)]
                : "";
            texPath = GamePaths.NormalizeRelativePath(tobjDir + path);
        }

        try {
            return new DdsFile(texPath).Image;
        } catch (Exception e) {
            CoreLog.Error($"DDS({texPath})读取错误:{e}");
            return null;
        }
    }
}
