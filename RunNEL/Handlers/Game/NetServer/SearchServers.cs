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
using Codexus.Cipher.Entities.WPFLauncher.NetGame;
using RunNEL.type;
using RunNEL.Manager;
using Serilog;
using RunNEL.Entities.Web.NetGame;

namespace RunNEL.Handlers.Game.NetServer;

public class SearchServers
{
    // 接口单页上限 100：传 500 会直接返回 code 41 且 data 为空，
    // 以前搜任何关键词都是 0 结果，就是因为一次性请求了 500 条。
    private const int PageLength = 100;
    private const int MaxPages = 12;

    public ListServersResult Execute(string keyword, int offset, int pageSize)
    {
        var last = UserManager.Instance.GetLastAvailableUser();
        if (last == null)
        {
            return new ListServersResult { NotLogin = true };
        }

        var kw = (keyword ?? string.Empty).Trim();
        try
        {
            var matches = new List<EntityNetGameItem>();
            for (var page = 0; page < MaxPages; page++)
            {
                var r = AppState.X19.GetAvailableNetGames(last.UserId, last.AccessToken, page * PageLength, PageLength);
                if (r.Code != 0)
                {
                    Log.Warning("搜索服务器：接口返回 code={Code}, message={Message}", r.Code, r.Message);
                    break;
                }
                var data = r.Data ?? Array.Empty<EntityNetGameItem>();
                if (data.Length == 0) break;

                foreach (var s in data)
                {
                    if (kw.Length == 0 || (s.Name ?? string.Empty).Contains(kw, StringComparison.OrdinalIgnoreCase))
                        matches.Add(s);
                }

                if (data.Length < PageLength) break;
                // 已经凑够当前这一页（+1 用于判断还有没有下一页），不用继续翻
                if (matches.Count > offset + pageSize) break;
            }

            var items = matches.Skip(offset).Take(pageSize)
                .Select(s => new ServerItem { EntityId = s.EntityId, Name = s.Name })
                .ToList();
            var hasMore = matches.Count > offset + pageSize;
            Log.Information("搜索服务器: 关键词={Keyword}, 命中={Matches}, 本页={Count}, 还有更多={HasMore}", kw, matches.Count, items.Count, hasMore);
            return new ListServersResult { Success = true, Items = items, HasMore = hasMore };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "搜索服务器失败");
            return new ListServersResult { Success = false, Message = "搜索失败，请稍后重试" };
        }
    }
}
