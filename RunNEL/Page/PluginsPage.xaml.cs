/*
<RunNEL>
Copyright (C) <2025>  <RunNEL>

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Collections.ObjectModel;
using RunNEL.Component;
using RunNEL.Handlers.Plugin;
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Serilog;
using System.Diagnostics;
using RunNEL.Utils;

namespace RunNEL.Page
{
    public sealed partial class PluginsPage : Microsoft.UI.Xaml.Controls.Page
    {
        public static string PageTitle => "插件";

        public ObservableCollection<PluginViewModel> Plugins { get; } = new ObservableCollection<PluginViewModel>();

        public PluginsPage()
        {
            InitializeComponent();
            LoadPlugins();
        }

        private void LoadPlugins()
        {
            Plugins.Clear();
            var list = new ListInstalledPlugins().Execute();
            foreach (var item in list)
            {
                Plugins.Add(item);
            }
        }

        private void RestartButton_Click(object sender, RoutedEventArgs e)
        {
            new RestartGateway().Execute();
        }

        private async void UninstallPluginButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: PluginViewModel plugin }) return;
            try
            {
                // 卸载会直接删掉插件文件，先确认，别让用户手滑点掉
                var ok = await DialogService.ShowConfirmAsync(XamlRoot, "卸载插件",
                    $"确定要卸载「{plugin.Name}」吗？插件文件会被删除。");
                if (!ok) return;

                new UninstallPlugin().Execute(plugin.Id);
                Plugins.Remove(plugin);
                NotificationHost.ShowGlobal("插件已卸载", ToastLevel.Success);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "卸载插件失败: {PluginId}", plugin.Id);
                NotificationHost.ShowGlobal("卸载失败：" + ex.Message, ToastLevel.Error);
            }
        }

        private void OpenPluginsFolderButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dir = FileUtil.GetPluginDirectory();
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Log.Error(ex, "打开插件目录失败");
            }
        }
    }
}
