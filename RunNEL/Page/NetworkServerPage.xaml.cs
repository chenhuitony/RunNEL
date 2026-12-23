/*
<RunNEL>
Copyright (C) <2025>  <RunNEL>

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RunNEL.Component;
using RunNEL.Entities.Web.NetGame;
using RunNEL.Handlers.Game.NetServer;
using RunNEL.Utils;
using Serilog;
using static RunNEL.Utils.StaTaskRunner;

namespace RunNEL.Page;

public sealed partial class NetworkServerPage : Microsoft.UI.Xaml.Controls.Page, INotifyPropertyChanged
{
    public static string PageTitle => "网络服务器";

    readonly SemaphoreSlim _imageLimiter = new(6);
    CancellationTokenSource? _cts;
    CancellationTokenSource? _searchDebounce;
    int _page = 1;
    int _refreshId;
    bool _hasMore;
    bool _notLogin;

    public ObservableCollection<ServerItem> Servers { get; } = new();
    public bool NotLogin { get => _notLogin; private set { _notLogin = value; OnPropertyChanged(nameof(NotLogin)); } }

    public NetworkServerPage()
    {
        InitializeComponent();
        DataContext = this;
        Loaded += async (_, _) => await RefreshAsync();
    }

    async Task RefreshAsync(string? keyword = null)
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var myId = Interlocked.Increment(ref _refreshId);

        ListServersResult result;
        try
        {
            result = await RunOnStaAsync(() =>
            {
                if (ct.IsCancellationRequested) return new ListServersResult();
                var offset = Math.Max(0, (_page - 1) * 20);
                return string.IsNullOrWhiteSpace(keyword)
                    ? new ListServers().Execute(offset, 20)
                    : new SearchServers().Execute(keyword, offset, 20);
            });
        }
        catch (Exception ex)
        {
            // 网络抖动 / SDK 抛异常时不能把异常丢给 async void，否则界面毫无反馈
            Log.Error(ex, "加载服务器列表异常");
            result = new ListServersResult { Success = false, Message = "加载服务器列表失败" };
        }
        if (myId != _refreshId) return;

        NotLogin = result.NotLogin;
        Servers.Clear();
        _hasMore = result.HasMore;

        if (!result.Success)
        {
            NotificationHost.ShowGlobal(string.IsNullOrWhiteSpace(result.Message) ? "加载服务器列表失败" : result.Message, ToastLevel.Error);
            UpdatePaging();
            return;
        }

        if (_page == 1 && DateTime.Now <= new DateTime(2026, 1, 5))
            Servers.Add(new ServerItem { EntityId = "77114517833647104", Name = "花雨庭(2026.1.5 R.I.P)" });

        foreach (var item in result.Items)
        {
            if (ct.IsCancellationRequested) break;
            Servers.Add(item);
            _ = LoadImageAsync(item, myId, ct);
        }
        UpdatePaging();
    }

    async Task LoadImageAsync(ServerItem item, int myId, CancellationToken ct)
    {
        await _imageLimiter.WaitAsync(ct);
        try
        {
            if (myId != _refreshId || ct.IsCancellationRequested) return;
            var d = await RunOnStaAsync(() => new GetServersDetail().Execute(item.EntityId));
            if (d.Success && d.Images.Count > 0 && myId == _refreshId)
                DispatcherQueue.TryEnqueue(() => item.ImageUrl = d.Images[0]);
        }
        catch (Exception ex) { Log.Debug(ex, "加载图片失败"); }
        finally { _imageLimiter.Release(); }
    }

    void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _ = DebouncedSearchAsync((sender as TextBox)?.Text);
    }

    // 输入框每敲一个字都会触发，直接查询会打一堆请求，这里做 300ms 防抖
    async Task DebouncedSearchAsync(string? keyword)
    {
        _searchDebounce?.Cancel();
        var cts = new CancellationTokenSource();
        _searchDebounce = cts;
        try { await Task.Delay(300, cts.Token); }
        catch (OperationCanceledException) { return; }

        _page = 1;
        Servers.Clear();
        UpdatePaging();
        await RefreshAsync(keyword);
    }

    async void SpecifyServerButton_Click(object sender, RoutedEventArgs e)
    {
        var id = await DialogService.ShowInputAsync(XamlRoot, "指定服务器", "请输入服务器号");
        if (string.IsNullOrWhiteSpace(id)) { if (id != null) NotificationHost.ShowGlobal("请输入服务器号", ToastLevel.Error); return; }
        await JoinServerAsync(id, id);
    }

    async void JoinServerButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ServerItem s }) await JoinServerAsync(s.EntityId, s.Name);
    }

    void PrevPageButton_Click(object sender, RoutedEventArgs e) { if (_page > 1) { _page--; _ = RefreshAsync(SearchBox?.Text); } }
    void NextPageButton_Click(object sender, RoutedEventArgs e) { if (_hasMore) { _page++; _ = RefreshAsync(SearchBox?.Text); } }

    void ServersGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ServersGrid.ItemsPanelRoot is ItemsWrapGrid panel && e.NewSize.Width > 0)
            panel.ItemWidth = Math.Max(240, (e.NewSize.Width - 24) / 4);
    }

    async Task JoinServerAsync(string serverId, string serverName)
    {
        var openResult = await RunOnStaAsync(() => new OpenServer().Execute(serverId));
        if (!openResult.Success) { await DialogService.ShowErrorAsync(XamlRoot, openResult.Message ?? "打开失败"); return; }

        var content = new JoinServerContent();
        content.Initialize(serverId, serverName, openResult.Items);

        var dlg = DialogService.Create(XamlRoot, "加入服务器", content, "启动", null, "关闭");
        content.ParentDialog = dlg;

        if (await DialogService.ShowAsync(dlg) == ContentDialogResult.Primary)
            await content.LaunchAsync();
    }

    void UpdatePaging()
    {
        if (PageInfoText != null) PageInfoText.Text = $"第 {_page} 页";
        if (PrevPageButton != null) PrevPageButton.IsEnabled = _page > 1;
        if (NextPageButton != null) NextPageButton.IsEnabled = _hasMore;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
