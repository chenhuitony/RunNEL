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
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Codexus.Game.Launcher.Utils;
using RunNEL.Manager;
using RunNEL.type;
using Serilog;

namespace RunNEL.Utils;

/// <summary>
/// 网络服整合包（服务器组件包）：加入服务器前先把包下好、校验、解压好，
/// 直接落在 SDK 自己用的缓存位置上（&lt;Cache&gt;\Game\&lt;serverId&gt;），
/// 这样 InstallerService.InstallGameMods 看到 &lt;serverId&gt;.MD5 与 &lt;serverId&gt;.json 就会跳过重复下载，
/// 只做「复制到实例目录」这一步，既省一次 100MB+ 下载，也不会因为下载失败卡在启动前。
/// </summary>
public static class ServerModPack
{
    public sealed class Result
    {
        public bool Success { get; init; }
        public string Message { get; init; } = string.Empty;
        public int ModCount { get; init; }
        public long DownloadedBytes { get; init; }
        public bool Skipped { get; init; }
    }

    static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    sealed class ModsInfo
    {
        [JsonPropertyName("modPath")] public string ModPath { get; set; } = string.Empty;
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("iid")] public string Iid { get; set; } = string.Empty;
        [JsonPropertyName("md5")] public string Md5 { get; set; } = string.Empty;
        [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    }

    sealed class ModsList
    {
        [JsonPropertyName("mods")] public List<ModsInfo> Mods { get; set; } = new();
    }

    public sealed class PackFile
    {
        public string Name { get; init; } = string.Empty;
        public string Url { get; init; } = string.Empty;
        /// <summary>接口原始 MD5（SDK 用它做「是否需要重新下载」的比对，必须原样保留）。</summary>
        public string RawMd5 { get; init; } = string.Empty;
        public long Size { get; init; }
        public string McVersion { get; init; } = string.Empty;
    }

    public static async Task<List<PackFile>> ListAsync(string userId, string userToken, string serverId)
    {
        return await Task.Run(() =>
        {
            var list = new List<PackFile>();
            var resp = AppState.X19.GetNetGameComponentDownloadList(userId, userToken, serverId);
            if (resp?.Data?.SubEntities == null) return list;
            foreach (var sub in resp.Data.SubEntities)
            {
                if (sub == null || string.IsNullOrWhiteSpace(sub.ResUrl)) continue;
                list.Add(new PackFile
                {
                    Name = sub.ResName ?? string.Empty,
                    Url = sub.ResUrl,
                    RawMd5 = sub.ResMd5 ?? string.Empty,
                    Size = sub.ResSize,
                    McVersion = sub.McVersionName ?? string.Empty
                });
            }
            return list;
        });
    }

