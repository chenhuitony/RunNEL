/*
<RunNEL>
Copyright (C) <2025>  <RunNEL>

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/
using System.Linq;
using RunNEL.Manager;
using RunNEL.type;
using RunNEL.Entities.Web.RentalGame;
using RunNEL.Utils;
using Serilog;

namespace RunNEL.Handlers.Game.RentalServer;

public class ListRentalServers
{
    public ListRentalServersResult Execute(int offset, int limit)
    {
        var user = UserManager.Instance.GetLastAvailableUser();
        if (user == null)
        {
            return new ListRentalServersResult { NotLogin = true };
        }

        try
        {
            // 走自己的请求：SDK 的 GetRentalGameList 用 JsonStringEnumConverter 解析 server_type，
            // 接口新出现的值（docker_guian）会让整份 JSON 反序列化失败，列表永远是空的
            var (ok, message, items, total) = X19Http
                .QueryRentalServersAsync(user.UserId, user.AccessToken, offset, limit)
                .GetAwaiter().GetResult();
            if (!ok)
            {
                return new ListRentalServersResult { Success = false, Message = message };
            }

            var hasMore = items.Count >= limit && offset + items.Count < total;
            return new ListRentalServersResult { Success = true, Items = items, HasMore = hasMore };
        }
        catch (System.Exception ex)
        {
            Log.Error(ex, "获取租赁服列表失败");
            return new ListRentalServersResult { Success = false, Message = "获取失败" };
        }
    }
}
