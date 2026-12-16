using System;
using System.IO;
using System.Runtime.InteropServices;
using Foundation;
using Metal;
using SDViOS.Diagnostics;
using SDViOS.Loader;

namespace SDViOS.Graphics
{
    [StructLayout(LayoutKind.Sequential)]
    public struct TileQuadInstance
    {
        public float DestX;
        public float DestY;
        public float DestW;
        public float DestH;
        public float SrcU0;
        public float SrcV0;
        public float SrcU1;
        public float SrcV1;
        public uint TintRgba;
    }

    /// <summary>
    /// Apple Metal bridge providing:
    /// 1. Zero-copy 16 KB page-aligned MTLBuffer -> MTLTexture wrapping via CreateBufferNoCopy (MTLStorageMode.Shared).
    /// 2. Instanced 2D tile-layer Metal shader pipeline for offscreen/composited tile rendering.
    /// Safe no-op fallback if disabled via Documents/disable_metal_renderer.txt or on unsupported hardware.
    /// </summary>
    public static class MetalSurfaceBridge
    {
        private const int PageAlignment = 16384;

        private const string TileInstancedMsl = @"
#include <metal_stdlib>
using namespace metal;

struct TileQuadInstance {
    float4 destRect; // x, y, w, h in NDC or pixel space
    float4 uvRect;   // u0, v0, u1, v1
    uint tintRgba;
};

struct Uniforms {
    float2 viewportSize;
};

struct VertexOut {
    float4 position [[position]];
    float2 texCoord;
    float4 color;
};

vertex VertexOut sdv_tile_vertex(
    uint vertexId [[vertex_id]],
    uint instanceId [[instance_id]],
    constant TileQuadInstance* instances [[buffer(0)]],
    constant Uniforms& uniforms [[buffer(1)]])
{
    const float2 corners[4] = {
        float2(0.0, 0.0),
        float2(1.0, 0.0),
        float2(0.0, 1.0),
        float2(1.0, 1.0)
    };
    float2 corner = corners[vertexId & 3u];
    TileQuadInstance inst = instances[instanceId];

    float2 px = inst.destRect.xy + corner * inst.destRect.zw;
    float2 ndc = float2(
        (px.x / uniforms.viewportSize.x) * 2.0 - 1.0,
        1.0 - (px.y / uniforms.viewportSize.y) * 2.0
    );

    VertexOut out;
    out.position = float4(ndc, 0.0, 1.0);
    out.texCoord = mix(inst.uvRect.xy, inst.uvRect.zw, corner);

    float r = float((inst.tintRgba) & 0xFFu) / 255.0;
    float g = float((inst.tintRgba >> 8) & 0xFFu) / 255.0;
    float b = float((inst.tintRgba >> 16) & 0xFFu) / 255.0;
    float a = float((inst.tintRgba >> 24) & 0xFFu) / 255.0;
    out.color = float4(r, g, b, a);
    return out;
}

fragment float4 sdv_tile_fragment(
    VertexOut in [[stage_in]],
    texture2d<float> tex [[texture(0)]],
    sampler samp [[sampler(0)]])
{
    return tex.sample(samp, in.texCoord) * in.color;
}
";

        private static bool _initialized;
        private static bool _enabled;
        private static IMTLDevice? _device;
        private static IMTLCommandQueue? _commandQueue;
        private static IMTLRenderPipelineState? _tilePipeline;
        private static IMTLSamplerState? _pointSampler;

        public static bool IsAvailable => _enabled && _device != null;
        public static long ZeroCopyTexturesCreated { get; private set; }
        public static long InstancedDrawsSubmitted { get; private set; }

        public static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;

            try
            {
                string killSwitch = Path.Combine(GameHost.DocumentsDir, "disable_metal_renderer.txt");
                if (File.Exists(killSwitch))
                {
                    _enabled = false;
                    EngineLogger.Log("[MetalSurfaceBridge] Disabled via Documents/disable_metal_renderer.txt.");
                    return;
                }

                _device = MTLDevice.SystemDefault;
                if (_device == null)
                {
                    _enabled = false;
                    EngineLogger.LogWarning("[MetalSurfaceBridge] MTLDevice.SystemDefault returned null.");
                    return;
                }

                _commandQueue = _device.CreateCommandQueue();
                CompileTilePipeline();

                _enabled = true;
                EngineLogger.Log($"[MetalSurfaceBridge] Initialized Metal GPU '{_device.Name}' (UnifiedMemory={_device.HasUnifiedMemory}, PipelineReady={_tilePipeline != null}).");
            }
            catch (Exception ex)
            {
                _enabled = false;
                EngineLogger.LogWarning($"[MetalSurfaceBridge] Initialization failed; using GLES fallback: {ex.Message}");
            }
        }

