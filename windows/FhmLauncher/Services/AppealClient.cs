using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
namespace FhmLauncher.Services;

public static class AppealClient
{
    public static Task<JsonObject> ListAsync(CancellationToken ct) =>
        RequestAsync(new JsonObject { ["operation"] = "list" }, ct);

    public static Task<JsonObject> SubmitAsync(string contact, string message, CancellationToken ct) =>
        RequestAsync(new JsonObject
        {
            ["operation"] = "submit",
            ["contact"] = contact,
            ["message"] = message
        }, ct);

    private static async Task<JsonObject> RequestAsync(JsonObject payload, CancellationToken ct)
    {
        var auth = await MicrosoftAuthService.EnsureValidAsync(ct);
        var baseUrl = ApiClient.DefaultBaseUrl;
        EndpointPolicy.RequireSecure(baseUrl, "申诉服务");
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        var session = await PostAsync(http, baseUrl + "/api/launcher/session",
            new JsonObject { ["accessToken"] = auth.McAccessToken }, ct);
        var ticket = session["token"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(ticket)) throw new InvalidOperationException("正版服务没有返回身份票据，请重新登录");
        payload["token"] = ticket;
        return await PostAsync(http, baseUrl + "/api/launcher/appeals", payload, ct);
    }
    private static async Task<JsonObject> PostAsync(HttpClient http, string url, JsonObject payload, CancellationToken ct)
    {
        using var body = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(url, body, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonObject json = null;
        try { json = JsonNode.Parse(text) as JsonObject; } catch (System.Text.Json.JsonException) { }
        if (!response.IsSuccessStatusCode || json?["ok"]?.ToString() != "true")
            throw new InvalidOperationException(json?["error"]?.ToString() ?? $"申诉服务暂不可用（HTTP {(int)response.StatusCode}）");
        return json!;
    }
    public static string FormatHistory(JsonObject result)
    {
        if (result["appeals"] is not JsonArray rows || rows.Count == 0) return "暂无申诉记录。";
        var output = new StringBuilder();
        foreach (var row in rows)
        {
            var status = row?["status"]?.ToString() switch {
                "open" => "待审核", "reviewing" => "审核中", "accepted" => "申诉通过，处罚处理请以服务器实际状态为准",
                "rejected" => "申诉驳回", _ => "处理中"
            };
            output.AppendLine($"{row?["id"]} · {status}").AppendLine(row?["at"]?.ToString());
            output.AppendLine(row?["message"]?.ToString());
            if (!string.IsNullOrWhiteSpace(row?["reply"]?.ToString())) output.AppendLine("管理员回复：" + row?["reply"]);
            output.AppendLine();
        }
        return output.ToString().TrimEnd();
    }
}
