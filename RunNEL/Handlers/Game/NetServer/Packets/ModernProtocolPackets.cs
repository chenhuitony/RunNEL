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
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Codexus.Development.SDK.Connection;
using Codexus.Development.SDK.Enums;
using Codexus.Development.SDK.Event;
using Codexus.Development.SDK.Extensions;
using Codexus.Development.SDK.Manager;
using Codexus.Development.SDK.Packet;
using DotNetty.Buffers;
using DotNetty.Transport.Channels;
using Serilog;

namespace RunNEL.Handlers.Game.NetServer.Packets;

// SDK 的 EnumProtocolVersion 只到 1.21（767）。1.21.5 之后协议号是 770~774（1.21.11=774），
// SDK 里没有这些枚举成员，PacketManager 查不到对应版本的登录包，拦截器于是完全不参与登录握手：
// 服务端的加密请求被原样转发给客户端，网易的“消息认证”永远不会发生，客户端连上本地端口后干等，
// 最后报 Failed to connect to the server / Timed out。
// 下面的类按 1.21（767）的包结构补注册 770~780，把登录握手重新接管回来。

/// <summary>登录阶段：服务端 → 客户端 加密请求，同时触发网易消息认证。</summary>
[RegisterPacket(EnumConnectionState.Login, EnumPacketDirection.ClientBound, 1, new[]
{
    (EnumProtocolVersion)770, (EnumProtocolVersion)771, (EnumProtocolVersion)772, (EnumProtocolVersion)773,
    (EnumProtocolVersion)774, (EnumProtocolVersion)775, (EnumProtocolVersion)776, (EnumProtocolVersion)777,
    (EnumProtocolVersion)778, (EnumProtocolVersion)779, (EnumProtocolVersion)780
}, false)]
public class ModernEncryptionRequest : IPacket
{
    public string ServerId { get; set; } = "";
    public byte[] PublicKey { get; set; } = Array.Empty<byte>();
    public byte[] VerifyToken { get; set; } = Array.Empty<byte>();
    public bool ShouldAuthenticate { get; set; }
    public EnumProtocolVersion ClientProtocolVersion { get; set; }

    public void ReadFromBuffer(IByteBuffer buffer)
    {
        ServerId = buffer.ReadStringFromBuffer(20);
        PublicKey = buffer.ReadByteArrayFromBuffer();
        VerifyToken = buffer.ReadByteArrayFromBuffer();
        ShouldAuthenticate = buffer.ReadBoolean();
    }

    public void WriteToBuffer(IByteBuffer buffer)
    {
        buffer.WriteStringToBuffer(ServerId);
        buffer.WriteByteArrayToBuffer(PublicKey);
        buffer.WriteByteArrayToBuffer(VerifyToken);
        buffer.WriteBoolean(ShouldAuthenticate);
    }

    public bool HandlePacket(GameConnection connection)
    {
        try
        {
            var secretKey = RandomNumberGenerator.GetBytes(16);
            var hash = MinecraftHash(ServerId, secretKey, PublicKey);
            Log.Information("加密请求: serverId={ServerId} 认证={Auth} hash={Hash}", ServerId, ShouldAuthenticate, hash);
            if (!EventManager.Instance.TriggerEvent("channel_interceptor", new EventEncryptionRequest(connection, hash)).IsCancelled)
            {
                connection.OnJoinServer?.Invoke(hash);
            }

            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(PublicKey, out _);
            var response = new ModernEncryptionResponse
            {
                ClientProtocolVersion = EnumProtocolVersion.V1210,
                SecretKeyEncrypted = rsa.Encrypt(secretKey, RSAEncryptionPadding.Pkcs1),
                VerifyTokenEncrypted = rsa.Encrypt(VerifyToken, RSAEncryptionPadding.Pkcs1)
            };

            if (connection.ServerChannel == null)
            {
                Log.Error("Server channel is null");
                return false;
            }

            connection.ServerChannel.Configuration.AutoRead = false;
            connection.ServerChannel.WriteAndFlushAsync(response).ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully) return;
                try
                {
                    GameConnection.EnableEncryption(connection.ServerChannel, secretKey);
                    connection.ServerChannel.Configuration.AutoRead = true;
                    Log.Debug("已向服务端发送加密响应");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "启用加密失败");
                }
            });
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "处理加密请求失败");
            return false;
        }
    }

    /// <summary>MC 的 serverId 哈希：sha1(serverId + secret + publicKey) 反序取有符号十六进制。</summary>
    static string MinecraftHash(string serverId, byte[] secretKey, byte[] publicKey)
    {
        using var ms = new MemoryStream(20 + secretKey.Length + publicKey.Length);
        ms.Write(Encoding.Latin1.GetBytes(serverId));
        ms.Write(secretKey);
        ms.Write(publicKey);
        var bytes = SHA1.HashData(ms.ToArray());
        Array.Reverse(bytes);
        var value = new BigInteger(bytes);
        return value < 0 ? "-" + (-value).ToString("x").TrimStart('0') : value.ToString("x").TrimStart('0');
    }
}

