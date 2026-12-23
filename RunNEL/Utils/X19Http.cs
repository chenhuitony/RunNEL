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
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Codexus.Cipher.Utils.Cipher;
using RunNEL.Entities.Web.NetGame;
using RunNEL.Entities.Web.RentalGame;

namespace RunNEL.Utils;

/// <summary>
/// 少数几个直接调用网易接口的地方。SDK 在这两块的处理有问题，绕开它自己发：
/// 1. 创建角色：SDK 只看 HTTP 状态码，接口出错也是 200，于是「角色名重复 / 长度不合法」
///    全被当成功，界面提示创建成功但列表里根本没有新角色。
/// 2. 租赁服列表：接口的 server_type 出现了 SDK 枚举里没有的值（docker_guian），
///    整份 JSON 反序列化直接抛异常，列表永远是空的。
/// </summary>
public static class X19Http
{
    public const string GameBaseUrl = "https://x19apigatewayobt.nie.netease.com";
    public const string RentalBaseUrl = "https://x19mclobt.nie.netease.com";

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30) };

    public readonly record struct ApiResult(bool Ok, int Code, string Message, JsonNode? Root);

    public static async Task<ApiResult> PostAsync(string baseUrl, string path, object body, string userId, string userToken)
    {
        var json = body as string ?? JsonSerializer.Serialize(body);
        var text = await PostRawAsync(baseUrl, path, json, userId, userToken).ConfigureAwait(false);
        try
        {
            var root = JsonNode.Parse(text);
            var code = root?["code"]?.GetValue<int>() ?? -1;
            var message = root?["message"]?.GetValue<string>() ?? string.Empty;
            return new ApiResult(code == 0, code, message, root);
        }
        catch (Exception)
        {
            return new ApiResult(false, -1, "接口返回无法解析", null);
        }
    }

    private static async Task<string> PostRawAsync(string baseUrl, string path, string body, string userId, string userToken)
    {
        var headers = TokenUtil.ComputeHttpRequestToken(path, body, userId, userToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + path);
        foreach (var kv in headers) request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await Client.SendAsync(request).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    /// <summary>查询账号在某服务器下的角色。</summary>
    public static async Task<List<RoleItem>> QueryRolesAsync(string userId, string userToken, string serverId)
    {
        var result = await PostAsync(GameBaseUrl, "/game-character/query/user-game-characters", new
        {
            offset = 0,
            length = 50,
            user_id = userId,
            game_id = serverId,
            game_type = "2"
        }, userId, userToken).ConfigureAwait(false);

        var list = new List<RoleItem>();
        if (result.Root?["entities"] is not JsonArray arr) return list;
        foreach (var node in arr)
        {
            var name = node?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (list.Exists(x => x.Name == name)) continue;
            list.Add(new RoleItem { Id = name!, Name = name! });
        }
        return list;
    }

    /// <summary>创建角色，返回服务器真实结果（不看 HTTP 状态码，看业务 code）。</summary>
    public static async Task<(bool Success, string Message)> CreateRoleAsync(
        string userId, string userToken, string serverId, string name)
    {
        var result = await PostAsync(GameBaseUrl, "/game-character", new
        {
            game_id = serverId,
            game_type = 2,
            user_id = userId,
            name,
            create_time = 555555,
            expire_time = 0
        }, userId, userToken).ConfigureAwait(false);

        if (result.Ok) return (true, "角色创建成功");
        return (false, DescribeCreateError(result.Code, result.Message));
    }

    private static string DescribeCreateError(int code, string message)
    {
        return code switch
        {
            800 => "角色名已存在，请换一个名字",
            14 => "角色名长度不符合要求，请调整后再试",
            4 => "角色名为空",
            _ => string.IsNullOrWhiteSpace(message) ? $"创建角色失败（错误码 {code}）" : message
        };
    }

    /// <summary>轮询等待新角色出现在列表里（服务器偶尔有延迟）。</summary>
    public static async Task<List<RoleItem>> WaitForRoleAsync(
        string userId, string userToken, string serverId, string name, int attempts = 8, int intervalMs = 500)
    {
        var roles = new List<RoleItem>();
        for (var i = 0; i < attempts; i++)
        {
            roles = await QueryRolesAsync(userId, userToken, serverId).ConfigureAwait(false);
            if (roles.Exists(r => r.Name == name)) return roles;
            await Task.Delay(intervalMs).ConfigureAwait(false);
        }
        return roles;
    }

    /// <summary>租赁服列表（跳过 SDK 的枚举反序列化）。</summary>
    public static async Task<(bool Success, string Message, List<RentalServerItem> Items, int Total)> QueryRentalServersAsync(
        string userId, string userToken, int offset, int limit)
    {
        var result = await PostAsync(RentalBaseUrl, "/rental-server/query/available-public-server", new
        {
            offset,
            limit,
            sort_type = 0
        }, userId, userToken).ConfigureAwait(false);

        if (!result.Ok)
        {
            return (false, string.IsNullOrWhiteSpace(result.Message) ? "获取租赁服列表失败" : result.Message,
                new List<RentalServerItem>(), 0);
        }

        var items = new List<RentalServerItem>();
        if (result.Root?["entities"] is JsonArray arr)
        {
            foreach (var node in arr)
            {
                if (node == null) continue;
                var serverName = node["server_name"]?.GetValue<string>();
                var plainName = node["name"]?.GetValue<string>();
                items.Add(new RentalServerItem
                {
                    EntityId = node["entity_id"]?.GetValue<string>() ?? string.Empty,
                    Name = string.IsNullOrEmpty(serverName) ? plainName ?? string.Empty : serverName,
                    PlayerCount = node["player_count"]?.GetValue<int>() ?? 0,
                    HasPassword = node["has_pwd"]?.GetValue<string>() == "1",
                    McVersion = node["mc_version"]?.GetValue<string>() ?? string.Empty
                });
            }
        }

        var total = result.Root?["total"]?.GetValue<int>() ?? items.Count;
        return (true, string.Empty, items, total);
    }
}
