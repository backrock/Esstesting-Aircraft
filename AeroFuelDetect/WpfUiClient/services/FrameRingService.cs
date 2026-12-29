using System;

namespace WpfAppUI.Services
{
    /// <summary>
    /// 流程循环要用的那一帧：只留“记录口径”用得到的字段，不存 JSON、不存状态字、不存 AR 报文。
    /// 拉力线程（300 ms 泵）填一份推进环，流程线程按秒来取，两边不共享任何对象。
    /// </summary>
    internal readonly struct SampleFrameModel
    {
        public readonly long TsMs;          // 帧时间戳（ms），只用来判断这一帧属于哪一秒
        public readonly double T1, T2, T3, T4, T5, T6, T7;   // 七个热电偶
        public readonly double WaterIn, WaterOut;   // 进水 / 出水（PLC DM0007 / DM0008，×0.1）
        public readonly double WaterRate;   // 水流速率 L/min
        public readonly double Pressure;    // 流体压力（bar，显示口径）
        public readonly double FluidTemp;   // 流体温度 ℃
        public readonly double Flow;        // 流体流量 L/min
        public readonly bool PlcOk;         // 这一帧 PLC 是否正常（不正常不参与统计）

        public SampleFrameModel(
            long tsMs,
            double t1, double t2, double t3, double t4, double t5, double t6, double t7,
            double waterIn, double waterOut,
            double waterRate, double pressure, double fluidTemp, double flow, bool plcOk)
        {
            TsMs = tsMs;
            T1 = t1; T2 = t2; T3 = t3; T4 = t4; T5 = t5; T6 = t6; T7 = t7;
            WaterIn = waterIn; WaterOut = waterOut;
            WaterRate = waterRate;
            Pressure = pressure;
            FluidTemp = fluidTemp;
            Flow = flow;
            PlcOk = plcOk;
        }
    }

    /// <summary>
    /// 跨线程环形缓冲：生产者（300 ms 泵）只追加、永不阻塞；消费者（流程循环）按自己的节奏整批取走。
    /// 满了覆盖最老的并记 dropped，取数时带回给调用方打日志——宁可标丢帧，也不能悄悄少算。
    /// 锁内只做索引与一次数组拷贝，不做任何运算、不做序列化。
    /// </summary>
    internal sealed class FrameRingService
    {
        /// <summary>默认容量：3.3 帧/秒 × 180 秒 ≈ 600 帧，约 60 KB。</summary>
        public const int DefaultCapacity = 600;

        private readonly SampleFrameModel[] _buf;
        private readonly object _mu = new object();
        private int _start;      // 最老一条的位置
        private int _count;      // 当前条数
        private long _dropped;   // 从上一次取数以来被覆盖丢失的条数

        public FrameRingService(int capacity = DefaultCapacity)
        {
            if (capacity < 8) capacity = 8;
            _buf = new SampleFrameModel[capacity];
        }

        public int Capacity => _buf.Length;

        public int Count
        {
            get { lock (_mu) return _count; }
        }

        /// <summary>生产者：追加一帧。永不阻塞，满了覆盖最老一条。</summary>
        public void Push(SampleFrameModel frame)
        {
            lock (_mu)
            {
                if (_count == _buf.Length)
                {
                    _start = (_start + 1) % _buf.Length;
                    _count--;
                    _dropped++;
                }
                _buf[(_start + _count) % _buf.Length] = frame;
                _count++;
            }
        }

        /// <summary>消费者：把当前所有未取的帧整批取走（按时间顺序），并带回期间丢弃条数。</summary>
        public int Take(out SampleFrameModel[] frames, out long dropped)
        {
            lock (_mu)
            {
                if (_count == 0)
                {
                    frames = Array.Empty<SampleFrameModel>();
                    dropped = _dropped;
                    _dropped = 0;
                    return 0;
                }

                var n = _count;
                frames = new SampleFrameModel[n];
                for (var i = 0; i < n; i++)
                    frames[i] = _buf[(_start + i) % _buf.Length];

                _start = (_start + n) % _buf.Length;
                _count = 0;
                dropped = _dropped;
                _dropped = 0;
                return n;
            }
        }

        /// <summary>清空（流程开始一段时调用，避免拿到上一段残留的帧）。</summary>
        public void Clear()
        {
            lock (_mu)
            {
                _start = 0;
                _count = 0;
                _dropped = 0;
            }
        }
    }
}
