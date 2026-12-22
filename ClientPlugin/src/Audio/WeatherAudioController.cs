using System;
using System.Collections.Generic;
using VRageMath;

#if !WEATHER_NO_GAME
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Sandbox;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using SharpDX.XAudio2;
using VRage.Audio;
#endif

namespace Revale.Weather
{
    public struct ThunderAcousticParams
    {
        public float DelaySec;
        public float Volume;
        public float PitchScale;
    }

    public struct AmbientAcousticParams
    {
        public float Volume;
        public float PitchScale;
    }

    public struct QueuedThunder
    {
        public long StrikeId;
        public Vector3D StrikePosition;
        public Vector3D CameraPosition;
        public string SoundCue;
        public float DelaySec;
        public float ElapsedSec;
        public float Volume;
        public float PitchScale;
        public float DistanceMeters;
        public CameraShelterState Shelter;
        public bool HelmetClosed;
        public bool RealisticSound;
        /// <summary>Play as a 2D cabin cue (sonic boom Onboard bank).</summary>
        public bool Force2D;
        /// <summary>Emit at the exact world position instead of the 35 m directional ring (WAV boom banks use the engine 3D distance curve).</summary>
        public bool TrueEmitterPosition;
    }

    /// <summary>
    /// Speed-of-sound thunder scheduler and shelter/cockpit/wind-gust acoustic calculator.
    /// Pure acoustic math and deterministic queue logic compile offline under WEATHER_NO_GAME;
    /// live SE 1.211 MyEntity3DSoundEmitter pool runs under !WEATHER_NO_GAME with Sync.IsDedicated guard.
    /// </summary>
    public sealed class WeatherAudioController
    {
        public const string ExternalUnderwaterAudioFilterKey = "HopelessWorlds.UnderwaterAudioFilter/1";
        const float AirCutoffHz = 20000f;
        const float SurfaceCutoffHz = 360f;
        const float DeepCutoffHz = 220f;
        const float SurfaceVolumeScale = 0.48f;
        const float DeepVolumeScale = 0.30f;
        const float UnderwaterDepthScaleM = 15f;
        const float UnderwaterBypassThreshold = 1e-4f;
        const float UnderwaterOneOverQ = 0.85f;
        const int DefaultVoiceSampleRate = 48000;

        public static float ComputeUnderwaterCutoffHz(float underwaterFactor, float depthMeters)
        {
            float m = Clamp01Finite(underwaterFactor);
            if (m <= UnderwaterBypassThreshold)
                return AirCutoffHz;
            float depth = (depthMeters > 0f && !float.IsNaN(depthMeters) && !float.IsInfinity(depthMeters)) ? depthMeters : 0f;
            float depthT = Clamp(depth / UnderwaterDepthScaleM, 0f, 1f);
            float subHz = Lerp(SurfaceCutoffHz, DeepCutoffHz, depthT);
            return AirCutoffHz * (float)Math.Pow(subHz / AirCutoffHz, m);
        }

        public static float ComputeUnderwaterXAudio2Freq(float cutoffHz, int sampleRate)
        {
            if (sampleRate <= 0 || float.IsNaN(cutoffHz) || float.IsInfinity(cutoffHz))
                return 1.0f;
            if (cutoffHz >= sampleRate / 6.0f)
                return 1.0f;
            if (cutoffHz <= 0f)
                return 0.002f;
            double rad = 2.0 * Math.Sin(Math.PI * cutoffHz / sampleRate);
            return Clamp((float)rad, 0.002f, 1.0f);
        }

        public static float ComputeUnderwaterVolumeScale(float underwaterFactor, float depthMeters)
        {
            float m = Clamp01Finite(underwaterFactor);
            float depth = (depthMeters > 0f && !float.IsNaN(depthMeters) && !float.IsInfinity(depthMeters)) ? depthMeters : 0f;
            float depthT = Clamp(depth / UnderwaterDepthScaleM, 0f, 1f);
            float subGain = Lerp(SurfaceVolumeScale, DeepVolumeScale, depthT);
            return Lerp(1.0f, subGain, m);
        }

        public static bool IsExternalUnderwaterAudioFilterActive(double nowMonoSec, object rawHeartbeat)
        {
            double[] arr = rawHeartbeat as double[];
            if (arr == null || arr.Length < 2 || double.IsNaN(nowMonoSec) || double.IsInfinity(nowMonoSec))
                return false;
            double age = nowMonoSec - arr[0];
            return age >= -0.25 && age <= 0.5 && arr[1] > 1e-4;
        }

