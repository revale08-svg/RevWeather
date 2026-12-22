using System;
using System.Globalization;

#if !WEATHER_NO_GAME
using System.Diagnostics;
using System.Threading;
using SharpDX.Direct3D11;
using DxDevice = SharpDX.Direct3D11.Device;
using DxDeviceContext = SharpDX.Direct3D11.DeviceContext;
#endif

namespace Revale.Weather
{
    public enum GpuLayerId
    {
        Coating = 0,
        Fog = 1,
        Precipitation = 2,
        Lightning = 3,
        Clouds = 4,
        Visor = 5,
        Spotlights = 6,
        Aurora = 7,
        AeroCondensation = 8,
        Imprints = 9,
        KickDust = 10,
        TrailDepression = 11,
        Count = 12,
    }

    /// <summary>
    /// Pure per-layer GPU time EMA tracker and sustained-over-limit safety cutoff.
    /// Compiled in both offline unit tests (WEATHER_NO_GAME) and the live Pulsar plugin.
    /// </summary>
    public sealed class LayerGpuBudget
    {
        public const double DefaultIdleDecaySeconds = 0.75;

        double _overLimitSince = -1.0;
        double _lastSampleSec = double.NegativeInfinity;
        volatile bool _isTripped;
        volatile string _tripReason;

        public float LastMs { get; private set; }
        public float AverageMs { get; private set; }
        public float PeakMs { get; private set; }
        public long Samples { get; private set; }
        public bool IsTripped { get { return _isTripped; } private set { _isTripped = value; } }
        public string TripReason { get { return _tripReason; } private set { _tripReason = value; } }
        public double LastSampleSec { get { return _lastSampleSec; } }

        public float GetDecayedAverageMs(double nowSec, double idleTimeoutSec = DefaultIdleDecaySeconds)
        {
            if (Samples <= 0 || double.IsNegativeInfinity(_lastSampleSec) || double.IsNaN(nowSec) || double.IsInfinity(nowSec))
                return 0f;
            if (nowSec - _lastSampleSec > idleTimeoutSec)
                return 0f;
            return AverageMs;
        }

        public bool RecordAndCheckCutoff(float gpuMs, double nowSec, float limitMs, double sustainSec = 4.0, double maxGapSec = 0.0, bool enforceCutoff = true)
        {
            if (float.IsNaN(gpuMs) || float.IsInfinity(gpuMs) || gpuMs < 0f)
                return enforceCutoff && IsTripped;

            if (double.IsNaN(nowSec) || double.IsInfinity(nowSec))
                return enforceCutoff && IsTripped;

            if (maxGapSec > 0.0 && !double.IsNegativeInfinity(_lastSampleSec) && (nowSec < _lastSampleSec || nowSec - _lastSampleSec > maxGapSec))
                _overLimitSince = -1.0;

            _lastSampleSec = nowSec;
            LastMs = gpuMs;
            Samples++;
            AverageMs = Samples == 1 ? gpuMs : (AverageMs * 0.90f + gpuMs * 0.10f);
            if (gpuMs > PeakMs) PeakMs = gpuMs;

            if (!enforceCutoff)
            {
                _overLimitSince = -1.0;
                IsTripped = false;
                TripReason = null;
                return false;
            }

            if (IsTripped)
                return true;

            if (limitMs > 0f && gpuMs > limitMs)
            {
                if (_overLimitSince < 0.0 || nowSec < _overLimitSince)
                    _overLimitSince = nowSec;

                if (nowSec - _overLimitSince >= sustainSec)
                {
                    IsTripped = true;
                    TripReason = string.Format(
                        CultureInfo.InvariantCulture,
                        "GPU {0:0.00}ms (avg {1:0.00}ms) exceeded {2:0.0}ms for {3:0.0}s",
                        gpuMs, AverageMs, limitMs, sustainSec);
                }
            }
            else
            {
                _overLimitSince = -1.0;
            }

            return IsTripped;
        }

        public void ResetOverLimitStreak()
        {
            _overLimitSince = -1.0;
        }

        public void ClearTrip()
        {
            _overLimitSince = -1.0;
            IsTripped = false;
            TripReason = null;
        }

