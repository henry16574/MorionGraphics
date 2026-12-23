using Morion.Graphics.Drawing;
using Morion.Graphics.Filters;
using Morion.Graphics.Imaging;
using Morion.Graphics.Shaders;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Layers;

/// <summary>非破壞多圖層文件之圖層節點抽象基類。</summary>
public abstract class LayerNode
{
    protected LayerNode(LayerKind kind, string name)
    {
        Kind = kind;
        Name = name ?? string.Empty;
    }

    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; }
    public LayerKind Kind { get; }
    public bool Visible { get; set; } = true;
    public bool Locked { get; set; }
    public float Opacity { get; set; } = 1f;
    public float FillOpacity { get; set; } = 1f;
    public BlendMode BlendMode { get; set; } = BlendMode.SrcOver;
    public IBlender? CustomBlender { get; set; }
    public bool ClipToBelow { get; set; }
    public Transform2D Transform { get; set; } = Transform2D.Identity;
    public LayerMask? Mask { get; set; }
    public LayerEffects? Effects { get; set; }
    public ColorFilter? ColorFilter { get; set; }
    public ImageFilter? ImageFilter { get; set; }
    public GroupLayer? Parent { get; internal set; }

    public abstract LayerNode Clone();

    internal abstract LayerNode ClonePreservingId();

    protected void CopyBaseTo(LayerNode target)
    {
        target.Name = Name;
        target.Visible = Visible;
        target.Locked = Locked;
        target.Opacity = Opacity;
        target.FillOpacity = FillOpacity;
        target.BlendMode = BlendMode;
        target.CustomBlender = CustomBlender;
        target.ClipToBelow = ClipToBelow;
        target.Transform = Transform;
        target.Mask = Mask?.Clone();
        target.Effects = Effects?.Clone();
        target.ColorFilter = ColorFilter;
        target.ImageFilter = ImageFilter;
    }
}

/// <summary>點陣像素圖層（Straight RGBA8888），支援 <see cref="AlphaLocked"/> 與偏移。</summary>
public sealed class RasterLayer : LayerNode
{
    public RasterLayer(int width, int height, string name = "Layer", byte[]? pixels = null)
        : base(LayerKind.Raster, name)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        Width = width;
        Height = height;
        int needed = checked(width * height * 4);
        if (pixels is null)
        {
            Pixels = new byte[needed];
        }
        else
        {
            if (pixels.Length < needed)
                throw new ArgumentException($"Pixel buffer length ({pixels.Length}) is smaller than required ({needed}).", nameof(pixels));
            Pixels = pixels.Length == needed ? pixels : pixels.AsSpan(0, needed).ToArray();
        }
    }

    public int Width { get; internal set; }
    public int Height { get; internal set; }
    public byte[] Pixels { get; internal set; }
    public bool AlphaLocked { get; set; }
    public PointI Offset { get; set; }

    public static RasterLayer FromImage(RgbaImage image, string name = "Image Layer")
    {
        ArgumentNullException.ThrowIfNull(image);
        return new RasterLayer(image.Width, image.Height, name, (byte[])image.RgbaPixels.Clone());
    }

    public RgbaImage ToRgbaImage() =>
        new(Width, Height, (byte[])Pixels.Clone(), RgbaImage.HasAnyNonOpaqueAlpha(Pixels, Width, Height));

    public Color GetPixel(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return Color.Transparent;
        int idx = ((y * Width) + x) * 4;
        return new Color(Pixels[idx], Pixels[idx + 1], Pixels[idx + 2], Pixels[idx + 3]);
    }

    public void SetPixel(int x, int y, Color color)
    {
        if (Locked) throw new InvalidOperationException($"Layer '{Name}' is locked.");
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return;
        int idx = ((y * Width) + x) * 4;
        Pixels[idx] = color.R;
        Pixels[idx + 1] = color.G;
        Pixels[idx + 2] = color.B;
        if (!AlphaLocked) Pixels[idx + 3] = color.A;
    }

    public void Clear(Color color)
    {
        if (Locked) throw new InvalidOperationException($"Layer '{Name}' is locked.");
        int pxCount = Width * Height;
        for (int i = 0; i < pxCount; i++)
        {
            int idx = i * 4;
            Pixels[idx] = color.R;
            Pixels[idx + 1] = color.G;
            Pixels[idx + 2] = color.B;
            if (!AlphaLocked) Pixels[idx + 3] = color.A;
        }
    }

    public void CopyFrom(RgbaImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (Locked) throw new InvalidOperationException($"Layer '{Name}' is locked.");
        Width = image.Width;
        Height = image.Height;
        int needed = checked(Width * Height * 4);
        Pixels = image.RgbaPixels.Length == needed
            ? (byte[])image.RgbaPixels.Clone()
            : image.RgbaPixels.AsSpan(0, needed).ToArray();
    }

    public override LayerNode Clone() => CloneCore(preserveId: false);

    internal override LayerNode ClonePreservingId() => CloneCore(preserveId: true);

    private RasterLayer CloneCore(bool preserveId)
    {
        var copy = new RasterLayer(Width, Height, Name, (byte[])Pixels.Clone())
        {
            Id = preserveId ? Id : Guid.NewGuid(),
            AlphaLocked = AlphaLocked,
            Offset = Offset
        };
        CopyBaseTo(copy);
        return copy;
    }
}

