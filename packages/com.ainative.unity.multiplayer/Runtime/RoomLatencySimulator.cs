#nullable enable
using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace AiNative.Unity.Multiplayer
{
    /// <summary>单个房间客户端的主线程测试工具。两方向分别按发送顺序排队，延迟设置只影响新入队的消息。</summary>
    public sealed class RoomLatencySimulator
    {
        internal delegate void Receive(long generation, ReadOnlySpan<byte> bytes);

        private readonly Receive _receive;
        private readonly Func<double> _now, _nextRandom;
        private Queue<(double Due, UniTaskCompletionSource Ready)> _outbound = new();
        private readonly Queue<(double Arrival, double Due, long Generation, byte[] Bytes)> _inbound = new();
        private int _uplink, _downlink, _jitter;

        internal RoomLatencySimulator(Receive receive)
            : this(receive, () => Time.realtimeSinceStartupAsDouble, new System.Random().NextDouble) { }

        internal RoomLatencySimulator(Receive receive, Func<double> now, Func<double> nextRandom)
        {
            _receive = receive;
            _now = now;
            _nextRandom = nextRandom;
        }

        public int UplinkMilliseconds
        {
            get => _uplink;
            set => _uplink = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        public int DownlinkMilliseconds
        {
            get => _downlink;
            set => _downlink = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        /// <summary>每条收发消息独立采样的正负波动幅度。负延迟取零，同方向仍按原顺序交付。</summary>
        public int JitterMilliseconds
        {
            get => _jitter;
            set => _jitter = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        private double SampleDelayMilliseconds(int baseline)
        {
            if (_jitter == 0) { return baseline; }
            return Math.Max(0, baseline + (2 * _nextRandom() - 1) * _jitter);
        }

        /// <summary>刚交付的消息在本机下行队列中实际等待的时长，单位为秒。</summary>
        public double LastDownlinkSeconds { get; private set; }

        internal UniTask WaitForUplinkAsync()
        {
            double delay = SampleDelayMilliseconds(_uplink);
            if (delay == 0 && _outbound.Count == 0) { return UniTask.CompletedTask; }
            var ready = new UniTaskCompletionSource();
            _outbound.Enqueue((_now() + delay / 1000d, ready));
            return ready.Task;
        }

        internal void ReceiveFrame(long generation, ReadOnlySpan<byte> bytes)
        {
            double delay = SampleDelayMilliseconds(_downlink);
            if (delay == 0 && _inbound.Count == 0)
            {
                LastDownlinkSeconds = 0;
                _receive(generation, bytes);
                return;
            }
            double now = _now();
            // 网络回调借出的缓冲区只在本次调用内有效。
            _inbound.Enqueue((now, now + delay / 1000d, generation, bytes.ToArray()));
        }

        /// <summary>启用模拟的宿主在每次 Update 调用，包括连接和等待回复期间。降低延迟时仍先交付队首。</summary>
        public void ProcessDueFrames()
        {
            double now = _now();
            while (_outbound.Count > 0 && _outbound.Peek().Due <= now)
            {
                _outbound.Dequeue().Ready.TrySetResult();
            }
            while (_inbound.Count > 0 && _inbound.Peek().Due <= now)
            {
                var frame = _inbound.Dequeue();
                LastDownlinkSeconds = now - frame.Arrival;
                _receive(frame.Generation, frame.Bytes);
            }
        }

        internal Action? DetachConnection()
        {
            _inbound.Clear();
            LastDownlinkSeconds = 0;
            if (_outbound.Count == 0) { return null; }
            // 取消会同步唤醒等待发送的调用者。它可以立即重连并向新的队列发送 Hello。
            var retired = _outbound;
            _outbound = new();
            return () =>
            {
                while (retired.Count > 0) { retired.Dequeue().Ready.TrySetCanceled(); }
            };
        }
    }
}
