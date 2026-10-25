using System;
using System.IO;
using System.Text;
using BusDriver.Core.Vfs;

namespace BusDriver.Core.Audio;

/// <summary>
/// VFS 配置加载的实现（由 core 音频实现填充）。位于独立文件，公共 API 与类型在
/// <see cref="VehicleAudioProfile"/> 中定义。
///
/// <para><b>规则</b>：</para>
/// <list type="bullet">
/// <item><description><c>vfs == null</c> 或 <see cref="NullVfs"/>：状态 <see cref="VehicleAudioProfileLoadStatus.NoVfs"/>，
/// 使用内置默认配置且全部素材标记为缺失（不尝试打开任何文件）。</description></item>
/// <item><description>VFS 中不存在 <c>audio/vehicles/&lt;id&gt;/profile.json</c>：状态
/// <see cref="VehicleAudioProfileLoadStatus.BuiltInDefault"/>，内置默认配置的素材仍按 VFS 实际存在性标记。</description></item>
/// <item><description>文件存在但 JSON/校验失败、或读取异常：状态
/// <see cref="VehicleAudioProfileLoadStatus.InvalidFallback"/>，回退内置默认配置并把原因写入
/// <see cref="VehicleAudioProfileLoadResult.Message"/>。</description></item>
/// <item><description>成功解析：状态 <see cref="VehicleAudioProfileLoadStatus.LoadedFromVfs"/>，素材存在性用
/// <see cref="IVirtualFileSystem.Exists"/> 逐个标记（缺失 = <c>Available=false</c> + <c>MissingReason</c>，不抛异常）。</description></item>
/// </list>
/// <para>本方法保证不因缺失/损坏/无权限的配置文件而抛异常；单个缺失素材只会让对应声部静音。</para>
/// </summary>
internal static class VehicleAudioProfileLoaderCore {
    /// <summary>profile.json 的读取上限；超过即按无效配置回退，避免损坏/恶意文件拖垮启动。</summary>
    private const int MaxProfileBytes = 1024 * 1024;

    /// <summary>读取 VFS JSON、解析校验、缺失/无效回退内置默认。</summary>
    public static VehicleAudioProfileLoadResult Load(
        IVirtualFileSystem? vfs,
        string? profileId) {
        string requestedId = string.IsNullOrWhiteSpace(profileId)
            ? VehicleAudioProfile.DefaultProfileId
            : profileId.Trim();
        bool idIsSafe = IsSafeProfileId(requestedId);
        string id = idIsSafe ? requestedId : VehicleAudioProfile.DefaultProfileId;

        if (vfs == null || ReferenceEquals(vfs, NullVfs.Instance)) {
            return new VehicleAudioProfileLoadResult {
                Profile = VehicleAudioProfile.CreateBuiltInDefault(null),
                Status = VehicleAudioProfileLoadStatus.NoVfs,
                Message = "no VFS mounted; built-in default diesel profile with all samples unavailable",
                VfsPath = "",
            };
        }

        if (!idIsSafe) {
            return new VehicleAudioProfileLoadResult {
                Profile = VehicleAudioProfile.CreateBuiltInDefault(vfs),
                Status = VehicleAudioProfileLoadStatus.BuiltInDefault,
                Message = $"invalid audio profile id '{requestedId}'; using built-in default diesel profile "
                          + "(allowed: letters, digits, '_', '-', '.', at most 64 characters)",
                VfsPath = "",
            };
        }

        string profilePath = VehicleAudioProfile.ProfileVfsPath(id);
        try {
            if (!VehicleAudioProfile.SafeExists(vfs, profilePath)) {
                return new VehicleAudioProfileLoadResult {
                    Profile = VehicleAudioProfile.CreateBuiltInDefault(vfs),
                    Status = VehicleAudioProfileLoadStatus.BuiltInDefault,
                    Message = $"'{profilePath}' not found in VFS; using built-in default diesel profile",
                    VfsPath = profilePath,
                };
            }

            string json = ReadProfileText(vfs, profilePath);
            CompiledVehicleAudioProfile parsed = VehicleAudioProfileJson.Parse(json);
            CompiledVehicleAudioProfile marked = new() {
                SchemaVersion = parsed.SchemaVersion,
                ProfileId = parsed.ProfileId,
                Fidelity = parsed.Fidelity,
                Samples = VehicleAudioProfile.MarkAvailability(parsed.Samples, vfs),
                Engine = parsed.Engine,
                Door = parsed.Door,
                Horn = parsed.Horn,
                Mix = parsed.Mix,
                AllowGenericEngineFallback = parsed.AllowGenericEngineFallback,
            };
            return new VehicleAudioProfileLoadResult {
                Profile = marked,
                Status = VehicleAudioProfileLoadStatus.LoadedFromVfs,
                Message = $"loaded '{profilePath}' ({CountAvailable(marked)}/{marked.Samples.Count} samples available)",
                VfsPath = profilePath,
            };
        } catch (FormatException exception) {
            return new VehicleAudioProfileLoadResult {
                Profile = VehicleAudioProfile.CreateBuiltInDefault(vfs),
                Status = VehicleAudioProfileLoadStatus.InvalidFallback,
                Message = $"invalid '{profilePath}': {exception.Message}; using built-in default diesel profile",
                VfsPath = profilePath,
            };
        } catch (Exception exception) {
            // 缺失/无权限/IO 损坏等任何读取失败都必须降级，不得让车辆加载失败。
            return new VehicleAudioProfileLoadResult {
                Profile = VehicleAudioProfile.CreateBuiltInDefault(vfs),
                Status = VehicleAudioProfileLoadStatus.InvalidFallback,
                Message = $"failed to read '{profilePath}': {exception.GetType().Name}: {exception.Message}; "
                          + "using built-in default diesel profile",
                VfsPath = profilePath,
            };
        }
    }

    private static int CountAvailable(CompiledVehicleAudioProfile profile) {
        int available = 0;
        foreach (CompiledAudioSample sample in profile.Samples) {
            if (sample.Available) {
                available++;
            }
        }
        return available;
    }

    private static string ReadProfileText(IVirtualFileSystem vfs, string profilePath) {
        using Stream stream = vfs.OpenRead(profilePath);
        using var memory = new MemoryStream();
        byte[] buffer = new byte[8192];
        int total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
            total += read;
            if (total > MaxProfileBytes) {
                throw new FormatException(
                    $"profile.json exceeds the {MaxProfileBytes} byte read limit");
            }
            memory.Write(buffer, 0, read);
        }
        string json = Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
        if (json.Length > 0 && json[0] == '\uFEFF') {
            json = json[1..];
        }
        return json;
    }

    private static bool IsSafeProfileId(string id) {
        if (string.IsNullOrEmpty(id) || id.Length > 64) {
            return false;
        }
        foreach (char character in id) {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-' or '.')) {
                return false;
            }
        }
        return true;
    }
}
