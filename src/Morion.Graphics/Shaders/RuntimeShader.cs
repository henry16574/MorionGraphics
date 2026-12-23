using System.Globalization;
using Morion.Graphics.ColorManagement;
using Morion.Graphics.Imaging;

namespace Morion.Graphics.Shaders;

/// <summary>
/// 可程式化自訂著色器（對標 Skia <c>SKRuntimeEffect</c> / SkSL）。
/// 支援 NativeAOT 安全委派模式以及純託管完整 SkSL 子集（struct、自訂函式、if/else、for/while 迴圈、mat2/mat3、uniform、swizzle、GLSL 數學與 <c>child.eval</c>）。
/// </summary>
public sealed partial class RuntimeShader : Shader
{
    private const int MaxLoopIterations = 4096;

    private readonly Func<float, float, IReadOnlyDictionary<string, float>, IReadOnlyDictionary<string, ColorF>, IReadOnlyDictionary<string, Shader>, ColorF>? _kernel;
    private readonly SkslProgram? _program;
    private readonly Dictionary<string, float> _floatUniforms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ColorF> _vecUniforms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Shader> _childShaders = new(StringComparer.Ordinal);
    private SkslBytecodeRunner? _cachedBytecodeRunner;
    private SkslScalarRunner? _cachedScalarRunner;
    private bool _scalarBindAttempted;

    private RuntimeShader(
        Func<float, float, IReadOnlyDictionary<string, float>, IReadOnlyDictionary<string, ColorF>, IReadOnlyDictionary<string, Shader>, ColorF>? kernel,
        SkslProgram? program,
        string? skslSource,
        Transform2D? localMatrix)
        : base(localMatrix)
    {
        _kernel = kernel;
        _program = program;
        SkslSource = skslSource;
    }

    public string? SkslSource { get; }
    public IReadOnlyDictionary<string, float> FloatUniforms => _floatUniforms;
    public IReadOnlyDictionary<string, ColorF> VecUniforms => _vecUniforms;
    public IReadOnlyDictionary<string, Shader> ChildShaders => _childShaders;

