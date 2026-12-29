namespace DroidBridge.Core;

/// <summary>ADB 报告的设备状态（adb devices -l 第二列）。</summary>
public enum AdbDeviceState
{
    /// <summary>已授权，可执行调试与端口转发命令。</summary>
    Authorized,
    /// <summary>已连接但未在这台电脑上确认 USB 调试授权。</summary>
    Unauthorized,
    /// <summary>设备已连接但对 adb 离线。</summary>
    Offline,
    /// <summary>正在进行授权协商。</summary>
    Authorizing,
    /// <summary>系统未授予访问该 USB 设备的权限。</summary>
    NoPermissions,
    Recovery,
    Sideload,
    Bootloader,
    Unknown,
}

/// <summary>adb devices -l 返回的一台设备。</summary>
public sealed record AdbDevice(
    string Serial,
    AdbDeviceState State,
    string RawState,
    string? Model = null,
    string? Product = null,
    string? DeviceName = null,
    int? TransportId = null,
    string? Usb = null)
{
    public bool IsAuthorized => State == AdbDeviceState.Authorized;

    /// <summary>adb 把型号里的空格写成下划线，展示时还原。</summary>
    public string DisplayModel => string.IsNullOrWhiteSpace(Model)
        ? Serial
        : Model.Replace('_', ' ');
}
