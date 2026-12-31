using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace FhmLauncher.Services;

/// <summary>fhm-core 返回 ok:false 时抛出。</summary>
public class RustCoreException : Exception
{
    public RustCoreException(string message) : base(message) { }
}

/// <summary>下载计划里的一个文件（与 fhm-core 的 PlanFile 一一对应）。</summary>
public sealed record RustPlanFile(string Url, string Path, string Sha1, long Size, string Label);

/// <summary>单文件进度。</summary>
public sealed record RustDownloadProgress(string Label, string Path, long Bytes, long Size);

/// <summary>一次下载的结果。</summary>
public sealed record RustDownloadReport(int Downloaded, int Skipped, long Bytes, IReadOnlyList<string> Failures)
{
    public bool IsClean => Failures.Count == 0;
}

/// <summary>
/// fhm-core（Rust）的 C ABI 包装。
///
/// 只负责安装外围：计划、校验、并发下载。游戏仍然由 java.exe 启动，
/// 这里不碰 JVM、不碰启动参数之外的任何东西。
///
/// 开关是 <see cref="LauncherSettings.UseRustCore"/>：关着的时候所有调用方
/// 都走原来的 C# 实现，dll 缺失也只是自动回退，不影响启动器可用。
/// </summary>
public static class RustCore
{
    private const string Dll = "fhm_core";
    private const string DllResource = "FhmLauncher.libs.fhm_core.dll";

    static RustCore()
    {
        // 单文件发布不会把 fhm_core.dll 解压到 exe 旁边；这里从程序集资源里
        // 取出来放到用户缓存目录，再把 DllImport 指过去。这样更新只需要换 exe。
        NativeLibrary.SetDllImportResolver(typeof(RustCore).Assembly, ResolveCore);
    }

    private static IntPtr ResolveCore(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(name, Dll, StringComparison.OrdinalIgnoreCase)) return IntPtr.Zero;

        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FhmLauncher", "native");
            Directory.CreateDirectory(dir);

            // 文件名带内容哈希：换 dll 时自动落到新文件，不会继续加载上一版的缓存。
            using var stream = assembly.GetManifestResourceStream(DllResource);
            if (stream == null) return IntPtr.Zero;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            var hash = Convert.ToHexString(SHA256.HashData(bytes))[..12].ToLowerInvariant();
            var path = Path.Combine(dir, $"fhm_core-{hash}.dll");