    /// <summary>
    /// 确保该服务器整合包已下载 + 解压 + 生成 SDK 需要的 MD5/清单文件。
    /// 一切就绪时会直接返回，不产生任何网络请求之外的重复下载。
    /// </summary>
    public static async Task<Result> EnsureAsync(string userId, string userToken, string serverId,
        IProgress<string>? progress = null, CancellationToken ct = default, string? cachePathOverride = null)
    {
        try
        {
            PathUtil.EnsureDirectoriesExist();
            progress?.Report("正在获取服务器整合包信息...");
            var files = await ListAsync(userId, userToken, serverId);
            if (files.Count == 0)
            {
                Log.Information("服务器 {ServerId} 没有整合包，跳过", serverId);
                return new Result { Success = true, Message = "该服务器没有整合包", Skipped = true };
            }
            if (files.Count > 1)
                Log.Warning("服务器 {ServerId} 返回了 {Count} 个整合包，SDK 只认第一个，按第一个处理", serverId, files.Count);

            var pack = files[0];
            var cacheRoot = string.IsNullOrWhiteSpace(cachePathOverride) ? PathUtil.CachePath : cachePathOverride;
            var compDir = Path.Combine(cacheRoot, "Game", serverId);
            var archive = compDir + ".7z";
            var md5File = Path.Combine(compDir, serverId + ".MD5");
            var jsonFile = Path.Combine(compDir, serverId + ".json");

            // 与 SDK 完全一致的「已就绪」判定：MD5 标记内容 == 接口 ResMd5 且清单存在
            if (!string.IsNullOrEmpty(pack.RawMd5) && File.Exists(md5File) && File.Exists(jsonFile))
            {
                var recorded = (await File.ReadAllTextAsync(md5File, ct)).Trim();
                if (string.Equals(recorded, pack.RawMd5.Trim(), StringComparison.Ordinal))
                {
                    Log.Information("整合包 {Name} 已就绪（MD5 未变），跳过下载", pack.Name);
                    progress?.Report("整合包已是最新");
                    return new Result { Success = true, Message = "整合包已是最新", Skipped = true };
                }
                Log.Information("整合包 {Name} 版本变化（{Old} -> {New}），重新下载", pack.Name, recorded, pack.RawMd5);
            }

            Directory.CreateDirectory(compDir);
            var sizeText = pack.Size > 0 ? $"{pack.Size / 1024d / 1024d:N1} MB" : "未知大小";
            progress?.Report($"正在下载整合包 {pack.Name}（{sizeText}）");
            Log.Information("下载整合包 {Name} ({Size}) <- {Url}", pack.Name, sizeText, pack.Url);

            var lastPercent = -20;
            await DownloadAsync(pack.Url, archive, total =>
            {
                if (pack.Size <= 0) return;
                var p = (int)(total * 100 / pack.Size);
                if (p - lastPercent >= 20 || p >= 100)
                {
                    lastPercent = p;
                    progress?.Report($"正在下载整合包 {p}%");
                }
            }, ct);

            if (!string.IsNullOrEmpty(pack.RawMd5))
            {
                var md5 = ComputeMd5(archive);
                if (!string.Equals(md5, pack.RawMd5, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(archive);
                    Log.Error("整合包 {Name} MD5 不匹配: 期望 {Expect} 实际 {Actual}", pack.Name, pack.RawMd5, md5);
                    return new Result { Success = false, Message = "整合包下载不完整（MD5 校验失败），请重试" };
                }
                Log.Information("整合包 {Name} MD5 校验通过", pack.Name);
            }

            progress?.Report("正在解压整合包...");
            TryDeleteDirectory(compDir);
            Directory.CreateDirectory(compDir);
            try
            {
                await CompressionUtil.Extract7ZAsync(archive, compDir, null);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "解压整合包 {Name} 失败", pack.Name);
                return new Result { Success = false, Message = "解压整合包失败：" + ex.Message };
            }

            var modsDir = Path.Combine(compDir, ".minecraft", "mods");
            var mods = new ModsList();
            if (Directory.Exists(modsDir))
            {
                foreach (var path in Directory.EnumerateFiles(modsDir, "*.jar", SearchOption.TopDirectoryOnly))
                {
                    var jarName = Path.GetFileName(path);
                    mods.Mods.Add(new ModsInfo
                    {
                        ModPath = jarName,
                        Name = string.Empty,
                        Version = string.Empty,
                        Id = jarName,
                        Iid = jarName.Split('@')[0],
                        Md5 = ComputeMd5(path)
                    });
                }
            }

            // 先写清单、最后写 MD5 标记：中途崩掉时标记不存在，下次会重来一遍，不会留下半套文件
            await File.WriteAllTextAsync(jsonFile, JsonSerializer.Serialize(mods), ct);
            await File.WriteAllTextAsync(md5File, pack.RawMd5 ?? string.Empty, ct);
            TryDelete(archive);

            Log.Information("整合包 {Name} 已解压到 {Path}，mod 数 {Count}", pack.Name, compDir, mods.Mods.Count);
            progress?.Report($"整合包已就绪（{mods.Mods.Count} 个 mod）");
            return new Result
            {
                Success = true,
                Message = $"整合包已就绪（{mods.Mods.Count} 个 mod）",
                ModCount = mods.Mods.Count,
                DownloadedBytes = pack.Size
            };
        }
        catch (OperationCanceledException)
        {
            return new Result { Success = false, Message = "已取消" };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "准备整合包失败: serverId={ServerId}", serverId);
            return new Result { Success = false, Message = "准备整合包失败：" + ex.Message };
        }
    }

    /// <summary>供 UI 直接用的精简入口：按账号 ID 取当前可用 token。</summary>
    public static async Task<Result> EnsureForAccountAsync(string accountId, string serverId,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var user = UserManager.Instance.GetAvailableUser(accountId);
        if (user == null)
            return new Result { Success = false, Message = "账号未激活，请先到「账号」页激活" };
        return await EnsureAsync(user.UserId, user.AccessToken, serverId, progress, ct);
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch (Exception ex) { Log.Warning(ex, "清理目录失败 {Path}", path); }
    }

    static string ComputeMd5(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(MD5.HashData(fs));
    }

    static async Task DownloadAsync(string url, string dest, Action<long>? onProgress, CancellationToken ct)
    {
        var tmp = dest + ".part";
        TryDelete(tmp);
        using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                total += read;
                onProgress?.Invoke(total);
            }
        }
        TryDelete(dest);
        File.Move(tmp, dest);
    }
}
