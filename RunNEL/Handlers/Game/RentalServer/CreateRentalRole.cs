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
using RunNEL.type;
using RunNEL.Manager;
using RunNEL.Entities.Web.RentalGame;
using Serilog;

namespace RunNEL.Handlers.Game.RentalServer;

public class CreateRentalRole
{
    public RentalServerRolesResult Execute(string serverId, string roleName)
    {
        var last = UserManager.Instance.GetLastAvailableUser();
        if (last == null)
        {
            return new RentalServerRolesResult { NotLogin = true };
        }
        if (string.IsNullOrWhiteSpace(serverId) || string.IsNullOrWhiteSpace(roleName))
        {
            return new RentalServerRolesResult { Success = false, Message = "参数错误" };
        }
        try
        {
            var name = roleName.Trim();
            var result = AppState.X19.AddRentalGameRole(last.UserId, last.AccessToken, serverId, name);

            if (result.Code != 0)
            {
                Log.Error("[RentalServer] 创建角色失败: code={Code}, message={Message}", result.Code, result.Message);
                return new RentalServerRolesResult { Success = false, Message = result.Message ?? "创建失败" };
            }

            // 建完再拉列表确认角色真的出现了（接口有延迟，轮询几次）
            var items = new List<RentalRoleItem>();
            for (var i = 0; i < 8; i++)
            {
                var entities = AppState.X19.GetRentalGameRolesList(last.UserId, last.AccessToken, serverId);
                items = (entities.Data ?? Array.Empty<Codexus.Cipher.Entities.WPFLauncher.RentalGame.EntityRentalGamePlayerList>())
                    .Select(r => new RentalRoleItem { Id = r.Name, Name = r.Name }).ToList();
                if (items.Any(r => r.Name == name)) break;
                System.Threading.Thread.Sleep(500);
            }

            var created = items.Any(r => r.Name == name);
            Log.Information("[RentalServer] 角色创建: serverId={ServerId}, name={Name}, 列表命中={Created}, 共 {Count} 个",
                serverId, name, created, items.Count);
            return new RentalServerRolesResult
            {
                Success = created,
                ServerId = serverId,
                Message = created ? "角色创建成功" : "角色已提交，但列表里还没出现，请稍后刷新",
                Items = items
            };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[RentalServer] 创建租赁服角色失败: serverId={ServerId}", serverId);
            return new RentalServerRolesResult { Success = false, Message = "创建失败" };
        }
    }
}