/// <summary>登录阶段：客户端 → 服务端 加密响应（拦截器自己发给服务端）。</summary>
[RegisterPacket(EnumConnectionState.Login, EnumPacketDirection.ServerBound, 1, new[]
{
    (EnumProtocolVersion)770, (EnumProtocolVersion)771, (EnumProtocolVersion)772, (EnumProtocolVersion)773,
    (EnumProtocolVersion)774, (EnumProtocolVersion)775, (EnumProtocolVersion)776, (EnumProtocolVersion)777,
    (EnumProtocolVersion)778, (EnumProtocolVersion)779, (EnumProtocolVersion)780
}, false)]
public class ModernEncryptionResponse : IPacket
{
    public byte[] SecretKeyEncrypted { get; set; } = Array.Empty<byte>();
    public byte[] VerifyTokenEncrypted { get; set; } = Array.Empty<byte>();
    public EnumProtocolVersion ClientProtocolVersion { get; set; }

    public void ReadFromBuffer(IByteBuffer buffer)
    {
        SecretKeyEncrypted = buffer.ReadByteArrayFromBuffer();
        VerifyTokenEncrypted = buffer.ReadByteArrayFromBuffer();
    }

    public void WriteToBuffer(IByteBuffer buffer)
    {
        buffer.WriteByteArrayToBuffer(SecretKeyEncrypted);
        buffer.WriteByteArrayToBuffer(VerifyTokenEncrypted);
    }

    public bool HandlePacket(GameConnection connection) => false;
}

/// <summary>登录阶段：服务端 → 客户端 开启压缩（只作用于与服务端之间的链路）。</summary>
[RegisterPacket(EnumConnectionState.Login, EnumPacketDirection.ClientBound, 3, new[]
{
    (EnumProtocolVersion)770, (EnumProtocolVersion)771, (EnumProtocolVersion)772, (EnumProtocolVersion)773,
    (EnumProtocolVersion)774, (EnumProtocolVersion)775, (EnumProtocolVersion)776, (EnumProtocolVersion)777,
    (EnumProtocolVersion)778, (EnumProtocolVersion)779, (EnumProtocolVersion)780
}, false)]
public class ModernEnableCompression : IPacket
{
    public int CompressionThreshold { get; set; }
    public EnumProtocolVersion ClientProtocolVersion { get; set; }

    public void ReadFromBuffer(IByteBuffer buffer) => CompressionThreshold = buffer.ReadVarIntFromBuffer();

    public void WriteToBuffer(IByteBuffer buffer) => buffer.WriteVarInt(CompressionThreshold);

    public bool HandlePacket(GameConnection connection)
    {
        Log.Debug("服务端开启压缩: {Threshold}", CompressionThreshold);
        GameConnection.EnableCompression(connection.ServerChannel, CompressionThreshold);
        return true;
    }
}