        public const float SpeedOfSoundMps = 343.0f;
        public const float MaxThunderDelaySec = 10.0f;
        public const float RealisticHelmetMultiplier = 0.30f;
        public const string DefaultThunderCue = "WM_Lightning";

        const int MaxPendingThunder = 32;
        const int SeenStrikeHistoryCapacity = 64;
        const double FireTimeEpsilonSec = 1e-6;

        struct PendingEntry
        {
            public QueuedThunder Data;
            public double ElapsedSecD;
        }

        readonly List<PendingEntry> _pending = new List<PendingEntry>(MaxPendingThunder);
        readonly long[] _seenIds = new long[SeenStrikeHistoryCapacity];
        readonly bool[] _seenValid = new bool[SeenStrikeHistoryCapacity];
        int _seenCursor;

        readonly Action<QueuedThunder> _onPlayThunder;
        readonly Action<string> _log;

#if !WEATHER_NO_GAME
        const int EmitterPoolSize = 8;
        MyEntity3DSoundEmitter[] _emitterPool;
        MySoundPair[] _soundPairPool;
        int _emitterCursor;
        int _playedLogCount;
        float _lastUnderwaterFactor;
        float _lastUnderwaterEyeDepthM;

        // Isolated XAudio2 runtime so headless / Torch servers never load SharpDX.XAudio2 types during WeatherAudioController type load.
        static class XAudio2Runtime
        {
            static readonly ConcurrentDictionary<IntPtr, SourceVoice> _weatherFilteredVoices = new ConcurrentDictionary<IntPtr, SourceVoice>();
            static readonly FilterParameters _underwaterBypassFilter = new FilterParameters
            {
                Type = FilterType.LowPassFilter,
                Frequency = 1.0f,
                OneOverQ = 1.0f,
            };
            static PropertyInfo _sourceVoiceNativeProp;
            static bool _sourceVoiceNativePropAttempted;

            internal static void Apply(IMySourceVoice voice, float underwaterFactor, float depthMeters, bool externalFilterActive)
            {
                if (externalFilterActive)
                {
                    DropAllTracked();
                    return;
                }
                if (underwaterFactor <= UnderwaterBypassThreshold)
                {
                    RestoreAllTracked();
                    return;
                }
                if (voice == null || !voice.IsValid)
                    return;
                SourceVoice native = ResolveNativeVoice(voice);
                if (native == null || native.IsDisposed)
                    return;
                IntPtr ptr = native.NativePointer;
                if (ptr == IntPtr.Zero)
                    return;
                try
                {
                    float cutoffHz = ComputeUnderwaterCutoffHz(underwaterFactor, depthMeters);
                    if (cutoffHz < AirCutoffHz - 10f)
                    {
                        int sr = native.VoiceDetails.InputSampleRate;
                        if (sr <= 0) sr = DefaultVoiceSampleRate;
                        native.SetFilterParameters(new FilterParameters
                        {
                            Type = FilterType.LowPassFilter,
                            Frequency = ComputeUnderwaterXAudio2Freq(cutoffHz, sr),
                            OneOverQ = UnderwaterOneOverQ,
                        });
                        _weatherFilteredVoices[ptr] = native;
                    }
                    else if (_weatherFilteredVoices.ContainsKey(ptr))
                    {
                        native.SetFilterParameters(_underwaterBypassFilter);
                        SourceVoice ignored;
                        _weatherFilteredVoices.TryRemove(ptr, out ignored);
                    }
                }
                catch
                {
                }
            }

            internal static void RestoreAllTracked()
            {
                if (_weatherFilteredVoices.IsEmpty)
                    return;
                foreach (KeyValuePair<IntPtr, SourceVoice> kv in _weatherFilteredVoices)
                {
                    SourceVoice sv = kv.Value;
                    try
                    {
                        if (sv != null && !sv.IsDisposed && sv.NativePointer == kv.Key)
                            sv.SetFilterParameters(_underwaterBypassFilter);
                    }
                    catch
                    {
                    }
                    SourceVoice ignored;
                    _weatherFilteredVoices.TryRemove(kv.Key, out ignored);
                }
            }

