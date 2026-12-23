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
using System.Linq;
using Codexus.Cipher.Entities;
using Codexus.Cipher.Entities.WPFLauncher.NetGame;
using RunNEL.type;
using RunNEL.Manager;
using RunNEL.Entities.Web.NetGame;
using RunNEL.Utils;
using Serilog;

namespace RunNEL.Handlers.Game.NetServer;

public class OpenServer
{
    public ServerRolesResult Execute(string serverId)
    {
        var last = UserManager.Instance.GetLastAvailableUser();
        if (last == null) return new ServerRolesResult { NotLogin = true };
        return ExecuteForAccount(last.UserId, serverId);
    }

    public ServerRolesResult ExecuteForAccount(string accountId, string serverId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return new ServerRolesResult { Success = false, Message = "参数错误" };
        if (string.IsNullOrWhiteSpace(serverId)) return new ServerRolesResult { Success = false, Message = "参数错误" };
        try
        {
            var u = UserManager.Instance.GetAvailableUser(accountId);
            if (u == null) return new ServerRolesResult { NotLogin = true };
            if (AppState.Debug) Log.Information("打开服务器: serverId={ServerId}, account={AccountId}", serverId, accountId);

            // 走自己的角色查询：SDK 那条会把空 entities 变成 NRE，也拿不到服务器给的错误信息
            var items = X19Http.QueryRolesAsync(u.UserId, u.AccessToken, serverId).GetAwaiter().GetResult();
            Log.Information("服务器角色列表: serverId={ServerId}, 数量={Count}", serverId, items.Count);
            return new ServerRolesResult { Success = true, ServerId = serverId, Items = items };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "获取服务器角色失败: serverId={ServerId}", serverId);
            return new ServerRolesResult { Success = false, Message = "获取角色列表失败，请稍后重试" };
        }
    }
}