/// <summary>非破壞向量圖層（以 <see cref="RecordedPicture"/> 保存解析度無關繪圖指令）。</summary>
public sealed class VectorLayer : LayerNode
{
    public VectorLayer(string name = "Vector Layer", RecordedPicture? picture = null, RectF? bounds = null)
        : base(LayerKind.Vector, name)
    {
        Picture = picture;
        Bounds = bounds ?? picture?.CullRect ?? RectF.Empty;
    }

    public RecordedPicture? Picture { get; set; }
    public RectF Bounds { get; set; }

    public void SetDrawing(float width, float height, Action<FrameCanvas> draw)
    {
        ArgumentNullException.ThrowIfNull(draw);
        using var recorder = new PictureRecorder();
        using (FrameCanvas canvas = recorder.BeginRecording(width, height))
        {
            draw(canvas);
        }
        Picture = recorder.EndRecording();
        Bounds = new RectF(0f, 0f, MathF.Max(1f, width), MathF.Max(1f, height));
    }

    public static VectorLayer FromDrawing(string name, float width, float height, Action<FrameCanvas> draw)
    {
        var layer = new VectorLayer(name);
        layer.SetDrawing(width, height, draw);
        return layer;
    }

    public RasterLayer Rasterize(int width, int height)
    {
        using var surface = GraphicsSurface.CreateSoftware(width, height);
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Transparent);
            if (Picture is not null) canvas.DrawPicture(Picture);
        });
        return RasterLayer.FromImage(surface.Snapshot(), Name);
    }

    public override LayerNode Clone() => CloneCore(preserveId: false);

    internal override LayerNode ClonePreservingId() => CloneCore(preserveId: true);

    private VectorLayer CloneCore(bool preserveId)
    {
        var copy = new VectorLayer(Name, Picture, Bounds) { Id = preserveId ? Id : Guid.NewGuid() };
        CopyBaseTo(copy);
        return copy;
    }
}

/// <summary>非破壞文字圖層。</summary>
public sealed class TextLayer : LayerNode
{
    public TextLayer(string text, RectF bounds, TextStyle style, string name = "Text Layer")
        : base(LayerKind.Text, name)
    {
        Text = text ?? string.Empty;
        Bounds = bounds;
        Style = style;
    }

    public string Text { get; set; }
    public RectF Bounds { get; set; }
    public TextStyle Style { get; set; }

    public RasterLayer Rasterize(int width, int height)
    {
        using var surface = GraphicsSurface.CreateSoftware(width, height);
        surface.Draw(canvas =>
        {
            canvas.Clear(Color.Transparent);
            if (!string.IsNullOrEmpty(Text))
            {
                canvas.DrawText(Text, Bounds, Style);
            }
        });
        return RasterLayer.FromImage(surface.Snapshot(), Name);
    }

    public override LayerNode Clone() => CloneCore(preserveId: false);

    internal override LayerNode ClonePreservingId() => CloneCore(preserveId: true);

    private TextLayer CloneCore(bool preserveId)
    {
        var copy = new TextLayer(Text, Bounds, Style, Name) { Id = preserveId ? Id : Guid.NewGuid() };
        CopyBaseTo(copy);
        return copy;
    }
}

/// <summary>填滿圖層（支援純色、可序列化線性漸層或任意 <see cref="Shaders.Shader"/>）。</summary>
public sealed class FillLayer : LayerNode
{
    public FillLayer(Color solidColor, string name = "Fill Layer")
        : base(LayerKind.Fill, name)
    {
        SolidColor = solidColor;
    }

