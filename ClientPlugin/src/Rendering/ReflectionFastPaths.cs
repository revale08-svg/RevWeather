using System;
using System.Linq.Expressions;
using System.Reflection;
using VRageMath;


namespace Revale.Weather
{
    /// <summary>
    /// Typed, allocation-free replacements for per-frame reflection calls (MethodInfo.Invoke boxes arguments into an
    /// object[] and boxes bool results). Pure BCL: no game, SharpDX or Harmony references, so it is unit-testable.
    /// Every builder returns null on any signature mismatch; callers keep their legacy reflection fallback.
    /// </summary>
    public static class ReflectionFastPaths
    {
        /// <summary>Static, parameterless, bool-returning method -> Func&lt;bool&gt; (no boxing per call).</summary>
        public static Func<bool> StaticBoolGetter(MethodInfo method)
        {
            if (method == null || !method.IsStatic || method.ReturnType != typeof(bool) || method.GetParameters().Length != 0)
                return null;
            try { return (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), method); }
            catch { return null; }
        }

        /// <summary>Static void method taking one Action (or a base type of it) -> Action&lt;Action&gt; (no object[] per call).</summary>
        public static Action<Action> StaticActionSink(MethodInfo method)
        {
            if (method == null || !method.IsStatic || method.ReturnType != typeof(void))
                return null;
            ParameterInfo[] ps = method.GetParameters();
            if (ps.Length != 1 || !ps[0].ParameterType.IsAssignableFrom(typeof(Action)))
                return null;
            try { return (Action<Action>)Delegate.CreateDelegate(typeof(Action<Action>), method); }
            catch { return null; }
        }

        /// <summary>Compiled accessors for a static "light" field exposing a bool property and a parameterless update method.</summary>
        public sealed class FlareAccessors
        {
            public Func<object> GetTarget;
            public Func<object, bool> GetFlag;
            public Action<object, bool> SetFlag;
            public Action<object> Update;
        }

