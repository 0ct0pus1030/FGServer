using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using kcp2k;

public class LanServer
{
    private KcpServer server;
    private Dictionary<int, int> connToPlayer = new(); // connId -> 0 or 1

    private bool[] ready = new bool[2];
    private bool isGaming = false;

    // 极简存储：Key = (frameId, playerId), Value = 原始字节（去掉Type和FrameId头）
    private Dictionary<(int frame, int player), byte[]> inputStorage = new();
    private int currentFrame = 0;
    private const float FIXED_DT = 1f / 30f;

    // 包格式约定（客户端必须遵守）：
    // Input 包: [Type(1) + FrameId(4) + Payload(2+字节)] 
    // Broadcast 包: [Type(1) + FrameId(4) + Payload0(N) + Payload1(N)]

    public LanServer(ushort port)
    {
        var config = new KcpConfig(
            DualMode: false,
            RecvBufferSize: 1024 * 1024,
            SendBufferSize: 1024 * 1024,
            Mtu: 1400,
            NoDelay: true,
            Interval: 10,
            FastResend: 2,
            CongestionWindow: false,
            SendWindowSize: 32,
            ReceiveWindowSize: 128
        );

        server = new KcpServer(OnConnect, OnData, OnDisconnect, OnError, config);
    }

    public void Start()
    {
        server.Start(7777);
        Console.WriteLine("[Server] 启动，等待2人连接...");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        double accumulator = 0;

        while (true)
        {
            server.Tick();
            accumulator += sw.Elapsed.TotalSeconds;
            sw.Restart();

            while (accumulator >= FIXED_DT)
            {
                if (isGaming) FixedUpdate();
                accumulator -= FIXED_DT;
            }
            Thread.Sleep(1);
        }
    }

    void OnConnect(int connId)
    {
        if (connToPlayer.Count >= 2)
        {
            server.Disconnect(connId);
            return;
        }

        int playerId = connToPlayer.Count;
        connToPlayer[connId] = playerId;
        server.Send(connId, new byte[] { (byte)PacketType.AssignId, (byte)playerId }, KcpChannel.Reliable);
        Console.WriteLine($"[Server] 玩家{playerId}连接");
    }

    void OnDisconnect(int connId)
    {
        if (connToPlayer.TryGetValue(connId, out int playerId))
        {
            Console.WriteLine($"[Server] 玩家{playerId}断开");
            connToPlayer.Remove(connId);
            ready[playerId] = false;
            isGaming = false;
        }
    }

    void OnData(int connId, ArraySegment<byte> seg, KcpChannel ch)
    {
        if (seg.Count == 0) return;

        byte[] data = new byte[seg.Count];
        Buffer.BlockCopy(seg.Array, seg.Offset, data, 0, seg.Count);

        var type = (PacketType)data[0];

        if (type == PacketType.Ready && connToPlayer.TryGetValue(connId, out int pid))
        {
            ready[pid] = true;
            Console.WriteLine($"[Server] 玩家{pid}准备");
            if (ready[0] && ready[1] && !isGaming) StartGame();
        }
        else if (type == PacketType.Input && isGaming && connToPlayer.TryGetValue(connId, out int playerId))
        {
            // 【最小解析】只读前5字节：Type(1) + FrameId(4)
            if (data.Length < 5) return;

            int frameId = BitConverter.ToInt32(data, 1);

            // 剩余部分作为黑盒存储（Payload = Buttons + Direction + 可能的其他数据）
            byte[] payload = new byte[data.Length - 5];
            Buffer.BlockCopy(data, 5, payload, 0, payload.Length);

            inputStorage[(frameId, playerId)] = payload;

            if (frameId % 30 == 0)
                Console.WriteLine($"[Server] 存: 帧{frameId} 玩家{playerId} 长度{payload.Length}");
        }
    }

    void OnError(int connId, ErrorCode code, string msg)
    {
        Console.WriteLine($"[Error] {connId}: {code}");
    }

    void StartGame()
    {
        isGaming = true;
        currentFrame = 0;
        inputStorage.Clear();

        byte[] startPacket = new byte[5];
        startPacket[0] = (byte)PacketType.GameStart;
        BitConverter.GetBytes(currentFrame).CopyTo(startPacket, 1);

        foreach (var kv in connToPlayer)
        {
            server.Send(kv.Key, startPacket, KcpChannel.Reliable);
        }

        Console.WriteLine($"[Server] 游戏开始！起始帧: {currentFrame}");

        
    }

    void FixedUpdate()
    {
        // 检查两个玩家是否都有当前帧的输入，没有就补空
        byte[][] payloads = new byte[2][];

        for (int i = 0; i < 2; i++)
        {
            if (!inputStorage.TryGetValue((currentFrame, i), out payloads[i]))
            {
                // 空输入：2字节（Buttons=0, Direction=5/中立）
                payloads[i] = new byte[] { 0, 5 };
            }
        }

        // 构造广播包：[Type(1) + FrameId(4) + Payload0 + Payload1]
        using (var ms = new MemoryStream())
        {
            ms.WriteByte((byte)PacketType.Broadcast);
            ms.Write(BitConverter.GetBytes(currentFrame), 0, 4);
            ms.Write(payloads[0], 0, payloads[0].Length);
            ms.Write(payloads[1], 0, payloads[1].Length);

            var packet = ms.ToArray();
            foreach (var kv in connToPlayer)
                server.Send(kv.Key, packet, KcpChannel.Reliable);
        }

        if (currentFrame % 30 == 0)
            Console.WriteLine($"[Server] 广播帧 {currentFrame}");

        // 清理旧数据（防止内存无限增长）
        var keysToRemove = new List<(int, int)>();
        foreach (var key in inputStorage.Keys)
        {
            if (key.Item1 < currentFrame - 300) // 保留10秒
                keysToRemove.Add(key);
        }
        foreach (var key in keysToRemove)
            inputStorage.Remove(key);

        currentFrame++;
    }
}

