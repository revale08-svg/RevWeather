using System;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using DxDevice = SharpDX.Direct3D11.Device;

namespace Revale.Weather
{
    public static class LutLoader
    {
        public static ShaderResourceView LoadRlutSrv(DxDevice device, string filePath, out Texture2D texture)
        {
            texture = null;
            if (device == null) throw new ArgumentNullException(nameof(device));
            using (var payload = LutPayload.LoadRlut(filePath))
            {
                texture = new Texture2D(device, new Texture2DDescription
                {
                    Width = payload.Width,
                    Height = payload.Height,
                    MipLevels = payload.MipCount,
                    ArraySize = 1,
                    Format = Format.R8G8B8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                }, CreateBoxes(payload));
            }
            try { return new ShaderResourceView(device, texture); }
            catch { texture.Dispose(); texture = null; throw; }
        }

        public static bool LoadTexture3D(DxDevice device, string filePath, int size, bool isDetailFallback,
            Action<string> log, out Texture3D tex, out ShaderResourceView srv)
        {
            tex = null;
            srv = null;
            if (device == null || size <= 0 || size > 512) return false;
            try
            {
                int mipCount;
                using (var payload = LutPayload.LoadVolume(filePath, size, isDetailFallback, log))
                {
                    mipCount = payload.MipCount;
                    tex = new Texture3D(device, new Texture3DDescription
                    {
                        Width = size,
                        Height = size,
                        Depth = size,
                        MipLevels = mipCount,
                        Format = Format.R8G8B8A8_UNorm,
                        Usage = ResourceUsage.Immutable,
                        BindFlags = BindFlags.ShaderResource,
                    }, CreateBoxes(payload));
                }
                srv = new ShaderResourceView(device, tex, new ShaderResourceViewDescription
                {
                    Format = Format.R8G8B8A8_UNorm,
                    Dimension = ShaderResourceViewDimension.Texture3D,
                    Texture3D = new ShaderResourceViewDescription.Texture3DResource
                    {
                        MostDetailedMip = 0,
                        MipLevels = mipCount,
                    },
                });
                return true;
            }
            catch (Exception ex)
            {
                if (tex != null) { try { tex.Dispose(); } catch { } tex = null; }
                log?.Invoke("LutLoader.LoadTexture3D: " + ex.Message);
                return false;
            }
        }

        static DataBox[] CreateBoxes(LutPayload payload)
        {
            var boxes = new DataBox[payload.MipCount];
            int offset = 0;
            for (int i = 0; i < boxes.Length; i++)
            {
                int row = Math.Max(1, payload.Width >> i) * 4;
                int slice = row * Math.Max(1, payload.Height >> i);
                boxes[i] = new DataBox(IntPtr.Add(payload.Data, offset), row, slice);
                offset += slice * Math.Max(1, payload.Depth >> i);
            }
            return boxes;
        }
    }
}