        public static FlareAccessors CompileFlare(FieldInfo staticField, PropertyInfo boolProp, MethodInfo updateMethod)
        {
            if (staticField == null || !staticField.IsStatic || boolProp == null || boolProp.PropertyType != typeof(bool)
                || updateMethod == null || updateMethod.IsStatic || updateMethod.GetParameters().Length != 0)
                return null;
            MethodInfo getter = boolProp.GetGetMethod(true);
            MethodInfo setter = boolProp.GetSetMethod(true);
            Type owner = boolProp.DeclaringType;
            if (getter == null || setter == null || owner == null || !owner.IsAssignableFrom(staticField.FieldType)
                || updateMethod.DeclaringType == null || !updateMethod.DeclaringType.IsAssignableFrom(staticField.FieldType))
                return null;
            try
            {
                ParameterExpression o = Expression.Parameter(typeof(object), "o");
                ParameterExpression v = Expression.Parameter(typeof(bool), "v");
                Expression typed = Expression.Convert(o, owner);
                return new FlareAccessors
                {
                    GetTarget = Expression.Lambda<Func<object>>(Expression.Convert(Expression.Field(null, staticField), typeof(object))).Compile(),
                    GetFlag = Expression.Lambda<Func<object, bool>>(Expression.Call(typed, getter), o).Compile(),
                    SetFlag = Expression.Lambda<Action<object, bool>>(Expression.Call(typed, setter, v), o, v).Compile(),
                    Update = Expression.Lambda<Action<object>>(Expression.Call(Expression.Convert(o, updateMethod.DeclaringType), updateMethod), o).Compile(),
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Cached accessors for "static member holding an object that exposes a bool member"
        /// (e.g. <c>VRageRender.MyRender11.DebugOverrides.OIT</c>).
        /// </summary>
        public sealed class StaticFlagAccessors
        {
            /// <summary>Reads the static owner object (never null delegate; the value may be null).</summary>
            public Func<object> GetOwner;
            /// <summary>Reads the bool member off that owner without boxing.</summary>
            public Func<object, bool> GetFlag;
            /// <summary>True when the static owner resolved as a property, false when it resolved as a field.</summary>
            public bool OwnerIsProperty;
            /// <summary>True when the bool member resolved as a property, false when it resolved as a field.</summary>
            public bool FlagIsProperty;
        }

        /// <summary>
        /// Resolves <paramref name="staticMemberName"/> on <paramref name="ownerType"/> as a static property FIRST
        /// (SE 1.211 exposes <c>MyRender11.DebugOverrides</c> as an internal static property, not a field) and falls
        /// back to a static field, then resolves <paramref name="boolMemberName"/> on the returned type as an instance
        /// field or property. Both accessors are compiled once, so the per-frame read allocates nothing (no
        /// <c>FieldInfo.GetValue</c> boxing). Returns null on any mismatch so callers keep their safe default.
        /// </summary>
        public static StaticFlagAccessors CompileStaticFlag(Type ownerType, string staticMemberName, string boolMemberName)
        {
            if (ownerType == null || string.IsNullOrEmpty(staticMemberName) || string.IsNullOrEmpty(boolMemberName))
                return null;

            const BindingFlags StaticAll = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags InstAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            try
            {
                Expression ownerAccess = null;
                Type ownerValueType = null;
                bool ownerIsProperty = false;

                PropertyInfo staticProp = ownerType.GetProperty(staticMemberName, StaticAll);
                MethodInfo staticGetter = staticProp != null ? staticProp.GetGetMethod(true) : null;
                if (staticGetter != null && staticGetter.IsStatic && staticGetter.GetParameters().Length == 0
                    && staticProp.PropertyType != typeof(void))
                {
                    ownerAccess = Expression.Call(null, staticGetter);
                    ownerValueType = staticProp.PropertyType;
                    ownerIsProperty = true;
                }
                else
                {
                    FieldInfo staticField = ownerType.GetField(staticMemberName, StaticAll);
                    if (staticField == null || !staticField.IsStatic)
                        return null;
                    ownerAccess = Expression.Field(null, staticField);
                    ownerValueType = staticField.FieldType;
                }

                // Value-type owners would box on every GetOwner() call; callers need a zero-alloc per-frame read.
                if (ownerValueType == null || ownerValueType.IsValueType)
                    return null;

                ParameterExpression o = Expression.Parameter(typeof(object), "o");
                Expression typedOwner = Expression.Convert(o, ownerValueType);

                Expression flagAccess = null;
                bool flagIsProperty = false;
                FieldInfo flagField = ownerValueType.GetField(boolMemberName, InstAll);
                if (flagField != null && flagField.FieldType == typeof(bool))
                {
                    flagAccess = Expression.Field(typedOwner, flagField);
                }
                else
                {
                    PropertyInfo flagProp = ownerValueType.GetProperty(boolMemberName, InstAll);
                    MethodInfo flagGetter = flagProp != null && flagProp.PropertyType == typeof(bool)
                        ? flagProp.GetGetMethod(true)
                        : null;
                    if (flagGetter == null || flagGetter.IsStatic || flagGetter.GetParameters().Length != 0)
                        return null;
                    flagAccess = Expression.Call(typedOwner, flagGetter);
                    flagIsProperty = true;
                }

                return new StaticFlagAccessors
                {
                    GetOwner = Expression.Lambda<Func<object>>(Expression.Convert(ownerAccess, typeof(object))).Compile(),
                    GetFlag = Expression.Lambda<Func<object, bool>>(flagAccess, o).Compile(),
                    OwnerIsProperty = ownerIsProperty,
                    FlagIsProperty = flagIsProperty,
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Zero-alloc render-thread lookup: <c>MyIDTracker&lt;MyActor&gt;.FindByID(uint)</c> then the public
        /// equivalent of <c>MyActor.WorldMatrix</c> (<c>UpdateWorldMatrix</c> when parented, then <c>LastWorldMatrix</c>).
        /// The live getter is <c>ref readonly MatrixD</c>, which net48 expression trees cannot call; this body matches it.
        /// <paramref name="render11"/> must be the loaded <c>VRage.Render11</c> assembly (camera host);
        /// <paramref name="vrageRender"/> must be the loaded <c>VRage.Render</c> assembly (actor tracker).
        /// Returns null on any signature mismatch. Never <c>Assembly.LoadFrom</c> a second copy in-process.
        /// </summary>
        public delegate bool RenderActorWorldMatrixGetter(uint renderObjectId, out MatrixD worldMatrix);

        public static string LastRenderActorCompileError { get; private set; }

        static RenderActorWorldMatrixGetter _renderActorWorld;
        static int _renderActorBindState;

        public static bool RenderActorWorldMatrixBound { get { return _renderActorWorld != null; } }
        public static bool RenderActorBindFailed { get { return _renderActorBindState < 0; } }

        public static RenderActorWorldMatrixGetter CompileRenderActorWorldMatrix(Assembly render11, Assembly vrageRender)
        {
            LastRenderActorCompileError = null;
            if (render11 == null || vrageRender == null)
            {
                LastRenderActorCompileError = "null assembly";
                return null;
            }

            try
            {
                Type envMatrices = render11.GetType("VRageRender.MyEnvironmentMatrices", false);
                FieldInfo cameraPos = envMatrices != null
                    ? envMatrices.GetField("CameraPosition", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    : null;
                if (cameraPos == null || cameraPos.FieldType != typeof(Vector3D))
                {
                    LastRenderActorCompileError = "VRage.Render11 MyEnvironmentMatrices.CameraPosition missing";
                    return null;
                }

                Type actorType = vrageRender.GetType("VRage.Render.Scene.MyActor", false);
                Type trackerOpen = vrageRender.GetType("VRage.Render.Scene.MyIDTracker`1", false);
                if (actorType == null || trackerOpen == null)
                {
                    LastRenderActorCompileError = "VRage.Render MyActor/MyIDTracker missing";
                    return null;
                }

                Type tracker = trackerOpen.MakeGenericType(actorType);
                MethodInfo find = tracker.GetMethod("FindByID", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(uint) }, null);
                MethodInfo update = actorType.GetMethod("UpdateWorldMatrix", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
                PropertyInfo last = actorType.GetProperty("LastWorldMatrix", BindingFlags.Instance | BindingFlags.Public);
                PropertyInfo destroyed = actorType.GetProperty("IsDestroyed", BindingFlags.Instance | BindingFlags.Public);
                PropertyInfo parent = actorType.GetProperty("Parent", BindingFlags.Instance | BindingFlags.Public);
                MethodInfo lastGet = last != null ? last.GetGetMethod() : null;
                MethodInfo destroyedGet = destroyed != null ? destroyed.GetGetMethod() : null;
                MethodInfo parentGet = parent != null ? parent.GetGetMethod() : null;
                if (find == null || find.ReturnType != actorType || update == null || lastGet == null || last.PropertyType != typeof(MatrixD)
                    || destroyedGet == null || destroyed.PropertyType != typeof(bool) || parentGet == null || parentGet.ReturnType.IsValueType)
                {
                    LastRenderActorCompileError = "FindByID/WorldMatrix public surface mismatch";
                    return null;
                }

                ParameterExpression id = Expression.Parameter(typeof(uint), "renderObjectId");
                ParameterExpression world = Expression.Parameter(typeof(MatrixD).MakeByRefType(), "worldMatrix");
                ParameterExpression actor = Expression.Variable(actorType, "actor");
                LabelTarget ret = Expression.Label(typeof(bool), "ret");
                Expression body = Expression.Block(
                    new[] { actor },
                    Expression.Assign(actor, Expression.Call(find, id)),
                    Expression.IfThen(
                        Expression.Equal(actor, Expression.Constant(null, actorType)),
                        Expression.Return(ret, Expression.Constant(false))),
                    Expression.IfThen(
                        Expression.Call(actor, destroyedGet),
                        Expression.Return(ret, Expression.Constant(false))),
                    Expression.IfThen(
                        Expression.NotEqual(Expression.Call(actor, parentGet), Expression.Constant(null, parentGet.ReturnType)),
                        Expression.Call(actor, update)),
                    Expression.Assign(world, Expression.Call(actor, lastGet)),
                    Expression.Label(ret, Expression.Constant(true)));
                return Expression.Lambda<RenderActorWorldMatrixGetter>(body, id, world).Compile();
            }
            catch (Exception ex)
            {
                LastRenderActorCompileError = ex.GetType().Name + ": " + ex.Message;
                return null;
            }
        }

        /// <summary>
        /// Render-thread actor world matrix. False for <see cref="uint.MaxValue"/>, a missing actor, a destroyed
        /// actor, or a non-finite translation. Binds once against the already-loaded Bin64 assemblies.
        /// </summary>
        public static bool TryGetRenderActorWorldMatrix(uint renderObjectId, out MatrixD worldMatrix)
        {
            worldMatrix = MatrixD.Identity;
            if (renderObjectId == uint.MaxValue)
                return false;

            RenderActorWorldMatrixGetter get = _renderActorWorld;
            if (get == null)
            {
                if (_renderActorBindState < 0)
                    return false;
                get = BindRenderActorWorldMatrixFromLoaded();
                if (get == null)
                    return false;
            }

            try
            {
                if (!get(renderObjectId, out worldMatrix) || !ShelterEvaluator.IsFiniteVec3D(worldMatrix.Translation))
                {
                    worldMatrix = MatrixD.Identity;
                    return false;
                }
                return true;
            }
            catch
            {
                worldMatrix = MatrixD.Identity;
                return false;
            }
        }

        static RenderActorWorldMatrixGetter BindRenderActorWorldMatrixFromLoaded()
        {
            if (_renderActorBindState != 0)
                return _renderActorWorld;
            _renderActorBindState = -1;
            try
            {
                Assembly render11 = null;
                Assembly vrageRender = null;
                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < loaded.Length; i++)
                {
                    AssemblyName name = loaded[i].GetName();
                    if (name == null)
                        continue;
                    if (name.Name == "VRage.Render11")
                        render11 = loaded[i];
                    else if (name.Name == "VRage.Render")
                        vrageRender = loaded[i];
                }

                RenderActorWorldMatrixGetter compiled = CompileRenderActorWorldMatrix(render11, vrageRender);
                if (compiled == null)
                    return null;
                _renderActorWorld = compiled;
                _renderActorBindState = 1;
                return compiled;
            }
            catch (Exception ex)
            {
                LastRenderActorCompileError = ex.GetType().Name + ": " + ex.Message;
                return null;
            }
        }
    }
}
