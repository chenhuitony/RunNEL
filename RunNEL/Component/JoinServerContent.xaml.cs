/*
<RunNEL>
Copyright (C) <2025>  <RunNEL>

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/

using System;
using Microsoft.UI.Xaml.Controls;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using RunNEL.Entities.Web.NetGame;
using RunNEL.Handlers.Game.NetServer;
using RunNEL.Manager;
using RunNEL.Utils;
using Serilog;
using Windows.ApplicationModel.DataTransfer;
using static RunNEL.Utils.StaTaskRunner;

namespace RunNEL.Component
{
    public sealed partial class JoinServerContent : UserControl
    {
        private string _serverId = string.Empty;
        private string _serverName = string.Empty;
        private List<RoleItem> _roles = new();

        public ContentDialog? ParentDialog { get; set; }

        public JoinServerContent()
        {
            InitializeComponent();
            try
            {
                var mode = SettingManager.Instance.Get().ThemeMode?.Trim().ToLowerInvariant() ?? "system";
                ElementTheme t = ElementTheme.Default;
                if (mode == "light") t = ElementTheme.Light;
                else if (mode == "dark") t = ElementTheme.Dark;
                RequestedTheme = t;
            }
            catch { }
        }

        public void Initialize(string serverId, string serverName, List<RoleItem> roles)
        {
            _serverId = serverId;
            _serverName = serverName;
            _roles = roles;

            var accounts = UserManager.Instance.GetAuthorizedAccounts();
            AccountCombo.ItemsSource = accounts.Select(a => new OptionItem { Label = a.Label, Value = a.Id }).ToList();
            if (AccountCombo.Items.Count > 0) AccountCombo.SelectedIndex = 0;
            else NotificationHost.ShowGlobal("没有已激活的账号，请先到「账号」页激活", ToastLevel.Warning);

            if (_roles.Count == 0)
                NotificationHost.ShowGlobal("该服务器下还没有角色，点「添加角色」先建一个", ToastLevel.Warning);

            RefreshRoles();
        }

        void RefreshRoles(string? selectName = null)
        {
            // Value 用角色名：JoinGame 里是按角色名去请求里带 Role 的
            var items = _roles.Select(r => new OptionItem { Label = r.Name, Value = r.Name }).ToList();
            RoleCombo.ItemsSource = items;
            if (items.Count == 0) return;

            // 优先选中刚创建的角色，其次上次选中的角色，最后第一个
            var index = 0;
            if (!string.IsNullOrEmpty(selectName))
            {
                var i = items.FindIndex(x => string.Equals(x.Value, selectName, StringComparison.Ordinal)
                                          || string.Equals(x.Label, selectName, StringComparison.Ordinal));
                if (i >= 0) index = i;
            }
            RoleCombo.SelectedIndex = index;
        }

        public class OptionItem
        {
            public string Label { get; set; } = string.Empty;
            public string Value { get; set; } = string.Empty;
        }

        string SelectedAccountId => AccountCombo.SelectedValue as string ?? string.Empty;
        string SelectedRoleId => RoleCombo.SelectedValue as string ?? string.Empty;

        private async void AccountCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var id = SelectedAccountId;
            if (string.IsNullOrWhiteSpace(id)) return;
            await RunOnStaAsync(() => new SelectAccount().Execute(id));
            var r = await RunOnStaAsync(() => new OpenServer().ExecuteForAccount(id, _serverId));
            if (r.Success)
            {
                _roles = r.Items;
                DispatcherQueue.TryEnqueue(() => RefreshRoles());
            }
        }

        private bool _addRoleDialogOpen;

        private async void AddRole_Click(object sender, RoutedEventArgs e)
        {
            if (_addRoleDialogOpen) return;
            _addRoleDialogOpen = true;
            try
            {
                var content = new AddRoleContent();
                content.SetServerId(_serverId);
                var dlg = DialogService.Create(XamlRoot, "添加角色", content, "添加", null, "关闭");
                // 本控件位于「加入服务器」对话框内，必须走 DialogService 的对话框栈，
                // 直接 dlg.ShowAsync() 会因同时存在两个 ContentDialog 抛 COMException
                if (await DialogService.ShowAsync(dlg) != ContentDialogResult.Primary) return;

                var result = await content.CreateRoleAsync();
                // 无论成功失败都拿服务器最新的角色列表刷新下拉，避免界面停留在旧列表
                if (result.Items.Count > 0 || result.Success)
                {
                    _roles = result.Items;
                    RefreshRoles(result.CreatedName);
                }

                if (result.Success)
                {
                    NotificationHost.ShowGlobal(string.IsNullOrWhiteSpace(result.Message) ? "角色创建成功" : result.Message, ToastLevel.Success);
                }
                else
                {
                    NotificationHost.ShowGlobal(string.IsNullOrWhiteSpace(result.Message) ? "角色创建失败" : result.Message, ToastLevel.Error);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "添加角色失败");
                NotificationHost.ShowGlobal("添加角色失败", ToastLevel.Error);
            }
            finally
            {
                _addRoleDialogOpen = false;
            }
        }

        public async Task<bool> LaunchAsync()
        {
            var accId = SelectedAccountId;
            var roleId = SelectedRoleId;
            if (string.IsNullOrWhiteSpace(accId) || string.IsNullOrWhiteSpace(roleId))
            {
                NotificationHost.ShowGlobal("请选择账号和角色", ToastLevel.Error);
                return false;
            }

            NotificationHost.ShowGlobal("正在准备游戏资源...", ToastLevel.Success);
            Log.Information("启动游戏: Server={Server}, Role={Role}", _serverId, roleId);

            // 进服前先把服务器整合包拉下来解压，缺包会被服务端直接踢掉
            var packProgress = new Progress<string>(s => NotificationHost.ShowGlobal(s, ToastLevel.Normal));
            var pack = await ServerModPack.EnsureForAccountAsync(accId, _serverId, packProgress);
            if (!pack.Success)
            {
                NotificationHost.ShowGlobal(string.IsNullOrWhiteSpace(pack.Message) ? "整合包准备失败" : pack.Message, ToastLevel.Error);
                return false;
            }
            Log.Information("整合包: {Message}", pack.Message);

            var result = await Task.Run(async () => await new JoinGame().Execute(accId, _serverId, _serverName, roleId));
            if (result.Success)
            {
                // 拦截器已就绪，接着把客户端真正拉起来并连到 127.0.0.1:<interceptor 端口>
                NotificationHost.ShowGlobal("正在启动游戏...", ToastLevel.Normal);
                var launch = await GameLauncher.LaunchForAccountAsync(accId, _serverId, _serverName, roleId,
                    result.Ip, result.Port, progress: packProgress);
                if (launch.Success)
                {
                    NotificationHost.ShowGlobal("游戏已启动", ToastLevel.Success);
                }
                else
                {
                    NotificationHost.ShowGlobal(launch.Message, ToastLevel.Error);
                    Log.Warning("客户端启动失败，回退为手动连接: {Message}", launch.Message);
                    var copyText = SettingManager.Instance.GetCopyIpText(result.Ip, result.Port);
                    if (copyText != null)
                    {
                        var dp = new DataPackage();
                        dp.SetText(copyText);
                        Clipboard.SetContent(dp);
                        Clipboard.Flush();
                        NotificationHost.ShowGlobal("地址已复制，可手动启动官方客户端连接", ToastLevel.Normal);
                    }
                }
            }
            else
            {
                NotificationHost.ShowGlobal(result.Message ?? "启动失败", ToastLevel.Error);
            }
            return result.Success;
        }
    }
}
