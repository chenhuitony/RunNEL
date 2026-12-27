/*
<RunNEL>
Copyright (C) <2025>  <RunNEL>

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/
using Codexus.OpenSDK.Entities.Yggdrasil;
using Codexus.OpenSDK.Yggdrasil;
using RunNEL.type;

namespace RunNEL.Utils;

/// <summary>
/// 把 App 启动时做的服务初始化抽成可复用的入口。
/// 拦截器拿到加密请求后会调用 Services.Yggdrasil.JoinServerAsync 完成网易消息认证，
/// 这条链路依赖 AppState.Services；测试宿主 / 命令行场景可以直接调用这里初始化，避免空引用。
/// </summary>
public static class Bootstrap
{
    public static void EnsureServices()
    {
        if (AppState.Services != null) return;
        var yggdrasil = new StandardYggdrasil(new YggdrasilData
        {
            LauncherVersion = AppState.GetLauncherVersion(),
            Channel = "netease",
            CrcSalt = string.Empty
        });
        AppState.Services = new Services(yggdrasil);
    }

    /// <summary>当前 SDK 里启动器版本号（消息认证消息需要）。</summary>
    public static string LauncherVersion() => AppState.GetLauncherVersion();

    /// <summary>进程内共享的 WPFLauncher 实例（切勿 Dispose）。</summary>
    public static Codexus.Cipher.Protocol.WPFLauncher Launcher19() => AppState.X19;

    /// <summary>
    /// 诊断用：直接拿一组参数跑一次网易消息认证（JoinServer），返回 "成功" 或失败原因。
    /// 用于定位认证服务器拒绝的具体原因（例如状态码 0x11），不影响正常流程。
    /// </summary>
    public static string ProbeJoinServer(
        string userId, string token, string gameId, string gameVersion,
        string bootstrapMd5, string datMd5, string modsJson, string serverId,
        string launcherVersion, string crcSalt, string channel = "netease")
    {
        var yggdrasil = new StandardYggdrasil(new YggdrasilData
        {
            LauncherVersion = launcherVersion,
            Channel = channel,
            CrcSalt = crcSalt
        });
        var profile = new GameProfile
        {
            GameId = gameId,
            GameVersion = gameVersion,
            BootstrapMd5 = bootstrapMd5,
            DatFileMd5 = datMd5,
            Mods = System.Text.Json.JsonSerializer.Deserialize<ModList>(modsJson) ?? new ModList(),
            User = new UserProfile { UserId = int.Parse(userId), UserToken = token }
        };
        var r = yggdrasil.JoinServerAsync(profile, serverId).GetAwaiter().GetResult();
        return r.IsSuccess ? "成功" : "失败: " + r.Error;
    }
}