    public Color SolidColor { get; set; }
    public FillGradientSpec? Gradient { get; set; }
    public Shader? Shader { get; set; }

    public override LayerNode Clone() => CloneCore(preserveId: false);

    internal override LayerNode ClonePreservingId() => CloneCore(preserveId: true);

    private FillLayer CloneCore(bool preserveId)
    {
        var copy = new FillLayer(SolidColor, Name)
        {
            Id = preserveId ? Id : Guid.NewGuid(),
            Gradient = Gradient?.DeepCopy(),
            Shader = Shader
        };
        CopyBaseTo(copy);
        return copy;
    }
}

/// <summary>非破壞調整圖層。</summary>
public sealed class AdjustmentLayer : LayerNode
{
    public AdjustmentLayer(LayerAdjustment adjustment, string name = "Adjustment Layer")
        : base(LayerKind.Adjustment, name)
    {
        Adjustment = adjustment ?? throw new ArgumentNullException(nameof(adjustment));
    }

    public LayerAdjustment Adjustment { get; set; }

    public override LayerNode Clone() => CloneCore(preserveId: false);

    internal override LayerNode ClonePreservingId() => CloneCore(preserveId: true);

    private AdjustmentLayer CloneCore(bool preserveId)
    {
        var copy = new AdjustmentLayer(Adjustment.Clone(), Name) { Id = preserveId ? Id : Guid.NewGuid() };
        CopyBaseTo(copy);
        return copy;
    }
}

/// <summary>群組圖層（支援 <see cref="GroupBlendMode.PassThrough"/> 與 <see cref="GroupBlendMode.Isolated"/>）。</summary>
public sealed class GroupLayer : LayerNode
{
    private readonly List<LayerNode> _children = [];

    public GroupLayer(string name = "Group", GroupBlendMode groupBlendMode = GroupBlendMode.PassThrough)
        : base(LayerKind.Group, name)
    {
        GroupBlendMode = groupBlendMode;
    }

    public GroupBlendMode GroupBlendMode { get; set; }
    public IReadOnlyList<LayerNode> Children => _children;

    public void Add(LayerNode child) => Insert(_children.Count, child);

    public void Insert(int index, LayerNode child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (ReferenceEquals(child, this))
            throw new InvalidOperationException("Cannot add a group layer to itself.");
        if (child is GroupLayer g && g.ContainsDescendant(this))
            throw new InvalidOperationException("Cannot move a group layer into its own descendant.");

        child.Parent?.Remove(child);
        int clamped = Math.Clamp(index, 0, _children.Count);
        _children.Insert(clamped, child);
        child.Parent = this;
    }

    public bool Remove(LayerNode child)
    {
        if (child is null) return false;
        if (_children.Remove(child))
        {
            if (ReferenceEquals(child.Parent, this)) child.Parent = null;
            return true;
        }
        return false;
    }

    public void MoveChild(int fromIndex, int toIndex)
    {
        if ((uint)fromIndex >= (uint)_children.Count)
            throw new ArgumentOutOfRangeException(nameof(fromIndex));
        int clampedTo = Math.Clamp(toIndex, 0, _children.Count - 1);
        if (fromIndex == clampedTo) return;
        LayerNode item = _children[fromIndex];
        _children.RemoveAt(fromIndex);
        _children.Insert(clampedTo, item);
    }

    public void ClearChildren()
    {
        for (int i = 0; i < _children.Count; i++) _children[i].Parent = null;
        _children.Clear();
    }

    public bool ContainsDescendant(LayerNode candidate)
    {
        for (int i = 0; i < _children.Count; i++)
        {
            LayerNode child = _children[i];
            if (ReferenceEquals(child, candidate)) return true;
            if (child is GroupLayer g && g.ContainsDescendant(candidate)) return true;
        }
        return false;
    }

    public override LayerNode Clone() => CloneCore(preserveId: false);

    internal override LayerNode ClonePreservingId() => CloneCore(preserveId: true);

    private GroupLayer CloneCore(bool preserveId)
    {
        var copy = new GroupLayer(Name, GroupBlendMode) { Id = preserveId ? Id : Guid.NewGuid() };
        CopyBaseTo(copy);
        for (int i = 0; i < _children.Count; i++)
        {
            copy.Add(preserveId ? _children[i].ClonePreservingId() : _children[i].Clone());
        }
        return copy;
    }
}
