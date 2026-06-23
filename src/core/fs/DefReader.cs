using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BusDriver.Core.fs {
    public class DefReader {
        public string extdefs;
        public Dictionary<string, string> keys;

        public DefReader(string path) {
            LoadFile(path);
        }

        void LoadFile(string path) {
            var normalized = GamePaths.NormalizeRelativePath(path);
            using var stream = FsIO.OpenRead(normalized);
            var encoding = DetectEncoding(stream);
            stream.Position = 0;
            using var sr = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false, leaveOpen: false);
            System.Diagnostics.Debug.WriteLine(normalized + "|" + encoding);
            keys = new Dictionary<string, string>();
            while (!sr.EndOfStream) {
                var temp = sr.ReadLine();
                if (temp == null) {
                    break;
                }

                temp = temp.Trim();
                if (temp.Contains('#')) {
                    int index = temp.IndexOf('#');
                    if (index == 0) continue;
                    temp = temp.Substring(0, index);
                    if (temp.Length < 1) continue;
                }
                if (temp.Contains("extdefs")) {
                    int index = temp.IndexOf('"');
                    int index2 = temp.LastIndexOf('"');
                    if (index < 0 || index == index2) {
                        continue;
                    }
                    extdefs = temp.Substring(index + 1, index2 - index - 1);
                }

                if (temp.Contains(":")) {
                    int index = temp.IndexOf(':');
                    string keyName = temp.Substring(0, index).Trim().ToLower();
                    string value = temp.Substring(index + 1, temp.Length - index - 1).Trim();
                    keys.Add(keyName, value);
                }
            }
        }

        static Encoding DetectEncoding(Stream stream) {
            try {
                if (stream.Length < 3) {
                    return Encoding.UTF8;
                }
                var position = stream.Position;
                Span<byte> header = stackalloc byte[3];
                stream.ReadExactly(header);
                stream.Position = position;
                return GetTypeFromHeader(header, stream);
            } catch (Exception e) {
                System.Diagnostics.Debug.WriteLine(e);
                return Encoding.UTF8;
            }
        }

        static Encoding GetTypeFromHeader(ReadOnlySpan<byte> header, Stream stream) {
            if (header.Length >= 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF) {
                return Encoding.UTF8;
            }
            if (header.Length >= 3 && header[0] == 0xFE && header[1] == 0xFF && header[2] == 0x00) {
                return Encoding.BigEndianUnicode;
            }
            if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xFE && header[2] == 0x41) {
                return Encoding.Unicode;
            }

            var position = stream.Position;
            stream.Position = 0;
            using var reader = new BinaryReader(stream, Encoding.Default, leaveOpen: true);
            var bytes = reader.ReadBytes((int)Math.Min(stream.Length, 4096));
            stream.Position = position;
            return IsUtf8Bytes(bytes) ? Encoding.UTF8 : Encoding.UTF8;
        }

        static bool IsUtf8Bytes(IReadOnlyList<byte> data) {
            int charByteCounter = 1;
            for (int i = 0; i < data.Count; i++) {
                byte curByte = data[i];
                if (charByteCounter == 1) {
                    if (curByte >= 0x80) {
                        while (((curByte <<= 1) & 0x80) != 0) {
                            charByteCounter++;
                        }
                        if (charByteCounter is 1 or > 6) {
                            return false;
                        }
                    }
                } else {
                    if ((curByte & 0xC0) != 0x80) {
                        return false;
                    }
                    charByteCounter--;
                }
            }
            if (charByteCounter > 1) {
                throw new Exception("非预期的byte格式");
            }
            return true;
        }
    }
}
