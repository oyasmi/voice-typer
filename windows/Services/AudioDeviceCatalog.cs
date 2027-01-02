using System;
using System.Collections.Generic;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using VoiceTyper.Support;

namespace VoiceTyper.Services;

/// <summary>
/// WASAPI 音频端点的枚举与分类（薄封装：任何 COM 失败都返回空 / Unknown，不抛异常）。
/// 选择策略本身是纯函数，见 <see cref="AudioInputSelector"/>。
///
/// <b>分类依据尚未在真机上核实</b>：端点属性库里的 <c>PKEY_Device_EnumeratorName</c> 是否总能给出
/// 底层总线（BTHENUM / USB / HDAUDIO …）取决于驱动，读不到时退回按名称关键字判断。
/// 每次录音会把分类结果（枚举值，不含设备名）写进耗时日志，便于真机核对。
/// </summary>
internal static class AudioDeviceCatalog
{
    // PKEY_Device_EnumeratorName {A45C254E-DF1C-4EFD-8020-67D146A850E0},24
    private static readonly PropertyKey EnumeratorNameKey = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 24);
    // PKEY_AudioEndpoint_FormFactor {1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E},0
    private static readonly PropertyKey FormFactorKey = new(new Guid("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"), 0);

    private const uint FormFactorMicrophone = 4;

    /// <summary>纯函数分类，见 AudioInputDeviceTests。</summary>
    internal static AudioTransport ClassifyTransport(string? enumeratorName, string? friendlyName, uint? formFactor)
    {
        var bus = (enumeratorName ?? "").Trim().ToUpperInvariant();
        if (bus.Contains("BTH")) return AudioTransport.Bluetooth;

        var name = (friendlyName ?? "").ToLowerInvariant();
        // Win11 下部分蓝牙耳机/免提端点挂载在 SWD 软件设备总线，需优先识别名称中的蓝牙特征，
        // 避免其因具备麦克风形态而误落入 BuiltIn。
        if (ContainsBluetoothKeyword(name)) return AudioTransport.Bluetooth;

        if (bus.Contains("USB")) return AudioTransport.Usb;

        if (bus.Length == 0)
        {
            if (name.Contains("usb")) return AudioTransport.Usb;
            return AudioTransport.Unknown;
        }

        if (bus == "SWD" && name.Contains("usb")) return AudioTransport.Usb;

        // 已知是板载总线：只有「麦克风」形态才当作内置麦克风（排除立体声混音等线路输入）。
        return formFactor == FormFactorMicrophone ? AudioTransport.BuiltIn : AudioTransport.Other;
    }

    private static bool ContainsBluetoothKeyword(string lowerName) =>
        lowerName.Contains("bluetooth")
        || lowerName.Contains("hands-free")
        || lowerName.Contains("handsfree")
        || lowerName.Contains("hands free")
        || lowerName.Contains("蓝牙")
        || lowerName.Contains("免提")
        || lowerName.Contains("bth");

    public static AudioDeviceInfo Describe(MMDevice device)
    {
        string name;
        try { name = device.FriendlyName ?? ""; } catch { name = ""; }
        var transport = TransportOf(device, name);
        // 仅在自动策略可能切往内置麦克风时检查端点静音/零音量，避免对其他端点发起多余 COM 激活。
        bool usable = transport != AudioTransport.BuiltIn || IsUsableCaptureEndpoint(device);
        return new AudioDeviceInfo(device.ID, name, transport, usable);
    }

    /// <summary>检查采集端点是否未被系统静音且音量大于 0；驱动不支持或读取异常时保守放行。</summary>
    private static bool IsUsableCaptureEndpoint(MMDevice device)
    {
        try
        {
            if (device.DataFlow != DataFlow.Capture) return true;
            var volume = device.AudioEndpointVolume;
            if (volume.Mute) return false;
            if (volume.MasterVolumeLevelScalar <= 0f) return false;
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Debug("audio", $"读取端点音量状态失败，保守放行: {ex.Message}");
            return true;
        }
    }

    private static AudioTransport TransportOf(MMDevice device, string name)
    {
        string? bus = null;
        uint? formFactor = null;
        try
        {
            var props = device.Properties;
            if (props.Contains(EnumeratorNameKey)) bus = props[EnumeratorNameKey].Value as string;
            if (props.Contains(FormFactorKey) && props[FormFactorKey].Value is uint ff) formFactor = ff;
        }
        catch (Exception ex)
        {
            AppLog.Debug("audio", $"读取端点属性失败（忽略）: {ex.Message}");
        }
        return ClassifyTransport(bus, name, formFactor);
    }

    /// <summary>当前所有活动的采集端点。</summary>
    public static IReadOnlyList<AudioDeviceInfo> ListCaptureDevices()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return ListCaptureDevices(enumerator);
        }
        catch (Exception ex)
        {
            AppLog.Warn("audio", $"枚举采集设备失败: {ex.Message}");
            return Array.Empty<AudioDeviceInfo>();
        }
    }

    /// <summary>
    /// 仅列出当前活动采集端点的 ID 与显示名称，跳过端点属性库扫描（避免每个设备多次 COM IPropertyStore 遍历）。
    /// 供设置页与引导页麦克风下拉框使用。
    /// </summary>
    public static IReadOnlyList<(string Id, string Name)> ListCaptureDeviceNames()
    {
        var result = new List<(string Id, string Name)>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    string name;
                    try { name = device.FriendlyName ?? ""; } catch { name = ""; }
                    result.Add((device.ID, name));
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("audio", $"枚举采集设备名称失败: {ex.Message}");
        }
        return result;
    }

    /// <summary>用调用方持有的枚举器列出活动采集端点（录音服务在控制线程上复用同一个枚举器）。</summary>
    public static IReadOnlyList<AudioDeviceInfo> ListCaptureDevices(MMDeviceEnumerator enumerator)
    {
        var result = new List<AudioDeviceInfo>();
        try
        {
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device) result.Add(Describe(device));
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("audio", $"枚举采集设备失败: {ex.Message}");
        }
        return result;
    }

    /// <summary>默认播放设备的传输类型；取不到时为 Unknown。</summary>
    public static AudioTransport DefaultRenderTransport(MMDeviceEnumerator enumerator)
    {
        try
        {
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            return Describe(device).Transport;
        }
        catch
        {
            return AudioTransport.Unknown;
        }
    }
}
