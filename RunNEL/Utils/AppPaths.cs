/*
<RunNEL>
Copyright (C) <2025>  <RunNEL>

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/
using System;
using System.IO;

namespace RunNEL.Utils;

/// <summary>
/// 程序自己的数据（users.json / setting.json / plugins）必须落在 exe 同目录。
/// 原来这些路径都是相对「当前工作目录」的：用快捷方式、任务栏固定、或者被别的程序
/// 以不同工作目录拉起时，会读到另一个位置的文件，表现成「账号全没了、设置回到默认、
/// 插件不加载」。这里统一改成以 exe 目录为准，同时兼容旧版本已经写在当前目录的文件。
/// </summary>
public static class AppPaths
{
    public static string BaseDir { get; } = ResolveBaseDir();

    private static string ResolveBaseDir()
    {
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) return dir!;
        }
        catch
        {
            // 取不到就退回 AppContext
        }
        return AppContext.BaseDirectory;
    }

    /// <summary>数据文件路径：exe 目录里有就用它，否则沿用旧版本写在当前目录的那份。</summary>
    public static string Get(string fileName)
    {
        var inBase = Path.Combine(BaseDir, fileName);
        if (File.Exists(inBase)) return inBase;

        var inCwd = Path.Combine(Directory.GetCurrentDirectory(), fileName);
        if (File.Exists(inCwd)) return inCwd;

        return inBase;
    }

    /// <summary>目录路径（不存在时按 exe 目录算）。</summary>
    public static string Dir(string name)
    {
        var inBase = Path.Combine(BaseDir, name);
        if (Directory.Exists(inBase)) return inBase;

        var inCwd = Path.Combine(Directory.GetCurrentDirectory(), name);
        if (Directory.Exists(inCwd)) return inCwd;

        return inBase;
    }
}
