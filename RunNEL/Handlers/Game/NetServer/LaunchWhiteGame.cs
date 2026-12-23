/*
<RunNEL>
Copyright (C) <2025>  <RunNEL>

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/
using System;
using System.IO;
using System.Threading.Tasks;
using Codexus.Cipher.Entities;
using Codexus.Cipher.Entities.WPFLauncher.NetGame;
using Codexus.Cipher.Entities.WPFLauncher.NetGame.Texture;
using Codexus.Cipher.Protocol;
using Codexus.Cipher.Utils;
using Codexus.Game.Launcher.Entities;
using Codexus.Game.Launcher.Services.Java;
using Codexus.Game.Launcher.Utils;
using RunNEL.Manager;
using RunNEL.Core.Utils;
using RunNEL.type;
using RunNEL.Entities.Web.NetGame;
using Serilog;

namespace RunNEL.Handlers.Game.NetServer;

public class LaunchWhiteGame
{
    private readonly IProgress<EntityProgressUpdate>? _progress;

    public LaunchWhiteGame(IProgress<EntityProgressUpdate>? progress = null)
    {
        _progress = progress;
    }

    public async Task<JoinGameResult> Execute(string accountId, string serverId, string serverName, string roleId)
    {
        if (string.IsNullOrWhiteSpace(accountId) || string.IsNullOrWhiteSpace(serverId) || string.IsNullOrWhiteSpace(roleId))
            return new JoinGameResult { Success = false, Message = "参数错误" };

        var available = UserManager.Instance.GetAvailableUser(accountId);
        if (available == null)
            return new JoinGameResult { NotLogin = true };

        try
        {
            PathUtil.EnsureDirectoriesExist();
            var wpf = AppState.X19;
            var details = wpf.QueryNetGameDetailById(available.UserId, available.AccessToken, serverId);
            var address = wpf.GetNetGameServerAddress(available.UserId, available.AccessToken, serverId);

            var serverIp = address.Data?.Ip;
            var serverPort = address.Data?.Port ?? 0;
            if (serverPort <= 0 && details.Data != null && !string.IsNullOrWhiteSpace(details.Data.ServerAddress) && details.Data.ServerPort > 0)
            {
                serverIp = details.Data.ServerAddress;
                serverPort = details.Data.ServerPort;
            }
            if (string.IsNullOrWhiteSpace(serverIp))
            {
                Log.Error("白端: 无法获取服务器地址: serverId={ServerId}", serverId);
                return new JoinGameResult { Success = false, Message = "无法获取服务器地址，服务器可能已关闭或正在维护" };
            }
            if (serverPort <= 0) serverPort = 25565;

            if (details.Data == null || details.Data.McVersionList == null || details.Data.McVersionList.Length == 0)
            {
                Log.Error("白端: 服务器未返回游戏版本: serverId={ServerId}", serverId);
                return new JoinGameResult { Success = false, Message = "服务器未返回游戏版本信息，请稍后重试" };
            }
            var version = details.Data.McVersionList[0];
            // SDK 内置启动器全靠 EnumGameVersion 的名字拼目录，1.21.8 之后网易换了命名
            // （1.21.11 + loader-10.0.36.jar），枚举里没有对应项，用它装出来的客户端一定是错的，
            // 这里直接给出明确提示，而不是崩在 SDK 深处。
            var gameVersion = GameVersionUtil.GetEnumFromGameVersion(version.Name);
            if (gameVersion == EnumGameVersion.NONE)
            {
                Log.Warning("白端: 版本 {Version} 超出内置启动器支持范围（枚举最高 1.21）", version.Name);
                return new JoinGameResult
                {
                    Success = false,
                    Message = $"内置启动器暂不支持 {version.Name}，请用官方客户端启动后连接"
                };
            }

            var versionStr = GameVersionUtil.GetGameVersionFromEnum(gameVersion);
            var jsonPath = Path.Combine(PathUtil.GameBasePath, ".minecraft", "versions", versionStr, versionStr + ".json");
            Log.Debug("白端: version.Name={Name}, gameVersion={GV}, jsonPath={Path}, exists={Exists}", 
                version.Name, gameVersion, jsonPath, File.Exists(jsonPath));

            var request = new EntityLaunchGame
            {
                GameName = serverName,
                GameId = serverId,
                RoleName = roleId,
                UserId = available.UserId,
                ClientType = EnumGameClientType.Java,
                GameType = EnumGType.ServerGame,
                GameVersionId = GameVersionConverter.Convert(gameVersion),
                GameVersion = version.Name,
                AccessToken = available.AccessToken,
                ServerIp = serverIp,
                ServerPort = serverPort,
                MaxGameMemory = 4096,
                LoadCoreMods = true
            };

            var launcher = LauncherService.CreateLauncher(request, available.AccessToken, wpf, wpf.MPay.GameVersion, _progress ?? new Progress<EntityProgressUpdate>());
            GameManager.Instance.AddLauncher(launcher);
            await InterConn.GameStart(available.UserId, available.AccessToken, serverId);

            Log.Information("白端启动中: ServerId={ServerId}, Role={Role}", serverId, roleId);
            return new JoinGameResult { Success = true, Message = "启动中" };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "白端启动失败");
            return new JoinGameResult { Success = false, Message = ex.Message };
        }
    }
}
