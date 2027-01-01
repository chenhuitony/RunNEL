/*
<RunNEL>
Copyright (C) <2025>  <RunNEL>

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Codexus.Cipher.Connection.Protocols;
using Codexus.Cipher.Entities.WPFLauncher.Minecraft;
using Codexus.Cipher.Entities.WPFLauncher.NetGame;
using Codexus.Cipher.Entities.WPFLauncher.NetGame.Mods;
using Codexus.Cipher.Entities.WPFLauncher.NetGame.Texture;
using Codexus.Cipher.Skip32;
using Codexus.Cipher.Utils;
using Codexus.Cipher.Utils.Cipher;
using Codexus.Development.SDK.Utils;
using Codexus.Game.Launcher.Services.Java.RPC;
using Codexus.Game.Launcher.Utils;
using RunNEL.type;
using Serilog;

namespace RunNEL.Utils;

/// <summary>
/// 自带启动器：负责把网易客户端装好（基础包 + 版本包）并用 javaw 把游戏真正拉起来。
/// SDK 的 LauncherService 全靠 EnumGameVersion 的名字拼目录，1.21.8 之后网易新增的版本
/// 在枚举里不存在（Enum.GetName 返回 null），路径会拼成版本\\.json 这种空名字，必崩；
/// 这里改为直接用接口返回的版本字符串 + 数值版本号，绕开枚举。
/// </summary>
public static class GameLauncher
{
    public sealed class Result
    {
        public bool Success { get; init; }
        public string Message { get; init; } = string.Empty;
        public int Pid { get; init; }
    }

    static readonly object Sync = new();
    // 认证 socket / RPC 服务必须活到游戏退出，否则会被 GC 收掉；这里存成释放动作
    static readonly List<Action> KeepAlive = new();
    static Process? _game;

    const string JdkMirrorRoot = "https://mirrors.tuna.tsinghua.edu.cn/Adoptium";

    /// <summary>是否启用网易 authlib native 库（-Druntime_path）。默认关闭：库能加载但会被
    /// WinLicense 反调试打掉（0xC0000005），排查时设 RUNNEL_NETEASE_AUTH=1 打开。</summary>
    public static bool UseNeteaseNativeAuth =>
        Environment.GetEnvironmentVariable("RUNNEL_NETEASE_AUTH") == "1";

    public static string VersionDir(string versionName) =>
        Path.Combine(PathUtil.GameBasePath, ".minecraft", "versions", versionName);

    public static bool IsClientInstalled(string versionName)
    {
        var dir = VersionDir(versionName);
        return File.Exists(Path.Combine(dir, versionName + ".json"))
            && File.Exists(Path.Combine(dir, versionName + ".jar"));
    }

    /// <summary>
    /// 确保指定版本的客户端已安装（版本包里有 .minecraft\libraries / assets / versions，一次解压就齐）。
    /// </summary>
    public static async Task<Result> EnsureClientAsync(string userId, string userToken, string versionName,
        int versionCode, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        try
        {
            PathUtil.EnsureDirectoriesExist();
            if (IsClientInstalled(versionName))
            {
                // 客户端在，但网易版 loader（含 com.netease.mc.* 类）可能没装过，补一次
                if (!IsCoreLoaderInstalled(versionName))
                {
                    var existInfo = await Task.Run(() => AppState.X19.GetMinecraftClientLibs(userId, userToken, (EnumGameVersion)(uint)versionCode), ct);
                    if (existInfo?.Data != null) await TryInstallCoreLibsAsync(existInfo.Data, versionName, progress, ct);
                }
                RepairNatives(versionName, progress);
                await VerifyAssetsAsync(versionName, progress, ct);
                progress?.Report($"客户端 {versionName} 已就绪");
                return new Result { Success = true, Message = "客户端已就绪" };
            }

            progress?.Report("正在获取客户端信息...");
            var enumVersion = (EnumGameVersion)(uint)versionCode;
            var info = await Task.Run(() => AppState.X19.GetMinecraftClientLibs(userId, userToken, enumVersion), ct);
            if (info == null || info.Code != 0 || info.Data == null)
            {
                Log.Error("获取客户端信息失败: code={Code} msg={Msg}", info?.Code, info?.Message);
                return new Result { Success = false, Message = $"获取客户端 {versionName} 信息失败：{info?.Message ?? "接口无返回"}" };
            }

            var data = info.Data;
            var archive = Path.Combine(PathUtil.CachePath, versionName + ".7z");
            var sizeMb = data.Size > 0 ? $"{data.Size / 1024d / 1024d:N1} MB" : "未知大小";
            progress?.Report($"正在下载客户端 {versionName}（{sizeMb}）");
            Log.Information("下载客户端 {Version} ({Size}) <- {Url}", versionName, sizeMb, data.Url);

            await DownloadAsync(data.Url, archive, data.Size, "客户端", progress, ct);

            if (!string.IsNullOrWhiteSpace(data.Md5))
            {
                var md5 = ComputeMd5(archive);
                if (!string.Equals(md5, data.Md5, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(archive);
                    Log.Error("客户端包 MD5 不匹配: 期望 {Expect} 实际 {Actual}", data.Md5, md5);
                    return new Result { Success = false, Message = "客户端包下载不完整（MD5 校验失败），请重试" };
                }
            }

            progress?.Report("正在解压客户端...");
            await CompressionUtil.Extract7ZAsync(archive, PathUtil.GameBasePath, null);
            TryDelete(archive);
            TryWrite(Path.Combine(PathUtil.GameBasePath, versionName + ".MD5"), data.Md5 ?? string.Empty);

            if (!IsClientInstalled(versionName))
            {
                // 极少数版本的 json/jar 在核心库里，跟 SDK 一样再兜一次
                await TryInstallCoreLibsAsync(data, versionName, progress, ct);
            }

            // 核心库里带网易改造过的 FancyModLoader（内含 com.netease.mc.* 全套类），
            // 不装的话 netease_official 模组会 NoClassDefFoundError 把游戏带崩
            if (!IsCoreLoaderInstalled(versionName))
                await TryInstallCoreLibsAsync(data, versionName, progress, ct);

            if (!IsClientInstalled(versionName))
            {
                Log.Error("客户端 {Version} 解压后仍缺少 versions\\{Version}\\{Version}.json/.jar", versionName, versionName);
                return new Result { Success = false, Message = $"客户端 {versionName} 安装不完整，请重试" };
            }

            // 解压偶发把 natives 里的 dll 写成 0 字节（freetype.dll 坏掉就是黑屏）
            RepairNatives(versionName, progress);
            await VerifyAssetsAsync(versionName, progress, ct);

            progress?.Report($"客户端 {versionName} 已就绪");
            return new Result { Success = true, Message = "客户端已就绪" };
        }
        catch (OperationCanceledException)
        {
            return new Result { Success = false, Message = "已取消" };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "安装客户端 {Version} 失败", versionName);
            return new Result { Success = false, Message = "安装客户端失败：" + ex.Message };
        }
    }

    /// <summary>
    /// 按 assets\indexes\&lt;assetIndex&gt;.json 校验 objects 是否齐全。网易客户端解压中断会悄悄少一批文件
    /// （实测 1.21.11 缺过 1150 个，字体资源一缺游戏就在 FreeType nFT_Load_Glyph 里崩），
    /// 这里按索引补齐：先走 Mojang 官方对象站，失败退 BMCLAPI 镜像。只做存在性 + 尺寸比对，不做 sha1 全量。
    /// 返回仍缺的数量。
    /// </summary>
    static async Task<int> VerifyAssetsAsync(string versionName, IProgress<string>? progress, CancellationToken ct)
    {
        try
        {
            var mcDir = Path.Combine(PathUtil.GameBasePath, ".minecraft");
            var assetsDir = Path.Combine(mcDir, "assets");
            var cfgPath = Path.Combine(VersionDir(versionName), versionName + ".json");
            if (!File.Exists(cfgPath) || !Directory.Exists(assetsDir)) return 0;

            var indexId = JsonNode.Parse(File.ReadAllText(cfgPath))?["assetIndex"]?["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(indexId)) return 0;
            var indexFile = Path.Combine(assetsDir, "indexes", indexId + ".json");
            if (!File.Exists(indexFile))
            {
                Log.Warning("assets 索引缺失: {File}", indexFile);
                return 0;
            }

            var objects = JsonNode.Parse(File.ReadAllText(indexFile))?["objects"]?.AsObject();
            if (objects == null) return 0;

            var missing = new List<(string Hash, long Size)>();
            foreach (var kv in objects)
            {
                var hash = kv.Value?["hash"]?.GetValue<string>();
                var size = kv.Value?["size"]?.GetValue<long>() ?? 0;
                if (string.IsNullOrWhiteSpace(hash) || hash.Length < 3) continue;
                var path = Path.Combine(assetsDir, "objects", hash[..2], hash);
                var fi = new FileInfo(path);
                if (!fi.Exists || (size > 0 && fi.Length != size)) missing.Add((hash, size));
            }
            if (missing.Count == 0) return 0;

            progress?.Report($"assets 缺 {missing.Count} 个对象，正在补齐...");
            Log.Warning("assets 校验: {Version} 缺 {Count} 个对象，开始补齐", versionName, missing.Count);

            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var sem = new SemaphoreSlim(6);
            int done = 0, fail = 0;
            var tasks = missing.Select(async m =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var dir = Path.Combine(assetsDir, "objects", m.Hash[..2]);
                    Directory.CreateDirectory(dir);
                    var dst = Path.Combine(dir, m.Hash);
                    var rel = m.Hash[..2] + "/" + m.Hash;
                    foreach (var root in new[] { "https://resources.download.minecraft.net/", "https://bmclapi2.bangbang93.com/objects/" })
                    {
                        try
                        {
                            var bytes = await http.GetByteArrayAsync(root + rel, ct);
                            if (m.Size > 0 && bytes.LongLength != m.Size) continue;
                            await File.WriteAllBytesAsync(dst, bytes, ct);
                            Interlocked.Increment(ref done);
                            return;
                        }
                        catch { }
                    }
                    Interlocked.Increment(ref fail);
                }
                catch { Interlocked.Increment(ref fail); }
                finally { sem.Release(); }
            }).ToList();
            await Task.WhenAll(tasks);
            Log.Information("assets 补齐完成: 成功 {Done} 失败 {Fail}", done, fail);
            if (fail > 0)
            {
                Log.Warning("仍有 {Fail} 个 assets 对象未补齐（多为可选资源，不影响启动）", fail);
                progress?.Report($"assets 仍有 {fail} 个对象缺失（不影响启动）");
            }
            return fail;
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception ex)
        {
            Log.Warning(ex, "assets 校验失败");
            return 0;
        }
    }

    /// <summary>客户端自带的 natives 目录里有 0 字节 dll 时（解压残缺），从 libraries 的 natives 包里重新解出来。</summary>
    static void RepairNatives(string versionName, IProgress<string>? progress)
    {
        try
        {
            var nativeDir = Path.Combine(VersionDir(versionName), "natives-windows-x86_64");
            if (!Directory.Exists(nativeDir)) return;

            // JNA 解压失败会留下 0 字节的 xxx.dll.x 占位（日志里报「以下运行库未能修复」的就是它），
            // JNA 下次启动时会重建，占位留着只会一直报警，直接清掉。
            foreach (var placeholder in Directory.EnumerateFiles(nativeDir, "*.x", SearchOption.AllDirectories).ToList())
            {
                try
                {
                    if (new FileInfo(placeholder).Length == 0)
                    {
                        File.Delete(placeholder);
                        Log.Information("已清理 0 字节占位 {File}", Path.GetFileName(placeholder));
                    }
                }
                catch { }
            }

            var broken = Directory.EnumerateFiles(nativeDir).Where(f => new FileInfo(f).Length == 0).Select(Path.GetFileName).ToList();
            if (broken.Count == 0) return;
            progress?.Report($"正在修复损坏的运行库（{string.Join(", ", broken)}）...");
            Log.Warning("natives 目录存在 0 字节文件: {Files}", string.Join(", ", broken));

            var libRoot = Path.Combine(PathUtil.GameBasePath, ".minecraft", "libraries");
            var pending = new HashSet<string>(broken, StringComparer.OrdinalIgnoreCase);
            foreach (var jar in Directory.EnumerateFiles(libRoot, "*.jar", SearchOption.AllDirectories))
            {
                if (pending.Count == 0) break;
                if (!jar.Contains("natives", StringComparison.OrdinalIgnoreCase)
                    && !jar.Contains("jna", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using var z = System.IO.Compression.ZipFile.OpenRead(jar);
                    foreach (var entry in z.Entries)
                    {
                        var name = Path.GetFileName(entry.FullName);
                        if (!pending.Contains(name)) continue;
                        // 只要有 windows/x64 版本，就不要 32 位 / arm64 的
                        if (entry.FullName.Contains("x86/") || entry.FullName.Contains("arm64", StringComparison.OrdinalIgnoreCase)) continue;
                        if (entry.Length == 0) continue;
                        System.IO.Compression.ZipFileExtensions.ExtractToFile(entry, Path.Combine(nativeDir, name), true);
                        pending.Remove(name);
                        Log.Information("已从 {Jar} 修复 {Dll}", Path.GetFileName(jar), name);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "读取 {Jar} 失败", jar);
                }
            }
            // 实在修不出来的 0 字节 dll 不要留着：留着 JVM 加载时是硬失败，删掉后 JNA/LWJGL
            // 下一次会从 jar 里重新解压到临时目录，反而能正常跑。
            foreach (var name in pending)
            {
                try
                {
                    var p = Path.Combine(nativeDir, name);
                    if (File.Exists(p) && new FileInfo(p).Length == 0)
                    {
                        File.Delete(p);
                        Log.Warning("运行库 {Dll} 无法从 jar 修复，已删除 0 字节副本（交给运行时重新解压）", name);
                    }
                }
                catch { }
            }
            if (pending.Count > 0) Log.Warning("以下运行库未能从 jar 修复: {Files}", string.Join(", ", pending));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "修复 natives 失败");
        }
    }

    /// <summary>网易核心库里的 FancyModLoader 是否已经装好（用它里面的 com.netease.mc 类判断）。</summary>
    static bool IsCoreLoaderInstalled(string versionName)
    {
        try
        {
            var loaderRoot = Path.Combine(PathUtil.GameBasePath, ".minecraft", "libraries", "net", "neoforged", "fancymodloader", "loader");
            if (!Directory.Exists(loaderRoot)) return false;
            foreach (var jar in Directory.EnumerateFiles(loaderRoot, "loader-*.jar", SearchOption.AllDirectories))
            {
                try
                {
                    using var z = System.IO.Compression.ZipFile.OpenRead(jar);
                    if (z.GetEntry("com/netease/mc/mod/network/message/reply/MessageReply.class") != null) return true;
                }
                catch { }
            }
        }
        catch { }
        return false;
    }

    static async Task TryInstallCoreLibsAsync(EntityCoreLibResponse data, string versionName,
        IProgress<string>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(data.CoreLibUrl)) return;
        var libsDir = Path.Combine(PathUtil.CachePath, versionName + "_libs");
        var archive = Path.Combine(PathUtil.CachePath, versionName + "_Lib.7z");
        try
        {
            progress?.Report("正在下载客户端核心库...");
            await DownloadAsync(data.CoreLibUrl, archive, data.CoreLibSize, "核心库", progress, ct);
            if (!string.IsNullOrWhiteSpace(data.CoreLibMd5))
            {
                var md5 = ComputeMd5(archive);
                if (!string.Equals(md5, data.CoreLibMd5, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(archive);
                    Log.Error("核心库 MD5 不匹配，跳过");
                    return;
                }
            }
            TryDeleteDirectory(libsDir);
            Directory.CreateDirectory(libsDir);
            await CompressionUtil.Extract7ZAsync(archive, libsDir, null);
            TryDelete(archive);

            var verDir = VersionDir(versionName);
            Directory.CreateDirectory(verDir);
            var mcDir = Path.Combine(PathUtil.GameBasePath, ".minecraft");
            foreach (var file in Directory.EnumerateFiles(libsDir, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                if (name.Equals(versionName + ".json", StringComparison.OrdinalIgnoreCase)
                    || name.Equals(versionName + ".jar", StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(file, Path.Combine(verDir, name), true);
                    continue;
                }
                // 网易版 FancyModLoader：替换游戏 classpath 上的 loader-<ver>.jar
                if (name.StartsWith("loader-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                {
                    var ver = Path.GetFileNameWithoutExtension(name).Substring("loader-".Length);
                    var target = Path.Combine(mcDir, "libraries", "net", "neoforged", "fancymodloader", "loader", ver, "loader-" + ver + ".jar");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(file, target, true);
                    Log.Information("已安装网易版 loader: {Target}", target);
                    continue;
                }
                // 其余（modlauncher / launchwrapper / forge / MercuriusUpdater）按 SDK 的规则落位
                if (name.StartsWith("modlauncher-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var sub in new[] { "9.1.0", "10.0.9", "10.2.1" })
                    {
                        if (!name.Contains(sub)) continue;
                        var dir = sub == "10.2.1"
                            ? Path.Combine(mcDir, "libraries", "net", "minecraftforge", "modlauncher", sub)
                            : Path.Combine(mcDir, "libraries", "cpw", "mods", "modlauncher", sub);
                        Directory.CreateDirectory(dir);
                        File.Copy(file, Path.Combine(dir, name), true);
                    }
                }
            }
            TryDeleteDirectory(libsDir);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "安装核心库失败");
        }
    }

    /// <summary>客户端 json 里声明的 Java 大版本（1.21.11 是 21，1.16~1.20 是 17，老版本是 8）。</summary>
    public static int GetRequiredJavaMajor(string versionName)
    {
        try
        {
            var jsonPath = Path.Combine(VersionDir(versionName), versionName + ".json");
            if (!File.Exists(jsonPath)) return 21;
            var cfg = JsonNode.Parse(File.ReadAllText(jsonPath));
            var major = cfg?["javaVersion"]?["majorVersion"]?.GetValue<int>();
            return major is > 0 ? major!.Value : 21;
        }
        catch { return 21; }
    }

    static string JavaDir(int major) => Path.Combine(PathUtil.JavaPath, "jdk" + major);

    public static bool IsJavaReady(int major) =>
        File.Exists(Path.Combine(JavaDir(major), "bin", "javaw.exe"));

    /// <summary>一个整合包一个 JVM 目录，里面只放一条 java.txt 记录这个包绑定的 javaw.exe。</summary>
    static string VersionJavaDir(string versionName)
    {
        var safe = new string(versionName.Select(ch =>
            Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray());
        return Path.Combine(PathUtil.JavaPath, "v_" + safe);
    }

    static string VersionJavaNote(string versionName) => Path.Combine(VersionJavaDir(versionName), "java.txt");

    static string? ReadJavaNote(string versionName)
    {
        try
        {
            var note = VersionJavaNote(versionName);
            if (!File.Exists(note)) return null;
            var exe = File.ReadAllText(note).Trim();
            return exe.Length > 0 && File.Exists(exe) ? exe : null;
        }
        catch { return null; }
    }

    /// <summary>把这版整合包绑定到某个 javaw.exe，之后这个包就一直用它。</summary>
    static void BindJava(string versionName, string javaExe)
    {
        try
        {
            Directory.CreateDirectory(VersionJavaDir(versionName));
            File.WriteAllText(VersionJavaNote(versionName), javaExe);
        }
        catch (Exception ex) { Log.Warning(ex, "记录整合包 Java 绑定失败"); }
    }

    /// <summary>
    /// 官方启动器给客户端配的 Java。官方把结论写在 %LOCALAPPDATA%\Netease\MCLauncher\dump\*\metadata.log
    /// 的 java_path 字段（实测 1.21.11 → D:\MCLDownload\ext\jre-v64-220420\jdk22\bin\javaw.exe），
    /// JRE 本体放在 &lt;客户端根&gt;\ext\jre-*\jdkNN 下。官方那一版带着配套的加固认证库，
    /// 标准 OpenJDK 21 即使把 libenvsdk/libcrypto 全补齐也过不了自检（实测 7 秒 0xC0000005），
    /// 所以只要官方配置过，就照抄官方那一版，不要自己换。
    /// </summary>
    public static string? FindOfficialJavaExe()
    {
        // 诊断开关：模拟「机器上没装过官方启动器」，用来验证随包 runtime-jre 的兜底是否生效
        if (Environment.GetEnvironmentVariable("RUNNEL_NO_OFFICIAL_JAVA") == "1") return null;

        var forced = Environment.GetEnvironmentVariable("RUNNEL_OFFICIAL_JAVA");
        if (!string.IsNullOrWhiteSpace(forced))
        {
            var exe = forced.EndsWith("javaw.exe", StringComparison.OrdinalIgnoreCase)
                ? forced
                : Path.Combine(forced, "bin", "javaw.exe");
            if (File.Exists(exe)) return exe;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var root in new[]
                 {
                     Path.Combine(localAppData, "Netease", "MCLauncher", "dump"),
                     Path.Combine(localAppData, "netease", "MCLauncher", "dump")
                 })
        {
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> metas;
            try { metas = Directory.EnumerateFiles(root, "metadata.log", SearchOption.AllDirectories); }
            catch { continue; }
            foreach (var meta in metas.OrderByDescending(f => { try { return File.GetLastWriteTimeUtc(f); } catch { return DateTime.MinValue; } }))
            {
                try
                {
                    var m = System.Text.RegularExpressions.Regex.Match(
                        File.ReadAllText(meta), "\"java_path\"\\s*:\\s*\"([^\"]+)\"");
                    if (!m.Success) continue;
                    var exe = m.Groups[1].Value.Replace("\\\\", "\\");
                    if (File.Exists(exe)) return exe;
                }
                catch { }
            }
        }

        // metadata.log 没有（官方启动器没跑过）时，退而在常见客户端根下按目录布局找同款 JRE：
        // <根>\ext\jre-*\jdkNN\bin\javaw.exe，取 major 不低于所需值的最高一版。
        return FindJavaInOfficialExt(21);
    }

    /// <summary>在 &lt;根&gt;\ext\jre-*\jdkNN 里找不低于 major 的 JRE（官方布局）。</summary>
    static string? FindJavaInOfficialExt(int major)
    {
        var roots = new List<string>();
        var envRoot = Environment.GetEnvironmentVariable("MCLDownload");
        if (!string.IsNullOrWhiteSpace(envRoot)) roots.Add(envRoot);
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                roots.Add(Path.Combine(drive.RootDirectory.FullName, "MCLDownload"));
            }
            catch { }
        }

        string? best = null;
        var bestMajor = int.MaxValue;
        foreach (var root in roots)
        {
            var ext = Path.Combine(root, "ext");
            if (!Directory.Exists(ext)) continue;
            IEnumerable<string> jreDirs;
            try { jreDirs = Directory.EnumerateDirectories(ext, "jre-*"); }
            catch { continue; }
            foreach (var jre in jreDirs)
            {
                IEnumerable<string> jdkDirs;
                try { jdkDirs = Directory.EnumerateDirectories(jre, "jdk*"); }
                catch { continue; }
                foreach (var jdk in jdkDirs)
                {
                    var name = Path.GetFileName(jdk);
                    if (!int.TryParse(name.AsSpan(3), out var n)) continue;
                    var exe = Path.Combine(jdk, "bin", "javaw.exe");
                    if (!File.Exists(exe)) continue;
                    if (n >= major && (best == null || n < bestMajor || (n == bestMajor && jre.CompareTo(best) > 0)))
                    {
                        best = exe; bestMajor = n;
                    }
                }
            }
            if (best != null) break;
        }
        return best;
    }

    /// <summary>
    /// 随包的官方 JRE：发布目录里的 runtime-jre\jdkNN（打包时从官方 ext\jre-*\jdkNN 原样复制过来的）。
    /// 给没装官方启动器的机器用 —— 只有官方那一版 JRE 带配套的加固认证库，标准 OpenJDK 过不了自检。
    /// </summary>
    public static string? FindBundledJavaExe()
    {
        var baseDir = Path.GetDirectoryName(Environment.ProcessPath);
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(baseDir)) roots.Add(Path.Combine(baseDir, "runtime-jre"));
        roots.Add(Path.Combine(AppContext.BaseDirectory, "runtime-jre"));
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;
            var candidates = new List<(int Major, string Exe)>();
            foreach (var dir in Directory.EnumerateDirectories(root, "jdk*"))
            {
                var exe = Path.Combine(dir, "bin", "javaw.exe");
                if (!File.Exists(exe)) continue;
                var name = Path.GetFileName(dir);
                candidates.Add((int.TryParse(name.AsSpan(3), out var n) ? n : 0, exe));
            }
            var best = candidates.OrderByDescending(c => c.Major).FirstOrDefault();
            if (best.Exe != null) return best.Exe;
        }
        return null;
    }

    /// <summary>
    /// 这版整合包实际要用的 javaw.exe：诊断覆盖 &gt; 本包已绑定的 Java &gt; 官方已配置的 Java
    /// &gt; 随包官方 JRE &gt; 自带 jdkNN。
    /// </summary>
    public static string ResolveJavaExe(string versionName, int major)
    {
        var home = Environment.GetEnvironmentVariable("RUNNEL_JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(home))
        {
            var exe = Path.Combine(home, "bin", "javaw.exe");
            if (File.Exists(exe)) return exe;
        }
        var bound = ReadJavaNote(versionName);
        if (bound != null) return bound;
        var official = FindOfficialJavaExe();
        if (official != null) return official;
        var bundled = FindBundledJavaExe();
        if (bundled != null) return bundled;
        return Path.Combine(JavaDir(major), "bin", "javaw.exe");
    }

    /// <summary>确保客户端需要的 Java 运行时就绪：优先复用系统已装的同大版本 JDK，否则从镜像下载。</summary>
    public static async Task<Result> EnsureJavaAsync(string versionName, IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var major = GetRequiredJavaMajor(versionName);
        try
        {
            PathUtil.EnsureDirectoriesExist();

            // 1) 这个整合包已经绑定过 Java 且文件还在 → 直接复用，保证「一个包一个 Java」不变。
            if (ReadJavaNote(versionName) is { } bound)
            {
                Log.Information("复用整合包已绑定的 Java: {Version} -> {Exe}", versionName, bound);
                progress?.Report("Java 已就绪");
                return new Result { Success = true, Message = "Java 已就绪" };
            }

            // 2) 官方启动器给这版配过 Java（metadata.log 的 java_path）→ 照抄官方那一版。
            //    官方 JRE 自带配套的加固认证库；自带的标准 OpenJDK 21 即使补齐依赖也过不了自检。
            if (FindOfficialJavaExe() is { } official)
            {
                BindJava(versionName, official);
                Log.Information("复用官方启动器配置的 Java: {Version} -> {Exe}", versionName, official);
                progress?.Report("已复用官方配置的 Java");
                return new Result { Success = true, Message = "Java 已就绪" };
            }

            // 3) 随包的官方 JRE（发布目录 runtime-jre\jdkNN，从官方 ext 原样复制）。
            if (FindBundledJavaExe() is { } bundled)
            {
                BindJava(versionName, bundled);
                Log.Information("复用随包官方 JRE: {Version} -> {Exe}", versionName, bundled);
                progress?.Report("已复用随包官方 JRE");
                return new Result { Success = true, Message = "Java 已就绪" };
            }

            // 4) 自带 jdkNN。
            if (IsJavaReady(major))
            {
                BindJava(versionName, Path.Combine(JavaDir(major), "bin", "javaw.exe"));
                return new Result { Success = true, Message = "Java 已就绪" };
            }

            foreach (var candidate in FindSystemJdk(major))
            {
                try
                {
                    var target = JavaDir(major);
                    if (Directory.Exists(target)) TryDeleteDirectory(target);
                    CopyDirectory(candidate, target, skipMods: false);
                    if (IsJavaReady(major))
                    {
                        BindJava(versionName, Path.Combine(JavaDir(major), "bin", "javaw.exe"));
                        progress?.Report($"已复用系统安装的 JDK {major}");
                        Log.Information("复用系统 JDK{major}: {Path}", major, candidate);
                        return new Result { Success = true, Message = "Java 已就绪" };
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "复制系统 JDK 失败: {Path}", candidate);
                }
            }

            progress?.Report($"正在查询 Java {major} 下载地址...");
            var url = await ResolveJdkUrlAsync(major, ct);
            if (string.IsNullOrWhiteSpace(url))
                return new Result { Success = false, Message = $"无法获取 Java {major} 的下载地址，请检查网络" };

            Log.Information("JDK 下载地址: {Url}", url);
            progress?.Report($"正在下载 Java {major} 运行时... URL={url}");
            var zip = Path.Combine(PathUtil.JavaPath, "jdk" + major + ".zip");
            await DownloadAsync(url, zip, 0, $"Java {major}", progress, ct);
            progress?.Report($"正在解压 Java {major}...");
            var tmp = Path.Combine(PathUtil.JavaPath, "jdk" + major + "_tmp");
            TryDeleteDirectory(tmp);
            Directory.CreateDirectory(tmp);
            await CompressionUtil.Extract7ZAsync(zip, tmp, null);
            TryDelete(zip);

            var inner = Directory.EnumerateDirectories(tmp).FirstOrDefault();
            var dest = JavaDir(major);
            if (Directory.Exists(dest)) TryDeleteDirectory(dest);
            if (inner != null && File.Exists(Path.Combine(inner, "bin", "javaw.exe")))
                Directory.Move(inner, dest);
            else
                Directory.Move(tmp, dest);
            TryDeleteDirectory(tmp);

            if (!IsJavaReady(major))
                return new Result { Success = false, Message = $"Java {major} 安装失败，请重试" };

            BindJava(versionName, Path.Combine(JavaDir(major), "bin", "javaw.exe"));
            progress?.Report($"Java {major} 已就绪");
            return new Result { Success = true, Message = "Java 已就绪" };
        }
        catch (OperationCanceledException)
        {
            return new Result { Success = false, Message = "已取消" };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "准备 Java 运行环境失败");
            return new Result { Success = false, Message = "准备 Java 运行环境失败：" + ex };
        }
    }

    /// <summary>从清华 Adoptium 镜像目录里取最新的 Windows x64 JDK 压缩包。</summary>
    static async Task<string?> ResolveJdkUrlAsync(int major, CancellationToken ct)
    {
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        // 华为云 OpenJDK 镜像实测可直连（清华 Adoptium 的 zip 直链会 403）
        const string hwRoot = "https://mirrors.huaweicloud.com/openjdk/";
        try
        {
            var html = await http.GetStringAsync(hwRoot, ct);
            var versions = System.Text.RegularExpressions.Regex.Matches(html, "href=\"(\\d+(?:\\.\\d+)*)/\"")
                .Select(m => m.Groups[1].Value)
                .Where(v => v == major.ToString() || v.StartsWith(major + ".", StringComparison.Ordinal))
                .ToList();
            Version Parse(string v)
            {
                var parts = v.Split('.').Select(x => int.TryParse(x, out var n) ? n : 0).ToList();
                while (parts.Count < 4) parts.Add(0);
                return new Version(parts[0], parts[1], parts[2], parts[3]);
            }
            var best = versions.OrderByDescending(Parse).FirstOrDefault();
            if (best != null)
            {
                // 华为云对 HEAD 不友好（会 403），这里只做 Range GET 探测首字节
                var url = $"{hwRoot}{best}/openjdk-{best}_windows-x64_bin.zip";
                using var probe = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
                probe.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                var resp = await http.SendAsync(probe, ct);
                if (resp.IsSuccessStatusCode) return url;
                Log.Warning("华为云 JDK 地址不可用: {Url} ({Code})", url, (int)resp.StatusCode);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "查询华为云 JDK 镜像失败");
        }

        var dir = $"{JdkMirrorRoot}/{major}/jdk/x64/windows/";
        try
        {
            var html = await http.GetStringAsync(dir, ct);
            var match = System.Text.RegularExpressions.Regex.Match(html, "href=\"(OpenJDK" + major + "U-jdk_x64_windows_hotspot_[^\"]+\\.zip)\"");
            if (match.Success) return dir + match.Groups[1].Value;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "查询清华 JDK 镜像失败");
        }
        return null;
    }


    static IEnumerable<string> FindSystemJdk(int major)
    {
        var roots = new[]
        {
            @"C:\Program Files\Eclipse Adoptium",
            @"C:\Program Files\Java",
            @"C:\Program Files\Microsoft",
            @"C:\Program Files\Zulu",
            @"C:\Program Files\BellSoft"
        };
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (!System.Text.RegularExpressions.Regex.IsMatch(name, "(^|[^0-9])" + major + "([^0-9]|$)")) continue;
                if (File.Exists(Path.Combine(dir, "bin", "javaw.exe"))) yield return dir;
            }
        }
    }

    /// <summary>
    /// 启动客户端并连接到指定地址（通常传 RunNEL 本地拦截器的 127.0.0.1:端口）。
    /// </summary>
    public static async Task<Result> LaunchAsync(string userId, string userToken, string roleName,
        string serverId, string versionName, int versionCode, string serverIp, int serverPort,
        int maxMemory, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        try
        {
            // 诊断开关：RUNNEL_OFFICIAL_DIR 指向一份官方客户端目录时，直接把它当成 base + gameDir 使用，
            // 用来区分「我们的文件布局/路径」与「启动参数、父进程」这两类差异。
            var officialDir = Environment.GetEnvironmentVariable("RUNNEL_OFFICIAL_DIR");
            bool useOfficial = !string.IsNullOrWhiteSpace(officialDir) && Directory.Exists(officialDir);

            if (!useOfficial && !IsClientInstalled(versionName))
                return new Result { Success = false, Message = $"客户端 {versionName} 尚未安装" };
            var javaMajor = useOfficial ? 21 : GetRequiredJavaMajor(versionName);
            // 智能选 Java：同一套参数下用官方配的 jdk22 能进服，用自带标准 OpenJDK 21 会被静默杀，
            // 所以按「诊断覆盖 > 本包已绑定 > 官方已配 > 自带 jdkNN」解析，一包一 Java。
            var javaExe = ResolveJavaExe(versionName, javaMajor);
            if (!File.Exists(javaExe))
                return new Result { Success = false, Message = $"Java 尚未就绪：{javaExe}" };

            progress?.Report("正在准备游戏目录...");
            string runtimeDir, runtimeMc, mcDir, verDir;
            if (useOfficial)
            {
                mcDir = officialDir!;
                runtimeDir = officialDir!;
                runtimeMc = officialDir!;
                verDir = Path.Combine(officialDir!, "versions", versionName);
                Log.Warning("诊断: 以官方客户端目录作为 base+gameDir 启动: {Dir}", officialDir);
            }
            else
            {
                runtimeDir = Path.Combine(PathUtil.GamePath, "Runtime", serverId + "-" + roleName);
                runtimeMc = Path.Combine(runtimeDir, ".minecraft");
                PrepareRuntime(serverId, runtimeDir, runtimeMc);

                mcDir = Path.Combine(PathUtil.GameBasePath, ".minecraft");
                verDir = VersionDir(versionName);
            }
            var jsonPath = Path.Combine(verDir, versionName + ".json");
            var cfg = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath, ct))!;

            var jvmArgs = cfg["jvm_arguments"]?.GetValue<string>();
            var gameArgs = cfg["parameter_arguments"]?.GetValue<string>();
            var mainClass = cfg["mainClass"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(jvmArgs) || string.IsNullOrWhiteSpace(gameArgs) || string.IsNullOrWhiteSpace(mainClass))
                return new Result { Success = false, Message = $"客户端 {versionName} 的启动配置不受支持（缺少 jvm_arguments/parameter_arguments）" };

            // 官方启动器用的是 5 位随机端口（实测 11709 / 9942），这里对齐
            int socketPort = NetworkUtil.GetAvailablePort(10000 + Random.Shared.Next(0, 8000));
            int rpcPort = NetworkUtil.GetAvailablePort(11413);
            if (socketPort <= 0) socketPort = 9876;
            if (rpcPort <= 0) rpcPort = 11413;
            // 诊断开关：分别关掉 launcher RPC 端口与认证 socket，用来看 0xC0000005 是谁引起的
            if (Environment.GetEnvironmentVariable("RUNNEL_RPC_OFF") == "1") rpcPort = 1;
            bool authOff = Environment.GetEnvironmentVariable("RUNNEL_AUTH_OFF") == "1";
            bool rpcOff = Environment.GetEnvironmentVariable("RUNNEL_RPC_OFF") == "1";

            var skip32 = new Skip32Cipher("SaintSteve"u8.ToArray());
            var uuid = skip32.GenerateRoleUuid(roleName, Convert.ToUInt32(userId));
            var encToken = TokenUtil.GenerateEncryptToken(userToken);
            var protocolVersion = AppState.X19.MPay.GameVersion;

            // 诊断开关：RUNNEL_RELATIVE=1 且 base==gameDir 时，完全照官方启动器的形状走——
            // CWD = 客户端目录、jvm/game 参数里保留相对路径、--gameDir .（官方 dump 里就是这么写的）。
            bool relativeMode = Environment.GetEnvironmentVariable("RUNNEL_RELATIVE") == "1"
                && string.Equals(runtimeMc.TrimEnd('\\'), mcDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            var jvm = (relativeMode ? jvmArgs : PrefixPaths(jvmArgs, mcDir))
                .Replace("-Xmx2G", string.Empty)
                .Trim();
            var args = relativeMode
                ? BuildGameArgsRelative(gameArgs, roleName, uuid, versionName)
                : BuildGameArgs(gameArgs, mcDir, runtimeMc, roleName, uuid, versionName);
            // 网易 mod 的 native 认证库靠 -Druntime_path 定位（Library.LoadLibrary 读这个属性），
            // 客户端自带 json 里没有，缺了会 "LoadLibrary runtime_path not defined" → Invalid session
            var nativesDir = Path.Combine(verDir, "natives-windows-x86_64");
            var neteaseRuntime = Path.Combine(nativesDir, "runtime");
            // 注意：1.21.11.json 的 jvm_arguments 尾部已经带了主类 net.neoforged.fml.startup.Client，
            // 之后再追加的任何 -D 都会被 JVM 当成程序参数丢掉，所以 JVM 参数必须放在最前面。
            var cmd = new StringBuilder()
                .Append($"-DlauncherControlPort={socketPort} -DlauncherGameId={serverId} -DuserId={userId} -DToken={encToken} -DServer=RELEASE ")
                .Append($"-Djava.library.path={nativesDir} ");
            // 网易认证 native 库（WinLicense 保护）能加载、preInit 也成功，但随后 JVM 会被反调试
            // 直接打掉（退出码 0xC0000005），暂不默认开启，留个开关方便继续排查。
            if (UseNeteaseNativeAuth)
                cmd.Append($"-Druntime_path={neteaseRuntime} ");
            // 诊断开关：关掉 FML 的早期加载窗口（fmlearlywindow）。开了网易 native 后进程正好死在
            // 这个阶段（"Loading ImmediateWindowProvider fmlearlywindow" 之后约 0.8s）。
            if (Environment.GetEnvironmentVariable("RUNNEL_NO_EARLYWIN") == "1")
                cmd.Append("-Dfml.earlyprogresswindow=false ");
            // 诊断开关：追加任意 JVM 参数（例如 -XX:ErrorFile=... 用来确认进程是被 AV 打掉还是被 TerminateProcess）
            var jvmExtra = Environment.GetEnvironmentVariable("RUNNEL_JVM_EXTRA");
            if (!string.IsNullOrWhiteSpace(jvmExtra))
                cmd.Append(jvmExtra).Append(' ');
            // 诊断开关：对齐官方 -Xmx（实测 2021M），也允许显式去掉 -Xmn
            var xmxOverride = Environment.GetEnvironmentVariable("RUNNEL_XMX");
            var xmxValue = int.TryParse(xmxOverride, out var xmxParsed) ? xmxParsed : ResolveXmxMb(maxMemory);
            var xmnPart = Environment.GetEnvironmentVariable("RUNNEL_NO_XMN") == "1" ? " " : " -Xmn128M";
            cmd.Append($"-Xmx{xmxValue}M{xmnPart} ")
                .Append(jvm).Append(' ')
                .Append(mainClass).Append(' ')
                .Append(args)
                .Append(" --userProperties ").Append(BuildUserProperties(userId, rpcPort, protocolVersion))
                .Append(" --userPropertiesEx ").Append(BuildUserPropertiesEx(protocolVersion))
                .Append(" --server ").Append(serverIp)
                .Append(" --port ").Append(serverPort)
                .ToString();

            // 认证 socket：游戏里的网易 mod 靠它换登录态
            var mods = LoadModsList(serverId);
            var auth = new AuthLibProtocol(IPAddress.Loopback, socketPort, JsonSerializer.Serialize(mods), versionName, userToken);
            if (!authOff) auth.Start();
            else Log.Warning("诊断: 已跳过 AuthLibProtocol 监听");
            var skinDir = Path.Combine(PathUtil.CachePath, "Skins");
            Directory.CreateDirectory(skinDir);
            GameRpcService? rpc = null;
            if (!rpcOff)
            {
                rpc = new GameRpcService(rpcPort, serverIp, serverPort.ToString(), roleName, userId, userToken,
                    (EnumGameVersion)(uint)versionCode);
                rpc.Connect(skinDir, AppState.X19.GetSkinListInGame, AppState.X19.GetNetGameComponentDownloadList);
            }
            else Log.Warning("诊断: 已跳过 GameRpcService");
            lock (Sync)
            {
                KeepAlive.Add(() => auth.Dispose());
                if (rpc != null) KeepAlive.Add(() => { try { rpc.CloseControlConnection(); } catch { } });
            }

            Log.Information("启动客户端: {Java} 版本={Version} 角色={Role} 服务器={Ip}:{Port} 工作目录={Work}",
                javaExe, versionName, roleName, serverIp, serverPort, runtimeMc);
            progress?.Report("正在启动游戏...");

            var psi = new ProcessStartInfo(javaExe, cmd.ToString())
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = relativeMode ? mcDir : runtimeMc,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            // 网易认证库是 WinLicense 保护的 dll，加载时只差一个同目录依赖 libenvsdk.dll（实测
            // "Can't find dependent libraries"）。JVM 的 System.load 不搜 dll 所在目录，所以把依赖
            // 单独放进一个空目录再塞进子进程 PATH —— 不能直接加 runtime 目录，那里面有改名成
            // api-ms-win-*/ucrtbase 的壳文件，会让 JVM 加载到错版本直接 0xC0000005 崩掉。
            if (UseNeteaseNativeAuth && Directory.Exists(neteaseRuntime))
            {
                var depDir = Path.Combine(PathUtil.CachePath, "NeteaseRuntimeDeps");
                Directory.CreateDirectory(depDir);
                foreach (var dep in new[] { "libenvsdk.dll" })
                {
                    var s = Path.Combine(neteaseRuntime, dep);
                    var t = Path.Combine(depDir, dep);
                    if (File.Exists(s) && (!File.Exists(t) || new FileInfo(t).Length != new FileInfo(s).Length))
                        File.Copy(s, t, true);
                }
                var oldPath = psi.Environment.TryGetValue("PATH", out var v) ? v : Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                psi.Environment["PATH"] = depDir + ";" + oldPath;
            }
            // 调试钩子：RUNNEL_DBGHOST_DLL 指向 dbghost.dll 时，游戏仍按正常方式启动，
            // 随后让 dbghost 以调试器身份 attach 上去，抓 0xC0000005 到底是异常还是 ExitProcess。
            var dbghostDll = Environment.GetEnvironmentVariable("RUNNEL_DBGHOST_DLL");

            var parentStub = ParentProcessLauncher.ResolveStub();
            Process? process = null;
            if (parentStub != null)
            {
                // 原生 CreateProcessW 路径拿不到管道，所以这条路上没有 stdout/stderr 转发
                psi.RedirectStandardOutput = false;
                psi.RedirectStandardError = false;
                try
                {
                    process = ParentProcessLauncher.Start(psi, parentStub);
                }
                catch (Exception ex)
                {
                    Log.Warning("父进程伪装启动失败，回退普通启动: {Msg}", ex.Message);
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                }
            }
            process ??= Process.Start(psi);
            if (process == null)
                return new Result { Success = false, Message = "游戏进程启动失败" };

            if (!string.IsNullOrWhiteSpace(dbghostDll) && File.Exists(dbghostDll))
            {
                try
                {
                    var dbgLog = Path.Combine(PathUtil.CachePath, "dbghost.log");
                    Log.Information("附加调试宿主: {Dbg} pid={Pid} 日志={Log}", dbghostDll, process.Id, dbgLog);
                    Process.Start(new ProcessStartInfo(
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"),
                        $"\"{dbghostDll}\" --pid {process.Id} --log \"{dbgLog}\" --hook-exit 1")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                }
                catch (Exception ex) { Log.Warning("启动调试宿主失败: {Msg}", ex.Message); }
            }

            process.EnableRaisingEvents = true;
            if (psi.RedirectStandardOutput)
                process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log.Debug("[游戏] {Line}", e.Data); };
            if (psi.RedirectStandardError)
                process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log.Warning("[游戏错误] {Line}", e.Data); };
            if (psi.RedirectStandardOutput) process.BeginOutputReadLine();
            if (psi.RedirectStandardError) process.BeginErrorReadLine();
            process.Exited += (_, _) =>
            {
                Log.Information("游戏进程已退出: pid={Pid}, code={Code}", process.Id, SafeExitCode(process));
                ParentProcessLauncher.Release(process.Id);
                lock (Sync)
                {
                    foreach (var d in KeepAlive) { try { d(); } catch { } }
                    KeepAlive.Clear();
                }
            };
            _game = process;

            // 等两秒：java 参数写错会立刻退出，这里能第一时间报出来
            await Task.Delay(2500, ct);
            if (process.HasExited)
            {
                Log.Error("游戏进程立即退出，退出码 {Code}", SafeExitCode(process));
                ParentProcessLauncher.Release(process.Id);
                lock (Sync)
                {
                    foreach (var d in KeepAlive) { try { d(); } catch { } }
                    KeepAlive.Clear();
                }
                return new Result { Success = false, Message = $"游戏启动后立即退出（退出码 {SafeExitCode(process)}），详情见日志" };
            }

            Log.Information("游戏已启动: pid={Pid}", process.Id);
            return new Result { Success = true, Message = "游戏已启动", Pid = process.Id };
        }
        catch (OperationCanceledException)
        {
            return new Result { Success = false, Message = "已取消" };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "启动游戏失败");
            return new Result { Success = false, Message = "启动游戏失败：" + ex.Message };
        }
    }

    /// <summary>
    /// UI 直接用的一步到位入口：按账号/服务器自己查出游戏版本 → 装客户端和 Java → 启动游戏并连到给定地址。
    /// </summary>
    public static async Task<Result> LaunchForAccountAsync(string accountId, string serverId, string serverName,
        string roleName, string serverIp, int serverPort, int maxMemory = 0,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        try
        {
            var user = RunNEL.Manager.UserManager.Instance.GetAvailableUser(accountId);
            if (user == null) return new Result { Success = false, Message = "账号未激活，请先到「账号」页激活" };

            progress?.Report("正在获取服务器版本...");
            var detail = await Task.Run(() => AppState.X19.QueryNetGameDetailById(user.UserId, user.AccessToken, serverId), ct);
            var version = detail?.Data?.McVersionList?.FirstOrDefault()?.Name;
            if (string.IsNullOrWhiteSpace(version))
                return new Result { Success = false, Message = "服务器未返回游戏版本，无法启动客户端" };

            int versionCode;
            if (!RunNEL.Core.Utils.Md5Mapping.TryGetVersionCode(version, out versionCode))
            {
                var gv = GameVersionUtil.GetEnumFromGameVersion(version);
                if (gv == EnumGameVersion.NONE)
                    return new Result { Success = false, Message = $"暂不支持服务器版本 {version}" };
                versionCode = (int)(uint)gv;
            }

            var client = await EnsureClientAsync(user.UserId, user.AccessToken, version, versionCode, progress, ct);
            if (!client.Success) return client;

            var java = await EnsureJavaAsync(version, progress, ct);
            if (!java.Success) return java;

            return await LaunchAsync(user.UserId, user.AccessToken, roleName, serverId, version, versionCode,
                serverIp, serverPort, maxMemory, progress, ct);
        }
        catch (OperationCanceledException)
        {
            return new Result { Success = false, Message = "已取消" };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "启动游戏流程失败");
            return new Result { Success = false, Message = "启动游戏失败：" + ex.Message };
        }
    }

    public static bool HasRunningGame()
    {
        var p = _game;
        try { return p != null && !p.HasExited; } catch { return false; }
    }

    public static void KillGame()
    {
        var p = _game;
        try { if (p != null && !p.HasExited) p.Kill(true); } catch { }
    }

    static int SafeExitCode(Process p)
    {
        try { return p.ExitCode; } catch { return -1; }
    }

    /// <summary>
    /// 堆大小：调用方指定了就照用；没指定（&lt;=0）时按物理内存的 1/4 自动算，
    /// 上限 4096M（官方实测 2021M，这里给自己留点余量），下限 2021M（再低整合包会 OOM）。
    /// </summary>
    static int ResolveXmxMb(int requested)
    {
        if (requested > 0) return requested;
        long totalMb = 0;
        try { totalMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024; } catch { }
        if (totalMb <= 0) return 2021;
        var auto = (int)(totalMb / 4);
        if (auto < 2021) auto = 2021;
        if (auto > 4096) auto = 4096;
        Log.Information("按物理内存自动设置堆大小: 可用 {Total}MB -> -Xmx{Heap}M", totalMb, auto);
        return auto;
    }

    static void PrepareRuntime(string serverId, string runtimeDir, string runtimeMc)
    {
        Directory.CreateDirectory(runtimeMc);
        var modsDir = Path.Combine(runtimeMc, "mods");
        var packMc = Path.Combine(PathUtil.CachePath, "Game", serverId, ".minecraft");
        if (Directory.Exists(packMc))
        {
            TryDeleteDirectory(modsDir);
            Directory.CreateDirectory(modsDir);
            CopyDirectory(packMc, runtimeMc, skipMods: false);
        }
        Directory.CreateDirectory(modsDir);
        var coreMods = Path.Combine(PathUtil.GameModsPath, serverId);
        if (Directory.Exists(coreMods)) CopyDirectory(coreMods, modsDir, skipMods: false);
        // 调试开关：RUNNEL_EXCLUDE_MODS="4681...,4692..." 按文件名前缀排除模组
        var excludeMods = Environment.GetEnvironmentVariable("RUNNEL_EXCLUDE_MODS");
        if (!string.IsNullOrWhiteSpace(excludeMods))
        {
            foreach (var pre in excludeMods.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                foreach (var f in Directory.EnumerateFiles(modsDir, pre + "*.jar"))
                {
                    try { File.Delete(f); Log.Warning("按 RUNNEL_EXCLUDE_MODS 排除模组 {Name}", Path.GetFileName(f)); } catch { }
                }
            }
        }
        var customMods = PathUtil.CustomModsPath;
        if (Directory.Exists(customMods))
        {
            foreach (var f in Directory.EnumerateFiles(customMods, "*.jar"))
            {
                try { File.Copy(f, Path.Combine(modsDir, Path.GetFileName(f)), true); } catch { }
            }
        }
    }

    static EntityModsList LoadModsList(string serverId)
    {
        var list = new EntityModsList();
        var json = Path.Combine(PathUtil.CachePath, "Game", serverId, serverId + ".json");
        if (!File.Exists(json)) return list;
        try
        {
            var parsed = JsonSerializer.Deserialize<EntityModsList>(File.ReadAllText(json));
            if (parsed?.Mods != null) return parsed;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "读取整合包清单失败");
        }
        return list;
    }

    /// <summary>把 jvm 参数里的相对路径（-cp/-p 列表、natives、log4j 配置等）补成 .minecraft 下的绝对路径。</summary>
    static string PrefixPaths(string jvmArgs, string mcDir)
    {
        string Abs(string p) => Path.IsPathRooted(p) ? p : Path.Combine(mcDir, p);

        var parts = jvmArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        for (int i = 0; i < parts.Count; i++)
        {
            var cur = parts[i];
            if ((cur == "-cp" || cur == "-p") && i + 1 < parts.Count)
            {
                var items = parts[i + 1].Split(';', StringSplitOptions.RemoveEmptyEntries).Select(Abs);
                parts[i + 1] = string.Join(";", items);
                continue;
            }
            if (cur.StartsWith("-D", StringComparison.Ordinal))
            {
                var eq = cur.IndexOf('=');
                if (eq > 0)
                {
                    var key = cur[..eq];
                    var value = cur[(eq + 1)..];
                    if (key is "-Djava.library.path" or "-Djna.tmpdir" or "-Dorg.lwjgl.system.SharedLibraryExtractPath"
                        or "-Dio.netty.native.workdir" or "-Dlog4j.configurationFile" or "-Dminecraft.client.jar"
                        or "-DlibraryDirectory")
                    {
                        parts[i] = key + "=" + Abs(value);
                    }
                }
            }
        }
        return string.Join(" ", parts);
    }

    /// <summary>只替换占位符，保留 json 里的相对路径（--gameDir . / --assetsDir assets）。</summary>
    static string BuildGameArgsRelative(string gameArgs, string roleName, string uuid, string versionName)
        => gameArgs
            .Replace("${auth_player_name}", roleName)
            .Replace("${auth_uuid}", uuid)
            .Replace("${auth_access_token}", "0")


            .Replace("${version_name}", versionName);

    static string BuildGameArgs(string gameArgs, string mcDir, string runtimeMc, string roleName, string uuid, string versionName)
    {
        var assets = Path.Combine(mcDir, "assets");
        return gameArgs
            .Replace("--gameDir .", $"--gameDir \"{runtimeMc}\"")
            .Replace("--assetsDir assets", $"--assetsDir \"{assets}\"")
            .Replace("${auth_player_name}", roleName)
            .Replace("${auth_uuid}", uuid)
            .Replace("${auth_access_token}", "0")


            .Replace("${version_name}", versionName);
    }

    static string BuildUserProperties(string userId, int rpcPort, string protocolVersion)
    {
        var filterKey = RandomUtil.GetRandomString(32, "abcdefghijklmnopqrstuvwxyz");
        // 官方启动器给的是真实可写目录（AppData\Local\Netease\MCLauncher\config\fltmp）；
        // 我们原来传空串，isFilter=true 时客户端消息过滤模块没有落地目录。
        var filterPath = Environment.GetEnvironmentVariable("RUNNEL_FILTERPATH");
        if (string.IsNullOrWhiteSpace(filterPath)) filterPath = Path.Combine(PathUtil.CachePath, "fltmp");
        try { Directory.CreateDirectory(filterPath); } catch { }
        var filterPathArg = filterPath.Replace('\\', '/');
        var body = $"\\\"uid\\\":[{userId},0],\\\"gameid\\\":[{0},0],\\\"launcherport\\\":[{rpcPort},0]," +
                   $"\\\"filterkey\\\":[\\\"{filterKey}\\\",\\\"0\\\"],\\\"filterpath\\\":[\\\"{filterPathArg}\\\",\\\"0\\\"]," +
                   $"\\\"timedelta\\\":[-1,0],\\\"launchversion\\\":[\\\"{protocolVersion}\\\",\\\"0\\\"]";
        return "\"{" + body + "}\"";
    }

    static string BuildUserPropertiesEx(string protocolVersion)
    {
        var ex = new EntityUserPropertiesEx
        {
            // 客户端用 GameType==2(NetGame) 判断“这是网易账号”，否则会走官方 Mojang 认证并失败
            GameType = (int)EnumGType.NetGame,
            // 官方实测是 a50_sdk_cn（UNISDK 渠道号），我们原来写 netease
            Channel = "a50_sdk_cn",
            TimeDelta = -1,
            IsFilter = true,
            LauncherVersion = protocolVersion
        };
        return JsonSerializer.Serialize(ex);
    }

    static async Task DownloadAsync(string url, string dest, long totalBytes, string label,
        IProgress<string>? progress, CancellationToken ct)
    {
        var tmp = dest + ".part";
        TryDelete(tmp);
        using (var http = new System.Net.Http.HttpClient { Timeout = Timeout.InfiniteTimeSpan })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) RunNEL/1.0");
            using var resp = await http.GetAsync(url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var body = string.Empty;
                try { body = await resp.Content.ReadAsStringAsync(ct); if (body.Length > 200) body = body[..200]; } catch { }
                Log.Error("下载失败 {Url} => {Code}, body={Body}", url, (int)resp.StatusCode, body);
                throw new InvalidOperationException($"下载{label}失败：HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
            }
            var total = totalBytes > 0 ? totalBytes : (resp.Content.Headers.ContentLength ?? 0);
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long done = 0;
                int read;
                var last = -20;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if (total > 0)
                    {
                        var p = (int)(done * 100 / total);
                        if (p - last >= 10 || p >= 100)
                        {
                            last = p;
                            progress?.Report($"正在下载{label} {p}%");
                        }
                    }
                }
                await dst.FlushAsync(ct);
            }
        }
        TryDelete(dest);
        File.Move(tmp, dest);
    }

    static string ComputeMd5(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.MD5.HashData(fs));
    }

    static void TryWrite(string path, string content)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        catch (Exception ex) { Log.Warning(ex, "写文件失败 {Path}", path); }
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch (Exception ex) { Log.Warning(ex, "删除目录失败 {Path}", path); }
    }

    static void CopyDirectory(string source, string dest, bool skipMods)
    {
        Directory.CreateDirectory(dest);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, dir);
            if (skipMods && rel.Split(Path.DirectorySeparatorChar).Contains("mods")) continue;
            Directory.CreateDirectory(Path.Combine(dest, rel));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            if (skipMods && rel.Split(Path.DirectorySeparatorChar).Contains("mods")) continue;
            var target = Path.Combine(dest, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }
    /// <summary>诊断用：把 JDK 解析过程的结果文本吐出来。</summary>
    public static async Task<string> DiagnoseJdkAsync(int major)
    {
        var sb = new System.Text.StringBuilder();
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            var html = await http.GetStringAsync("https://mirrors.huaweicloud.com/openjdk/");
            var vers = System.Text.RegularExpressions.Regex.Matches(html, "href=\"(\\d+(?:\\.\\d+)*)/\"")
                .Select(m => m.Groups[1].Value).Where(v => v == major.ToString() || v.StartsWith(major + ".", StringComparison.Ordinal)).ToList();
            sb.AppendLine("华为云版本: " + string.Join(",", vers));
            foreach (var v in vers)
            {
                var u = $"https://mirrors.huaweicloud.com/openjdk/{v}/openjdk-{v}_windows-x64_bin.zip";
                using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, u);
                req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                try { var r = await http.SendAsync(req); sb.AppendLine($"  probe {v} => {(int)r.StatusCode}"); }
                catch (Exception ex) { sb.AppendLine($"  probe {v} => 异常 {ex.Message}"); }
            }
        }
        catch (Exception ex) { sb.AppendLine("华为云根目录异常: " + ex.Message); }
        return sb.ToString();
    }
}
