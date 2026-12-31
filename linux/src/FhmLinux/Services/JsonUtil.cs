using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FhmLinux.Services;

/// <summary>轻量 JSON 读取，全部容错：服务端少字段、类型变化都不抛。</summary>
public static class J
{
    public static JsonNode? Node(JsonNode? node, string key) =>
        node is JsonObject obj && obj.TryGetPropertyValue(key, out var value) ? value : null;

    public static string Str(JsonNode? node, string fallback = "")
    {
        if (node is null) return fallback;
        try { return node.ToString(); }
        catch { return fallback; }
    }

    public static bool Bool(JsonNode? node, bool fallback = false)
    {
        if (node is null) return fallback;
        try
        {
            return node.GetValueKind() switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => node.GetValue<double>() != 0,
                JsonValueKind.String => bool.TryParse(node.GetValue<string>(), out var b) ? b : fallback,
                _ => fallback
            };
        }
        catch { return fallback; }
    }

    public static double Num(JsonNode? node, double fallback = 0)
    {
        if (node is null) return fallback;
        try
        {
            return node.GetValueKind() switch
            {
                JsonValueKind.Number => node.GetValue<double>(),
                JsonValueKind.String => double.TryParse(node.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : fallback,
                _ => fallback
            };
        }
        catch { return fallback; }
    }

    public static double? NullableNum(JsonNode? node)
    {
        if (node is null) return null;
        try
        {
            if (node.GetValueKind() is JsonValueKind.Number or JsonValueKind.String) return Num(node);
        }
        catch { }
        return null;
    }

    public static long Long(JsonNode? node, long fallback = 0) => (long)Num(node, fallback);

    public static int Int(JsonNode? node, int fallback = 0) => (int)Num(node, fallback);

    public static List<JsonNode> Array(JsonNode? node)
    {
        if (node is JsonArray arr) return arr.Where(x => x != null).Select(x => x!).ToList();
        return new List<JsonNode>();
    }
}

public static class JsonOptions
{
    public static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
