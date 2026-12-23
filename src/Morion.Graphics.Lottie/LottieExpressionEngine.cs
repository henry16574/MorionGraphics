namespace Morion.Graphics.Lottie;

internal readonly struct LottieExpressionContext(
    LottieAnimation animation,
    LottieLayer? layer,
    LottieAnimatedProperty property,
    float frame,
    IReadOnlyDictionary<int, LottieLayer>? byIndex = null,
    IReadOnlyList<LottieLayer>? activeLayers = null,
    int evalDepth = 0)
{
    public readonly LottieAnimation Animation = animation;
    public readonly LottieLayer? Layer = layer;
    public readonly LottieAnimatedProperty Property = property;
    public readonly float Frame = frame;
    public readonly IReadOnlyDictionary<int, LottieLayer>? ByIndex = byIndex;
    public readonly IReadOnlyList<LottieLayer>? ActiveLayers = activeLayers;
    public readonly int EvalDepth = evalDepth;
    public float FrameRate => Animation.FrameRate > 0f ? Animation.FrameRate : 30f;
    public float Time => Frame / FrameRate;
}

/// <summary>
/// 純託管 NativeAOT-Safe Lottie / After Effects JavaScript 表達式直譯引擎：
/// 支援 <c>$bm_rt</c> 賦值、<c>wiggle</c>、<c>loopOut</c>/<c>loopIn</c>（cycle/pingpong/offset/continue）、
/// <c>linear</c>/<c>ease</c>/<c>easeIn</c>/<c>easeOut</c>/<c>clamp</c>、<c>valueAtTime</c>/<c>velocityAtTime</c>、
/// <c>thisComp</c>/<c>thisLayer</c>/<c>thisProperty</c>/<c>Math.*</c> 與步驟數上限保護。
/// </summary>
internal static class LottieExpressionEvaluator
{
    private const int MaxSteps = 16384;