            if (!File.Exists(path))
            {
                var temp = path + "." + Environment.ProcessId + ".tmp";
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, path, true);
            }

            return NativeLibrary.Load(path);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ProgressCallback(IntPtr json, IntPtr user);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fhm_core_version();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fhm_core_plan_build(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string versionJson,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string outDir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string storeDir);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fhm_core_plan_missing(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string planJson);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fhm_core_download_run_with_progress(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string planJson,
        uint concurrency,
        ProgressCallback callback,
        IntPtr user);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fhm_core_java_scan(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string candidatesJson);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fhm_core_launch_args(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string specJson);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fhm_core_check_ban(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string listJson,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string player,
        long now);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fhm_core_announcement_fingerprint(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string announcementJson);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fhm_core_verify_update(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string version,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string url,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sha256,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string signatureBase64,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string publicKeyPem);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fhm_core_auth_begin(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string clientId);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fhm_core_auth_poll(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string clientId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string deviceCode);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr fhm_core_auth_login(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string microsoftToken);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    private static extern void fhm_core_free(IntPtr pointer);

    /// <summary>settings.json 里的 UseRustCore 打开，且 dll 真的能加载。</summary>
    public static bool Enabled { get; private set; }

    /// <summary>dll 能不能加载（和开关无关，用于设置页显示状态）。</summary>
    public static bool Available { get; private set; }

    public static string Version { get; private set; } = "";

    /// <summary>App 启动时调一次。任何失败都只是关掉开关，不抛。</summary>
    public static void Initialize(LauncherSettings settings)
    {
        try
        {
            var root = CallNode(fhm_core_version());
            Version = root?.ToString() ?? "";
            Available = Version.Length > 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            Available = false;
            Version = "";
            Log($"加载 fhm_core.dll 失败：{ex.Message}");
        }

        Enabled = Available && settings?.UseRustCore == true;
        if (Enabled) Log($"Rust 下载器已启用（fhm-core {Version}）");
    }

    /// <summary>用版本 JSON 文件生成下载计划。返回 (label, 路径, url, sha1, size)。</summary>
    public static JsonObject PlanBuild(string versionJsonPath, string outDir, string storeDir) =>
        CallData(fhm_core_plan_build(versionJsonPath, outDir, storeDir));

    public static JsonObject PlanMissing(string planJson) =>
        CallData(fhm_core_plan_missing(planJson));

    /// <summary>并发下载。进度回调在后台线程触发，调用方自己 Dispatcher。</summary>
    public static RustDownloadReport Download(IReadOnlyList<RustPlanFile> files, int concurrency,
        Action<RustDownloadProgress> onProgress, CancellationToken ct)
    {
        var array = new JsonArray();
        foreach (var file in files)
        {
            array.Add(new JsonObject
            {
                ["url"] = file.Url,
                ["path"] = file.Path,
                ["sha1"] = file.Sha1,
                ["size"] = file.Size,
                ["label"] = file.Label,
            });
        }
        var planJson = new JsonObject { ["files"] = array }.ToJsonString();

        ProgressCallback callback = (json, _) =>
        {
            // 异常绝不能穿过 native 边界。
            try
            {
                if (ct.IsCancellationRequested) return;
                var text = Marshal.PtrToStringUTF8(json);
                if (string.IsNullOrEmpty(text)) return;
                var node = JsonNode.Parse(text)?.AsObject();
                if (node == null) return;
                onProgress?.Invoke(new RustDownloadProgress(
                    node["label"]?.ToString() ?? "",
                    node["path"]?.ToString() ?? "",
                    node["bytes"]?.GetValue<long>() ?? 0,
                    node["size"]?.GetValue<long>() ?? 0));
            }
            catch { /* 进度只是显示，失败不影响下载 */ }
        };

        try
        {
            var data = CallData(fhm_core_download_run_with_progress(
                planJson, (uint)Math.Max(1, concurrency), callback, IntPtr.Zero));
            var failures = new List<string>();
            if (data["failures"] is JsonArray list)
            {
                foreach (var item in list)
                {
                    var target = item?["target"]?.ToString() ?? "";
                    var error = item?["error"]?.ToString() ?? "";
                    failures.Add(string.IsNullOrEmpty(target) ? error : $"{target}：{error}");
                }
            }
            return new RustDownloadReport(
                data["downloaded"]?.GetValue<int>() ?? 0,
                data["skipped"]?.GetValue<int>() ?? 0,
                data["bytes"]?.GetValue<long>() ?? 0,
                failures);
        }
        finally
        {
            // 回调在 native 返回前一直有效。
            GC.KeepAlive(callback);
        }
    }

    public static JsonArray ScanJava(IEnumerable<string> candidates)
    {
        var array = new JsonArray();
        foreach (var candidate in candidates) array.Add(candidate);
        var node = CallNode(fhm_core_java_scan(array.ToJsonString()));
        return node as JsonArray ?? new JsonArray();
    }

    public static JsonArray LaunchArgs(string specJson) =>
        CallData(fhm_core_launch_args(specJson))?["args"] as JsonArray ?? new JsonArray();

    public static JsonNode CheckBan(string listJson, string player, long now) =>
        CallNode(fhm_core_check_ban(listJson, player, now));

    public static string Fingerprint(string announcementJson) =>
        CallText(fhm_core_announcement_fingerprint(announcementJson)) ?? "";

    public static JsonNode VerifyUpdate(string version, string url, string sha256,
        string signatureBase64, string publicKeyPem) =>
        CallNode(fhm_core_verify_update(version, url, sha256, signatureBase64, publicKeyPem));

    /// <summary>申请设备代码：user_code / verification_uri / interval / expires_in / device_code。</summary>
    public static JsonObject AuthBegin(string clientId) => CallData(fhm_core_auth_begin(clientId));

    /// <summary>轮询一次：status 为 token / pending / slow_down，token 时带 access_token 与 refresh_token。</summary>
    public static JsonObject AuthPoll(string clientId, string deviceCode) =>
        CallData(fhm_core_auth_poll(clientId, deviceCode));

    /// <summary>微软 token → Xbox → XSTS → Minecraft access token。</summary>
    public static string AuthLogin(string microsoftToken) =>
        CallData(fhm_core_auth_login(microsoftToken))["access_token"]?.ToString() ?? "";

    // ---- 统一解析 ----

    private static JsonNode CallNode(IntPtr pointer)
    {
        var text = CallText(pointer) ?? "{}";
        var root = JsonNode.Parse(text)?.AsObject()
                   ?? throw new RustCoreException("fhm-core 返回了空 JSON");
        if (root["ok"]?.GetValue<bool>() != true)
            throw new RustCoreException(root["message"]?.ToString() ?? "fhm-core 调用失败");
        return root["data"];
    }

    private static JsonObject CallData(IntPtr pointer) =>
        CallNode(pointer) as JsonObject ?? new JsonObject();

    private static string CallText(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) return null;
        try
        {
            return Marshal.PtrToStringUTF8(pointer);
        }
        finally
        {
            fhm_core_free(pointer);
        }
    }

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(DataPaths.Logs);
            File.AppendAllText(Path.Combine(DataPaths.Logs, "rust-core.log"),
                $"{DateTime.Now:s} {message}{Environment.NewLine}");
        }
        catch { }
    }
}
