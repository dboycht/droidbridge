namespace DroidBridge.Core;

/// <summary>控制通道异常基类。</summary>
public class ControlException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>等待对端消息超时（welcome 或 pong）。</summary>
public sealed class ControlTimeoutException(string message, Exception? innerException = null)
    : ControlException(message, innerException);

/// <summary>消息格式、长度、类型或顺序不符合协议。</summary>
public sealed class ControlProtocolException(string message, Exception? innerException = null)
    : ControlException(message, innerException);

/// <summary>对端返回了显式 error 帧（unsupported_version / busy / bad_message）。</summary>
public sealed class ControlRemoteErrorException(string code, string message)
    : ControlException(message)
{
    public string Code { get; } = code;
}

/// <summary>套接字被对端关闭或传输中断。</summary>
public sealed class ControlConnectionClosedException(string message, Exception? innerException = null)
    : ControlException(message, innerException);

/// <summary>目标设备不存在、离线或未授权。</summary>
public sealed class ControlDeviceUnavailableException(string message)
    : ControlException(message);