        public void Reset()
        {
            _overLimitSince = -1.0;
            _lastSampleSec = double.NegativeInfinity;
            LastMs = 0f;
            AverageMs = 0f;
            PeakMs = 0f;
            Samples = 0;
            IsTripped = false;
            TripReason = null;
        }
    }

#if !WEATHER_NO_GAME
    /// <summary>
    /// Asynchronous 4-slot D3D11 timestamp ring supporting independent per-layer brackets
    /// and a single shared TimestampDisjoint frequency query.
    /// D3D11 rule: Timestamp End() brackets run on the pass draw context (deferred or immediate);
    /// TimestampDisjoint Begin()/End() and GetData(DoNotFlush) run exclusively on the immediate context.
    /// </summary>
    public sealed class GpuTimer : IDisposable
    {
        public const float DefaultCoatingLimitMs = 2.0f;
        public const float DefaultFogLimitMs = 2.0f;
        public const float DefaultPrecipAndLightningLimitMs = 2.0f;
        public const float DefaultCloudsLimitMs = 4.5f;
        public const float DefaultVisorLimitMs = 1.5f;
        public const float DefaultSpotlightsLimitMs = 1.5f;
        public const float DefaultAuroraLimitMs = 4.0f;
        public const float DefaultAeroLimitMs = 1.0f;
        public const float DefaultImprintsLimitMs = 1.0f;
        public const float DefaultKickDustLimitMs = 0.8f;
        public const float DefaultTrailDepressionLimitMs = 1.0f;
        public const float DefaultCombinedLimitMs = 6.0f;
        public const double DefaultSustainSeconds = 4.0;

        const int RingSize = 4;
        const double FreqRefreshIntervalSec = 2.0;
        const double ActiveSampleWindowSec = 0.35;

        sealed class LayerSlot
        {
            public readonly Query[] Start = new Query[RingSize];
            public readonly Query[] End = new Query[RingSize];
            public readonly int[] Pending = new int[RingSize];
            public readonly LayerGpuBudget Budget = new LayerGpuBudget();
            public int WriteIdx;
            public int PendingCount;
            public double LastCompletedSec = -10.0;
        }

        readonly LayerSlot[] _layers = new LayerSlot[(int)GpuLayerId.Count];
        readonly LayerGpuBudget _precipAndLightningBudget = new LayerGpuBudget();
        readonly LayerGpuBudget _combinedBudget = new LayerGpuBudget();
        readonly object _stateLock = new object();
        volatile bool _cutoffEnabled;

        DxDevice _device;
        Query _freqQuery;
        bool _freqPending;
        long _gpuFreq;
        double _nextFreqRefreshSec;
        double _lastPrecipLightningSec = -10.0;
        double _lastCombinedSec = -10.0;
        int _totalPending;
        int _initCount;

        public GpuTimer()
        {
            for (int i = 0; i < _layers.Length; i++)
                _layers[i] = new LayerSlot();
        }

        public const double IdleDecaySeconds = LayerGpuBudget.DefaultIdleDecaySeconds;

        public bool HasPending { get { return Volatile.Read(ref _totalPending) > 0; } }
        public long GpuFrequencyHz { get { return _gpuFreq; } }
        public int InitCount { get { return _initCount; } }
        public LayerGpuBudget PrecipAndLightningBudget { get { return _precipAndLightningBudget; } }
        public LayerGpuBudget CombinedBudget { get { return _combinedBudget; } }

        public bool CutoffEnabled { get { return _cutoffEnabled; } }

        public void SetCutoffEnabled(bool enabled)
        {
            lock (_stateLock)
            {
                bool changed = _cutoffEnabled != enabled;
                _cutoffEnabled = enabled;
                if (!enabled || changed)
                    ClearAllTripsLocked();
            }
        }

        public void ClearAllTrips()
        {
            lock (_stateLock)
            {
                ClearAllTripsLocked();
            }
        }

        void ClearAllTripsLocked()
        {
            for (int i = 0; i < _layers.Length; i++)
                _layers[i].Budget.ClearTrip();
            _precipAndLightningBudget.ClearTrip();
            _combinedBudget.ClearTrip();
        }