    public static bool TryEvaluate(
        LottieExpressionProgram program,
        float[] baseValue,
        in LottieExpressionContext ctx,
        out float[] result)
    {
        result = baseValue;
        try
        {
            var vm = new Vm(ctx, baseValue);
            vm.Run(program.Statements);
            LottieExprValue ret = vm.HasReturned ? vm.ReturnValue
                : vm.Vars.TryGetValue("$bm_rt", out LottieExprValue bm) ? bm
                : vm.LastExprValue;

            if (ret.Kind is LottieExprValueKind.Number or LottieExprValueKind.Bool or LottieExprValueKind.Vector ||
                (ret.Kind == LottieExprValueKind.ObjectRef && ret.ObjKind == LottieExprObjectKind.Property))
            {
                float[] evaluated = ret.AsFloatArray();
                if (evaluated.Length > 0)
                {
                    result = evaluated;
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private sealed class Vm(LottieExpressionContext ctx, float[] baseValue)
    {
        private const int MaxArrayLength = 1024;
        private readonly LottieExpressionContext _ctx = ctx;
        private readonly float[] _baseValue = baseValue;
        private readonly LottieExprValue _valueVal = LottieExprValue.Vector(baseValue);
        private int _steps;
        private int _seed = unchecked(((ctx.Layer?.Index ?? 0) * 7919) + ((int)MathF.Round(ctx.Frame * 100f) * 31337) + 17);
        private double _wiggleSeedOffset;
        private bool _hasCustomSeed;
        private bool _hasBroken;
        private bool _hasContinued;

        public readonly Dictionary<string, LottieExprValue> Vars = new(StringComparer.Ordinal);
        public bool HasReturned { get; private set; }
        public LottieExprValue ReturnValue { get; private set; } = LottieExprValue.Null;
        public LottieExprValue LastExprValue { get; private set; } = LottieExprValue.Null;

        public void Run(List<LStmt> stmts)
        {
            foreach (LStmt s in stmts)
            {
                Exec(s);
                if (HasReturned) break;
            }
        }

        private void StepGuard()
        {
            if (++_steps > MaxSteps) throw new InvalidOperationException("Lottie expression step limit exceeded.");
        }

        private void Exec(LStmt s)
        {
            StepGuard();
            switch (s)
            {
                case LBlockStmt b:
                    foreach (LStmt child in b.Stmts)
                    {
                        Exec(child);
                        if (HasReturned || _hasBroken || _hasContinued) return;
                    }
                    break;
                case LBreakStmt:
                    _hasBroken = true;
                    break;
                case LContinueStmt:
                    _hasContinued = true;
                    break;
                case LVarDeclStmt v:
                    Vars[v.Name] = v.Init is not null ? Eval(v.Init) : LottieExprValue.Null;
                    break;
                case LExprStmt e:
                    LastExprValue = Eval(e.Expr);
                    break;
                case LReturnStmt r:
                    ReturnValue = r.Expr is not null ? Eval(r.Expr) : LottieExprValue.Null;
                    HasReturned = true;
                    break;
                case LIfStmt iff:
                    if (Eval(iff.Cond).AsBool()) Exec(iff.Then);
                    else if (iff.Else is not null) Exec(iff.Else);
                    break;
                case LWhileStmt w:
                    while (!HasReturned && Eval(w.Cond).AsBool())
                    {
                        StepGuard();
                        Exec(w.Body);
                        if (_hasBroken) { _hasBroken = false; break; }
                        if (_hasContinued) _hasContinued = false;
                    }
                    break;
                case LForStmt f:
                    if (f.Init is not null) Exec(f.Init);
                    while (!HasReturned && (f.Cond is null || Eval(f.Cond).AsBool()))
                    {
                        StepGuard();
                        Exec(f.Body);
                        if (_hasBroken) { _hasBroken = false; break; }
                        if (_hasContinued) _hasContinued = false;
                        if (!HasReturned && f.Post is not null) _ = Eval(f.Post);
                    }
                    break;
            }
        }

        private LottieExprValue Eval(LExpr e)
        {
            StepGuard();
            switch (e)
            {
                case LNumExpr n: return LottieExprValue.Number(n.Val);
                case LStrExpr s: return LottieExprValue.String(s.Val);
                case LBoolExpr b: return LottieExprValue.Boolean(b.Val);
                case LIdExpr id: return ResolveId(id.Name);
                case LArrayExpr arr:
                {
                    float[] vec = new float[arr.Items.Count];
                    for (int i = 0; i < arr.Items.Count; i++) vec[i] = (float)Eval(arr.Items[i]).AsScalar();
                    return LottieExprValue.Vector(vec);
                }
                case LUnaryExpr u:
                {
                    if (u.Op is "++" or "--" && u.Inner is LIdExpr uid)
                    {
                        double cur = ResolveId(uid.Name).AsScalar();
                        double next = u.Op == "++" ? cur + 1.0 : cur - 1.0;
                        Vars[uid.Name] = LottieExprValue.Number(next);
                        return LottieExprValue.Number(next);
                    }
                    LottieExprValue inner = Eval(u.Inner);
                    if (u.Op == "!") return LottieExprValue.Boolean(!inner.AsBool());
                    if (u.Op == "+") return inner;
                    return Negate(inner);
                }
                case LPostfixExpr post when post.Target is LIdExpr id:
                {
                    double cur = ResolveId(id.Name).AsScalar();
                    double next = post.Op == "++" ? cur + 1.0 : cur - 1.0;
                    Vars[id.Name] = LottieExprValue.Number(next);
                    return LottieExprValue.Number(cur);
                }
                case LAssignExpr assign:
                {
                    LottieExprValue rhs = Eval(assign.Value);
                    if (assign.IndexExpr is not null)
                    {
                        int idx = Math.Clamp((int)Eval(assign.IndexExpr).AsScalar(), 0, MaxArrayLength);
                        float[] arr = ResolveId(assign.Name).AsFloatArray();
                        float[] copy = arr.Length > idx ? [.. arr] : new float[idx + 1];
                        if (arr.Length <= idx) Array.Copy(arr, copy, arr.Length);
                        copy[idx] = (float)ApplyCompoundScalar(copy[idx], rhs.AsScalar(), assign.Op);
                        Vars[assign.Name] = LottieExprValue.Vector(copy);
                        return LottieExprValue.Number(copy[idx]);
                    }
                    if (assign.Op != "=") rhs = CombineBinary(assign.Op[..1], ResolveId(assign.Name), rhs);
                    Vars[assign.Name] = rhs;
                    return rhs;
                }
                case LBinaryExpr bin:
                    if (bin.Op == "&&")
                    {
                        LottieExprValue left = Eval(bin.Left);
                        return left.AsBool() ? Eval(bin.Right) : left;
                    }
                    if (bin.Op == "||")
                    {
                        LottieExprValue left = Eval(bin.Left);
                        return left.AsBool() ? left : Eval(bin.Right);
                    }
                    return CombineBinary(bin.Op, Eval(bin.Left), Eval(bin.Right));
                case LTernaryExpr tern:
                    return Eval(tern.Cond).AsBool() ? Eval(tern.TrueExpr) : Eval(tern.FalseExpr);
                case LMemberExpr mem:
                    return ResolveMember(Eval(mem.Target), mem.Member);
                case LIndexExpr idx:
                {
                    LottieExprValue tgt = Eval(idx.Target);
                    int i = Math.Max(0, (int)Eval(idx.Index).AsScalar());
                    float[] vec = tgt.AsFloatArray();
                    return LottieExprValue.Number(i < vec.Length ? vec[i] : 0.0);
                }
                case LCallExpr call:
                    return EvalCall(call.Callee, call.Args);
                default:
                    return LottieExprValue.Null;
            }
        }

        private LottieExprValue ResolveId(string name)
        {
            if (Vars.TryGetValue(name, out LottieExprValue v)) return v;
            return name switch
            {
                "time" => LottieExprValue.Number(_ctx.Time),
                "frame" => LottieExprValue.Number(_ctx.Frame),
                "fps" => LottieExprValue.Number(_ctx.FrameRate),
                "value" => _valueVal,
                "index" => LottieExprValue.Number(_ctx.Layer?.Index ?? 0),
                "name" => LottieExprValue.String(_ctx.Layer?.Name ?? ""),
                "width" => LottieExprValue.Number(_ctx.Layer?.LayerType == LottieLayerType.Solid ? _ctx.Layer.SolidWidth : _ctx.Animation.Width),
                "height" => LottieExprValue.Number(_ctx.Layer?.LayerType == LottieLayerType.Solid ? _ctx.Layer.SolidHeight : _ctx.Animation.Height),
                "inPoint" => LottieExprValue.Number((_ctx.Layer?.InPoint ?? _ctx.Animation.InPoint) / _ctx.FrameRate),
                "outPoint" => LottieExprValue.Number((_ctx.Layer?.OutPoint ?? _ctx.Animation.OutPoint) / _ctx.FrameRate),
                "duration" => LottieExprValue.Number(_ctx.Animation.DurationSeconds),
                "thisComp" => LottieExprValue.Object(LottieExprObjectKind.ThisComp),
                "thisLayer" => LottieExprValue.Object(LottieExprObjectKind.Layer, _ctx.Layer?.Index ?? 0),
                "thisProperty" => LottieExprValue.Property(_ctx.Property, _ctx.Layer, _baseValue),
                "Math" => LottieExprValue.Object(LottieExprObjectKind.Math),
                "numKeys" => LottieExprValue.Number(_ctx.Property.Keyframes.Count),
                _ => LottieExprValue.Null
            };
        }

        private LottieExprValue ResolveMember(LottieExprValue tgt, string member)
        {
            if (tgt.Kind == LottieExprValueKind.Vector)
            {
                float[] v = tgt.Vec ?? [];
                return member switch
                {
                    "length" => LottieExprValue.Number(v.Length),
                    "x" or "0" => LottieExprValue.Number(v.Length > 0 ? v[0] : 0),
                    "y" or "1" => LottieExprValue.Number(v.Length > 1 ? v[1] : 0),
                    "z" or "2" => LottieExprValue.Number(v.Length > 2 ? v[2] : 0),
                    "w" or "3" => LottieExprValue.Number(v.Length > 3 ? v[3] : 0),
                    _ => LottieExprValue.Null
                };
            }
            if (tgt.ObjKind == LottieExprObjectKind.ThisComp)
            {
                return member switch
                {
                    "width" => LottieExprValue.Number(_ctx.Animation.Width),
                    "height" => LottieExprValue.Number(_ctx.Animation.Height),
                    "duration" => LottieExprValue.Number(_ctx.Animation.DurationSeconds),
                    "frameDuration" => LottieExprValue.Number(1.0 / _ctx.FrameRate),
                    "numLayers" => LottieExprValue.Number((_ctx.ActiveLayers ?? _ctx.Animation.Layers).Count),
                    _ => LottieExprValue.Null
                };
            }
            if (tgt.ObjKind == LottieExprObjectKind.Layer)
            {
                LottieLayer? l = FindLayerByArg(tgt.ObjArg);
                return member switch
                {
                    "index" => LottieExprValue.Number(l?.Index ?? 0),
                    "name" => LottieExprValue.String(l?.Name ?? ""),
                    "inPoint" => LottieExprValue.Number((l?.InPoint ?? 0f) / _ctx.FrameRate),
                    "outPoint" => LottieExprValue.Number((l?.OutPoint ?? 0f) / _ctx.FrameRate),
                    "width" => LottieExprValue.Number(l?.LayerType == LottieLayerType.Solid ? l.SolidWidth : _ctx.Animation.Width),
                    "height" => LottieExprValue.Number(l?.LayerType == LottieLayerType.Solid ? l.SolidHeight : _ctx.Animation.Height),
                    "transform" => LottieExprValue.Object(LottieExprObjectKind.Transform, l?.Index ?? 0),
                    "position" or "anchorPoint" or "scale" or "rotation" or "zRotation" or
                    "xRotation" or "yRotation" or "orientation" or "opacity" => ResolveTransformProperty(l, member),
                    _ => LottieExprValue.Null
                };
            }
            if (tgt.ObjKind == LottieExprObjectKind.Transform)
            {
                LottieLayer? l = FindLayerByArg(tgt.ObjArg);
                return ResolveTransformProperty(l, member);
            }
            if (tgt.ObjKind == LottieExprObjectKind.Property)
            {
                LottieAnimatedProperty prop = tgt.PropRef ?? _ctx.Property;
                float[] curVec = tgt.Vec ?? _baseValue;
                return member switch
                {
                    "value" => LottieExprValue.Vector(curVec),
                    "numKeys" => LottieExprValue.Number(prop.Keyframes.Count),
                    "length" => LottieExprValue.Number(curVec.Length),
                    "x" or "0" => LottieExprValue.Number(curVec.Length > 0 ? curVec[0] : 0),
                    "y" or "1" => LottieExprValue.Number(curVec.Length > 1 ? curVec[1] : 0),
                    "z" or "2" => LottieExprValue.Number(curVec.Length > 2 ? curVec[2] : 0),
                    _ => LottieExprValue.Null
                };
            }
            if (tgt.ObjKind == LottieExprObjectKind.Keyframe)
            {
                LottieAnimatedProperty prop = tgt.PropRef ?? _ctx.Property;
                int kIdx = Math.Clamp(tgt.ObjArg - 1, 0, Math.Max(0, prop.Keyframes.Count - 1));
                if (kIdx >= prop.Keyframes.Count) return LottieExprValue.Null;
                LottieKeyframe kf = prop.Keyframes[kIdx];
                return member switch
                {
                    "time" => LottieExprValue.Number(kf.Time / _ctx.FrameRate),
                    "value" => LottieExprValue.Vector(kf.StartValue),
                    "index" => LottieExprValue.Number(kIdx + 1),
                    _ => LottieExprValue.Null
                };
            }
            if (tgt.ObjKind == LottieExprObjectKind.Math)
            {
                return member switch
                {
                    "PI" => LottieExprValue.Number(Math.PI),
                    "E" => LottieExprValue.Number(Math.E),
                    "SQRT2" => LottieExprValue.Number(Math.Sqrt(2.0)),
                    _ => LottieExprValue.Null
                };
            }
            return LottieExprValue.Null;
        }

        private LottieExprValue ResolveTransformProperty(LottieLayer? l, string member)
        {
            if (l is null) return LottieExprValue.Null;
            LottieAnimatedProperty? prop = member switch
            {
                "position" => l.Transform.Position,
                "anchorPoint" => l.Transform.AnchorPoint,
                "scale" => l.Transform.Scale,
                "rotation" or "zRotation" => l.Transform.Rotation,
                "xRotation" => l.Transform.RotationX,
                "yRotation" => l.Transform.RotationY,
                "orientation" => l.Transform.Orientation,
                "opacity" => l.Transform.Opacity,
                _ => null
            };
            if (prop is null) return LottieExprValue.Null;
            float[] val = EvaluateTargetProperty(prop, l, _ctx.Frame);
            return LottieExprValue.Property(prop, l, val);
        }

        private float[] EvaluateTargetProperty(LottieAnimatedProperty prop, LottieLayer? owner, float frame)
        {
            if (_ctx.EvalDepth >= 8 || ReferenceEquals(prop, _ctx.Property))
                return prop.EvaluateRawArray(frame);
            var subCtx = new LottieExpressionContext(_ctx.Animation, owner, prop, frame, _ctx.ByIndex, _ctx.ActiveLayers, _ctx.EvalDepth + 1);
            return prop.EvaluateArray(frame, in subCtx);
        }

        private LottieExprValue EvalCall(LExpr callee, List<LExpr> argExprs)
        {
            LottieExprValue[] args = new LottieExprValue[argExprs.Count];
            for (int i = 0; i < argExprs.Count; i++) args[i] = Eval(argExprs[i]);

            if (callee is LMemberExpr mem)
            {
                LottieExprValue obj = Eval(mem.Target);
                if (obj.ObjKind == LottieExprObjectKind.Math) return CallMath(mem.Member, args);
                if (obj.ObjKind == LottieExprObjectKind.ThisComp && mem.Member == "layer" && args.Length > 0)
                    return ResolveCompLayer(args[0]);
                if (obj.ObjKind == LottieExprObjectKind.Property)
                {
                    LottieAnimatedProperty targetProp = obj.PropRef ?? _ctx.Property;
                    LottieLayer? targetLayer = obj.LayerRef ?? _ctx.Layer;
                    if (mem.Member == "valueAtTime" && args.Length >= 1)
                        return LottieExprValue.Vector(EvaluateTargetProperty(targetProp, targetLayer, (float)(args[0].AsScalar() * _ctx.FrameRate)));
                    if (mem.Member == "key" && args.Length >= 1)
                        return LottieExprValue.Object(LottieExprObjectKind.Keyframe, Math.Max(1, (int)args[0].AsScalar()));
                    return CallGlobal(mem.Member, args);
                }
            }

            if (callee is LIdExpr id) return CallGlobal(id.Name, args);
            return LottieExprValue.Null;
        }

        private LottieExprValue CallGlobal(string name, LottieExprValue[] args) => name switch
        {
            "$bm_sum" or "sum" or "add" when args.Length >= 2 => CombineBinary("+", args[0], args[1]),
            "$bm_sub" or "sub" when args.Length >= 2 => CombineBinary("-", args[0], args[1]),
            "$bm_mul" or "mul" when args.Length >= 2 => CombineBinary("*", args[0], args[1]),
            "$bm_div" or "div" when args.Length >= 2 => CombineBinary("/", args[0], args[1]),
            "$bm_mod" or "mod" when args.Length >= 2 => CombineBinary("%", args[0], args[1]),
            "$bm_neg" when args.Length >= 1 => Negate(args[0]),
            "clamp" when args.Length >= 3 => ClampVal(args[0], args[1], args[2]),
            "linear" => EvalInterpolate(args, mode: 0),
            "ease" => EvalInterpolate(args, mode: 1),
            "easeIn" => EvalInterpolate(args, mode: 2),
            "easeOut" => EvalInterpolate(args, mode: 3),
            "wiggle" when args.Length >= 2 => EvalWiggle(args),
            "loopOut" => EvalLoop(isOut: true, args),
            "loopIn" => EvalLoop(isOut: false, args),
            "valueAtTime" when args.Length >= 1 => LottieExprValue.Vector(_ctx.Property.EvaluateRawArray((float)(args[0].AsScalar() * _ctx.FrameRate))),
            "velocityAtTime" when args.Length >= 1 => EvalVelocityAtTime(args[0].AsScalar()),
            "speedAtTime" when args.Length >= 1 => LottieExprValue.Number(VecLen(EvalVelocityAtTime(args[0].AsScalar()).AsFloatArray())),
            "key" when args.Length >= 1 => LottieExprValue.Object(LottieExprObjectKind.Keyframe, Math.Max(1, (int)args[0].AsScalar())),
            "degreesToRadians" when args.Length >= 1 => LottieExprValue.Number(args[0].AsScalar() * (Math.PI / 180.0)),
            "radiansToDegrees" when args.Length >= 1 => LottieExprValue.Number(args[0].AsScalar() * (180.0 / Math.PI)),
            "framesToTime" when args.Length >= 1 => LottieExprValue.Number(args[0].AsScalar() / _ctx.FrameRate),
            "timeToFrames" when args.Length >= 1 => LottieExprValue.Number(args[0].AsScalar() * _ctx.FrameRate),
            "length" when args.Length == 1 => LottieExprValue.Number(VecLen(args[0].AsFloatArray())),
            "length" when args.Length >= 2 => LottieExprValue.Number(VecLen(CombineBinary("-", args[0], args[1]).AsFloatArray())),
            "normalize" when args.Length >= 1 => NormalizeVec(args[0]),
            "dot" when args.Length >= 2 => DotVec(args[0], args[1]),
            "cross" when args.Length >= 2 => CrossVec(args[0], args[1]),
            "seedRandom" => SetSeed(args),
            "random" => NextRandom(args),
            "noise" when args.Length >= 1 => LottieExprValue.Number(GradientNoise1D(args[0].AsScalar())),
            _ => CallMath(name, args)
        };

        private static LottieExprValue CallMath(string name, LottieExprValue[] a) => name switch
        {
            "sin" when a.Length >= 1 => LottieExprValue.Number(Math.Sin(a[0].AsScalar())),
            "cos" when a.Length >= 1 => LottieExprValue.Number(Math.Cos(a[0].AsScalar())),
            "tan" when a.Length >= 1 => LottieExprValue.Number(Math.Tan(a[0].AsScalar())),
            "asin" when a.Length >= 1 => LottieExprValue.Number(Math.Asin(Math.Clamp(a[0].AsScalar(), -1, 1))),
            "acos" when a.Length >= 1 => LottieExprValue.Number(Math.Acos(Math.Clamp(a[0].AsScalar(), -1, 1))),
            "atan2" when a.Length >= 2 => LottieExprValue.Number(Math.Atan2(a[0].AsScalar(), a[1].AsScalar())),
            "abs" when a.Length >= 1 => LottieExprValue.Number(Math.Abs(a[0].AsScalar())),
            "sqrt" when a.Length >= 1 => LottieExprValue.Number(Math.Sqrt(Math.Max(0, a[0].AsScalar()))),
            "pow" when a.Length >= 2 => LottieExprValue.Number(Math.Pow(a[0].AsScalar(), a[1].AsScalar())),
            "floor" when a.Length >= 1 => LottieExprValue.Number(Math.Floor(a[0].AsScalar())),
            "ceil" when a.Length >= 1 => LottieExprValue.Number(Math.Ceiling(a[0].AsScalar())),
            "round" when a.Length >= 1 => LottieExprValue.Number(Math.Round(a[0].AsScalar())),
            "min" when a.Length >= 1 => ReduceMinMax(a, findMax: false),
            "max" when a.Length >= 1 => ReduceMinMax(a, findMax: true),
            "exp" when a.Length >= 1 => LottieExprValue.Number(Math.Exp(a[0].AsScalar())),
            "log" when a.Length >= 1 => LottieExprValue.Number(Math.Log(Math.Max(1e-9, a[0].AsScalar()))),
            _ => LottieExprValue.Null
        };

        private static LottieExprValue ReduceMinMax(LottieExprValue[] a, bool findMax)
        {
            double best = a[0].AsScalar();
            for (int i = 1; i < a.Length; i++)
            {
                double v = a[i].AsScalar();
                best = findMax ? Math.Max(best, v) : Math.Min(best, v);
            }
            return LottieExprValue.Number(best);
        }

        private LottieExprValue ResolveCompLayer(LottieExprValue key)
        {
            IReadOnlyList<LottieLayer> layers = _ctx.ActiveLayers ?? _ctx.Animation.Layers;
            if (key.Kind == LottieExprValueKind.String && !string.IsNullOrEmpty(key.Str))
            {
                foreach (LottieLayer l in layers)
                    if (string.Equals(l.Name, key.Str, StringComparison.Ordinal))
                        return LottieExprValue.Object(LottieExprObjectKind.Layer, l.Index);
                foreach (LottieLayer l in _ctx.Animation.Layers)
                    if (string.Equals(l.Name, key.Str, StringComparison.Ordinal))
                        return LottieExprValue.Object(LottieExprObjectKind.Layer, l.Index);
            }
            int idx = (int)key.AsScalar();
            return LottieExprValue.Object(LottieExprObjectKind.Layer, idx);
        }

        private LottieLayer? FindLayerByArg(int index)
        {
            if (_ctx.Layer is not null && _ctx.Layer.Index == index) return _ctx.Layer;
            if (_ctx.ByIndex is not null && _ctx.ByIndex.TryGetValue(index, out LottieLayer? found)) return found;
            if (_ctx.ActiveLayers is not null)
                foreach (LottieLayer l in _ctx.ActiveLayers) if (l.Index == index) return l;
            foreach (LottieLayer l in _ctx.Animation.Layers) if (l.Index == index) return l;
            return null;
        }

        private LottieExprValue EvalWiggle(LottieExprValue[] args)
        {
            double freq = args[0].AsScalar();
            double amp = args[1].AsScalar();
            int octaves = args.Length >= 3 ? Math.Clamp((int)args[2].AsScalar(), 1, 5) : 1;
            double ampMult = args.Length >= 4 ? args[3].AsScalar() : 0.5;
            double t = args.Length >= 5 ? args[4].AsScalar() : _ctx.Time;
            double seedShift = _hasCustomSeed ? _wiggleSeedOffset : ((_ctx.Layer?.Index ?? 0) * 19.1);

            float[] res = new float[_baseValue.Length];
            for (int d = 0; d < _baseValue.Length; d++)
            {
                double sum = 0.0, f = freq, a = amp;
                for (int o = 0; o < octaves; o++)
                {
                    sum += a * GradientNoise1D((t * f) + (d * 31.7) + (o * 113.3) + seedShift);
                    f *= 2.0;
                    a *= ampMult;
                }
                res[d] = (float)(_baseValue[d] + sum);
            }
            return LottieExprValue.Vector(res);
        }

        private LottieExprValue EvalLoop(bool isOut, LottieExprValue[] args)
        {
            List<LottieKeyframe> kfs = _ctx.Property.Keyframes;
            if (kfs.Count < 2) return _valueVal;

            string type = args.Length >= 1 && args[0].Kind == LottieExprValueKind.String ? (args[0].Str ?? "cycle") : "cycle";
            int nKeys = args.Length >= 2 ? (int)args[1].AsScalar() : 0;
            int firstIdx = isOut ? (nKeys > 0 ? Math.Max(0, kfs.Count - 1 - nKeys) : 0) : 0;
            int lastIdx = isOut ? kfs.Count - 1 : (nKeys > 0 ? Math.Min(kfs.Count - 1, nKeys) : kfs.Count - 1);
            if (lastIdx <= firstIdx) return _valueVal;

            float t0 = kfs[firstIdx].Time, t1 = kfs[lastIdx].Time, span = t1 - t0;
            if (span <= 1e-4f) return _valueVal;

            float f = _ctx.Frame;
            if (isOut && f <= t1) return _valueVal;
            if (!isOut && f >= t0) return _valueVal;

            if (string.Equals(type, "continue", StringComparison.OrdinalIgnoreCase))
            {
                float refFrame = isOut ? t1 : t0;
                float dt = MathF.Min(0.1f, span * 0.25f);
                float[] vRef = _ctx.Property.EvaluateRawArray(refFrame);
                float[] vIn = _ctx.Property.EvaluateRawArray(isOut ? refFrame - dt : refFrame + dt);
                float diffF = f - refFrame;
                int len = Math.Min(vRef.Length, vIn.Length);
                float[] outV = new float[len];
                for (int i = 0; i < len; i++)
                {
                    float slope = isOut ? (vRef[i] - vIn[i]) / dt : (vIn[i] - vRef[i]) / dt;
                    outV[i] = vRef[i] + (slope * diffF);
                }
                return LottieExprValue.Vector(outV);
            }

            float elapsed = isOut ? f - t0 : t0 - f;
            int cycleNum = (int)MathF.Floor(elapsed / span);
            float local = elapsed - (cycleNum * span);

            if (string.Equals(type, "pingpong", StringComparison.OrdinalIgnoreCase))
            {
                float sampleFrame = (cycleNum & 1) == 1 ? t1 - local : t0 + local;
                return LottieExprValue.Vector(_ctx.Property.EvaluateRawArray(sampleFrame));
            }
            if (string.Equals(type, "offset", StringComparison.OrdinalIgnoreCase))
            {
                float sampleFrame = isOut ? t0 + local : t1 - local;
                float[] sampled = _ctx.Property.EvaluateRawArray(sampleFrame);
                float[] startV = kfs[firstIdx].StartValue;
                float[] endV = kfs[lastIdx].StartValue;
                float[] outV = new float[sampled.Length];
                for (int i = 0; i < outV.Length; i++)
                {
                    float delta = i < startV.Length && i < endV.Length ? (isOut ? endV[i] - startV[i] : startV[i] - endV[i]) : 0f;
                    outV[i] = sampled[i] + (cycleNum * delta);
                }
                return LottieExprValue.Vector(outV);
            }

            // Default: "cycle"
            float cycFrame = isOut ? t0 + local : t1 - local;
            return LottieExprValue.Vector(_ctx.Property.EvaluateRawArray(cycFrame));
        }

        private LottieExprValue EvalVelocityAtTime(double tSec)
        {
            float f = (float)(tSec * _ctx.FrameRate);
            float[] a = _ctx.Property.EvaluateRawArray(f - 0.1f);
            float[] b = _ctx.Property.EvaluateRawArray(f + 0.1f);
            float dtSec = 0.2f / _ctx.FrameRate;
            float[] vel = new float[Math.Min(a.Length, b.Length)];
            for (int i = 0; i < vel.Length; i++) vel[i] = (b[i] - a[i]) / dtSec;
            return LottieExprValue.Vector(vel);
        }

        private static LottieExprValue EvalInterpolate(LottieExprValue[] a, int mode)
        {
            double t, tMin, tMax;
            LottieExprValue v1, v2;
            if (a.Length >= 5)
            {
                t = a[0].AsScalar(); tMin = a[1].AsScalar(); tMax = a[2].AsScalar(); v1 = a[3]; v2 = a[4];
            }
            else if (a.Length >= 3)
            {
                t = a[0].AsScalar(); tMin = 0.0; tMax = 1.0; v1 = a[1]; v2 = a[2];
            }
            else return LottieExprValue.Null;

            double u = Math.Abs(tMax - tMin) < 1e-9 ? 0.0 : Math.Clamp((t - tMin) / (tMax - tMin), 0.0, 1.0);
            u = mode switch
            {
                1 => u * u * (3.0 - (2.0 * u)),           // ease (smoothstep)
                2 => u * u,                               // easeIn
                3 => 1.0 - ((1.0 - u) * (1.0 - u)),       // easeOut
                _ => u                                    // linear
            };
            return LerpVal(v1, v2, u);
        }

        private static LottieExprValue LerpVal(LottieExprValue a, LottieExprValue b, double u)
        {
            if (a.Kind == LottieExprValueKind.Vector || b.Kind == LottieExprValueKind.Vector)
            {
                float[] va = a.AsFloatArray(), vb = b.AsFloatArray();
                int n = Math.Max(va.Length, vb.Length);
                float[] r = new float[n];
                for (int i = 0; i < n; i++)
                {
                    float x0 = i < va.Length ? va[i] : (va.Length > 0 ? va[^1] : 0f);
                    float x1 = i < vb.Length ? vb[i] : (vb.Length > 0 ? vb[^1] : 0f);
                    r[i] = (float)(x0 + ((x1 - x0) * u));
                }
                return LottieExprValue.Vector(r);
            }
            double s0 = a.AsScalar(), s1 = b.AsScalar();
            return LottieExprValue.Number(s0 + ((s1 - s0) * u));
        }

        private static LottieExprValue Negate(LottieExprValue v)
        {
            if (v.Kind != LottieExprValueKind.Vector) return LottieExprValue.Number(-v.AsScalar());
            float[] arr = v.Vec ?? [];
            float[] r = new float[arr.Length];
            for (int i = 0; i < arr.Length; i++) r[i] = -arr[i];
            return LottieExprValue.Vector(r);
        }

        private static LottieExprValue CombineBinary(string op, LottieExprValue a, LottieExprValue b)
        {
            if (op is "==" or "!=")
            {
                bool eq = ValuesEqual(a, b);
                return LottieExprValue.Boolean(op == "==" ? eq : !eq);
            }
            if (op is "<" or ">" or "<=" or ">=")
            {
                double x = a.AsScalar(), y = b.AsScalar();
                return LottieExprValue.Boolean(op switch
                {
                    "<" => x < y,
                    ">" => x > y,
                    "<=" => x <= y,
                    _ => x >= y
                });
            }

            if (a.Kind == LottieExprValueKind.Vector || b.Kind == LottieExprValueKind.Vector)
            {
                float[] va = a.AsFloatArray(), vb = b.AsFloatArray();
                int n = Math.Max(va.Length, vb.Length);
                float[] r = new float[n];
                for (int i = 0; i < n; i++)
                {
                    double x = va.Length == 1 ? va[0] : (i < va.Length ? va[i] : 0.0);
                    double y = vb.Length == 1 ? vb[0] : (i < vb.Length ? vb[i] : 0.0);
                    r[i] = (float)ApplyScalarOp(op, x, y);
                }
                return LottieExprValue.Vector(r);
            }

            return LottieExprValue.Number(ApplyScalarOp(op, a.AsScalar(), b.AsScalar()));
        }

        private static double ApplyCompoundScalar(double cur, double rhs, string op) => op switch
        {
            "+=" => cur + rhs,
            "-=" => cur - rhs,
            "*=" => cur * rhs,
            "/=" => Math.Abs(rhs) < 1e-9 ? 0.0 : cur / rhs,
            _ => rhs
        };

        private static double ApplyScalarOp(string op, double x, double y) => op switch
        {
            "+" => x + y,
            "-" => x - y,
            "*" => x * y,
            "/" => Math.Abs(y) < 1e-9 ? 0.0 : x / y,
            "%" => Math.Abs(y) < 1e-9 ? 0.0 : x % y,
            _ => 0.0
        };

        private static LottieExprValue ClampVal(LottieExprValue v, LottieExprValue lo, LottieExprValue hi)
        {
            if (v.Kind != LottieExprValueKind.Vector)
                return LottieExprValue.Number(Math.Clamp(v.AsScalar(), lo.AsScalar(), hi.AsScalar()));
            float[] arr = v.Vec ?? [], vlo = lo.AsFloatArray(), vhi = hi.AsFloatArray();
            float[] r = new float[arr.Length];
            for (int i = 0; i < arr.Length; i++)
            {
                float mn = i < vlo.Length ? vlo[i] : (vlo.Length > 0 ? vlo[0] : 0f);
                float mx = i < vhi.Length ? vhi[i] : (vhi.Length > 0 ? vhi[0] : 1f);
                r[i] = Math.Clamp(arr[i], mn, mx);
            }
            return LottieExprValue.Vector(r);
        }

        private static double VecLen(float[] v)
        {
            double s = 0;
            foreach (float x in v) s += x * x;
            return Math.Sqrt(s);
        }

        private static LottieExprValue NormalizeVec(LottieExprValue v)
        {
            float[] a = v.AsFloatArray();
            double l = VecLen(a);
            if (l < 1e-9) return v;
            float[] r = new float[a.Length];
            for (int i = 0; i < a.Length; i++) r[i] = (float)(a[i] / l);
            return LottieExprValue.Vector(r);
        }

        private static LottieExprValue DotVec(LottieExprValue a, LottieExprValue b)
        {
            float[] va = a.AsFloatArray(), vb = b.AsFloatArray();
            double s = 0;
            for (int i = 0; i < Math.Min(va.Length, vb.Length); i++) s += va[i] * vb[i];
            return LottieExprValue.Number(s);
        }

        private static LottieExprValue CrossVec(LottieExprValue a, LottieExprValue b)
        {
            float[] va = a.AsFloatArray(), vb = b.AsFloatArray();
            float ax = va.Length > 0 ? va[0] : 0f, ay = va.Length > 1 ? va[1] : 0f, az = va.Length > 2 ? va[2] : 0f;
            float bx = vb.Length > 0 ? vb[0] : 0f, by = vb.Length > 1 ? vb[1] : 0f, bz = vb.Length > 2 ? vb[2] : 0f;
            return LottieExprValue.Vector([(ay * bz) - (az * by), (az * bx) - (ax * bz), (ax * by) - (ay * bx)]);
        }

        private static bool ValuesEqual(LottieExprValue a, LottieExprValue b)
        {
            if (a.Kind == LottieExprValueKind.Null && b.Kind == LottieExprValueKind.Null) return true;
            if (a.Kind == LottieExprValueKind.Null || b.Kind == LottieExprValueKind.Null) return false;
            if (a.Kind == LottieExprValueKind.String || b.Kind == LottieExprValueKind.String)
                return string.Equals(a.Str, b.Str, StringComparison.Ordinal);
            if (a.Kind == LottieExprValueKind.Vector || b.Kind == LottieExprValueKind.Vector)
            {
                float[] va = a.AsFloatArray(), vb = b.AsFloatArray();
                if (va.Length != vb.Length) return false;
                for (int i = 0; i < va.Length; i++)
                {
                    if (va[i] != vb[i]) return false;
                }
                return true;
            }
            return a.AsScalar() == b.AsScalar();
        }

        private LottieExprValue SetSeed(LottieExprValue[] args)
        {
            int rawSeed = args.Length > 0 ? (int)args[0].AsScalar() : 0;
            bool timeless = args.Length >= 2 && args[1].AsBool();
            int frameMix = timeless ? 0 : (int)MathF.Round(_ctx.Frame * 100f) * 31337;
            _seed = unchecked((rawSeed * 747796405) + frameMix + 1013904223);
            _wiggleSeedOffset = (rawSeed * 37.3) + (timeless ? 0.0 : 0.0);
            _hasCustomSeed = true;
            return LottieExprValue.Null;
        }

        private LottieExprValue NextRandom(LottieExprValue[] args)
        {
            _seed = unchecked(_seed * 1664525 + 1013904223);
            double u = ((uint)_seed) / 4294967296.0;
            if (args.Length == 0) return LottieExprValue.Number(u);
            if (args.Length == 1) return LottieExprValue.Number(u * args[0].AsScalar());
            double lo = args[0].AsScalar(), hi = args[1].AsScalar();
            return LottieExprValue.Number(lo + (u * (hi - lo)));
        }

        private static double GradientNoise1D(double x)
        {
            int i0 = (int)Math.Floor(x);
            int i1 = i0 + 1;
            double t = x - i0;
            double u = t * t * (3.0 - (2.0 * t));
            return (Hash1(i0) * (1.0 - u)) + (Hash1(i1) * u);
        }

        private static double Hash1(int i)
        {
            uint h = unchecked((uint)i * 374761393u);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return ((h & 0xFFFFu) / 32767.5) - 1.0;
        }
    }
}
