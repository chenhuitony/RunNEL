/*
<RunNEL>
Copyright (C) <2025>  <RunNEL>

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/
using System;
using Codexus.Cipher.Protocol;
using Serilog;

namespace RunNEL.type;

internal static class AppState
{
    private static readonly object X19Lock = new();
    private static WPFLauncher? _x19;

    /// <summary>
    /// 全局唯一的 WPFLauncher 实例，全进程复用，且永不 Dispose。
    /// 注意：WPFLauncher.Dispose() 会把 SDK 内部的静态 HttpWrapper（及其 HttpClient）一起释放，
    /// 之后整个进程里任何 new WPFLauncher() / GetLatestVersionAsync() 都会抛
    /// ObjectDisposedException: Cannot access a disposed object. 'System.Net.Http.HttpClient'。
    /// 这个静态字段是 readonly 的，一旦被释放无法通过反射重建，只能重启程序，
    /// 所以任何调用方都不要对 WPFLauncher 使用 using/Dispose，统一从这里取。
    /// </summary>
    public static WPFLauncher X19
    {
        get
        {
            lock (X19Lock)
            {
                return _x19 ??= new WPFLauncher();
            }
        }
    }

    public static Services? Services;
    public static bool Debug;
    public static string AutoDisconnectOnBan;

    /// <summary>
    /// 获取启动器版本号，失败时返回空串而不是让调用方直接崩掉。
    /// </summary>
    public static string GetLauncherVersion()
    {
        try
        {
            return WPFLauncher.GetLatestVersionAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "获取启动器版本失败");
            return string.Empty;
        }
    }
}