    public static RuntimeShader FromKernel(
        Func<float, float, IReadOnlyDictionary<string, float>, IReadOnlyDictionary<string, ColorF>, IReadOnlyDictionary<string, Shader>, ColorF> kernel,
        Transform2D? localMatrix = null)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        return new RuntimeShader(kernel, null, null, localMatrix);
    }

    public static RuntimeShader CompileSksl(string skslSource, Transform2D? localMatrix = null)
    {
        if (!TryCompileSksl(skslSource, out RuntimeShader? shader, out string? error, localMatrix))
            throw new FormatException(error ?? "Failed to compile SkSL source.");
        return shader!;
    }

    public static bool TryCompileSksl(string skslSource, out RuntimeShader? shader, out string? error, Transform2D? localMatrix = null)
    {
        shader = null;
        if (string.IsNullOrWhiteSpace(skslSource))
        {
            error = "SkSL source cannot be empty.";
            return false;
        }
        if (!SkslParser.TryParse(skslSource, out SkslProgram? prog, out error) || prog is null)
            return false;

        shader = new RuntimeShader(null, prog, skslSource, localMatrix);
        return true;
    }

    public RuntimeShader SetUniform(string name, float value)
    {
        _floatUniforms[name] = value;
        _cachedBytecodeRunner = null;
        _cachedScalarRunner = null;
        _scalarBindAttempted = false;
        return this;
    }

    public RuntimeShader SetUniform(string name, float x, float y, float z = 0f, float w = 1f)
    {
        _vecUniforms[name] = new ColorF(x, y, z, w);
        _cachedBytecodeRunner = null;
        _cachedScalarRunner = null;
        _scalarBindAttempted = false;
        return this;
    }

    public RuntimeShader SetChild(string name, Shader child)
    {
        ArgumentNullException.ThrowIfNull(child);
        _childShaders[name] = child;
        _cachedBytecodeRunner = null;
        _cachedScalarRunner = null;
        _scalarBindAttempted = false;
        return this;
    }

    protected override ColorF SampleLocal(float x, float y)
    {
        if (_kernel is not null)
            return _kernel(x, y, _floatUniforms, _vecUniforms, _childShaders);
        if (_program is not null)
            return _program.Execute(x, y, _floatUniforms, _vecUniforms, _childShaders);
        return ColorF.Transparent;
    }

    /// <summary>以純託管 CPU 管線渲染此著色器至指定大小之 <see cref="RgbaImage"/>（大型畫布自動啟用多執行緒）。</summary>
    public RgbaImage RenderToImage(int width, int height, float offsetX = 0f, float offsetY = 0f)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        byte[] rgba = GC.AllocateUninitializedArray<byte>(width * height * 4);
        RenderInto(rgba, width, height, out bool hasAlpha, offsetX, offsetY);
        return new RgbaImage(width, height, rgba, hasAlpha);
    }

    /// <summary>以純託管 CPU 管線渲染此著色器並直接寫入呼叫端緩衝區（單執行緒零配置並快取 Bytecode Runner）。</summary>
    public bool RenderInto(byte[] destinationRgba, int width, int height, out bool hasNonOpaqueAlpha, float offsetX = 0f, float offsetY = 0f)
    {
        ArgumentNullException.ThrowIfNull(destinationRgba);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        int need = checked(width * height * 4);
        if (destinationRgba.Length < need)
        {
            hasNonOpaqueAlpha = false;
            return false;
        }

        byte[] rgba = destinationRgba;
        bool hasAlpha = false;
        Transform2D? invMat = null;
        if (LocalMatrix is { IsIdentity: false } mat && mat.TryInvert(out Transform2D inv))
        {
            invMat = inv;
        }

        if (_program is not null)
        {
            if (_program.ScalarPlan is { } sp)
            {
                if (!_scalarBindAttempted)
                {
                    _cachedScalarRunner = sp.TryBind(_floatUniforms, _vecUniforms, _childShaders);
                    _scalarBindAttempted = true;
                }
                if (_cachedScalarRunner is { } scalarRunner)
                {
                    if (MorionExecutionOptions.EnableIntraImageMultiThreading && (long)width * height >= 4096 && Environment.ProcessorCount > 1)
                    {
                        hasAlpha = RenderScalarParallel(scalarRunner, width, height, offsetX, offsetY, invMat, rgba);
                    }
                    else
                    {
                        hasAlpha = scalarRunner.ExecuteImage(width, height, offsetX, offsetY, invMat, rgba);
                    }
                    hasNonOpaqueAlpha = hasAlpha;
                    return true;
                }
            }

            if (_program.Bytecode is { } bc)
            {
                if (MorionExecutionOptions.EnableIntraImageMultiThreading && (long)width * height >= 4096 && Environment.ProcessorCount > 1)
                {
                    hasAlpha = RenderBytecodeParallel(bc, width, height, offsetX, offsetY, invMat, rgba);
                }
                else
                {
                    SkslBytecodeRunner runner = _cachedBytecodeRunner ??= bc.CreateRunner(_floatUniforms, _vecUniforms, _childShaders);
                    for (int y = 0; y < height; y++)
                    {
                        if (runner.ExecuteRow(y, width, offsetX, offsetY, invMat, rgba))
                            hasAlpha = true;
                    }
                }
                hasNonOpaqueAlpha = hasAlpha;
                return true;
            }

            if (MorionExecutionOptions.EnableIntraImageMultiThreading && (long)width * height >= 4096 && Environment.ProcessorCount > 1)
            {
                hasAlpha = RenderAstParallel(width, height, offsetX, offsetY, invMat, rgba);
            }
            else
            {
                SkslCtx ctx = _program.CreateExecutionContext(_floatUniforms, _vecUniforms, _childShaders);
                for (int y = 0; y < height; y++)
                {
                    float sy = offsetY + y + 0.5f;
                    int row = y * width * 4;
                    for (int x = 0; x < width; x++)
                    {
                        float sx = offsetX + x + 0.5f;
                        PointF lp = invMat.HasValue ? invMat.Value.TransformPoint(new PointF(sx, sy)) : new PointF(sx, sy);
                        Color c = ctx.ExecuteMainAt(lp.X, lp.Y).ToColor();
                        int o = row + (x * 4);
                        rgba[o] = c.R;
                        rgba[o + 1] = c.G;
                        rgba[o + 2] = c.B;
                        rgba[o + 3] = c.A;
                        if (c.A < 255) hasAlpha = true;
                    }
                }
            }

            hasNonOpaqueAlpha = hasAlpha;
            return true;
        }

        if (MorionExecutionOptions.EnableIntraImageMultiThreading && (long)width * height >= 4096 && Environment.ProcessorCount > 1)
        {
            hasAlpha = RenderFallbackParallel(width, height, offsetX, offsetY, rgba);
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                float sy = offsetY + y + 0.5f;
                int row = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    Color c = Sample(offsetX + x + 0.5f, sy).Clamp01().ToColor();
                    int o = row + (x * 4);
                    rgba[o] = c.R;
                    rgba[o + 1] = c.G;
                    rgba[o + 2] = c.B;
                    rgba[o + 3] = c.A;
                    if (c.A < 255) hasAlpha = true;
                }
            }
        }

        hasNonOpaqueAlpha = hasAlpha;
        return true;
    }

    private static bool RenderScalarParallel(
        SkslScalarRunner runner, int width, int height, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
    {
        int alphaSeen = 0;
        int stripes = Math.Min(height, Environment.ProcessorCount * 2);
        int rowsPerStripe = (height + stripes - 1) / stripes;
        Parallel.For(0, stripes, s =>
        {
            int y0 = s * rowsPerStripe;
            int y1 = Math.Min(height, y0 + rowsPerStripe);
            if (y0 < y1 && runner.ExecuteRowRange(y0, y1, width, offsetX, offsetY, invMat, rgba))
                Interlocked.Exchange(ref alphaSeen, 1);
        });
        return alphaSeen != 0;
    }

    private bool RenderBytecodeParallel(
        SkslBytecodeProgram bc, int width, int height, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
    {
        int alphaSeen = 0;
        Parallel.For(
            0,
            height,
            () => bc.CreateRunner(_floatUniforms, _vecUniforms, _childShaders),
            (y, _, runner) =>
            {
                if (runner.ExecuteRow(y, width, offsetX, offsetY, invMat, rgba))
                    Interlocked.Exchange(ref alphaSeen, 1);
                return runner;
            },
            _ => { });
        return alphaSeen != 0;
    }

    private bool RenderAstParallel(
        int width, int height, float offsetX, float offsetY, Transform2D? invMat, byte[] rgba)
    {
        int alphaSeen = 0;
        Parallel.For(
            0,
            height,
            () => _program!.CreateExecutionContext(_floatUniforms, _vecUniforms, _childShaders),
            (y, _, ctx) =>
            {
                bool rowAlpha = false;
                float sy = offsetY + y + 0.5f;
                int row = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    float sx = offsetX + x + 0.5f;
                    PointF lp = invMat.HasValue ? invMat.Value.TransformPoint(new PointF(sx, sy)) : new PointF(sx, sy);
                    Color c = ctx.ExecuteMainAt(lp.X, lp.Y).ToColor();
                    int o = row + (x * 4);
                    rgba[o] = c.R;
                    rgba[o + 1] = c.G;
                    rgba[o + 2] = c.B;
                    rgba[o + 3] = c.A;
                    if (c.A < 255) rowAlpha = true;
                }
                if (rowAlpha) Interlocked.Exchange(ref alphaSeen, 1);
                return ctx;
            },
            _ => { });
        return alphaSeen != 0;
    }

    private bool RenderFallbackParallel(int width, int height, float offsetX, float offsetY, byte[] rgba)
    {
        int alphaSeen = 0;
        Parallel.For(0, height, y =>
        {
            bool rowAlpha = false;
            float sy = offsetY + y + 0.5f;
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                Color c = Sample(offsetX + x + 0.5f, sy).Clamp01().ToColor();
                int o = row + (x * 4);
                rgba[o] = c.R;
                rgba[o + 1] = c.G;
                rgba[o + 2] = c.B;
                rgba[o + 3] = c.A;
                if (c.A < 255) rowAlpha = true;
            }
            if (rowAlpha) Interlocked.Exchange(ref alphaSeen, 1);
        });
        return alphaSeen != 0;
    }

    internal sealed record SkslStructDef(string Name, List<string> FieldNames);
    internal sealed record SkslFuncDef(string Name, List<string> ParamNames, BlockStmt Body);

    internal sealed class SkslCtx
    {
        private readonly BlockStmt _mainBody;
        private readonly string[] _slotNames;
        private readonly Val[] _initialSlots;
        public readonly Val[] MainSlots;
        private readonly Dictionary<string, SkslStructDef> _structs;
        private readonly Dictionary<string, SkslFuncDef> _funcs;
        private readonly Dictionary<string, byte> _uniformArities;
        private readonly Stack<Dictionary<string, Val>> _scopes = new();
        private IReadOnlyDictionary<string, float> _floats = null!;
        private IReadOnlyDictionary<string, ColorF> _vecs = null!;
        private IReadOnlyDictionary<string, Shader> _children = null!;
        private int _callDepth;

        public bool InRootScope => _callDepth == 0;
        public bool HasCustomTypesOrFuncs { get; }

        public SkslCtx(
            BlockStmt mainBody,
            string[] slotNames,
            Dictionary<string, SkslStructDef> structs,
            Dictionary<string, SkslFuncDef> funcs,
            Dictionary<string, byte> uniformArities)
        {
            _mainBody = mainBody;
            _slotNames = slotNames;
            _initialSlots = new Val[slotNames.Length];
            MainSlots = new Val[slotNames.Length];
            _structs = structs;
            _funcs = funcs;
            _uniformArities = uniformArities;
            HasCustomTypesOrFuncs = structs.Count > 0 || funcs.Count > 0;
        }

        public void InitializeUniforms(
            IReadOnlyDictionary<string, float> floats,
            IReadOnlyDictionary<string, ColorF> vecs,
            IReadOnlyDictionary<string, Shader> children)
        {
            _floats = floats;
            _vecs = vecs;
            _children = children;
            _callDepth = 0;
            _scopes.Clear();

            for (int i = 0; i < _slotNames.Length; i++)
            {
                string name = _slotNames[i];
                if (floats.TryGetValue(name, out float f)) _initialSlots[i] = Val.Scalar(f);
                else if (vecs.TryGetValue(name, out ColorF c)) _initialSlots[i] = MakeVecUniform(name, c);
                else _initialSlots[i] = MakeZeroUniform(name);
            }
        }

        private Val MakeVecUniform(string name, ColorF c) =>
            _uniformArities.TryGetValue(name, out byte arity)
                ? arity switch
                {
                    1 => Val.Scalar(c.R),
                    2 => Val.Vec2(c.R, c.G),
                    3 => Val.Vec3(c.R, c.G, c.B),
                    _ => Val.Vec4(c.R, c.G, c.B, c.A)
                }
                : Val.Vec4(c.R, c.G, c.B, c.A);

        private Val MakeZeroUniform(string name) =>
            _uniformArities.TryGetValue(name, out byte arity)
                ? arity switch
                {
                    2 => Val.Vec2(0f, 0f),
                    3 => Val.Vec3(0f, 0f, 0f),
                    4 => Val.Vec4(0f, 0f, 0f, 0f),
                    _ => Val.Scalar(0f)
                }
                : Val.Scalar(0f);

        public ColorF ExecuteMainAt(float x, float y)
        {
            Array.Copy(_initialSlots, MainSlots, _initialSlots.Length);
            MainSlots[0] = Val.Vec2(x, y);
            FlowSignal sig = _mainBody.Execute(this, out Val ret);
            return sig == FlowSignal.Return ? new ColorF(ret.X, ret.Y, ret.Z, ret.W).Clamp01() : ColorF.Transparent;
        }

        public void SetVar(string name, Val val) => _scopes.Peek()[name] = val;

        public Val GetVar(string name)
        {
            if (_scopes.Count > 0 && _scopes.Peek().TryGetValue(name, out Val v)) return v;
            if (_floats.TryGetValue(name, out float f)) return Val.Scalar(f);
            if (_vecs.TryGetValue(name, out ColorF c)) return MakeVecUniform(name, c);
            return MakeZeroUniform(name);
        }

        public ColorF EvalChild(string name, float cx, float cy) =>
            _children.TryGetValue(name, out Shader? s) ? s.Sample(cx, cy) : ColorF.Transparent;

        public bool TryConstructStruct(string name, List<Expr> args, out Val result)
        {
            result = default;
            if (!_structs.TryGetValue(name, out SkslStructDef? def)) return false;
            var dict = new Dictionary<string, Val>(def.FieldNames.Count, StringComparer.Ordinal);
            for (int i = 0; i < def.FieldNames.Count; i++)
                dict[def.FieldNames[i]] = i < args.Count ? args[i].Eval(this).Clone() : Val.Scalar(0f);
            result = Val.Struct(dict);
            return true;
        }

        public bool TryCallUserFunction(string name, List<Expr> args, out Val result)
        {
            result = default;
            if (!_funcs.TryGetValue(name, out SkslFuncDef? fn) || _callDepth >= 16) return false;
            var frame = new Dictionary<string, Val>(fn.ParamNames.Count, StringComparer.Ordinal);
            for (int i = 0; i < fn.ParamNames.Count && i < args.Count; i++)
                frame[fn.ParamNames[i]] = args[i].Eval(this).Clone();
            _scopes.Push(frame);
            _callDepth++;
            try
            {
                FlowSignal sig = fn.Body.Execute(this, out result);
                if (sig != FlowSignal.Return) result = Val.Scalar(0f);
                return true;
            }
            finally { _callDepth--; _scopes.Pop(); }
        }
    }

    private sealed class SkslProgram
    {
        private readonly BlockStmt _mainBody;
        private readonly Dictionary<string, SkslStructDef> _structs;
        private readonly Dictionary<string, SkslFuncDef> _funcs;
        private readonly Dictionary<string, byte> _uniformArities;
        private readonly string[] _slotNames;
        // 避免 ThreadStatic Dictionary 強參考洩漏 SkslProgram，改以每程式實例可重入有界池管理執行緒狀態
        private readonly System.Collections.Concurrent.ConcurrentBag<SkslCtx> _ctxPool = new();
        internal SkslBytecodeProgram? Bytecode { get; }
        internal SkslScalarPlan? ScalarPlan { get; }

        public SkslProgram(
            string coordParamName,
            BlockStmt mainBody,
            Dictionary<string, SkslStructDef> structs,
            Dictionary<string, SkslFuncDef> funcs,
            Dictionary<string, byte> uniformArities)
        {
            _mainBody = mainBody;
            _structs = structs;
            _funcs = funcs;
            _uniformArities = uniformArities;

            var slotMap = new Dictionary<string, int>(16, StringComparer.Ordinal)
            {
                [coordParamName] = 0
            };
            mainBody.BindSlots(slotMap);
            _slotNames = new string[slotMap.Count];
            foreach (var kv in slotMap) _slotNames[kv.Value] = kv.Key;

            if (structs.Count == 0 && funcs.Count == 0)
            {
                Bytecode = SkslBytecodeCompiler.TryCompile(mainBody, _slotNames, uniformArities);
                ScalarPlan = SkslScalarPlanCompiler.TryCompile(mainBody, _slotNames, uniformArities);
            }
        }

        public SkslCtx CreateExecutionContext(
            IReadOnlyDictionary<string, float> floats,
            IReadOnlyDictionary<string, ColorF> vecs,
            IReadOnlyDictionary<string, Shader> children)
        {
            var ctx = new SkslCtx(_mainBody, _slotNames, _structs, _funcs, _uniformArities);
            ctx.InitializeUniforms(floats, vecs, children);
            return ctx;
        }

        public ColorF Execute(
            float x, float y,
            IReadOnlyDictionary<string, float> floats,
            IReadOnlyDictionary<string, ColorF> vecs,
            IReadOnlyDictionary<string, Shader> children)
        {
            if (!_ctxPool.TryTake(out SkslCtx? ctx))
            {
                ctx = new SkslCtx(_mainBody, _slotNames, _structs, _funcs, _uniformArities);
            }
            try
            {
                ctx.InitializeUniforms(floats, vecs, children);
                return ctx.ExecuteMainAt(x, y);
            }
            finally
            {
                if (_ctxPool.Count < 8) _ctxPool.Add(ctx);
            }
        }
    }
}