/// <summary>登录阶段：客户端 → 服务端 登录确认，进入配置阶段。</summary>
[RegisterPacket(EnumConnectionState.Login, EnumPacketDirection.ServerBound, 3, new[]
{
    (EnumProtocolVersion)770, (EnumProtocolVersion)771, (EnumProtocolVersion)772, (EnumProtocolVersion)773,
    (EnumProtocolVersion)774, (EnumProtocolVersion)775, (EnumProtocolVersion)776, (EnumProtocolVersion)777,
    (EnumProtocolVersion)778, (EnumProtocolVersion)779, (EnumProtocolVersion)780
}, false)]
public class ModernLoginAcknowledged : IPacket
{
    public EnumProtocolVersion ClientProtocolVersion { get; set; }

    public void ReadFromBuffer(IByteBuffer buffer)
    {
    }

    public void WriteToBuffer(IByteBuffer buffer)
    {
    }

    public bool HandlePacket(GameConnection connection)
    {
        connection.State = EnumConnectionState.Configuration;
        Log.Debug("进入配置阶段");
        return false;
    }
}

/// <summary>配置阶段：服务端 → 客户端 结束配置。</summary>
[RegisterPacket(EnumConnectionState.Configuration, EnumPacketDirection.ClientBound, 3, new[]
{
    (EnumProtocolVersion)770, (EnumProtocolVersion)771, (EnumProtocolVersion)772, (EnumProtocolVersion)773,
    (EnumProtocolVersion)774, (EnumProtocolVersion)775, (EnumProtocolVersion)776, (EnumProtocolVersion)777,
    (EnumProtocolVersion)778, (EnumProtocolVersion)779, (EnumProtocolVersion)780
}, false)]
public class ModernFinishConfiguration : IPacket
{
    public EnumProtocolVersion ClientProtocolVersion { get; set; }

    public void ReadFromBuffer(IByteBuffer buffer)
    {
    }

    public void WriteToBuffer(IByteBuffer buffer)
    {
    }

    public bool HandlePacket(GameConnection connection) => false;
}

/// <summary>配置阶段：客户端 → 服务端 确认结束配置，回到游玩阶段。</summary>
[RegisterPacket(EnumConnectionState.Configuration, EnumPacketDirection.ServerBound, 3, new[]
{
    (EnumProtocolVersion)770, (EnumProtocolVersion)771, (EnumProtocolVersion)772, (EnumProtocolVersion)773,
    (EnumProtocolVersion)774, (EnumProtocolVersion)775, (EnumProtocolVersion)776, (EnumProtocolVersion)777,
    (EnumProtocolVersion)778, (EnumProtocolVersion)779, (EnumProtocolVersion)780
}, false)]
public class ModernAcknowledgeFinishConfiguration : IPacket
{
    public EnumProtocolVersion ClientProtocolVersion { get; set; }

    public void ReadFromBuffer(IByteBuffer buffer)
    {
    }

    public void WriteToBuffer(IByteBuffer buffer)
    {
    }

    public bool HandlePacket(GameConnection connection)
    {
        connection.State = EnumConnectionState.Play;
        Log.Debug("配置完成，进入游戏");
        return false;
    }
}

/// <summary>游玩阶段：服务端 → 客户端 重新进入配置阶段。</summary>
[RegisterPacket(EnumConnectionState.Play, EnumPacketDirection.ClientBound, 105, new[]
{
    (EnumProtocolVersion)770, (EnumProtocolVersion)771, (EnumProtocolVersion)772, (EnumProtocolVersion)773,
    (EnumProtocolVersion)774, (EnumProtocolVersion)775, (EnumProtocolVersion)776, (EnumProtocolVersion)777,
    (EnumProtocolVersion)778, (EnumProtocolVersion)779, (EnumProtocolVersion)780
}, false)]
public class ModernStartConfiguration : IPacket
{
    public EnumProtocolVersion ClientProtocolVersion { get; set; }

    public void ReadFromBuffer(IByteBuffer buffer)
    {
    }

    public void WriteToBuffer(IByteBuffer buffer)
    {
    }

    public bool HandlePacket(GameConnection connection)
    {
        connection.State = EnumConnectionState.Configuration;
        return false;
    }
}
