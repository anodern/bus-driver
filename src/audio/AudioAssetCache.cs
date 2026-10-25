using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BusDriver.Core;
using BusDriver.Core.Vfs;
using Godot;

namespace BusDriver.Audio;

/// <summary>
/// 共享的 VFS 声音素材缓存：把 <c>GamePaths.Vfs</c> 里的 Ogg/WAV 解码成不可变
/// <see cref="AudioStream"/>，供多辆车共享（每个播放器仍有独立 playback/相位）。
///
/// <para><b>缓存键</b>：规范化后的游戏相对路径 + 是否循环。循环/不循环是不同的共享资源，
/// 因为 Godot 的 <see cref="AudioStreamOggVorbis.Loop"/> / <see cref="AudioStreamWav.LoopMode"/>
/// 是资源级元数据；一次设定后不再改动。</para>
///
/// <para><b>失败语义</b>：任何 VFS/解码失败都返回 <c>null</c> 并给出一次错误文本，同时做负缓存，
/// 不抛异常、不每帧重试；调用方只静音该声部。</para>
///
/// <para><b>已知限制</b>：旧版 SCS Ogg 素材（如 <c>idle_old.ogg</c>）的 comment 头不规范，Godot
/// 解码时会打印一次 “Invalid comment in Ogg Vorbis file …” 警告——素材本身可正常解码，与本缓存
/// 无关。共享的 RefCounted 音频流在进程退出时可能触发一次良性 “ObjectDB instances were leaked”
/// 警告（C# GC 尚未回收 wrapper）；会话内不会持续增长，且关闭音频（<c>BUSDRIVER_AUDIO=0</c>）时不出现。</para>
/// </summary>
public sealed class AudioAssetCache {
    private sealed class CachedStream {
        public AudioStream? Stream;
        public string Error = "";
    }

    private readonly Dictionary<string, CachedStream> _cache = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly List<string> _missing = new();
    private long _bytesRead;
    private int _loadedCount;
    private int _missingCount;
    private int _decodeFailures;

    /// <summary>成功解码并缓存的 (路径, 循环标志) 条目数。</summary>
    public int LoadedCount {
        get {
            lock (_gate) {
                return _loadedCount;
            }
        }
    }

    /// <summary>VFS 中不存在或解码失败、已负缓存的条目数。</summary>
    public int MissingCount {
        get {
            lock (_gate) {
                return _missingCount;
            }
        }
    }

    /// <summary>实际从 VFS 读出的字节总数（诊断用；不包含缓存命中）。</summary>
    public long BytesRead {
        get {
            lock (_gate) {
                return _bytesRead;
            }
        }
    }

    /// <summary>
    /// 取（必要时解码）一个共享素材。失败返回 null，并把可显示的原因写入 <paramref name="error"/>；
    /// 已负缓存的失败会直接返回相同错误且不重复读 VFS。永不抛异常。
    /// </summary>
    public AudioStream? TryGet(string vfsPath, bool looped, out string error) {
        error = "";
        string path = NormalizePath(vfsPath);
        if (path.Length == 0) {
            error = "empty sample path";
            return null;
        }

        string key = (looped ? "loop|" : "once|") + path;
        lock (_gate) {
            if (_cache.TryGetValue(key, out CachedStream? cached)) {
                error = cached.Error;
                return cached.Stream;
            }
        }

        AudioStream? stream;
        string loadError;
        long bytes;
        try {
            stream = Decode(path, looped, out loadError, out bytes);
        } catch (Exception e) {
            stream = null;
            loadError = $"{e.GetType().Name}: {e.Message}";
            bytes = 0;
        }

        var entry = new CachedStream { Stream = stream, Error = stream != null ? "" : loadError };
        lock (_gate) {
            if (stream != null) {
                _loadedCount++;
                _bytesRead += bytes;
            } else {
                _missingCount++;
                if (!loadError.StartsWith("missing in VFS", StringComparison.Ordinal)) {
                    _decodeFailures++;
                }
                _missing.Add(path);
            }
            _cache[key] = entry;
        }

        error = entry.Error;
        if (stream == null) {
            AudioWorld.WarnOnce("asset:" + key, $"sample unavailable ({path}, loop={looped}): {entry.Error}");
        } else if (AudioWorld.LogEnabled) {
            AudioWorld.LogOnce("asset-ok:" + key,
                $"decoded {path} loop={looped} bytes={bytes} " +
                $"rate={(stream is AudioStreamWav wav ? wav.MixRate : 0)}");
        }
        return stream;
    }