        public float GetLayerAverageMs(GpuLayerId layer)
        {
            return GetLayerAverageMs(layer, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        }

        public float GetLayerAverageMs(GpuLayerId layer, double nowSec)
        {
            int idx = (int)layer;
            if (idx < 0 || idx >= _layers.Length)
                throw new ArgumentOutOfRangeException("layer");
            LayerSlot slot = _layers[idx];
            if (slot.LastCompletedSec < 0.0 || (nowSec - slot.LastCompletedSec) > IdleDecaySeconds)
                return 0f;
            return slot.Budget.GetDecayedAverageMs(nowSec, IdleDecaySeconds);
        }

        public float TotalAverageMs
        {
            get { return GetTotalAverageMs(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency); }
        }

        public float GetTotalAverageMs(double nowSec)
        {
            float sum = 0f;
            for (int i = 0; i < _layers.Length; i++)
                sum += GetLayerAverageMs((GpuLayerId)i, nowSec);
            return sum;
        }

        public LayerGpuBudget GetBudget(GpuLayerId layer)
        {
            int idx = (int)layer;
            if (idx < 0 || idx >= _layers.Length)
                throw new ArgumentOutOfRangeException("layer");
            return _layers[idx].Budget;
        }

        public bool IsLayerTripped(GpuLayerId layer)
        {
            if (!_cutoffEnabled)
                return false;
            var budget = GetBudget(layer);
            if (budget.IsTripped || _combinedBudget.IsTripped)
                return true;
            if ((layer == GpuLayerId.Precipitation || layer == GpuLayerId.Lightning) && _precipAndLightningBudget.IsTripped)
                return true;
            return false;
        }

        public bool Init(DxDevice device)
        {
            if (device == null) return false;
            if (SharedGpuResources.SameDevice(_device, device)) return true;

            Dispose();
            _device = device;
            try
            {
                _freqQuery = new Query(device, new QueryDescription { Type = QueryType.TimestampDisjoint });
                var qTs = new QueryDescription { Type = QueryType.Timestamp };
                for (int l = 0; l < _layers.Length; l++)
                {
                    var slot = _layers[l];
                    for (int i = 0; i < RingSize; i++)
                    {
                        slot.Start[i] = new Query(device, qTs);
                        slot.End[i] = new Query(device, qTs);
                        Volatile.Write(ref slot.Pending[i], 0);
                    }
                    slot.WriteIdx = 0;
                    slot.PendingCount = 0;
                    slot.LastCompletedSec = -10.0;
                }
                Volatile.Write(ref _totalPending, 0);
                _freqPending = false;
                _gpuFreq = 0;
                _nextFreqRefreshSec = 0.0;
                _lastPrecipLightningSec = -10.0;
                _lastCombinedSec = -10.0;
                _initCount++;
                return true;
            }
            catch
            {
                Dispose();
                return false;
            }
        }

        public int Begin(GpuLayerId layer, DxDeviceContext ctx)
        {
            int idx = (int)layer;
            if (_device == null || ctx == null || idx < 0 || idx >= _layers.Length)
                return -1;

            LayerSlot layerSlot = _layers[idx];
            int ringIdx = layerSlot.WriteIdx;
            if (Volatile.Read(ref layerSlot.Pending[ringIdx]) != 0)
                return -1;

            layerSlot.WriteIdx = (ringIdx + 1) % RingSize;
            try
            {
                ctx.End(layerSlot.Start[ringIdx]);
                return ringIdx;
            }
            catch
            {
                return -1;
            }
        }

        public void End(GpuLayerId layer, DxDeviceContext ctx, int ringIdx)
        {
            int idx = (int)layer;
            if (ringIdx < 0 || ringIdx >= RingSize || _device == null || ctx == null || idx < 0 || idx >= _layers.Length)
                return;

            LayerSlot layerSlot = _layers[idx];
            try
            {
                ctx.End(layerSlot.End[ringIdx]);
                Volatile.Write(ref layerSlot.Pending[ringIdx], 1);
                Interlocked.Increment(ref layerSlot.PendingCount);
                Interlocked.Increment(ref _totalPending);
            }
            catch { }
        }

        public void PollOnImmediate(DxDeviceContext immediateCtx, WeatherConfig cfg, Action<string> log)
        {
            if (_device == null || immediateCtx == null)
                return;

            lock (_stateLock)
            {
                bool enforce = cfg != null && cfg.EnableGpuSafetyCutoff;
                bool changed = _cutoffEnabled != enforce;
                _cutoffEnabled = enforce;
                if (!enforce || changed)
                    ClearAllTripsLocked();
            }

            bool hasPending = HasPending;
            if (!hasPending && !_freqPending && _gpuFreq > 0)
                return;

            double nowSec = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

            if (!_freqPending)
            {
                if (_gpuFreq <= 0 || nowSec >= _nextFreqRefreshSec)
                {
                    try
                    {
                        immediateCtx.Begin(_freqQuery);
                        immediateCtx.End(_freqQuery);
                        _freqPending = true;
                    }
                    catch { }
                }
            }
            else
            {
                QueryDataTimestampDisjoint disj;
                if (immediateCtx.GetData(_freqQuery, AsynchronousFlags.DoNotFlush, out disj))
                {
                    _freqPending = false;
                    if (!disj.Disjoint && disj.Frequency > 0)
                    {
                        _gpuFreq = disj.Frequency;
                        _nextFreqRefreshSec = nowSec + FreqRefreshIntervalSec;
                    }
                }
            }

            if (_gpuFreq <= 0 || !hasPending)
                return;

            bool anyCompleted = false;
            bool precipOrLightningCompleted = false;

            for (int l = 0; l < _layers.Length; l++)
            {
                LayerSlot layerSlot = _layers[l];
                if (Volatile.Read(ref layerSlot.PendingCount) <= 0)
                    continue;

                float limit = GetDefaultLimit((GpuLayerId)l);
                for (int i = 0; i < RingSize; i++)
                {
                    if (Volatile.Read(ref layerSlot.Pending[i]) == 0)
                        continue;

                    long t0, t1;
                    if (!immediateCtx.GetData(layerSlot.Start[i], AsynchronousFlags.DoNotFlush, out t0))
                        continue;
                    if (!immediateCtx.GetData(layerSlot.End[i], AsynchronousFlags.DoNotFlush, out t1))
                        continue;

                    Volatile.Write(ref layerSlot.Pending[i], 0);
                    Interlocked.Decrement(ref layerSlot.PendingCount);
                    Interlocked.Decrement(ref _totalPending);
                    if (t1 < t0) continue;

                    double msD = (t1 - t0) * 1000.0 / _gpuFreq;
                    if (msD < 0.0 || msD > 250.0) continue; // ignore disjoint clock glitches

                    bool wasTripped;
                    bool nowTripped;
                    string tripReason = null;
                    lock (_stateLock)
                    {
                        bool enforceNow = _cutoffEnabled && cfg != null && cfg.EnableGpuSafetyCutoff;
                        if (nowSec - layerSlot.LastCompletedSec > 0.5)
                            layerSlot.Budget.ResetOverLimitStreak();

                        wasTripped = layerSlot.Budget.IsTripped;
                        nowTripped = layerSlot.Budget.RecordAndCheckCutoff((float)msD, nowSec, limit, DefaultSustainSeconds, maxGapSec: 0.5, enforceCutoff: enforceNow);
                        layerSlot.LastCompletedSec = nowSec;
                        if (!wasTripped && nowTripped)
                            tripReason = layerSlot.Budget.TripReason;
                    }
                    anyCompleted = true;

                    if (l == (int)GpuLayerId.Precipitation || l == (int)GpuLayerId.Lightning)
                        precipOrLightningCompleted = true;

                    if (!wasTripped && nowTripped && log != null)
                        log("SAFETY CUTOFF [" + ((GpuLayerId)l) + "]: " + tripReason + " — disabling layer (/rw reset to re-enable)");
                }
            }

            if (precipOrLightningCompleted)
            {
                bool wasTripped;
                bool nowTripped;
                string tripReason = null;
                lock (_stateLock)
                {
                    bool enforceNow = _cutoffEnabled && cfg != null && cfg.EnableGpuSafetyCutoff;
                    if (nowSec - _lastPrecipLightningSec > 0.5)
                        _precipAndLightningBudget.ResetOverLimitStreak();
                    _lastPrecipLightningSec = nowSec;

                    float plSum = 0f;
                    LayerSlot pSlot = _layers[(int)GpuLayerId.Precipitation];
                    LayerSlot lSlot = _layers[(int)GpuLayerId.Lightning];
                    if (nowSec - pSlot.LastCompletedSec <= ActiveSampleWindowSec) plSum += pSlot.Budget.LastMs;
                    if (nowSec - lSlot.LastCompletedSec <= ActiveSampleWindowSec) plSum += lSlot.Budget.LastMs;

                    wasTripped = _precipAndLightningBudget.IsTripped;
                    nowTripped = _precipAndLightningBudget.RecordAndCheckCutoff(plSum, nowSec, DefaultPrecipAndLightningLimitMs, DefaultSustainSeconds, maxGapSec: 0.5, enforceCutoff: enforceNow);
                    if (!wasTripped && nowTripped)
                        tripReason = _precipAndLightningBudget.TripReason;
                }
                if (!wasTripped && nowTripped && log != null)
                    log("SAFETY CUTOFF [Precip+Lightning]: " + tripReason + " — disabling layer (/rw reset to re-enable)");
            }

            if (anyCompleted)
            {
                bool wasTripped;
                bool nowTripped;
                string tripReason = null;
                lock (_stateLock)
                {
                    bool enforceNow = _cutoffEnabled && cfg != null && cfg.EnableGpuSafetyCutoff;
                    if (nowSec - _lastCombinedSec > 0.5)
                        _combinedBudget.ResetOverLimitStreak();
                    _lastCombinedSec = nowSec;

                    float totalSum = 0f;
                    for (int l = 0; l < _layers.Length; l++)
                    {
                        if (nowSec - _layers[l].LastCompletedSec <= ActiveSampleWindowSec)
                            totalSum += _layers[l].Budget.LastMs;
                    }
                    float combinedLimit = (cfg != null && cfg.GpuSafetyMs > 0f) ? cfg.GpuSafetyMs : DefaultCombinedLimitMs;
                    wasTripped = _combinedBudget.IsTripped;
                    nowTripped = _combinedBudget.RecordAndCheckCutoff(totalSum, nowSec, combinedLimit, DefaultSustainSeconds, maxGapSec: 0.5, enforceCutoff: enforceNow);
                    if (!wasTripped && nowTripped)
                        tripReason = _combinedBudget.TripReason;
                }
                if (!wasTripped && nowTripped && log != null)
                    log("SAFETY CUTOFF [Combined]: " + tripReason + " — disabling weather layers (/rw reset to re-enable)");
            }
        }

        public void ResetLayer(GpuLayerId layer)
        {
            lock (_stateLock)
            {
                int idx = (int)layer;
                if (idx >= 0 && idx < _layers.Length)
                {
                    _layers[idx].Budget.Reset();
                    _layers[idx].LastCompletedSec = -10.0;
                }
                if (layer == GpuLayerId.Precipitation || layer == GpuLayerId.Lightning)
                {
                    _precipAndLightningBudget.Reset();
                    _lastPrecipLightningSec = -10.0;
                }
                _combinedBudget.Reset();
                _lastCombinedSec = -10.0;
            }
        }

        public void ResetAll()
        {
            lock (_stateLock)
            {
                for (int i = 0; i < _layers.Length; i++)
                {
                    _layers[i].Budget.Reset();
                    _layers[i].LastCompletedSec = -10.0;
                }
                _precipAndLightningBudget.Reset();
                _combinedBudget.Reset();
                _lastPrecipLightningSec = -10.0;
                _lastCombinedSec = -10.0;
            }
        }

        public static float GetDefaultLimitMs(GpuLayerId layer)
        {
            switch (layer)
            {
                case GpuLayerId.Coating: return DefaultCoatingLimitMs;
                case GpuLayerId.Fog: return DefaultFogLimitMs;
                case GpuLayerId.Precipitation:
                case GpuLayerId.Lightning: return DefaultPrecipAndLightningLimitMs;
                case GpuLayerId.Clouds: return DefaultCloudsLimitMs;
                case GpuLayerId.Visor: return DefaultVisorLimitMs;
                case GpuLayerId.Spotlights: return DefaultSpotlightsLimitMs;
                case GpuLayerId.Aurora: return DefaultAuroraLimitMs;
                case GpuLayerId.AeroCondensation: return DefaultAeroLimitMs;
                case GpuLayerId.Imprints: return DefaultImprintsLimitMs;
                case GpuLayerId.KickDust: return DefaultKickDustLimitMs;
                case GpuLayerId.TrailDepression: return DefaultTrailDepressionLimitMs;
                default: return DefaultCombinedLimitMs;
            }
        }

        static float GetDefaultLimit(GpuLayerId layer)
        {
            return GetDefaultLimitMs(layer);
        }

        public void Dispose()
        {
            try { if (_freqQuery != null) _freqQuery.Dispose(); } catch { }
            _freqQuery = null;
            _freqPending = false;
            _gpuFreq = 0;
            _lastPrecipLightningSec = -10.0;
            _lastCombinedSec = -10.0;
            Volatile.Write(ref _totalPending, 0);
            for (int l = 0; l < _layers.Length; l++)
            {
                LayerSlot slot = _layers[l];
                slot.LastCompletedSec = -10.0;
                for (int i = 0; i < RingSize; i++)
                {
                    try { if (slot.Start[i] != null) slot.Start[i].Dispose(); } catch { }
                    try { if (slot.End[i] != null) slot.End[i].Dispose(); } catch { }
                    slot.Start[i] = null;
                    slot.End[i] = null;
                    Volatile.Write(ref slot.Pending[i], 0);
                }
                slot.PendingCount = 0;
            }
            _device = null;
        }
    }
#endif
}
