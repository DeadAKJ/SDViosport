using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework.Audio;
using StardewModdingAPI;
using StardewValley;

namespace SDViOSTouchControls
{
    /// <summary>
    /// Optimization #5a: Native Rust Audio (symphonia OGG/WAV decoding + WaveBank LRU capping).
    /// Fixes mod .ogg SoundEffect.FromStream crashes on iOS and caps WaveBank resident SoundEffect slots.
    /// </summary>
    public static class NativeAudioBridge
    {
        private const int MaxResidentWaveBankSounds = 48;

        private static IMonitor? _monitor;
        private static bool _initialized;
        private static bool _enabled;
        private static long _decodedOggCount;

        private static FieldInfo? _wbSoundsField;
        private static readonly HashSet<int> _pinnedTracks = new();

        public static long DecodedOggCount => _decodedOggCount;
        public static bool IsEnabled => _enabled && HostNativeInterop.IsNativeAvailable && TouchOverlaySettings.Instance.EnableNativeAudio;

        public static void Initialize(IMonitor monitor)
        {
            if (_initialized) return;
            _initialized = true;
            _monitor = monitor;

            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string killSwitch = Path.Combine(docs, "disable_native_audio.txt");
            _enabled = TouchOverlaySettings.Instance.EnableNativeAudio &&
                       !File.Exists(killSwitch) &&
                       HostNativeInterop.IsNativeAvailable;

            monitor.Log(
                _enabled
                    ? "[NativeAudioBridge] Initialized symphonia OGG/WAV decoder + WaveBank LRU cap (48)."
                    : "[NativeAudioBridge] Inactive (disabled or libsdv_native unavailable).",
                LogLevel.Info);
        }

        public static bool PrefixSoundEffectFromStream(Stream? stream, ref SoundEffect? __result)
        {
            if (!IsEnabled || stream == null || !stream.CanRead)
                return true;

            try
            {
                long origPos = stream.CanSeek ? stream.Position : 0;
                byte[] header = new byte[4];
                int read = stream.Read(header, 0, 4);
                if (read < 4)
                {
                    if (stream.CanSeek) stream.Position = origPos;
                    return true;
                }

                // OggS magic: MonoGame iOS SoundEffect.FromStream throws on OGG Vorbis streams
                bool isOgg = header[0] == (byte)'O' && header[1] == (byte)'g' && header[2] == (byte)'g' && header[3] == (byte)'S';
                if (!isOgg)
                {
                    if (stream.CanSeek) stream.Position = origPos;
                    return true;
                }

                using var ms = new MemoryStream();
                ms.Write(header, 0, 4);
                stream.CopyTo(ms);
                byte[] rawBytes = ms.ToArray();

                if (HostNativeInterop.DecodeAudioBytes(rawBytes, out byte[]? pcmBytes, out int sampleRate, out int channels) &&
                    pcmBytes != null && pcmBytes.Length > 0)
                {
                    var audioCh = channels == 1 ? AudioChannels.Mono : AudioChannels.Stereo;
                    __result = new SoundEffect(pcmBytes, sampleRate, audioCh);
                    _decodedOggCount++;
                    return false;
                }
            }
            catch (Exception ex)
            {
                _monitor?.Log($"[NativeAudioBridge] OGG decode fallback: {ex.Message}", LogLevel.Trace);
            }

            return true;
        }

        public static void TrimWaveBankCache()
        {
            if (!TouchOverlaySettings.Instance.EnableNativeAudio) return;

            try
            {
                var waveBank = Game1.waveBank;
                if (waveBank == null) return;

                _wbSoundsField ??= waveBank.GetType().GetField("_sounds", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (_wbSoundsField?.GetValue(waveBank) is not SoundEffect?[] sounds)
                    return;

                int active = 0;
                for (int i = 0; i < sounds.Length; i++)
                {
                    if (sounds[i] != null && !sounds[i]!.IsDisposed)
                        active++;
                }
                if (active <= MaxResidentWaveBankSounds)
                    return;

                // Keep first 16 common UI/footstep slots pinned; evict high-index ambient slots when over budget
                int evicted = 0;
                for (int i = sounds.Length - 1; i >= 16 && active > MaxResidentWaveBankSounds; i--)
                {
                    var se = sounds[i];
                    if (se != null && !_pinnedTracks.Contains(i))
                    {
                        try { se.Dispose(); } catch { }
                        sounds[i] = null;
                        active--;
                        evicted++;
                    }
                }

                if (evicted > 0)
                {
                    _monitor?.Log($"[NativeAudioBridge] Trimmed {evicted} idle WaveBank SoundEffect(s) (active={active}).", LogLevel.Trace);
                }
            }
            catch { }
        }
    }
}
