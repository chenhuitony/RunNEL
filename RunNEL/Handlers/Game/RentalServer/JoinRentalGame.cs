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
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Codexus.Cipher.Protocol;
using RunNEL.Manager;
using RunNEL.type;
using RunNEL.Entities.Web.RentalGame;
using Codexus.Development.SDK.Entities;
using Codexus.Game.Launcher.Services.Java;
using Codexus.Game.Launcher.Utils;
using Codexus.Interceptors;
using RunNEL.Core.Utils;
using Serilog;

namespace RunNEL.Handlers.Game.RentalServer;

public class JoinRentalGame
{
    private EntityJoinRentalGame? _request;
    private string _lastIp = string.Empty;
    private int _lastPort;
    private string? _failMessage;

    public async Task<JoinRentalGameResult> Execute(EntityJoinRentalGame request)
    {
        _request = request;
        var serverId = _request.ServerId;
        var serverName = _request.ServerName;
        var role = _request.Role;
        var password = _request.Password;
        var mcVersion = _request.McVersion;
        var last = UserManager.Instance.GetLastAvailableUser();
        if (last == null) return new JoinRentalGameResult { NotLogin = true };
        if (string.IsNullOrWhiteSpace(serverId) || string.IsNullOrWhiteSpace(role))
        {
            return new JoinRentalGameResult { Success = false, Message = "参数错误" };
        }
        try
        {
            var ok = await StartAsync(serverId, serverName, role, password, mcVersion);
            if (!ok) return new JoinRentalGameResult { Success = false, Message = _failMessage ?? "启动失败" };
            return new JoinRentalGameResult { Success = true, Ip = _lastIp, Port = _lastPort };
        }
        catch (ObjectDisposedException ex)
        {
            Log.Error(ex, "加入租赁服失败：SDK 网络组件已被释放");
            return new JoinRentalGameResult { Success = false, Message = "启动失败：网络组件已失效，请重启程序" };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "加入租赁服失败");
            return new JoinRentalGameResult { Success = false, Message = _failMessage ?? ("启动失败：" + ex.Message) };
        }
    }

    public async Task<bool> StartAsync(string serverId, string serverName, string roleId, string password, string mcVersion)
    {
        _failMessage = null;
        var available = UserManager.Instance.GetLastAvailableUser();
        if (available == null) { _failMessage = "请先登录账号"; return false; }

        var pwd = string.IsNullOrWhiteSpace(password) ? null : password;
        var addressResult = AppState.X19.GetRentalGameServerAddress(available.UserId, available.AccessToken, serverId, pwd);
        if (addressResult.Data == null)
        {
            Log.Error("无法获取租赁服地址: serverId={ServerId}", serverId);
            _failMessage = string.IsNullOrWhiteSpace(password)
                ? "无法获取租赁服地址，服务器可能已关闭，或该服需要密码"
                : "无法获取租赁服地址，请检查密码是否正确";
            return false;
        }

        var serverIp = addressResult.Data.McServerHost;
        var serverPort = addressResult.Data.McServerPort;

        var roles = AppState.X19.GetRentalGameRolesList(available.UserId, available.AccessToken, serverId);
        var selected = roles.Data?.FirstOrDefault(r => r.Name == roleId);
        if (selected == null)
        {
            Log.Error("[RentalServer] 找不到角色: {RoleId}, 现有角色数={Count}", roleId, roles.Data?.Length ?? 0);
            _failMessage = $"该租赁服下没有角色「{roleId}」，请先添加角色";
            return false;
        }

        var versionName = mcVersion;
        var versionMatch = System.Text.RegularExpressions.Regex.Match(versionName, @"(\d+\.\d+\.\d+)");
        string fullVersion = "";
        string shortVersion = "";
        if (versionMatch.Success)
        {
            fullVersion = versionMatch.Groups[1].Value; 
            var parts = fullVersion.Split('.');
            shortVersion = parts[0] + "." + parts[1];
        }
        else
        {
            var shortMatch = System.Text.RegularExpressions.Regex.Match(versionName, @"(\d+\.\d+)");
            if (shortMatch.Success)
            {
                shortVersion = shortMatch.Groups[1].Value;
            }
        }
        
        string resolvedVersion;
        if (!string.IsNullOrEmpty(fullVersion) && Md5Mapping.TryGetMd5FromGameVersion(fullVersion, out _))
        {
            resolvedVersion = fullVersion;
        }
        else if (!string.IsNullOrEmpty(shortVersion) && Md5Mapping.TryGetMd5FromGameVersion(shortVersion, out _))
        {
            resolvedVersion = shortVersion;
        }
        else
        {
            resolvedVersion = !string.IsNullOrEmpty(fullVersion) ? fullVersion : shortVersion;
        }
        
        versionName = resolvedVersion;
        Log.Debug("[RentalServer] 解析版本: {Original} -> full={Full}, short={Short}, resolved={Resolved}", mcVersion, fullVersion, shortVersion, versionName);
        // 同 JoinGame：先按版本号算出网易版本 ID，SDK 枚举没有新版本时也能拿到正确值
        var gameVersion = Md5Mapping.TryGetVersionCode(versionName, out var rentalVersionCode)
            ? (Codexus.Cipher.Entities.WPFLauncher.NetGame.EnumGameVersion)(uint)rentalVersionCode
            : GameVersionUtil.GetEnumFromGameVersion(versionName);
        if (gameVersion == Codexus.Cipher.Entities.WPFLauncher.NetGame.EnumGameVersion.NONE)
        {
            Log.Error("[RentalServer] 无法识别的游戏版本: {Version}", versionName);
            _failMessage = $"无法识别的游戏版本 {versionName}";
            return false;
        }
        if (!Md5Mapping.HasExactVersion(versionName))
            Log.Warning("[RentalServer] 版本 {Version} 的客户端 MD5 未收录，暂按 {Fallback} 处理", versionName, Md5Mapping.NormalizeVersion(versionName));

        var serverMod = await InstallerService.InstallGameMods(
            available.UserId,
            available.AccessToken,
            gameVersion,
            AppState.X19,
            serverId,
            true);
        var mods = JsonSerializer.Serialize(serverMod);
        SemaphoreSlim authorizedSignal = new SemaphoreSlim(0);
        var pair = Md5Mapping.GetMd5FromGameVersion(versionName);

        _lastIp = serverIp;
        _lastPort = serverPort;

        // 请求里可能没带 Socks5，统一兜空对象，避免后面 NRE
        var socksCfg = _request?.Socks5 ?? new EntitySocks5();
        _request!.Socks5 = socksCfg;
        var socksAddr = socksCfg.Address ?? string.Empty;
        var socksPort = socksCfg.Port;
        Log.Information("JoinRentalGame SOCKS5 配置: Address={Addr}, Port={Port}, Username={User}", socksAddr, socksPort, socksCfg.Username);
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

        Interceptor interceptor = Interceptor.CreateInterceptor(
            socksCfg,
            mods,
            serverId,
            serverName,
            versionName,
            serverIp,
            serverPort,
            roleId,
            available.UserId,
            available.AccessToken,
            delegate(string certification)
            {
                Log.Logger.Information("Rental server certification: {Certification}", certification);
                Task.Run(async delegate
                {
                    try
                    {
                        var salt = CrcSalt.GetCached();
                        Log.Information("租赁服 CrcSalt: {Salt}", salt);
                        AppState.Services?.RefreshYggdrasil();
                        var latest = UserManager.Instance.GetAvailableUser(available.UserId);
                        var currentToken = latest?.AccessToken ?? available.AccessToken;
                        var success = await AppState.Services!.Yggdrasil.JoinServerAsync(new Codexus.OpenSDK.Entities.Yggdrasil.GameProfile
                        {
                            GameId = serverId,
                            GameVersion = versionName,
                            BootstrapMd5 = pair.BootstrapMd5,
                            DatFileMd5 = pair.DatFileMd5,
                            Mods = JsonSerializer.Deserialize<Codexus.OpenSDK.Entities.Yggdrasil.ModList>(mods)!,
                            User = new Codexus.OpenSDK.Entities.Yggdrasil.UserProfile { UserId = int.Parse(available.UserId), UserToken = currentToken }
                        }, certification);
                        if (success.IsSuccess)
                        {
                            Log.Information("租赁服消息认证成功: 版本={Version}", versionName);
                        }
                        else
                        {
                            Log.Error("租赁服消息认证失败: 版本={Version}, Error={Error}", versionName, success.Error);
                        }
                    }
                    catch (Exception e)
                    {
                        Log.Error(e, "租赁服认证过程中发生异常");
                    }
                    finally
                    {
                        authorizedSignal.Release();
                    }
                });
                // 最多等 60 秒，认证接口卡住时不能把游戏连接一起挂死
                if (!authorizedSignal.Wait(TimeSpan.FromSeconds(60)))
                    Log.Warning("[RentalServer] 等待消息认证超时（60s），继续放行游戏连接");
            });

        InterConn.GameStart(available.UserId, available.AccessToken, _request?.GameId ?? serverId).GetAwaiter().GetResult();
        GameManager.Instance.AddInterceptor(interceptor);
        _lastIp = interceptor.LocalAddress;
        _lastPort = interceptor.LocalPort;
        return true;
    }
}
