/*
<RunNEL>
Copyright (C) <2025>  <RunNEL>

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/
using System;
using System.Threading.Tasks;
using Codexus.Development.SDK.Connection;
using DotNetty.Buffers;
using DotNetty.Common.Utilities;
using DotNetty.Buffers;
using DotNetty.Transport.Channels;
using Serilog;

namespace RunNEL.Handlers.Game.NetServer;

/// <summary>
/// 诊断用抓包器：挂在拦截器的客户端/服务端通道上，打印原始字节，
/// 用来确认网易服务端到底回了什么（或什么都没回）。
/// </summary>
public class NetTap(string tag) : ChannelDuplexHandler
{
    public override void ChannelRead(IChannelHandlerContext context, object message)
    {
        if (message is IByteBuffer buffer)
        {
            Log.Information("[TAP {Tag}] <- {Len}B {Hex}", tag, buffer.ReadableBytes, Dump(buffer));
        }
        context.FireChannelRead(message);
    }

    public override Task WriteAsync(IChannelHandlerContext context, object message)
    {
        if (message is IByteBuffer buffer)
        {
            Log.Information("[TAP {Tag}] -> {Len}B {Hex}", tag, buffer.ReadableBytes, Dump(buffer));
        }
        return context.WriteAsync(message);
    }

    static string Dump(IByteBuffer buffer)
    {
        try
        {
            var len = Math.Min(64, buffer.ReadableBytes);
            var sb = new System.Text.StringBuilder(); for (var i = 0; i < len; i++) sb.Append(buffer.GetByte(buffer.ReaderIndex + i).ToString("x2")).Append(i + 1 == len ? "" : " "); return sb.ToString();
        }
        catch
        {
            return "(dump failed)";
        }
    }
}

