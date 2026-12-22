#if !WEATHER_NO_GAME
using System;
using System.Linq.Expressions;
using System.Reflection;
using RevRenderBus;
using SharpDX.Direct3D11;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Render-thread reflection helpers shared by all RevaleWeather passes (R5/R6): preallocated
    /// MethodInfo.Invoke argument arrays and a compiled IResource.Size getter, so per-frame state
    /// restores and LBuffer size probes allocate 0 B (no object[] per call, no boxed Vector2I).
    /// Render thread only (the argument arrays are never mutated by Invoke for by-value params).
    /// </summary>
    internal static class RenderReflectionCache
    {
        internal static readonly object[] NullBlendArgs = new object[] { null, null };
        internal static readonly object[] NullDepthStencilArgs = new object[] { null, 0 };
        internal static readonly object[] NullRasterizerArgs = new object[] { null };

        // MyRenderContext.SetViewport(float x, float y, float width, float height, float minZ, float maxZ)
        // updates both D3D11 and MyRenderContextState.m_viewport.
        internal static Action<object, float, float> CreateViewportSetter(Type renderContext)
        {
            var method = renderContext.GetMethod("SetViewport", BindingFlags.Instance | BindingFlags.NonPublic,
                null, new[] { typeof(float), typeof(float), typeof(float), typeof(float), typeof(float), typeof(float) }, null);
            if (method == null) throw new MissingMethodException(renderContext.FullName, "SetViewport(float x6)");
            var rc = Expression.Parameter(typeof(object));
            var width = Expression.Parameter(typeof(float));
            var height = Expression.Parameter(typeof(float));
            var body = Expression.Call(Expression.Convert(rc, renderContext), method,
                Expression.Constant(0f), Expression.Constant(0f), width, height, Expression.Constant(0f), Expression.Constant(1f));
            return Expression.Lambda<Action<object, float, float>>(body, rc, width, height).Compile();
        }

        // Raw high-slot overrides leave Keen's cache untouched. Read it once per pass and restore
        // those same sampler objects to hardware after all raw unbinds (PUL-75).
        internal static Func<object, SamplerState[]> CreatePixelSamplerCacheGetter(MethodInfo getPixelStage)
        {
            var commonStage = getPixelStage.ReturnType.BaseType;
            var field = commonStage.GetField("m_samplers", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field == null || field.FieldType != typeof(SamplerState[]))
                throw new MissingFieldException(commonStage.FullName, "m_samplers");
            var rc = Expression.Parameter(typeof(object));
            var stage = Expression.Call(Expression.Convert(rc, getPixelStage.DeclaringType), getPixelStage);
            return Expression.Lambda<Func<object, SamplerState[]>>(Expression.Field(stage, field), rc).Compile();
        }

        /// <summary>Reads Keen's tracked pixel samplers (null on any reflection failure) for post-pass replay.</summary>
        internal static SamplerState[] ReadTrackedPixelSamplers(ref Func<object, SamplerState[]> cachedGetter, MethodInfo getPixelStage, object renderContext)
        {
            try
            {
                if (cachedGetter == null)
                    cachedGetter = CreatePixelSamplerCacheGetter(getPixelStage);
                return cachedGetter(renderContext);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Reads Keen's tracked vertex samplers (null on any reflection failure) for post-pass replay.</summary>
        internal static SamplerState[] ReadTrackedVertexSamplers(ref Func<object, SamplerState[]> cachedGetter, MethodInfo getPixelStage, object renderContext)
        {
            try
            {
                if (cachedGetter == null)
                {
                    if (getPixelStage == null || getPixelStage.DeclaringType == null)
                        return null;
                    PropertyInfo vsProp = getPixelStage.DeclaringType.GetProperty("VertexShader",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    MethodInfo getVs = vsProp != null ? vsProp.GetGetMethod(true) : null;
                    if (getVs == null)
                        return null;
                    cachedGetter = CreatePixelSamplerCacheGetter(getVs);
                }
                return cachedGetter(renderContext);
            }
            catch
            {
                return null;
            }
        }

        static readonly object SizeLock = new object();
        static MethodInfo _sizeMethod;
        static Func<object, Vector2I> _sizeGetter;

        /// <summary>Reads IResource.Size via a compiled delegate (falls back to Invoke on incompatible signatures).</summary>
        internal static bool TryGetResourceSize(Render11Handles h, object resource, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (h == null || h.ResourceSize == null || resource == null)
                return false;

            Func<object, Vector2I> getter = GetSizeGetter(h.ResourceSize);
            try
            {
                Vector2I sz;
                if (getter != null)
                {
                    if (!h.ResourceSize.DeclaringType.IsInstanceOfType(resource))
                        return false;
                    sz = getter(resource);
                }
                else
                {
                    object raw = h.ResourceSize.Invoke(resource, null);
                    if (!(raw is Vector2I))
                        return false;
                    sz = (Vector2I)raw;
                }
                width = sz.X;
                height = sz.Y;
                return width > 0 && height > 0;
            }
            catch
            {
                return false;
            }
        }

        static Func<object, Vector2I> GetSizeGetter(MethodInfo method)
        {
            if (ReferenceEquals(method, _sizeMethod))
                return _sizeGetter;

            lock (SizeLock)
            {
                if (ReferenceEquals(method, _sizeMethod))
                    return _sizeGetter;

                Func<object, Vector2I> compiled = null;
                try
                {
                    if (!method.IsStatic && method.GetParameters().Length == 0 && method.ReturnType == typeof(Vector2I) && method.DeclaringType != null)
                    {
                        ParameterExpression p = Expression.Parameter(typeof(object), "res");
                        Expression call = Expression.Call(Expression.Convert(p, method.DeclaringType), method);
                        compiled = Expression.Lambda<Func<object, Vector2I>>(call, p).Compile();
                    }
                }
                catch
                {
                    compiled = null;
                }

                _sizeGetter = compiled;
                _sizeMethod = method;
                return compiled;
            }
        }
    }
}
#endif