            internal static void DropAllTracked()
            {
                if (!_weatherFilteredVoices.IsEmpty)
                    _weatherFilteredVoices.Clear();
            }

            static SourceVoice ResolveNativeVoice(IMySourceVoice voice)
            {
                if (!_sourceVoiceNativePropAttempted)
                {
                    _sourceVoiceNativePropAttempted = true;
                    try
                    {
                        _sourceVoiceNativeProp = voice.GetType().GetProperty("Voice", BindingFlags.Instance | BindingFlags.Public);
                    }
                    catch
                    {
                        _sourceVoiceNativeProp = null;
                    }
                }
                if (_sourceVoiceNativeProp == null)
                    return null;
                try
                {
                    return _sourceVoiceNativeProp.GetValue(voice, null) as SourceVoice;
                }
                catch
                {
                    return null;
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void ApplyVoiceUnderwaterFilterInternal(IMySourceVoice voice, float underwaterFactor, float depthMeters, bool externalFilterActive)
        {
            XAudio2Runtime.Apply(voice, underwaterFactor, depthMeters, externalFilterActive);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void RestoreTrackedVoicesInternal()
        {
            XAudio2Runtime.RestoreAllTracked();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void DropTrackedVoicesInternal()
        {
            XAudio2Runtime.DropAllTracked();
        }

        public static void ApplyVoiceUnderwaterFilter(IMySourceVoice voice, float underwaterFactor, float depthMeters, bool externalFilterActive)
        {
            if (Sync.IsDedicated) return;
            ApplyVoiceUnderwaterFilterInternal(voice, underwaterFactor, depthMeters, externalFilterActive);
        }

        public static void RestoreAllUnderwaterFilteredVoices()
        {
            if (Sync.IsDedicated) return;
            RestoreTrackedVoicesInternal();
        }

        void ApplyUnderwaterToLiveEmitters(float underwaterFactor, float depthMeters, bool externalFilterActive)
        {
            if (Sync.IsDedicated)
                return;
            if (externalFilterActive)
            {
                DropTrackedVoicesInternal();
                return;
            }
            if (underwaterFactor <= UnderwaterBypassThreshold)
            {
                RestoreTrackedVoicesInternal();
                return;
            }
            if (_emitterPool == null)
                return;
            for (int i = 0; i < _emitterPool.Length; i++)
            {
                MyEntity3DSoundEmitter emitter = _emitterPool[i];
                if (emitter == null || !emitter.IsPlaying || emitter.Sound == null)
                    continue;
                ApplyVoiceUnderwaterFilterInternal(emitter.Sound, underwaterFactor, depthMeters, false);
            }
        }
#endif

        public int PendingThunderCount
        {
            get { return _pending.Count; }
        }

        public bool HasPlayingEmitters
        {
            get
            {
#if !WEATHER_NO_GAME
                if (_emitterPool == null) return false;
                for (int i = 0; i < _emitterPool.Length; i++)
                {
                    if (_emitterPool[i] != null && _emitterPool[i].IsPlaying)
                        return true;
                }
#endif
                return false;
            }
        }

        public WeatherAudioController(Action<QueuedThunder> onPlayThunder = null, Action<string> log = null)
        {
            _onPlayThunder = onPlayThunder;
            _log = log;
        }

        public static ThunderAcousticParams ComputeThunderAcoustic(
            float distanceMeters,
            CameraShelterState shelter,
            bool helmetClosed,
            bool realisticSound,
            float thunderVolumeScale = 1.0f)
        {
            float d = SanitizeDistance(distanceMeters);
            float delay = Clamp(d / SpeedOfSoundMps, 0.0f, MaxThunderDelaySec);

            // Close (< 250 m): sharp crack (~1.05..1.12); distant (> 600 m): deeper rolling rumble (~0.68..0.85)
            float pitch;
            if (d <= 250.0f)
            {
                pitch = Lerp(1.12f, 1.05f, d / 250.0f);
            }
            else if (d <= 600.0f)
            {
                pitch = Lerp(1.05f, 0.85f, (d - 250.0f) / 350.0f);
            }
            else
            {
                float t = Clamp((d - 600.0f) / 2400.0f, 0.0f, 1.0f);
                pitch = Lerp(0.85f, 0.68f, t);
            }

            float distAtten;
            if (d >= 18000.0f)
            {
                distAtten = 0.0f;
            }
            else
            {
                distAtten = 1.0f / (1.0f + d / 1400.0f);
                if (d <= 12000.0f)
                {
                    distAtten = Math.Max(distAtten, 0.18f);
                }
                else
                {
                    float floorAt12k = Math.Max(1.0f / (1.0f + 12000.0f / 1400.0f), 0.18f);
                    float t = (d - 12000.0f) / 6000.0f;
                    distAtten = Lerp(floorAt12k, 0.0f, t);
                }
            }
            float shelterGain = GetShelterGain(shelter);
            float helmetGain = (realisticSound && helmetClosed) ? RealisticHelmetMultiplier : 1.0f;
            float scale = SanitizeScale(thunderVolumeScale);
            float volume = Clamp(distAtten * shelterGain * helmetGain * scale, 0.0f, 2.0f);

            return new ThunderAcousticParams
            {
                DelaySec = delay,
                Volume = volume,
                PitchScale = pitch,
            };
        }

        /// <summary>
        /// Projects distant lightning strikes onto a directional ring around the listener
        /// (default 35 m) so XAudio2 preserves exact 3D stereo panning without double distance
        /// attenuation or the 5000 m MaxDistance hard culling cutoff in Audio_Weather.sbc.
        /// </summary>
        public static Vector3D ComputeDirectionalEmitterPosition(
            Vector3D listenerPos,
            Vector3D strikePos,
            double ringDistanceMeters = 35.0)
        {
            if (!IsFiniteVec3D(listenerPos) || !IsFiniteVec3D(strikePos))
                return IsFiniteVec3D(listenerPos) ? listenerPos : Vector3D.Zero;

            double ring = (double.IsNaN(ringDistanceMeters) || double.IsInfinity(ringDistanceMeters) || ringDistanceMeters <= 0.0)
                ? 35.0
                : ringDistanceMeters;
            Vector3D delta = strikePos - listenerPos;
            double dist = delta.Length();
            if (double.IsNaN(dist) || double.IsInfinity(dist) || dist <= ring || dist <= 1e-4)
                return strikePos;

            return listenerPos + (delta / dist) * ring;
        }

        public static AmbientAcousticParams ComputeAmbientGain(
            float weatherIntensity,
            float windGust,
            CameraShelterState shelter,
            bool helmetClosed,
            bool realisticSound)
        {
            float intensity = Clamp01Finite(weatherIntensity);
            float gust = Clamp01Finite(windGust);
            float shelterGain = GetShelterGain(shelter);
            float helmetGain = (realisticSound && helmetClosed) ? RealisticHelmetMultiplier : 1.0f;

            float volume = Clamp(intensity * (1.0f + 0.22f * gust) * shelterGain * helmetGain, 0.0f, 1.5f);
            float pitch = Clamp(0.94f + 0.14f * gust, 0.5f, 2.0f);

            return new AmbientAcousticParams
            {
                Volume = volume,
                PitchScale = pitch,
            };
        }

        public void QueueThunder(
            long strikeId,
            Vector3D strikePos,
            Vector3D cameraPos,
            string soundCue,
            float baseGain,
            CameraShelterState shelter,
            bool helmetClosed,
            bool realisticSound,
            float volumeScale = 1.0f,
            bool isDedicated = false)
        {
#if !WEATHER_NO_GAME
            if (Sync.IsDedicated)
                return;
#endif
            if (isDedicated)
                return;

            if (!IsFiniteVec3D(strikePos) || !IsFiniteVec3D(cameraPos))
                return;

            if (IsStrikeSeen(strikeId))
                return;

            RecordSeenStrike(strikeId);

            double distD = Vector3D.Distance(strikePos, cameraPos);
            float distMeters = (double.IsNaN(distD) || double.IsInfinity(distD) || distD < 0.0)
                ? 0.0f
                : (float)Math.Min(distD, 50000.0);

            ThunderAcousticParams acoustic = ComputeThunderAcoustic(
                distMeters,
                shelter,
                helmetClosed,
                realisticSound,
                volumeScale);

            float safeBaseGain = SanitizeScale(baseGain);
            float finalVolume = Clamp(acoustic.Volume * safeBaseGain, 0.0f, 2.0f);
            string cue = string.IsNullOrEmpty(soundCue) ? DefaultThunderCue : soundCue;

            if (_pending.Count >= MaxPendingThunder)
                _pending.RemoveAt(0);

            _pending.Add(new PendingEntry
            {
                Data = new QueuedThunder
                {
                    StrikeId = strikeId,
                    StrikePosition = strikePos,
                    CameraPosition = cameraPos,
                    SoundCue = cue,
                    DelaySec = acoustic.DelaySec,
                    ElapsedSec = 0.0f,
                    Volume = finalVolume,
                    PitchScale = acoustic.PitchScale,
                    DistanceMeters = distMeters,
                    Shelter = shelter,
                    HelmetClosed = helmetClosed,
                    RealisticSound = realisticSound,
                },
                ElapsedSecD = 0.0,
            });
        }

        /// <summary>
        /// Dispatches a zero-extra-delay directional sonic boom cue (BT-11 Part 1: retarded Mach-cone
        /// crossing already encodes acoustic travel time, so DelaySec is strictly 0 with zero double-delay).
        /// Applies shelter/cockpit/helmet muffling and shares the 8-emitter pool cleanly.
        /// </summary>
        public void QueueImmediateBoom(
            long eventId,
            Vector3D emitPos,
            Vector3D cameraPos,
            string soundCue,
            float baseGain,
            float pitchScale,
            CameraShelterState shelter,
            bool helmetClosed,
            bool realisticSound,
            float volumeScale = 1.0f,
            bool isDedicated = false)
        {
            QueueBoomInternal(eventId, emitPos, cameraPos, soundCue, baseGain, pitchScale, shelter, helmetClosed,
                realisticSound, volumeScale, isDedicated, false, false);
        }

        /// <summary>Directory holding assets/Audio (dev) or Audio (staged Pulsar Local) with the four clean-room boom WAVs.</summary>
        public string AssetRoot { get; set; }

        /// <summary>Test seam: non-null forces WAV-bank availability instead of probing the live audio engine.</summary>
        public bool? WavBanksOverride { get; set; }

        /// <summary>Test seam: non-null forces Large-Grid bank availability instead of probing the live cue bank.</summary>
        public bool? LargeBankOverride { get; set; }

        bool LargeBankAvailable()
        {
            if (LargeBankOverride.HasValue)
                return LargeBankOverride.Value;
#if !WEATHER_NO_GAME
            return SonicBoomAudioBank.LargeBankRegistered;
#else
            return false;
#endif
        }

        bool WavBanksAvailable()
        {
            if (WavBanksOverride.HasValue)
                return WavBanksOverride.Value;
#if !WEATHER_NO_GAME
            return SonicBoomAudioBank.EnsureRegistered(AssetRoot, _log);
#else
            return false;
#endif
        }

        /// <summary>
        /// Queues a sonic boom through the clean-room WAV banks (Onboard 2D cabin thump at full volume, or Close/Far/VeryFar played
        /// at the true 3D retarded emission position; large-grid ships use the deeper Large_* bank when registered). Falls back to the WM_Lightning cue when the WAVs could not be registered.
        /// Returns true when a WAV bank cue was used.
        /// </summary>
        public bool QueueSonicBoom(
            long eventId,
            Vector3D emitPos,
            Vector3D cameraPos,
            bool isOnboard,
            float baseGain,
            float pitchScale,
            CameraShelterState shelter,
            bool helmetClosed,
            bool realisticSound,
            float volumeScale = 1.0f,
            bool isDedicated = false,
            bool isLargeGrid = false)
        {
            if (!IsFiniteVec3D(emitPos) || !IsFiniteVec3D(cameraPos))
                return false;
            if (WavBanksAvailable())
            {
                double d = Vector3D.Distance(emitPos, cameraPos);
                string cue = SonicBoomAudioBank.SelectBoomCueBank(isOnboard, (float)Math.Min(d, 50000.0), isLargeGrid, isLargeGrid && LargeBankAvailable());
                QueueBoomInternal(eventId, emitPos, cameraPos, cue, baseGain, 1.0f, shelter, helmetClosed,
                    realisticSound, volumeScale, isDedicated, isOnboard, true);
                return true;
            }
            QueueBoomInternal(eventId, emitPos, cameraPos, SonicBoomCore.SonicBoomCue, baseGain, pitchScale, shelter,
                helmetClosed, realisticSound, volumeScale, isDedicated, false, false);
            return false;
        }

        void QueueBoomInternal(
            long eventId,
            Vector3D emitPos,
            Vector3D cameraPos,
            string soundCue,
            float baseGain,
            float pitchScale,
            CameraShelterState shelter,
            bool helmetClosed,
            bool realisticSound,
            float volumeScale,
            bool isDedicated,
            bool onboard,
            bool wavBacked)
        {
#if !WEATHER_NO_GAME
            if (Sync.IsDedicated)
                return;
#endif
            if (isDedicated)
                return;

            if (!IsFiniteVec3D(emitPos) || !IsFiniteVec3D(cameraPos))
                return;

            // Namespace sonic boom IDs into a distinct bit range so they never collide with lightning StrikeIds.
            long namespacedId = eventId ^ unchecked((long)0x534F4E4943000000UL);
            if (IsStrikeSeen(namespacedId))
                return;
            RecordSeenStrike(namespacedId);

            double distD = Vector3D.Distance(emitPos, cameraPos);
            float distMeters = (double.IsNaN(distD) || double.IsInfinity(distD) || distD < 0.0)
                ? 0.0f
                : (float)Math.Min(distD, 50000.0);

            float safeScale = SanitizeScale(volumeScale);
            float safeGain = SanitizeScale(baseGain);
            float finalVolume;
            if (wavBacked && onboard)
            {
                // Cabin thump: punchy full volume, no shelter/helmet/thunder muffle.
                finalVolume = Clamp(Clamp(safeGain, 0.85f, 1.0f) * safeScale, 0.0f, 2.0f);
            }
            else
            {
                float shelterGain = GetShelterGain(shelter);
                float helmetGain = (realisticSound && helmetClosed) ? RealisticHelmetMultiplier : 1.0f;
                finalVolume = Clamp(safeGain * shelterGain * helmetGain * safeScale, 0.0f, 2.0f);
            }
            float safePitch = (float.IsNaN(pitchScale) || float.IsInfinity(pitchScale)) ? 1.15f : Clamp(pitchScale, 0.5f, 2.0f);
            string cue = string.IsNullOrEmpty(soundCue) ? DefaultThunderCue : soundCue;

            if (finalVolume <= 1e-4f)
                return;

            if (_pending.Count >= MaxPendingThunder)
                _pending.RemoveAt(0);

            _pending.Add(new PendingEntry
            {
                Data = new QueuedThunder
                {
                    StrikeId = namespacedId,
                    StrikePosition = emitPos,
                    CameraPosition = cameraPos,
                    SoundCue = cue,
                    DelaySec = 0.0f,
                    ElapsedSec = 0.0f,
                    Volume = finalVolume,
                    PitchScale = safePitch,
                    DistanceMeters = distMeters,
                    Shelter = shelter,
                    HelmetClosed = helmetClosed,
                    RealisticSound = realisticSound,
                    Force2D = wavBacked && onboard,
                    TrueEmitterPosition = wavBacked && !onboard,
                },
                ElapsedSecD = 0.0,
            });
        }

        public void Update(double dt, bool hasPlanet, bool isDedicated, float underwaterFactor = 0f, float underwaterEyeDepthM = 0f)
        {
#if !WEATHER_NO_GAME
            if (Sync.IsDedicated)
                isDedicated = true;
#endif
            if (isDedicated)
            {
                Clear();
                return;
            }
            if (!hasPlanet)
            {
                // Drop queued weather thunder in deep space, restore any tracked underwater LPF voices, and let playing cues finish.
                _pending.Clear();
#if !WEATHER_NO_GAME
                _lastUnderwaterFactor = 0f;
                _lastUnderwaterEyeDepthM = 0f;
                RestoreAllUnderwaterFilteredVoices();
#endif
                return;
            }

#if !WEATHER_NO_GAME
            _lastUnderwaterFactor = underwaterFactor;
            _lastUnderwaterEyeDepthM = underwaterEyeDepthM;
            double nowMono = HopelessUnderwaterContract.MonoSeconds();
            object heartbeat = AppDomain.CurrentDomain.GetData(ExternalUnderwaterAudioFilterKey);
            bool externalFilterActive = IsExternalUnderwaterAudioFilterActive(nowMono, heartbeat);
            ApplyUnderwaterToLiveEmitters(underwaterFactor, underwaterEyeDepthM, externalFilterActive);
#endif

            double safeDt = (double.IsNaN(dt) || double.IsInfinity(dt) || dt <= 0.0)
                ? 0.0
                : Math.Min(dt, 10.0);

            int i = 0;
            while (i < _pending.Count)
            {
                PendingEntry entry = _pending[i];
                entry.ElapsedSecD += safeDt;
                entry.Data.ElapsedSec = (float)entry.ElapsedSecD;

                if (entry.ElapsedSecD + FireTimeEpsilonSec >= entry.Data.DelaySec)
                {
                    QueuedThunder due = entry.Data;
                    _pending.RemoveAt(i);
                    DispatchThunder(due);
                }
                else
                {
                    _pending[i] = entry;
                    i++;
                }
            }
        }

        public void Clear()
        {
            _pending.Clear();
            Array.Clear(_seenIds, 0, _seenIds.Length);
            Array.Clear(_seenValid, 0, _seenValid.Length);
            _seenCursor = 0;

#if !WEATHER_NO_GAME
            _playedLogCount = 0;
            StopLiveEmitters();
            if (MySession.Static == null)
            {
                _emitterPool = null;
                _soundPairPool = null;
                _emitterCursor = 0;
            }
#endif
        }

        void DispatchThunder(QueuedThunder thunder)
        {
            if (_onPlayThunder != null)
            {
                _onPlayThunder(thunder);
                return;
            }

#if !WEATHER_NO_GAME
            PlayThunderLive(thunder);
#endif
        }

#if !WEATHER_NO_GAME
        void PlayThunderLive(QueuedThunder thunder)
        {
            if (Sync.IsDedicated || MyAudio.Static == null || MySandboxGame.Static == null)
                return;

            if (thunder.Volume <= 1e-4f)
                return;

            try
            {
                EnsureEmitterPool();

                int chosen = -1;
                for (int i = 0; i < EmitterPoolSize; i++)
                {
                    int idx = (_emitterCursor + i) % EmitterPoolSize;
                    if (!_emitterPool[idx].IsPlaying)
                    {
                        chosen = idx;
                        break;
                    }
                }
                if (chosen < 0)
                {
                    chosen = _emitterCursor;
                    _emitterPool[chosen].StopSound(forced: true, cleanUp: true, cleanupSound: false);
                }
                _emitterCursor = (chosen + 1) % EmitterPoolSize;

                MyEntity3DSoundEmitter emitter = _emitterPool[chosen];
                MySoundPair pair = _soundPairPool[chosen];

                Vector3D listenerPos = MySector.MainCamera != null ? MySector.MainCamera.Position : thunder.CameraPosition;
                string cueName = string.IsNullOrEmpty(thunder.SoundCue) ? DefaultThunderCue : thunder.SoundCue;
                bool force2D = thunder.Force2D;
                bool trueEmit = thunder.TrueEmitterPosition;
                if (SonicBoomAudioBank.IsSonicBoomCue(cueName))
                {
                    if (!SonicBoomAudioBank.EnsureRegistered(AssetRoot, _log))
                    {
                        // Audio engine rebuilt its cue bank and the WAVs could not be re-registered: degrade to the stock cue.
                        cueName = DefaultThunderCue;
                        force2D = false;
                        trueEmit = false;
                    }
                    else if (!LargeBankAvailable())
                    {
                        // Large bank absent from the (re)built cue bank: use the standard twin.
                        cueName = SonicBoomAudioBank.ToStandardCue(cueName);
                    }
                }
                Vector3D emitterPos = trueEmit
                    ? thunder.StrikePosition
                    : ComputeDirectionalEmitterPosition(listenerPos, thunder.StrikePosition, 35.0);
                // Cabin thump plays at its authored level (<= 1.0); stock-cue and 3D boom paths keep the 1.35x live boost.
                float liveGain = force2D ? Clamp(thunder.Volume, 0.0f, 1.0f) : Clamp(thunder.Volume * 1.35f, 0.0f, 2.0f);
                double nowMono = HopelessUnderwaterContract.MonoSeconds();
                object heartbeat = AppDomain.CurrentDomain.GetData(ExternalUnderwaterAudioFilterKey);
                bool externalFilterActive = IsExternalUnderwaterAudioFilterActive(nowMono, heartbeat);
                if (!externalFilterActive && _lastUnderwaterFactor > UnderwaterBypassThreshold)
                    liveGain = Clamp(liveGain * ComputeUnderwaterVolumeScale(_lastUnderwaterFactor, _lastUnderwaterEyeDepthM), 0.0f, 2.0f);

                pair.Init(cueName, useLog: false);
                emitter.SetPosition(emitterPos);
                emitter.VolumeMultiplier = liveGain;
                emitter.PlaySound(pair, stopPrevious: true, skipIntro: false, force2D: force2D, alwaysHearOnRealistic: true);

                emitter.VolumeMultiplier = liveGain;
                if (emitter.Sound != null)
                {
                    emitter.Sound.FrequencyRatio = thunder.PitchScale;
                    ApplyVoiceUnderwaterFilter(emitter.Sound, _lastUnderwaterFactor, _lastUnderwaterEyeDepthM, externalFilterActive);
                }

                if (_log != null && _playedLogCount < 5)
                {
                    _playedLogCount++;
                    _log(string.Format(
                        CultureInfo.InvariantCulture,
                        "[WeatherAudioController] Thunder played (dist={0:0}m, delay={1:0.00}s, vol={2:0.00}, pitch={3:0.00}, cue={4})",
                        thunder.DistanceMeters,
                        thunder.DelaySec,
                        liveGain,
                        thunder.PitchScale,
                        cueName));
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                    _log("[WeatherAudioController] PlayThunderLive failed: " + ex.Message);
            }
        }

        void EnsureEmitterPool()
        {
            if (_emitterPool != null)
                return;

            _emitterPool = new MyEntity3DSoundEmitter[EmitterPoolSize];
            _soundPairPool = new MySoundPair[EmitterPoolSize];
            for (int i = 0; i < EmitterPoolSize; i++)
            {
                _emitterPool[i] = new MyEntity3DSoundEmitter(null);
                _soundPairPool[i] = new MySoundPair();
            }
        }

        void StopLiveEmitters()
        {
            RestoreAllUnderwaterFilteredVoices();
            if (_emitterPool == null || MySandboxGame.Static == null)
                return;

            for (int i = 0; i < _emitterPool.Length; i++)
            {
                MyEntity3DSoundEmitter emitter = _emitterPool[i];
                if (emitter == null)
                    continue;

                try
                {
                    if (emitter.IsPlaying || emitter.Sound != null)
                        emitter.StopSound(forced: true, cleanUp: true, cleanupSound: true);
                }
                catch
                {
                }
            }
        }
#endif

        bool IsStrikeSeen(long strikeId)
        {
            for (int i = 0; i < _pending.Count; i++)
            {
                if (_pending[i].Data.StrikeId == strikeId)
                    return true;
            }
            for (int i = 0; i < _seenIds.Length; i++)
            {
                if (_seenValid[i] && _seenIds[i] == strikeId)
                    return true;
            }
            return false;
        }

        void RecordSeenStrike(long strikeId)
        {
            _seenIds[_seenCursor] = strikeId;
            _seenValid[_seenCursor] = true;
            _seenCursor = (_seenCursor + 1) % _seenIds.Length;
        }

        static float GetShelterGain(CameraShelterState shelter)
        {
            switch (shelter)
            {
                case CameraShelterState.OpenOutdoors:
                    return 1.00f;
                case CameraShelterState.UnderRoof:
                    return 0.72f;
                case CameraShelterState.SealedInterior:
                    return 0.42f;
                case CameraShelterState.ClosedCockpit:
                    return 0.38f;
                default:
                    return 1.00f;
            }
        }

        static float SanitizeDistance(float distanceMeters)
        {
            if (float.IsNaN(distanceMeters) || float.IsInfinity(distanceMeters) || distanceMeters <= 0.0f)
                return 0.0f;
            return distanceMeters;
        }

        static float SanitizeScale(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return 1.0f;
            return Clamp(value, 0.0f, 2.0f);
        }

        static float Clamp01Finite(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value) || value <= 0.0f)
                return 0.0f;
            return value >= 1.0f ? 1.0f : value;
        }

        static float Lerp(float a, float b, float t)
        {
            return a + (b - a) * t;
        }

        static float Clamp(float v, float lo, float hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        static bool IsFiniteVec3D(Vector3D v)
        {
            return !double.IsNaN(v.X) && !double.IsInfinity(v.X)
                && !double.IsNaN(v.Y) && !double.IsInfinity(v.Y)
                && !double.IsNaN(v.Z) && !double.IsInfinity(v.Z);
        }
    }
}
