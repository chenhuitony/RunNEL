/*
<RunNEL>
Copyright (C) <2025>  <RunNEL>

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/
using System;
using System.Linq;
using RunNEL.type;
using RunNEL.Manager;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Net;
using Codexus.Cipher.Protocol;
using Codexus.Cipher.Entities.WPFLauncher.NetGame;
using Codexus.Game.Launcher.Services.Java;
using Codexus.Game.Launcher.Utils;
using Codexus.Interceptors;
using Codexus.Development.SDK.Entities;
using RunNEL.Entities.Web.NetGame;
using RunNEL.Core.Utils;
using Serilog;

namespace RunNEL.Handlers.Game.NetServer;

public class JoinGame
{
    private EntityJoinGame? _request;
    private string _lastIp = string.Empty;
    private int _lastPort;
    // StartAsync 里各条失败分支把原因写在这里，交给 Execute 返回给界面
    private string? _failMessage;

    public async Task<JoinGameResult> Execute(string accountId, string serverId, string serverName, string roleId)
    {
        new SelectAccount().Execute(accountId);
        var req = BuildRequest(serverId, serverName, roleId);
        return await Execute(req);
    }

    static EntityJoinGame BuildRequest(string serverId, string serverName, string roleId)
    {
        var req = new EntityJoinGame { ServerId = serverId, ServerName = serverName, Role = roleId, GameId = serverId };
        var set = SettingManager.Instance.Get();
        var enabled = set.Socks5Enabled;
        req.Socks5 = !enabled || string.IsNullOrWhiteSpace(set.Socks5Address)
            ? new EntitySocks5 { Address = string.Empty, Port = 0, Username = string.Empty, Password = string.Empty }
            : new EntitySocks5 { Address = set!.Socks5Address, Port = set.Socks5Port, Username = set.Socks5Username, Password = set.Socks5Password };
        return req;
    }

    public async Task<JoinGameResult> Execute(EntityJoinGame request)
    {
        _request = request;
        var serverId = _request.ServerId;
        var serverName = _request.ServerName;
        var role = _request.Role;
        var last = UserManager.Instance.GetLastAvailableUser();
        if (last == null) return new JoinGameResult { NotLogin = true };
        if (string.IsNullOrWhiteSpace(serverId) || string.IsNullOrWhiteSpace(role))
        {
            return new JoinGameResult { Success = false, Message = "参数错误" };
        }
        try
        {
            var ok = await StartAsync(serverId!, serverName, role!);
            if (!ok) return new JoinGameResult { Success = false, Message = _failMessage ?? "启动失败" };
            return new JoinGameResult { Success = true, Ip = _lastIp, Port = _lastPort };
        }
        catch (ObjectDisposedException ex)
        {
            // SDK 的静态 HttpClient 被释放后无法在本进程内恢复，只能提示重启
            Log.Error(ex, "启动失败：SDK 网络组件已被释放");
            return new JoinGameResult { Success = false, Message = "启动失败：网络组件已失效，请重启程序" };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "启动失败");
            return new JoinGameResult { Success = false, Message = _failMessage ?? "启动失败：" + ex.Message };
        }
    }

    public async Task<bool> StartAsync(string serverId, string serverName, string roleId)
    {
        _failMessage = null;
        var available = UserManager.Instance.GetLastAvailableUser();
        if (available == null) { _failMessage = "请先登录账号"; return false; }

        var roles = AppState.X19.QueryNetGameCharacters(available.UserId, available.AccessToken, serverId);
        var selected = roles.Data?.FirstOrDefault(r => r.Name == roleId);
        if (selected == null)
        {
            Log.Warning("服务器 {ServerId} 下找不到角色 {Role}，现有角色数={Count}", serverId, roleId, roles.Data?.Length ?? 0);
            _failMessage = $"该服务器下没有角色「{roleId}」，请先添加角色";
            return false;
        }

        var details = AppState.X19.QueryNetGameDetailById(available.UserId, available.AccessToken, serverId);
        var detail = details.Data;
        if (detail == null)
        {
            Log.Error("无法获取服务器详情: serverId={ServerId}", serverId);
            _failMessage = "无法获取服务器详情，请稍后重试";
            return false;
        }

        var address = AppState.X19.GetNetGameServerAddress(available.UserId, available.AccessToken, serverId);

        var serverIp = address.Data?.Ip;
        var serverPort = address.Data?.Port ?? 0;
        if (serverPort <= 0)
        {
            if (!string.IsNullOrWhiteSpace(detail.ServerAddress) && detail.ServerPort > 0)
            {
                serverIp = detail.ServerAddress;
                serverPort = detail.ServerPort;
            }
        }

        if (string.IsNullOrWhiteSpace(serverIp))
        {
            Log.Error("无法获取服务器地址: serverId={ServerId}", serverId);
            _failMessage = "无法获取服务器地址，服务器可能已关闭或正在维护";
            return false;
        }

        if (serverPort <= 0)
        {
            Log.Warning("服务器端口为 0，强制使用默认端口 25565");
            serverPort = 25565;
        }

        var versionList = detail.McVersionList;
        if (versionList == null || versionList.Length == 0)
        {
            Log.Error("服务器未返回游戏版本: serverId={ServerId}", serverId);
            _failMessage = "服务器未返回游戏版本信息，请稍后重试";
            return false;
        }
        var version = versionList[0];
        if (!Md5Mapping.TryGetMd5FromGameVersion(version.Name, out _))
        {
            Log.Error("暂不支持该服务器版本: {Version}", version.Name);
            _failMessage = $"暂不支持该服务器的游戏版本 {version.Name}";
            return false;
        }
        // 版本名 → 网易版本 ID。SDK 的 EnumGameVersion 只到 1.21，1.21.8/1.21.10/1.21.11
        // 这类新版本查出来是 NONE，但接口本身按数值走，算出 ID 强转枚举即可。
        var gameVersion = Md5Mapping.TryGetVersionCode(version.Name, out var versionCode)
            ? (EnumGameVersion)(uint)versionCode
            : GameVersionUtil.GetEnumFromGameVersion(version.Name);
        if (gameVersion == EnumGameVersion.NONE)
        {
            Log.Error("无法识别的游戏版本: {Version}", version.Name);
            _failMessage = $"无法识别的游戏版本 {version.Name}";
            return false;
        }
        if (!Md5Mapping.HasExactVersion(version.Name))
            Log.Warning("版本 {Version} 的客户端 MD5 未收录，暂按 {Fallback} 的 MD5 处理",
                version.Name, Md5Mapping.NormalizeVersion(version.Name));
        Log.Information("游戏版本 {Version} => 版本ID {Code}", version.Name, (int)gameVersion);
        var serverMod = await InstallerService.InstallGameMods(
            available.UserId,
            available.AccessToken,
            gameVersion,
            AppState.X19,
            serverId,
            false);
        var mods = JsonSerializer.Serialize(serverMod);
        SemaphoreSlim authorizedSignal = new SemaphoreSlim(0);
        var pair = Md5Mapping.GetMd5FromGameVersion(version.Name);

        _lastIp = serverIp;
        _lastPort = serverPort;
        // 请求里可能没带 Socks5（旧调用方），统一兜一个空对象，避免后面 NRE
        var socksCfg = _request?.Socks5 ?? new EntitySocks5();
        _request!.Socks5 = socksCfg;
        var socksAddr = socksCfg.Address ?? string.Empty;
        var socksPort = socksCfg.Port;
        Log.Information("JoinGame 接收的 SOCKS5 配置: Address={Addr}, Port={Port}, Username={User}, Enabled={Enabled}", socksAddr, socksPort, socksCfg.Username, !string.IsNullOrWhiteSpace(socksAddr) && socksPort > 0);
        if (!string.IsNullOrWhiteSpace(socksAddr) && socksPort <= 0)
        {
            _failMessage = "SOCKS5 代理端口无效";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(socksAddr) && socksPort > 0)
        {
            try { Dns.GetHostAddresses(socksAddr); }
            catch
            {
                _failMessage = $"无法解析 SOCKS5 代理地址 {socksAddr}";
                return false;
            }
        }
        Interceptor interceptor = Interceptor.CreateInterceptor(socksCfg, mods, serverId, serverName, version.Name, serverIp, serverPort, _request.Role, available.UserId, available.AccessToken, delegate(string certification)
        {
            Log.Information("SOCKS5 => Host: {Host}, Port: {Port}, User: {User} pass: {Pass}",
                socksCfg.Address,
                socksCfg.Port,
                socksCfg.Username,
                socksCfg.Password);
            Log.Logger.Information("Server certification: {Certification}", certification);
                    Task.Run(async delegate
                    {
                        try
                        {
                            var salt = CrcSalt.GetCached();
                            Log.Information("加入游戏 CrcSalt: {Salt}", salt);
                            AppState.Services?.RefreshYggdrasil();
                            var latest = UserManager.Instance.GetAvailableUser(available.UserId);
                            var currentToken = latest?.AccessToken ?? available.AccessToken;
                            var success = await AppState.Services!.Yggdrasil.JoinServerAsync(new Codexus.OpenSDK.Entities.Yggdrasil.GameProfile
                            {
                                GameId = serverId,
                        GameVersion = version.Name,
                        BootstrapMd5 = pair.BootstrapMd5,
                        DatFileMd5 = pair.DatFileMd5,
                        Mods = JsonSerializer.Deserialize<Codexus.OpenSDK.Entities.Yggdrasil.ModList>(mods)!,
                        User = new Codexus.OpenSDK.Entities.Yggdrasil.UserProfile { UserId = int.Parse(available.UserId), UserToken = currentToken }
                    }, certification);
                    if (success.IsSuccess)
                    {
                        Log.Information("消息认证成功: 版本={Version}", version.Name);
                    }
                    else
                    {
                        if (AppState.Debug) Log.Error(new Exception(success.Error ?? "未知错误"), "消息认证失败，详细信息: {Error}", success.Error);
                        else Log.Error("消息认证失败: {Error}", success.Error);
                    }
                }
                catch (Exception e)
                {
                    Log.Error(e, "认证过程中发生异常");
                }
                finally
                {
                    authorizedSignal.Release();
                }
            });
            // 最多等 60 秒：认证接口卡住时不能让游戏连接一直挂着
            if (!authorizedSignal.Wait(TimeSpan.FromSeconds(60)))
                Log.Warning("等待消息认证超时（60s），继续放行游戏连接");
        });
        InterConn.GameStart(available.UserId, available.AccessToken, _request.GameId).GetAwaiter().GetResult();
        GameManager.Instance.AddInterceptor(interceptor);
        _lastIp = interceptor.LocalAddress;
        _lastPort = interceptor.LocalPort;
        return true;
    }
}
