using System.Text.Json;

namespace DroidBridge.Core;

public abstract record ControlInbound;

public sealed record WelcomeMessage(string App, int Version) : ControlInbound;

public sealed record PongMessage(long Id) : ControlInbound;

public sealed record ErrorMessage(string Code) : ControlInbound;

/// <summary>控制协议 v1 的 JSON 行编解码。</summary>
public static class ControlMessages
{
    private static readonly string[] KnownFields = ["type", "app", "v", "id"];

    public static string Hello(string appVersion) =>
        JsonSerializer.Serialize(new { type = "hello", v = ControlProtocol.Version, app = appVersion });

    public static string Ping(long id) =>
        JsonSerializer.Serialize(new { type = "ping", id });

    /// <summary>解析 Android 发来的单行消息；格式或类型不符抛出 ControlProtocolException。</summary>
    public static ControlInbound Parse(string line)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            throw new ControlProtocolException("消息不是合法 JSON", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new ControlProtocolException("消息必须是 JSON 对象");
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (KnownFields.Contains(property.Name) && !seen.Add(property.Name))
                {
                    throw new ControlProtocolException($"消息包含重复字段：{property.Name}");
                }
            }

            var type = RequireString(root, "type");
            switch (type)
            {
                case "welcome":
                {
                    var version = RequireInt64(root, "v");
                    if (version != ControlProtocol.Version)
                    {
                        throw new ControlProtocolException($"welcome 协议版本不符：{version}");
                    }

                    var app = RequireString(root, "app");
                    if (string.IsNullOrWhiteSpace(app))
                    {
                        throw new ControlProtocolException("welcome 缺少 app");
                    }

                    return new WelcomeMessage(app, (int)version);
                }
                case "pong":
                {
                    var id = RequireInt64(root, "id");
                    if (id <= 0)
                    {
                        throw new ControlProtocolException("pong 的 id 必须为正整数");
                    }

                    return new PongMessage(id);
                }
                case "error":
                {
                    var code = RequireString(root, "code");
                    if (string.IsNullOrWhiteSpace(code))
                    {
                        throw new ControlProtocolException("error 缺少 code");
                    }

                    return new ErrorMessage(code);
                }
                default:
                    throw new ControlProtocolException($"未预期的消息类型：{type}");
            }
        }
    }

    private static string RequireString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            throw new ControlProtocolException($"消息缺少字符串字段：{name}");
        }

        return element.GetString()!;
    }

    private static long RequireInt64(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) ||
            element.ValueKind != JsonValueKind.Number ||
            !element.TryGetInt64(out var value))
        {
            throw new ControlProtocolException($"消息缺少数值字段：{name}");
        }

        return value;
    }
}
