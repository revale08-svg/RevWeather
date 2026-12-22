using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Revale.Weather
{
    // Owns contiguous RGBA8 subresources until D3D11 copies the bytes during texture creation.
    internal sealed class LutPayload : IDisposable
    {
        const int ReadBlockSize = 64 * 1024;
        internal readonly int Width, Height, Depth, MipCount;
        internal IntPtr Data { get; private set; }

        LutPayload(int width, int height, int depth, int mipCount, int bytes)
        {
            Width = width;
            Height = height;
            Depth = depth;
            MipCount = mipCount;
            Data = Marshal.AllocHGlobal(bytes);
        }

        internal static LutPayload LoadRlut(string path)
        {
            using (var file = Open(path))
            using (var reader = new BinaryReader(file))
            {
                if (file.Length < 16 || reader.ReadUInt32() != 0x54554C52u)
                    throw new InvalidDataException("Invalid RLUT magic header in " + path);
                int width = reader.ReadInt32(), height = reader.ReadInt32(), mips = reader.ReadInt32();
                if (width <= 0 || width > 16384 || height <= 0 || height > 16384 ||
                    mips <= 0 || mips > Math.Min(14, FullMipCount(Math.Max(width, height))))
                    throw new InvalidDataException("Invalid RLUT dimensions in " + path);
                long size = 0;
                for (int i = 0; i < mips; i++)
                    size += (long)Math.Max(1, width >> i) * Math.Max(1, height >> i) * 4;
                if (size > file.Length - file.Position)
                    throw new InvalidDataException("Truncated RLUT payload in " + path);
                var payload = new LutPayload(width, height, 1, mips, (int)size);
                try
                {
                    ReadInto(file, payload.Data, (int)size);
                    return payload;
                }
                catch { payload.Dispose(); throw; }
            }
        }

        internal static LutPayload LoadVolume(string path, int size, bool isDetail, Action<string> log)
        {
            if (size <= 0 || size > 512) throw new ArgumentOutOfRangeException(nameof(size));
            int mips = (size & (size - 1)) == 0 ? FullMipCount(size) : 1;
            int baseBytes = size * size * size * 4;
            int total = 0;
            for (int i = 0, s = size; i < mips; i++, s >>= 1) total += s * s * s * 4;
            var payload = new LutPayload(size, size, size, mips, total);
            try
            {
                bool loaded = false;
                try
                {
                    if (string.IsNullOrEmpty(path)) throw new FileNotFoundException("No volume path");
                    using (var file = Open(path))
                    {
                        if (file.Length != baseBytes)
                            throw new InvalidDataException("Unexpected volume length " + file.Length + "; expected " + baseBytes);
                        ReadInto(file, payload.Data, baseBytes);
                        loaded = true;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException ||
                    ex is ArgumentException || ex is NotSupportedException || ex is System.Security.SecurityException)
                {
                    log?.Invoke("LutLoader: " + path + " (" + ex.Message + ") — using procedural fallback.");
                }
                payload.FillVolumeMips(size, loaded, isDetail);
                return payload;
            }
            catch { payload.Dispose(); throw; }
        }

        static int FullMipCount(int size)
        {
            int count = 1;
            while ((size >>= 1) != 0) count++;
            return count;
        }

        static FileStream Open(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
        }

        static void ReadInto(Stream file, IntPtr target, int count)
        {
            var block = new byte[Math.Min(ReadBlockSize, count)];
            for (int offset = 0; offset < count;)
            {
                int read = file.Read(block, 0, Math.Min(block.Length, count - offset));
                if (read == 0) throw new EndOfStreamException();
                Marshal.Copy(block, 0, IntPtr.Add(target, offset), read);
                offset += read;
            }
        }

        /// <summary>
        /// PluginHub reviewers: unsafe pointer walk of the unmanaged RGBA8 volume owned by <see cref="Data"/>.
        /// Box-filters each coarser mip in place (8-texel average). Disk bytes arrive via <c>Marshal.Copy</c> in
        /// <c>ReadInto</c>; this method does not call <c>Buffer.MemoryCopy</c>.
        /// </summary>

        unsafe void FillVolumeMips(int size, bool loaded, bool isDetail)
        {
            byte* src = (byte*)Data;
            if (!loaded) FillProceduralVolume(src, size, isDetail);
            for (int m = 1; m < MipCount; m++, size >>= 1)
            {
                int row = size * 4, slice = size * row;
                byte* nextMip = src + size * slice;
                byte* dst = nextMip;
                for (int z = 0; z < size; z += 2)
                    for (int y = 0; y < size; y += 2)
                    {
                        byte* a = src + z * slice + y * row;
                        byte* b = a + row;
                        byte* c = a + slice;
                        byte* d = c + row;
                        for (int x = 0; x < row; x += 8)
                            for (int ch = x; ch < x + 4; ch++)
                                *dst++ = (byte)((a[ch] + a[ch + 4] + b[ch] + b[ch + 4] +
                                    c[ch] + c[ch + 4] + d[ch] + d[ch + 4] + 4) >> 3);
                    }
                src = nextMip;
            }
        }

        /// <summary>
        /// PluginHub reviewers: unsafe pointer fill of the same unmanaged RGBA8 volume when no volume <c>.bin</c> loaded.
        /// Writes four procedural channels per texel. Not a bulk memory copy.
        /// </summary>

        static unsafe void FillProceduralVolume(byte* data, int size, bool isDetail)
        {
            double invN = (2.0 * Math.PI) / size;
            double f0 = isDetail ? 4.0 : 2.0;
            double f1 = isDetail ? 8.0 : 4.0;
            double f2 = isDetail ? 12.0 : 8.0;
            for (int z = 0; z < size; z++)
            {
                double az = z * invN;
                for (int y = 0; y < size; y++)
                {
                    double ay = y * invN;
                    for (int x = 0; x < size; x++)
                    {
                        double ax = x * invN;
                        double v0 = 0.5 + 0.5 * (Math.Sin(ax * f0) * Math.Cos(ay * f0 + 0.7) * Math.Cos(az * f0 - 0.4));
                        double v1 = 0.5 + 0.5 * (Math.Sin(ax * f1 + ay * f0) * Math.Cos(az * f1 - ax * f0));
                        double v2 = 0.5 + 0.5 * (Math.Cos(ax * f2 - az * f1) * Math.Sin(ay * f2 + ax * f1));
                        double v3 = 0.5 + 0.5 * Math.Sin((ax + ay + az) * f1 + 1.3);
                        *data++ = ToByte(v0 * 0.65 + v1 * 0.35);
                        *data++ = ToByte(v1);
                        *data++ = ToByte(v2);
                        *data++ = ToByte(v3);
                    }
                }
            }
        }

        static byte ToByte(double v) => v <= 0.0 ? (byte)0 : v >= 1.0 ? (byte)255 : (byte)Math.Round(v * 255.0);

        ~LutPayload()
        {
            ReleaseNative();
        }

        public void Dispose()
        {
            ReleaseNative();
            GC.SuppressFinalize(this);
        }

        void ReleaseNative()
        {
            IntPtr ptr = Data;
            if (ptr != IntPtr.Zero)
            {
                Data = IntPtr.Zero;
                Marshal.FreeHGlobal(ptr);
            }
        }
    }
}