    /// <summary>丢弃所有已解码流引用（世界重建/热更后调用）。</summary>
    public void Clear() {
        lock (_gate) {
            _cache.Clear();
            _missing.Clear();
            _loadedCount = 0;
            _missingCount = 0;
            _decodeFailures = 0;
            _bytesRead = 0;
        }
    }

    /// <summary>诊断报告（单行或多行，含缺失清单；不触发新的 VFS 读取）。</summary>
    public string BuildDebugReport() {
        lock (_gate) {
            var sb = new StringBuilder();
            sb.Append("assets: loaded=").Append(_loadedCount)
              .Append(" missing=").Append(_missingCount)
              .Append(" decodeFailures=").Append(_decodeFailures)
              .Append(" bytes=").Append(_bytesRead)
              .Append(" entries=").Append(_cache.Count);
            if (_missing.Count > 0) {
                sb.Append(" missingList=[");
                int count = Math.Min(_missing.Count, 8);
                for (int i = 0; i < count; i++) {
                    if (i > 0) {
                        sb.Append(',');
                    }
                    sb.Append(_missing[i]);
                }
                if (_missing.Count > count) {
                    sb.Append(",+").Append(_missing.Count - count);
                }
                sb.Append(']');
            }
            return sb.ToString();
        }
    }

    private static string NormalizePath(string? vfsPath) {
        try {
            return GamePaths.NormalizeRelativePath(vfsPath ?? "");
        } catch {
            return "";
        }
    }

    private static AudioStream? Decode(string path, bool looped, out string error, out long bytesRead) {
        error = "";
        bytesRead = 0;

        IVirtualFileSystem? vfs = GamePaths.Vfs;
        if (vfs == null || ReferenceEquals(vfs, NullVfs.Instance)) {
            error = "no VFS mounted";
            return null;
        }

        bool exists;
        try {
            exists = vfs.Exists(path);
        } catch (Exception e) {
            error = $"VFS exists() failed: {e.Message}";
            return null;
        }
        if (!exists) {
            error = "missing in VFS";
            return null;
        }

        byte[] data;
        try {
            using Stream input = vfs.OpenRead(path);
            using var memory = new MemoryStream(input.CanSeek ? (int)Math.Min(input.Length, 64L * 1024 * 1024) : 0);
            input.CopyTo(memory);
            data = memory.ToArray();
        } catch (Exception e) {
            error = $"VFS read failed: {e.Message}";
            return null;
        }
        bytesRead = data.Length;
        if (data.Length < 4) {
            error = $"file too small ({data.Length} bytes)";
            return null;
        }

        string ext = Path.GetExtension(path).ToLowerInvariant();
        try {
            switch (ext) {
                case ".ogg":
                case ".oggvorbis": {
                    AudioStreamOggVorbis? ogg = AudioStreamOggVorbis.LoadFromBuffer(data);
                    if (ogg == null) {
                        error = "AudioStreamOggVorbis.LoadFromBuffer returned null";
                        return null;
                    }
                    ogg.Loop = looped;
                    return ogg;
                }
                case ".wav": {
                    AudioStreamWav? wav = AudioStreamWav.LoadFromBuffer(
                        data, new Godot.Collections.Dictionary());
                    if (wav == null) {
                        error = "AudioStreamWav.LoadFromBuffer returned null";
                        return null;
                    }
                    if (looped) {
                        wav.LoopMode = AudioStreamWav.LoopModeEnum.Forward;
                        wav.LoopBegin = 0;
                        // LoopEnd is in samples; only formats with a fixed sample size can be
                        // derived here (the legacy bus sounds are Ogg, so WAV is best-effort).
                        if (wav.Format == AudioStreamWav.FormatEnum.Format16Bits) {
                            int channels = wav.Stereo ? 2 : 1;
                            wav.LoopEnd = Math.Max(1, wav.Data.Length / (2 * channels));
                        } else if (wav.Format == AudioStreamWav.FormatEnum.Format8Bits) {
                            int channels = wav.Stereo ? 2 : 1;
                            wav.LoopEnd = Math.Max(1, wav.Data.Length / channels);
                        }
                    } else {
                        wav.LoopMode = AudioStreamWav.LoopModeEnum.Disabled;
                    }
                    return wav;
                }
                default:
                    error = $"unsupported sample format '{ext}'";
                    return null;
            }
        } catch (Exception e) {
            error = $"decode failed: {e.GetType().Name}: {e.Message}";
            return null;
        }
    }
}
