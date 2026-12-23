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
using RunNEL.Entities.Web.NetGame;
using RunNEL.Utils;
using Serilog;
using RunNEL.Manager;

namespace RunNEL.Handlers.Game.NetServer;

public class CreateRoleNamed
{
    public ServerRolesResult Execute(string serverId, string name)
    {
        var last = UserManager.Instance.GetLastAvailableUser();
        if (last == null) return new ServerRolesResult { NotLogin = true };
        var roleName = (name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(serverId) || roleName.Length == 0)
        {
            return new ServerRolesResult { Success = false, Message = "角色名不能为空" };
        }

        try
        {
            // 不能用 SDK 的 CreateCharacter：它只判断 HTTP 状态码，接口用 200 返回业务错误
            // （角色名重复 800、长度不合法 14 等），于是界面会假报成功但列表里没有新角色。
            var (ok, message) = X19Http
                .CreateRoleAsync(last.UserId, last.AccessToken, serverId, roleName)
                .GetAwaiter().GetResult();

            if (!ok)
            {
                Log.Warning("角色创建被服务器拒绝: serverId={ServerId}, name={Name}, message={Message}",
                    serverId, roleName, message);
                var current = X19Http.QueryRolesAsync(last.UserId, last.AccessToken, serverId).GetAwaiter().GetResult();
                return new ServerRolesResult { Success = false, Message = message, ServerId = serverId, Items = current };
            }

            // 建成功后再拉一次列表（服务器偶尔有延迟），确认角色确实出现在列表里
            var roles = X19Http
                .WaitForRoleAsync(last.UserId, last.AccessToken, serverId, roleName)
                .GetAwaiter().GetResult();
            var created = roles.Any(r => r.Name == roleName);
            Log.Information("角色创建: serverId={ServerId}, name={Name}, 列表命中={Created}, 现有 {Count} 个角色",
                serverId, roleName, created, roles.Count);

            return new ServerRolesResult
            {
                Success = created,
                Message = created ? "角色创建成功" : "角色已提交，但列表里还没出现，请稍后刷新",
                ServerId = serverId,
                CreatedName = roleName,
                Items = roles
            };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "角色创建失败: serverId={ServerId}, name={Name}", serverId, name);
            return new ServerRolesResult { Success = false, Message = "创建角色失败" };
        }
    }
}
