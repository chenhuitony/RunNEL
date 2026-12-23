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
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using RunNEL.Component;
using Serilog;

namespace RunNEL.Utils;

public static class DialogService
{
    /// <summary>
    /// 一个正在显示的对话框。被上层（子对话框）借位时 Suspended 置真，
    /// 等子对话框关闭后通过 ResumeSignal 唤醒，重新 ShowAsync 显示回来。
    /// </summary>
    private sealed class DialogEntry
    {
        public ContentDialog Dialog = null!;
        public bool Suspended;
        public TaskCompletionSource<bool> ResumeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Windows.Foundation.IAsyncOperation<ContentDialogResult>? ShowTask;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<XamlRoot, List<DialogEntry>> OpenDialogs = new();

    public static ThemedContentDialog Create(XamlRoot root, string title, object content,
        string? primaryText = null, string? secondaryText = null, string? closeText = "关闭")
    {
        return new ThemedContentDialog
        {
            XamlRoot = root,
            Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
            Title = title,
            Content = content,
            PrimaryButtonText = primaryText,
            SecondaryButtonText = secondaryText,
            CloseButtonText = closeText,
            DefaultButton = primaryText != null ? ContentDialogButton.Primary : ContentDialogButton.Close
        };
    }

    /// <summary>
    /// 显示对话框。WinUI 在同一个 XamlRoot 上只允许存在一个 ContentDialog，
    /// 直接嵌套调用会抛 COMException(0x80000019): Only a single ContentDialog can be open at any time。
    /// 这里统一维护对话框栈：打开子对话框前先把父对话框挂起（隐藏），
    /// 子对话框关闭后再把父对话框原样显示回来，并返回父对话框最终真实的点击结果。
    /// </summary>
    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        if (dialog == null) throw new ArgumentNullException(nameof(dialog));

        var root = dialog.XamlRoot;
        if (root == null)
        {
            // 没设置 XamlRoot 时 WinUI 自己会给出明确的异常信息，这里不做额外包装
            return await dialog.ShowAsync();
        }

        var entry = new DialogEntry { Dialog = dialog };

        DialogEntry? parent;
        List<DialogEntry> stack;
        lock (Gate)
        {
            if (!OpenDialogs.TryGetValue(root, out var existing))
            {
                existing = new List<DialogEntry>();
                OpenDialogs[root] = existing;
            }
            stack = existing;
            parent = stack.Count > 0 ? stack[^1] : null;
        }

        if (parent != null) await SuspendAsync(parent);

        lock (Gate) stack.Add(entry);

        var result = ContentDialogResult.None;
        var attempts = 0;
        try
        {
            while (true)
            {
                try
                {
                    entry.ShowTask = dialog.ShowAsync();
                    result = await entry.ShowTask;
                    attempts = 0;
                }
                catch (Exception ex)
                {
                    // 可能同一 XamlRoot 上还有一个不受本服务管理的对话框正在关闭，稍等后重试一次
                    if (ex is COMException && attempts++ == 0)
                    {
                        await Task.Delay(200);
                        continue;
                    }
                    Log.Error(ex, "显示对话框失败: {Title}", dialog.Title);
                    result = ContentDialogResult.None;
                    break;
                }

                if (!entry.Suspended) break;

                // 被下级对话框借位，等它关闭后再重新显示
                await entry.ResumeSignal.Task;
                entry.Suspended = false;
                entry.ResumeSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                // 给 WinUI 一点时间完成子对话框的关闭清理，避免立刻 ShowAsync 撞上内部状态未复位
                await Task.Delay(80);
            }
        }
        finally
        {
            lock (Gate)
            {
                stack.Remove(entry);
                if (stack.Count == 0) OpenDialogs.Remove(root);
            }

            if (parent != null)
            {
                parent.Suspended = false;
                parent.ResumeSignal.TrySetResult(true);
            }
        }

        return result;
    }

    private static async Task SuspendAsync(DialogEntry entry)
    {
        entry.Suspended = true;
        try { entry.Dialog.Hide(); }
        catch (Exception ex) { Log.Debug(ex, "隐藏父对话框失败: {Title}", entry.Dialog.Title); }

        var showTask = entry.ShowTask;
        if (showTask == null) return;
        try { await showTask; }
        catch { /* Hide 会以 None 结束本次 ShowAsync，异常忽略即可 */ }
    }

    public static async Task<string?> ShowInputAsync(XamlRoot root, string title, string placeholder)
    {
        var input = new TextBox { PlaceholderText = placeholder, Width = 300 };
        var dlg = Create(root, title, input, "确定", null, "取消");
        var result = await ShowAsync(dlg);
        return result == ContentDialogResult.Primary ? input.Text?.Trim() : null;
    }

    public static async Task ShowErrorAsync(XamlRoot root, string message)
    {
        try
        {
            var dlg = Create(root, "错误", new TextBlock { Text = message });
            await ShowAsync(dlg);
        }
        catch (System.Exception ex) { Log.Debug(ex, "显示错误对话框失败"); }
    }

    public static async Task<bool> ShowConfirmAsync(XamlRoot root, string title, string message)
    {
        var dlg = Create(root, title, new TextBlock { Text = message }, "确定", null, "取消");
        var result = await ShowAsync(dlg);
        return result == ContentDialogResult.Primary;
    }
}
