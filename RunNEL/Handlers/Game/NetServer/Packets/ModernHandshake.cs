/*
<RunNEL>
Copyright (C) <2025>  <RunNEL>

This program is free software: you can redistribute it and/or modify
it under the terms of the GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.
*/
using System;
using Codexus.Development.SDK.Connection;
using Codexus.Development.SDK.Enums;
using Codexus.Development.SDK.Extensions;
using Codexus.Development.SDK.Packet;
using DotNetty.Buffers;
using Serilog;

namespace RunNEL.Handlers.Game.NetServer.Packets;

// SDK 自带的 CHandshake 只读取「版本/地址/端口/下一状态」四个字段，写回时也只写这四个，
// 并且会把地址改成 ForwardAddress + "\0FORGE"。实测网易 1.21.11 服务端收到这种握手后一声不响
// （客户端干等 25 秒后 Timed out）。
// 关键点：握手包到达时协议版本还是 None（版本号由握手包自己带），所以这里必须注册到 None 上，
// 靠 JoinGame 里 RegisterPacketFromAssembly 的注册顺序覆盖 SDK 的 CHandshake。
[RegisterPacket(EnumConnectionState.Handshaking, EnumPacketDirection.ServerBound, 0, new[]
{
    EnumProtocolVersion.None,
    (EnumProtocolVersion)770, (EnumProtocolVersion)771, (EnumProtocolVersion)772, (EnumProtocolVersion)773,
    (EnumProtocolVersion)774, (EnumProtocolVersion)775, (EnumProtocolVersion)776, (EnumProtocolVersion)777,
    (EnumProtocolVersion)778, (EnumProtocolVersion)779, (EnumProtocolVersion)780
}, false)]
public class ModernHandshake : IPacket
{
    public int ProtocolVersion { get; set; }
    public string ServerAddress { get; set; } = "";
    public int ServerPort { get; set; }
    public int NextState { get; set; }
    public byte[] Tail { get; set; } = Array.Empty<byte>();
    public EnumProtocolVersion ClientProtocolVersion { get; set; }

    public void ReadFromBuffer(IByteBuffer buffer)
    {
        ProtocolVersion = buffer.ReadVarIntFromBuffer();
        ServerAddress = buffer.ReadStringFromBuffer(255);
        ServerPort = buffer.ReadUnsignedShort();
        NextState = buffer.ReadVarIntFromBuffer();
        var remain = buffer.ReadableBytes;
        if (remain > 0)
        {
            Tail = new byte[remain];
            buffer.ReadBytes(Tail);
        }
    }

    public void WriteToBuffer(IByteBuffer buffer)
    {
        buffer.WriteVarInt(ProtocolVersion);
        buffer.WriteStringToBuffer(ServerAddress);
        buffer.WriteShort(ServerPort);
        buffer.WriteVarInt(NextState);
        if (Tail.Length > 0) buffer.WriteBytes(Tail);
    }

    public bool HandlePacket(GameConnection connection)
    {
        connection.ProtocolVersion = (EnumProtocolVersion)ProtocolVersion;
        connection.State = (EnumConnectionState)NextState;
        var original = ServerAddress;
        ServerAddress = connection.ForwardAddress;
        ServerPort = connection.ForwardPort;
        Log.Information("握手转发: {Orig} -> {Addr}:{Port} 协议={Ver} 附加={Tail}B",
            original, ServerAddress, ServerPort, ProtocolVersion, Tail.Length);
        return false;
    }
}
