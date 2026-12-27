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
using Codexus.Development.SDK.Entities;
using RunNEL.Entities.Web.RentalGame;
using RunNEL.Handlers.Game.NetServer;
using RunNEL.Handlers.Game.RentalServer;
using RunNEL.Manager;
using RunNEL.Utils;
using Serilog;
using Windows.ApplicationModel.DataTransfer;
using static RunNEL.Utils.StaTaskRunner;

namespace RunNEL.Component
{
    public sealed partial class JoinRentalServerContent : UserControl
    {
        private string _serverId = string.Empty;
        private string _serverName = string.Empty;
        private string _mcVersion = string.Empty;
        private bool _hasPassword;
        private List<RentalRoleItem> _roles = new();

        public ContentDialog? ParentDialog { get; set; }

        public JoinRentalServerContent()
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

        public void Initialize(string serverId, string serverName, string mcVersion, bool hasPassword, List<RentalRoleItem> roles)
        {
            _serverId = serverId;
            _serverName = serverName;
            _mcVersion = mcVersion;
            _hasPassword = hasPassword;
            _roles = roles;

            PasswordPanel.Visibility = hasPassword ? Visibility.Visible : Visibility.Collapsed;

            var accounts = UserManager.Instance.GetAuthorizedAccounts();
            AccountCombo.ItemsSource = accounts.Select(a => new OptionItem { Label = a.Label, Value = a.Id }).ToList();
            if (AccountCombo.Items.Count > 0) AccountCombo.SelectedIndex = 0;
            else NotificationHost.ShowGlobal("没有已激活的账号，请先到「账号」页激活", ToastLevel.Warning);

            if (_roles.Count == 0)
                NotificationHost.ShowGlobal("该租赁服下还没有角色，点「添加角色」先建一个", ToastLevel.Warning);

            RefreshRoles();
        }

        void RefreshRoles(string? selectName = null)
        {
            var items = _roles.Select(r => new OptionItem { Label = r.Name, Value = r.Name }).ToList();
            RoleCombo.ItemsSource = items;
            if (items.Count == 0) return;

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
        string Password => PasswordBox.Password ?? string.Empty;

        private async void AccountCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var id = SelectedAccountId;
            if (string.IsNullOrWhiteSpace(id)) return;
            try
            {
                await RunOnStaAsync(() => new SelectAccount().Execute(id));
                var r = await RunOnStaAsync(() => new OpenRentalServer().ExecuteForAccount(id, _serverId));
                if (r.Success)
                {
                    _roles = r.Items;
                    DispatcherQueue.TryEnqueue(() => RefreshRoles());
                }
            }
            catch (System.Exception ex) { Log.Debug(ex, "切换账号失败"); }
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
                // 本控件位于「加入租赁服」对话框内，必须走 DialogService 的对话框栈，
                // 直接 dlg.ShowAsync() 会因同时存在两个 ContentDialog 抛 COMException
                if (await DialogService.ShowAsync(dlg) != ContentDialogResult.Primary) return;
                // 角色名先在 UI 线程取出来，离屏线程读 TextBox 会跨线程崩溃
                var roleName = content.RoleName;
                if (string.IsNullOrWhiteSpace(roleName)) return;

                var result = await RunOnStaAsync(() => new CreateRentalRole().Execute(_serverId, roleName.Trim()));
                if (result.Items.Count > 0 || result.Success)
                {
                    _roles = result.Items;
                    RefreshRoles(roleName.Trim());
                }

                if (result.Success)
                {
                    NotificationHost.ShowGlobal(string.IsNullOrWhiteSpace(result.Message) ? "角色创建成功" : result.Message, ToastLevel.Success);
                }
                else
                {
                    NotificationHost.ShowGlobal(string.IsNullOrWhiteSpace(result.Message) ? "创建角色失败" : result.Message, ToastLevel.Error);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "添加租赁服角色失败");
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
            var password = Password;

            if (string.IsNullOrWhiteSpace(accId) || string.IsNullOrWhiteSpace(roleId))
            {
                NotificationHost.ShowGlobal("请选择账号和角色", ToastLevel.Error);
                return false;
            }
            if (_hasPassword && string.IsNullOrWhiteSpace(password))
            {
                NotificationHost.ShowGlobal("请输入服务器密码", ToastLevel.Error);
                return false;
            }

            NotificationHost.ShowGlobal("正在准备游戏资源...", ToastLevel.Success);
            await RunOnStaAsync(() => new SelectAccount().Execute(accId));

            // 租赁服若有整合包组件，同样在进服前拉取解压
            var packProgress = new Progress<string>(s => NotificationHost.ShowGlobal(s, ToastLevel.Normal));
            var pack = await ServerModPack.EnsureForAccountAsync(accId, _serverId, packProgress);
            if (!pack.Success)
            {
                NotificationHost.ShowGlobal(string.IsNullOrWhiteSpace(pack.Message) ? "整合包准备失败" : pack.Message, ToastLevel.Error);
                return false;
            }
            Log.Information("租赁服整合包: {Message}", pack.Message);

            var set = SettingManager.Instance.Get();
            var enabled = set?.Socks5Enabled ?? false;
            var req = new EntityJoinRentalGame
            {
                ServerId = _serverId,
                ServerName = _serverName,
                Role = roleId,
                GameId = _serverId,
                Password = password,
                McVersion = _mcVersion,
                Socks5 = (!enabled || string.IsNullOrWhiteSpace(set?.Socks5Address))
                    ? new EntitySocks5 { Address = string.Empty, Port = 0, Username = string.Empty, Password = string.Empty }
                    : new EntitySocks5 { Address = set!.Socks5Address, Port = set.Socks5Port, Username = set.Socks5Username, Password = set.Socks5Password }
            };

            var result = await Task.Run(async () => await new JoinRentalGame().Execute(req));
            if (result.Success)
            {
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
                    Log.Warning("租赁服客户端启动失败，回退为手动连接: {Message}", launch.Message);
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