        private static void CompileTilePipeline()
        {
            if (_device == null) return;
            try
            {
                using var opts = new MTLCompileOptions();
                using var lib = _device.CreateLibrary(TileInstancedMsl, opts, out NSError? err);
                if (lib == null)
                {
                    EngineLogger.LogWarning($"[MetalSurfaceBridge] MSL compile warning: {err?.LocalizedDescription}");
                    return;
                }

                using var vFn = lib.CreateFunction("sdv_tile_vertex");
                using var fFn = lib.CreateFunction("sdv_tile_fragment");
                if (vFn == null || fFn == null) return;

                using var desc = new MTLRenderPipelineDescriptor
                {
                    VertexFunction = vFn,
                    FragmentFunction = fFn
                };
                desc.ColorAttachments[0].PixelFormat = MTLPixelFormat.RGBA8Unorm;
                desc.ColorAttachments[0].BlendingEnabled = true;
                desc.ColorAttachments[0].SourceRgbBlendFactor = MTLBlendFactor.One;
                desc.ColorAttachments[0].DestinationRgbBlendFactor = MTLBlendFactor.OneMinusSourceAlpha;
                desc.ColorAttachments[0].SourceAlphaBlendFactor = MTLBlendFactor.One;
                desc.ColorAttachments[0].DestinationAlphaBlendFactor = MTLBlendFactor.OneMinusSourceAlpha;

                _tilePipeline = _device.CreateRenderPipelineState(desc, out err);
                if (_tilePipeline == null)
                {
                    EngineLogger.LogWarning($"[MetalSurfaceBridge] Pipeline state warning: {err?.LocalizedDescription}");
                    return;
                }

                using var sampDesc = new MTLSamplerDescriptor
                {
                    MinFilter = MTLSamplerMinMagFilter.Nearest,
                    MagFilter = MTLSamplerMinMagFilter.Nearest,
                    SAddressMode = MTLSamplerAddressMode.ClampToEdge,
                    TAddressMode = MTLSamplerAddressMode.ClampToEdge
                };
                _pointSampler = _device.CreateSamplerState(sampDesc);
            }
            catch (Exception ex)
            {
                EngineLogger.LogWarning($"[MetalSurfaceBridge] Pipeline setup skipped: {ex.Message}");
            }
        }

        private static readonly System.Collections.Generic.LinkedList<IMTLTexture> _noCopyLru = new();
        private const int MaxNoCopyTextures = 16;

        /// <summary>
        /// Wraps a 16 KB page-aligned RGBA8888 memory region in a zero-copy shared MTLBuffer + MTLTexture.
        /// Keeps up to 16 recent textures alive in a bounded LRU to avoid leaking GPU memory.
        /// Returns an opaque handle to the retained IMTLTexture, or IntPtr.Zero if alignment/Metal is unavailable.
        /// </summary>
        public static IntPtr CreateNoCopyTextureFromPageAlignedRgba(IntPtr pixelPtr, int pixelBytes, int width, int height)
        {
            if (!_enabled || _device == null || pixelPtr == IntPtr.Zero || pixelBytes <= 0 || width <= 0 || height <= 0)
                return IntPtr.Zero;

            if ((pixelPtr.ToInt64() & (PageAlignment - 1)) != 0)
                return IntPtr.Zero;

            int alignedLen = (pixelBytes + PageAlignment - 1) & ~(PageAlignment - 1);
            try
            {
                using var buf = _device.CreateBufferNoCopy(
                    pixelPtr,
                    (nuint)alignedLen,
                    MTLResourceOptions.StorageModeShared,
                    deallocator: null);
                if (buf == null) return IntPtr.Zero;

                using var texDesc = MTLTextureDescriptor.CreateTexture2DDescriptor(
                    MTLPixelFormat.RGBA8Unorm,
                    (nuint)width,
                    (nuint)height,
                    mipmapped: false);
                texDesc.StorageMode = MTLStorageMode.Shared;
                texDesc.Usage = MTLTextureUsage.ShaderRead;

                var tex = buf.CreateTexture(texDesc, 0, (nuint)(width * 4));
                if (tex == null) return IntPtr.Zero;

                lock (_noCopyLru)
                {
                    _noCopyLru.AddFirst(tex);
                    while (_noCopyLru.Count > MaxNoCopyTextures)
                    {
                        var oldest = _noCopyLru.Last?.Value;
                        _noCopyLru.RemoveLast();
                        try { oldest?.Dispose(); } catch { }
                    }
                }

                ZeroCopyTexturesCreated++;
                return tex.Handle;
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        public static unsafe bool RenderTileQuadsToTexture(
            IMTLTexture? targetTex,
            IMTLTexture? sheetTex,
            TileQuadInstance[] instances,
            int instanceCount,
            float viewportWidth,
            float viewportHeight)
        {
            if (!_enabled || _device == null || _commandQueue == null || _tilePipeline == null || _pointSampler == null)
                return false;
            if (targetTex == null || sheetTex == null || instances == null || instanceCount <= 0)
                return false;

            try
            {
                int byteLen = instanceCount * Marshal.SizeOf<TileQuadInstance>();
                IMTLBuffer? instBuf;
                fixed (TileQuadInstance* instPtr = instances)
                {
                    instBuf = _device.CreateBuffer((IntPtr)instPtr, (nuint)byteLen, MTLResourceOptions.StorageModeShared);
                }
                if (instBuf == null) return false;
                using var ownedInstBuf = instBuf;

                using var cmdBuf = _commandQueue.CommandBuffer();
                if (cmdBuf == null) return false;

                using var rpd = new MTLRenderPassDescriptor();
                rpd.ColorAttachments[0].Texture = targetTex;
                rpd.ColorAttachments[0].LoadAction = MTLLoadAction.Clear;
                rpd.ColorAttachments[0].StoreAction = MTLStoreAction.Store;
                rpd.ColorAttachments[0].ClearColor = new MTLClearColor(0, 0, 0, 0);

                using var enc = cmdBuf.CreateRenderCommandEncoder(rpd);
                if (enc == null) return false;

                enc.SetRenderPipelineState(_tilePipeline);
                enc.SetVertexBuffer(instBuf, 0, 0);
                float[] uniforms = { viewportWidth, viewportHeight };
                fixed (float* uPtr = uniforms)
                {
                    enc.SetVertexBytes((IntPtr)uPtr, 8, 1);
                }
                enc.SetFragmentTexture(sheetTex, 0);
                enc.SetFragmentSamplerState(_pointSampler, 0);
                enc.DrawPrimitives(MTLPrimitiveType.TriangleStrip, 0, 4, (nuint)instanceCount);
                enc.EndEncoding();

                cmdBuf.Commit();
                cmdBuf.WaitUntilCompleted();
                InstancedDrawsSubmitted++;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
