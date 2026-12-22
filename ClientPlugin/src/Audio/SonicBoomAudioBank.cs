using System;
using System.IO;

#if !WEATHER_NO_GAME
using System.Collections.Generic;
using System.Reflection;
using VRage;
using VRage.Audio;
using VRage.Data.Audio;
using VRage.Utils;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Clean-room CC0 sonic boom WAV bank: pure cue selection + WAV header validation (offline-testable) and,
    /// under !WEATHER_NO_GAME, one-time runtime registration of four MySoundData cues into the live MyCueBank/MyWaveBank
    /// (never MyAudio.ReloadData). Registration re-runs only when the audio engine swaps its cue bank instance.
    /// </summary>
    public static class SonicBoomAudioBank
    {
        public const string OnboardCue = "Revale_SonicBoom_Onboard";
        public const string CloseCue = "Revale_SonicBoom_Close";
        public const string FarCue = "Revale_SonicBoom_Far";
        public const string VeryFarCue = "Revale_SonicBoom_VeryFar";

        // Deeper, heavier Large-Grid bank. Onset is the 2D cabin/onboard pressure thump (counterpart of Onboard).
        public const string LargeOnsetCue = "Revale_SonicBoom_Large_Onset";
        public const string LargeCloseCue = "Revale_SonicBoom_Large_Close";
        public const string LargeFarCue = "Revale_SonicBoom_Large_Far";
        public const string LargeVeryFarCue = "Revale_SonicBoom_Large_VeryFar";

        public const float CloseMaxDistanceM = 1500f;
        public const float FarMaxDistanceM = 3200f;
        public const float VeryFarMaxDistanceM = 5000f;
        // SE 1.211 engine bug: MyWaveFormat.Equals keys MySourceVoicePool only by (Encoding, Channels, SampleRate)
        // and OMITS BitsPerSample/BlockAlign. All 18 vanilla 48000 Hz mono PCM WAVs (e.g. ArcWepShipGatlingShot3d01..07.wav)
        // are 24-bit (BlockAlign=3, odd byte sizes like 56253). Registering a 48000 Hz 16-bit WAV would poison
        // the (Pcm, 1, 48000) pool and crash XAudio2 (XAUDIO2_E_INVALID_CALL) when firing Small Gatling Guns.
        // All RevaleWeather boom WAVs MUST be 44100 Hz 16-bit mono PCM to stay in a separate safe pool.
        public const int RequiredSampleRate = 44100;

        public static readonly string[] CueNames = { OnboardCue, CloseCue, FarCue, VeryFarCue };
        public static readonly string[] WavFileNames =
        {
            "SonicBoom_Onboard.wav", "SonicBoom_Close.wav", "SonicBoom_Far.wav", "SonicBoom_VeryFar.wav"
        };
        public static readonly string[] LargeCueNames = { LargeOnsetCue, LargeCloseCue, LargeFarCue, LargeVeryFarCue };
        public static readonly string[] LargeWavFileNames =
        {
            "SonicBoom_Large_Onset.wav", "SonicBoom_Large_Close.wav", "SonicBoom_Large_Far.wav", "SonicBoom_Large_VeryFar.wav"
        };
        static readonly float[] CueMaxDistances = { 100f, 2000f, 3500f, 5000f };

        /// <summary>
        /// Onboard -> cabin thump (2D); else Close &lt; 1500 m, Far 1500..3200 m, VeryFar beyond.
        /// Large-grid ships use the deeper Large_* bank only when <paramref name="largeBankAvailable"/>; otherwise the standard bank.
        /// </summary>
        public static string SelectBoomCueBank(bool isOnboard, float distanceM, bool isLargeGrid, bool largeBankAvailable)
        {
            bool large = isLargeGrid && largeBankAvailable;
            if (isOnboard) return large ? LargeOnsetCue : OnboardCue;
            float d = (float.IsNaN(distanceM) || distanceM < 0f) ? 0f : distanceM;
            if (d < CloseMaxDistanceM) return large ? LargeCloseCue : CloseCue;
            if (d < FarMaxDistanceM) return large ? LargeFarCue : FarCue;
            return large ? LargeVeryFarCue : VeryFarCue;
        }

        public static bool IsSonicBoomCue(string cue)
        {
            if (string.IsNullOrEmpty(cue)) return false;
            for (int i = 0; i < CueNames.Length; i++)
                if (string.Equals(CueNames[i], cue, StringComparison.Ordinal)) return true;
            for (int i = 0; i < LargeCueNames.Length; i++)
                if (string.Equals(LargeCueNames[i], cue, StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>Maps a Large_* cue to its standard-bank twin (identity for any other cue); used when the Large bank was lost on a cue-bank rebuild.</summary>
        public static string ToStandardCue(string cue)
        {
            for (int i = 0; i < LargeCueNames.Length; i++)
                if (string.Equals(LargeCueNames[i], cue, StringComparison.Ordinal)) return CueNames[i];
            return cue;
        }

        /// <summary>Checks both <c>assetRoot/assets/Audio</c> (dev tree) and <c>assetRoot/Audio</c> (staged Pulsar Local); null when missing.</summary>
        public static string ResolveWavPath(string assetRoot, string fileName)
        {
            if (string.IsNullOrEmpty(assetRoot) || string.IsNullOrEmpty(fileName)) return null;
            try
            {
                string a = Path.Combine(Path.Combine(assetRoot, "assets"), Path.Combine("Audio", fileName));
                if (File.Exists(a)) return Path.GetFullPath(a);
                string b = Path.Combine(Path.Combine(assetRoot, "Audio"), fileName);
                if (File.Exists(b)) return Path.GetFullPath(b);
            }
            catch
            {
            }
            return null;
        }

        /// <summary>Parses a RIFF/WAVE header; true only for a well-formed file with a fmt and a non-empty data chunk.</summary>
        public static bool TryReadWavFormat(string path, out int formatTag, out int channels, out int sampleRate, out int bitsPerSample, out int dataBytes)
        {
            formatTag = channels = sampleRate = bitsPerSample = dataBytes = 0;
            try
            {
                using (FileStream fs = File.OpenRead(path))
                using (BinaryReader br = new BinaryReader(fs))
                {
                    if (fs.Length < 44) return false;
                    if (br.ReadUInt32() != 0x46464952u) return false; // "RIFF"
                    br.ReadUInt32();
                    if (br.ReadUInt32() != 0x45564157u) return false; // "WAVE"
                    bool haveFmt = false, haveData = false;
                    while (fs.Position + 8 <= fs.Length)
                    {
                        uint id = br.ReadUInt32();
                        uint size = br.ReadUInt32();
                        long next = fs.Position + size + (size & 1u);
                        if (id == 0x20746D66u) // "fmt "
                        {
                            if (size < 16) return false;
                            formatTag = br.ReadUInt16();
                            channels = br.ReadUInt16();
                            sampleRate = br.ReadInt32();
                            br.ReadInt32();
                            br.ReadUInt16();
                            bitsPerSample = br.ReadUInt16();
                            haveFmt = true;
                        }
                        else if (id == 0x61746164u) // "data"
                        {
                            dataBytes = (int)Math.Min(size, (uint)int.MaxValue);
                            haveData = true;
                        }
                        if (haveFmt && haveData) return dataBytes > 0;
                        if (next > fs.Length) break;
                        fs.Position = next;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        /// <summary>
        /// True for 44100 Hz 16-bit PCM mono (the format MyWaveBank requires for 3D cues at this rate).
        /// Rejects 48 kHz WAVs explicitly to prevent Keen's (Pcm,1,48000) voice-pool collision with
        /// 24-bit vanilla weapon cues (e.g. Gatling gun shots), which would cause XAUDIO2_E_INVALID_CALL.
        /// </summary>
        public static bool IsValidBoomWav(string path, out int sampleRate)
        {
            int tag, ch, bits, bytes;
            bool ok = TryReadWavFormat(path, out tag, out ch, out sampleRate, out bits, out bytes);
            return ok && tag == 1 && ch == 1 && bits == 16 && sampleRate == RequiredSampleRate;
        }

        /// <summary>One-line startup summary: how many of the clean-room WAVs (standard + Large-Grid) were found and valid under the asset root.</summary>
        public static string DescribeAssets(string assetRoot)
        {
            int valid = CountValid(assetRoot, WavFileNames);
            int validLarge = CountValid(assetRoot, LargeWavFileNames);
            return "[SonicBoomAudioBank] clean-room WAV boom banks found: " + valid + "/" + WavFileNames.Length
                + (valid == WavFileNames.Length ? " (will register on first boom)" : " (missing -> WM_Lightning fallback)")
                + "; Large-Grid bank: " + validLarge + "/" + LargeWavFileNames.Length
                + (validLarge == LargeWavFileNames.Length ? " (deep bank active)" : " (incomplete -> standard bank for large grids)");
        }

        static int CountValid(string assetRoot, string[] files)
        {
            int valid = 0;
            for (int i = 0; i < files.Length; i++)
            {
                string path = ResolveWavPath(assetRoot, files[i]);
                int rate;
                if (path != null && IsValidBoomWav(path, out rate)) valid++;
            }
            return valid;
        }

#if !WEATHER_NO_GAME
        static readonly object Gate = new object();
        static FieldInfo _fiCueBank, _fiWaveBank;
        static MyCueBank _registeredBank;
        static bool _registeredOk;
        static bool _largeRegisteredOk;
        static bool _fatal;
        static string _lastLog;

        /// <summary>True once the complete Large-Grid cue set is live in the current cue bank.</summary>
        public static bool LargeBankRegistered { get { lock (Gate) return _registeredOk && _largeRegisteredOk; } }

        /// <summary>
        /// Registers the four boom cues once per audio-engine cue bank. Returns true when all four cues are live.
        /// Must be called on the game update thread; fails closed (false) on any unavailable target.
        /// </summary>
        public static bool EnsureRegistered(string assetRoot, Action<string> log)
        {
            lock (Gate)
            {
                if (_fatal) return false;
                try
                {
                    MyXAudio2 engine = MyAudio.Static as MyXAudio2;
                    if (engine == null) return Fail(log, "MyAudio.Static is not MyXAudio2; WAV boom cues unavailable (falling back to WM_Lightning)", false);
                    if (_fiCueBank == null)
                        _fiCueBank = typeof(MyXAudio2).GetField("m_cueBank", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (_fiWaveBank == null)
                        _fiWaveBank = typeof(MyCueBank).GetField("m_waveBank", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (_fiCueBank == null || _fiWaveBank == null)
                        return Fail(log, "MyXAudio2.m_cueBank / MyCueBank.m_waveBank not found; WAV boom cues unavailable (falling back to WM_Lightning)", true);

                    MyCueBank bank = _fiCueBank.GetValue(engine) as MyCueBank;
                    if (bank == null || bank.m_cues == null) return false; // audio engine not ready yet; retry on next call
                    if (ReferenceEquals(bank, _registeredBank)) return _registeredOk;

                    _registeredBank = bank;
                    _registeredOk = Register(bank, assetRoot, log);
                    return _registeredOk;
                }
                catch (Exception ex)
                {
                    return Fail(log, "WAV boom registration failed: " + ex.Message + " (falling back to WM_Lightning)", true);
                }
            }
        }

        static bool Fail(Action<string> log, string message, bool fatal)
        {
            if (fatal) _fatal = true;
            Log(log, message);
            return false;
        }

        static void Log(Action<string> log, string message)
        {
            if (log == null || string.Equals(_lastLog, message, StringComparison.Ordinal)) return;
            _lastLog = message;
            log("[SonicBoomAudioBank] " + message);
        }

        static bool Register(MyCueBank bank, string assetRoot, Action<string> log)
        {
            MyWaveBank waveBank = _fiWaveBank.GetValue(bank) as MyWaveBank;
            if (waveBank == null)
            {
                Log(log, "MyCueBank.m_waveBank is null; WAV boom cues unavailable (falling back to WM_Lightning)");
                return false;
            }

            MyStringId category = MyStringId.GetOrCompute("SHOT");
            List<MySoundData> cues = BuildCues(bank, waveBank, category, CueNames, WavFileNames, assetRoot, log, "WM_Lightning");
            if (cues == null) return false;
            // Large-Grid bank is optional and all-or-nothing: any missing/invalid file keeps large grids on the standard bank.
            List<MySoundData> largeCues = BuildCues(bank, waveBank, category, LargeCueNames, LargeWavFileNames, assetRoot, log, "standard bank for large grids");
            _largeRegisteredOk = largeCues != null;

            // Copy-and-swap so concurrent audio-thread readers never observe a mutating dictionary.
            Dictionary<MyCueId, MySoundData> copy = new Dictionary<MyCueId, MySoundData>(bank.m_cues, MyCueId.Comparer);
            for (int i = 0; i < cues.Count; i++)
                copy[new MyCueId(cues[i].SubtypeId)] = cues[i];
            if (largeCues != null)
                for (int i = 0; i < largeCues.Count; i++)
                    copy[new MyCueId(largeCues[i].SubtypeId)] = largeCues[i];
            bank.m_cues = copy;
            Log(log, "registered " + (largeCues != null ? "8" : "4") + " clean-room WAV sonic boom cues (Onboard/Close/Far/VeryFar"
                + (largeCues != null ? " + Large Onset/Close/Far/VeryFar" : "") + ") from '" + Path.GetDirectoryName(ResolveWavPath(assetRoot, WavFileNames[0])) + "'");
            return true;
        }

        static List<MySoundData> BuildCues(MyCueBank bank, MyWaveBank waveBank, MyStringId category, string[] names, string[] files,
            string assetRoot, Action<string> log, string fallbackName)
        {
            List<MySoundData> cues = new List<MySoundData>(names.Length);
            for (int i = 0; i < names.Length; i++)
            {
                string path = ResolveWavPath(assetRoot, files[i]);
                int rate;
                if (path == null || !IsValidBoomWav(path, out rate))
                {
                    Log(log, "missing or invalid 44.1 kHz 16-bit mono PCM WAV '" + files[i] + "' under assetRoot '" + assetRoot
                        + "'; falling back to " + fallbackName);
                    return null;
                }

                MySoundData data = new MySoundData
                {
                    SubtypeId = MyStringHash.GetOrCompute(names[i]),
                    Category = category,
                    StreamSound = false,
                    Volume = 1.0f,
                    MaxDistance = CueMaxDistances[i],
                    ModifiableByHelmetFilters = i != 0,
                    Waves = new List<MyAudioWave>(1)
                };
                // All banks are mono 3D waves; the Onboard/Onset bank is played with force2D, which MyCueBank serves from the D3 wave.
                data.Waves.Add(new MyAudioWave { Type = MySoundDimensions.D3, Start = path });
                waveBank.Add(data, data.Waves[0], bank.CacheLoaded);
                if (waveBank.GetWave(path) == null)
                {
                    Log(log, "MyWaveBank rejected '" + path + "'; falling back to " + fallbackName);
                    return null;
                }
                cues.Add(data);
            }
            return cues;
        }
#endif
    }
}
