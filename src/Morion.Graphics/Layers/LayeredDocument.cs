using Morion.Graphics.Drawing;
using Morion.Graphics.Imaging;
using Morion.Graphics.Surface;

namespace Morion.Graphics.Layers;

/// <summary>非破壞多圖層文件門面：管理圖層樹、排序、合併壓平、光柵化、畫布裁切縮放、合成渲染與原生 .mld 存讀。</summary>
public sealed class LayeredDocument
{
    public LayeredDocument(int width, int height, Color? backgroundColor = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        Width = width;
        Height = height;
        BackgroundColor = backgroundColor ?? Color.Transparent;
        Root = new GroupLayer("Root", GroupBlendMode.PassThrough);
        History = new LayerHistory();
    }

    public int Width { get; internal set; }
    public int Height { get; internal set; }
    public Color BackgroundColor { get; set; }
    public GroupLayer Root { get; }
    public IReadOnlyList<LayerNode> Layers => Root.Children;
    public SelectionMask? Selection { get; set; }
    public LayerHistory History { get; }

    public RasterLayer AddRasterLayer(string name = "Layer", Color? fillColor = null, GroupLayer? parent = null)
    {
        var layer = new RasterLayer(Width, Height, name);
        if (fillColor.HasValue && fillColor.Value.A > 0) layer.Clear(fillColor.Value);
        (parent ?? Root).Add(layer);
        return layer;
    }

    public VectorLayer AddVectorLayer(string name, Action<FrameCanvas> draw, GroupLayer? parent = null)
    {
        VectorLayer layer = VectorLayer.FromDrawing(name, Width, Height, draw);
        (parent ?? Root).Add(layer);
        return layer;
    }

    public TextLayer AddTextLayer(string text, RectF bounds, TextStyle style, string name = "Text Layer", GroupLayer? parent = null)
    {
        var layer = new TextLayer(text, bounds, style, name);
        (parent ?? Root).Add(layer);
        return layer;
    }

    public FillLayer AddFillLayer(Color solidColor, string name = "Fill Layer", GroupLayer? parent = null)
    {
        var layer = new FillLayer(solidColor, name);
        (parent ?? Root).Add(layer);
        return layer;
    }

    public AdjustmentLayer AddAdjustmentLayer(LayerAdjustment adjustment, string name = "Adjustment Layer", GroupLayer? parent = null)
    {
        var layer = new AdjustmentLayer(adjustment, name);
        (parent ?? Root).Add(layer);
        return layer;
    }

    public GroupLayer AddGroupLayer(string name = "Group", GroupBlendMode blendMode = GroupBlendMode.PassThrough, GroupLayer? parent = null)
    {
        var group = new GroupLayer(name, blendMode);
        (parent ?? Root).Add(group);
        return group;
    }

    public bool RemoveLayer(LayerNode layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        return layer.Parent?.Remove(layer) ?? false;
    }

    public LayerNode DuplicateLayer(LayerNode layer, string? newName = null)
    {
        ArgumentNullException.ThrowIfNull(layer);
        LayerNode copy = layer.Clone();
        copy.Name = newName ?? $"{layer.Name} Copy";
        GroupLayer parent = layer.Parent ?? Root;
        int idx = FindIndex(parent.Children, layer);
        parent.Insert(idx >= 0 ? idx + 1 : parent.Children.Count, copy);
        return copy;
    }

    public void MoveLayer(LayerNode layer, GroupLayer? targetGroup, int targetIndex)
    {
        ArgumentNullException.ThrowIfNull(layer);
        GroupLayer dst = targetGroup ?? Root;
        if (ReferenceEquals(layer, dst))
            throw new InvalidOperationException("Cannot move a layer into itself.");
        if (layer is GroupLayer grp && grp.ContainsDescendant(dst))
            throw new InvalidOperationException("Cannot move a group layer into its own descendant.");

        if (ReferenceEquals(layer.Parent, dst))
        {
            int curIdx = FindIndex(dst.Children, layer);
            if (curIdx >= 0)
            {
                dst.MoveChild(curIdx, Math.Clamp(targetIndex, 0, dst.Children.Count - 1));
                return;
            }
        }
        dst.Insert(targetIndex, layer);
    }

    public LayerNode? FindLayer(Guid id) => FindLayerRecursive(Root, id);

    public LayerNode? FindLayerByName(string name) => FindLayerByNameRecursive(Root, name);

    public RasterLayer RasterizeLayer(LayerNode layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (layer.Locked)
            throw new InvalidOperationException($"Layer '{layer.Name}' is locked.");
        if (layer is RasterLayer already) return already;

        LayerNode renderClone = layer.Clone();
        renderClone.Visible = true;
        renderClone.ClipToBelow = false;
        renderClone.Opacity = 1f;
        renderClone.BlendMode = BlendMode.SrcOver;
        renderClone.CustomBlender = null;

        byte[] pixels = LayerCompositor.CompositeNodes([renderClone], Width, Height, Color.Transparent, new RectI(0, 0, Width, Height));
        var raster = new RasterLayer(Width, Height, layer.Name, pixels)
        {
            Visible = layer.Visible,
            Locked = layer.Locked,
            Opacity = layer.Opacity,
            BlendMode = layer.BlendMode,
            CustomBlender = layer.CustomBlender,
            ClipToBelow = layer.ClipToBelow
        };

        GroupLayer? parent = layer.Parent;
        if (parent is not null)
        {
            int idx = FindIndex(parent.Children, layer);
            parent.Remove(layer);
            parent.Insert(Math.Max(0, idx), raster);
        }
        return raster;
    }

    public RasterLayer MergeDown(LayerNode layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        GroupLayer parent = layer.Parent ?? Root;
        int idx = FindIndex(parent.Children, layer);
        if (idx <= 0)
            throw new InvalidOperationException("No layer exists below the specified layer to merge down.");

        LayerNode below = parent.Children[idx - 1];
        if (layer.Locked || below.Locked)
            throw new InvalidOperationException($"Cannot merge locked layer ('{below.Name}' or '{layer.Name}').");

        LayerNode belowClone = below.Clone();
        belowClone.ClipToBelow = false;
        belowClone.BlendMode = BlendMode.SrcOver;
        belowClone.CustomBlender = null;

        LayerNode topClone = layer.Clone();
        byte[] mergedPixels = LayerCompositor.CompositeNodes([belowClone, topClone], Width, Height, Color.Transparent, new RectI(0, 0, Width, Height));
        var merged = new RasterLayer(Width, Height, below.Name, mergedPixels)
        {
            Visible = below.Visible || layer.Visible,
            BlendMode = below.BlendMode,
            CustomBlender = below.CustomBlender,
            ClipToBelow = below.ClipToBelow
        };
        parent.Remove(layer);
        parent.Remove(below);
        parent.Insert(idx - 1, merged);
        return merged;
    }

    public RasterLayer MergeGroup(GroupLayer group)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (ReferenceEquals(group, Root))
            return MergeVisible();
        if (group.Locked)
            throw new InvalidOperationException($"Group layer '{group.Name}' is locked.");

        LayerNode renderClone = group.Clone();
        renderClone.Visible = true;
        renderClone.ClipToBelow = false;
        renderClone.Opacity = 1f;
        renderClone.BlendMode = BlendMode.SrcOver;
        renderClone.CustomBlender = null;

        byte[] mergedPixels = LayerCompositor.CompositeNodes([renderClone], Width, Height, Color.Transparent, new RectI(0, 0, Width, Height));
        var merged = new RasterLayer(Width, Height, group.Name, mergedPixels)
        {
            Visible = group.Visible,
            Opacity = group.Opacity,
            BlendMode = group.BlendMode,
            CustomBlender = group.CustomBlender,
            ClipToBelow = group.ClipToBelow
        };
        GroupLayer parent = group.Parent ?? Root;
        int idx = FindIndex(parent.Children, group);
        parent.Remove(group);
        parent.Insert(Math.Max(0, idx), merged);
        return merged;
    }

    public RasterLayer MergeVisible()
    {
        byte[] pixels = LayerCompositor.CompositeNodes(Root.Children, Width, Height, Color.Transparent, new RectI(0, 0, Width, Height));
        var merged = new RasterLayer(Width, Height, "Merged", pixels);
        Root.ClearChildren();
        Root.Add(merged);
        return merged;
    }

    public RasterLayer Flatten()
    {
        RgbaImage comp = Composite();
        var flat = new RasterLayer(Width, Height, "Background", comp.RgbaPixels);
        BackgroundColor = Color.Transparent;
        Root.ClearChildren();
        Root.Add(flat);
        return flat;
    }

    public void CropCanvas(RectI rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(rect), "Crop rect width and height must be positive.");

        EnsureNoLockedLayers(Root.Children);
        CropNodes(Root.Children, rect);
        Width = rect.Width;
        Height = rect.Height;
        Selection = null;
    }

    public void ResizeCanvas(int newWidth, int newHeight, CanvasAnchor anchor = CanvasAnchor.Center)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(newWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(newHeight, 0);

        (int ox, int oy) = ComputeAnchorOffset(Width, Height, newWidth, newHeight, anchor);
        CropCanvas(new RectI(-ox, -oy, newWidth, newHeight));
    }

    public void ResizeImage(int newWidth, int newHeight, SamplingOptions? sampling = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(newWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(newHeight, 0);

        EnsureNoLockedLayers(Root.Children);
        float sx = newWidth / (float)Width;
        float sy = newHeight / (float)Height;
        SamplingOptions samp = sampling ?? SamplingOptions.Bilinear;
        ResizeNodes(Root.Children, newWidth, newHeight, sx, sy, samp);
        Width = newWidth;
        Height = newHeight;
        Selection = null;
    }

    public RgbaImage Composite(RectI? dirtyRect = null) => LayerCompositor.Composite(this, dirtyRect);

    public void CompositeInto(byte[] destinationRgba, out bool hasNonOpaqueAlpha, RectI? dirtyRect = null) =>
        LayerCompositor.CompositeInto(this, destinationRgba, out hasNonOpaqueAlpha, dirtyRect);

    public void CompositeInto(Span<byte> destinationRgba, out bool hasNonOpaqueAlpha, RectI? dirtyRect = null) =>
        LayerCompositor.CompositeInto(this, destinationRgba, out hasNonOpaqueAlpha, dirtyRect);

    public void RenderTo(GraphicsSurface surface, RectI? dirtyRect = null) => LayerCompositor.RenderTo(this, surface, dirtyRect);

    public void RenderTo(ref FrameCanvas canvas, RectI? dirtyRect = null) => LayerCompositor.RenderTo(this, ref canvas, dirtyRect);

    public void Save(Stream stream) => LayeredDocumentSerializer.Save(this, stream);

    public static LayeredDocument Load(Stream stream) => LayeredDocumentSerializer.Load(stream);

    internal List<LayerNode> CloneRootChildren()
    {
        var list = new List<LayerNode>(Root.Children.Count);
        for (int i = 0; i < Root.Children.Count; i++) list.Add(Root.Children[i].ClonePreservingId());
        return list;
    }

    internal void RestoreState(int width, int height, Color backgroundColor, List<LayerNode> children, SelectionMask? selection = null)
    {
        Width = width;
        Height = height;
        BackgroundColor = backgroundColor;
        Selection = selection?.Clone();
        Root.ClearChildren();
        for (int i = 0; i < children.Count; i++) Root.Add(children[i].ClonePreservingId());
    }

    private static void EnsureNoLockedLayers(IReadOnlyList<LayerNode> nodes)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            LayerNode node = nodes[i];
            if (node.Locked)
                throw new InvalidOperationException($"Cannot transform document while layer '{node.Name}' is locked.");
            if (node is GroupLayer g)
                EnsureNoLockedLayers(g.Children);
        }
    }

    private static void CropNodes(IReadOnlyList<LayerNode> nodes, RectI rect)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            LayerNode node = nodes[i];
            if (node.Mask is { } mask)
            {
                mask.Offset = new PointI(mask.Offset.X - rect.Left, mask.Offset.Y - rect.Top);
            }
            switch (node)
            {
                case RasterLayer r:
                    RasterLayerEditor.Crop(r, rect.Offset(-r.Offset.X, -r.Offset.Y));
                    r.Offset = PointI.Zero;
                    break;
                case VectorLayer v:
                    v.Transform = Transform2D.Multiply(v.Transform, Transform2D.CreateTranslation(-rect.Left, -rect.Top));
                    v.Bounds = v.Bounds.Offset(-rect.Left, -rect.Top);
                    break;
                case TextLayer t:
                    t.Bounds = t.Bounds.Offset(-rect.Left, -rect.Top);
                    break;
                case FillLayer f:
                    if (f.Shader is not null || f.Gradient is not null || !f.Transform.IsIdentity)
                        f.Transform = Transform2D.Multiply(f.Transform, Transform2D.CreateTranslation(-rect.Left, -rect.Top));
                    break;
                case GroupLayer g:
                    CropNodes(g.Children, rect);
                    break;
            }
        }
    }

    private static void ResizeNodes(IReadOnlyList<LayerNode> nodes, int nw, int nh, float sx, float sy, SamplingOptions samp)
    {
        float avgScale = (sx + sy) * 0.5f;
        for (int i = 0; i < nodes.Count; i++)
        {
            LayerNode node = nodes[i];
            if (node.Mask is { } mask)
            {
                if (mask.RasterMask is { } rm)
                {
                    int mw = Math.Max(1, (int)MathF.Round(rm.Width * sx));
                    int mh = Math.Max(1, (int)MathF.Round(rm.Height * sy));
                    mask.RasterMask = ImageResizer.Resize(rm, mw, mh, samp);
                }
                if (mask.VectorMask is { } vm)
                {
                    var scaledVm = vm.Clone();
                    scaledVm.Transform(Transform2D.CreateScale(sx, sy));
                    mask.VectorMask = scaledVm;
                }
                mask.Offset = new PointI((int)MathF.Round(mask.Offset.X * sx), (int)MathF.Round(mask.Offset.Y * sy));
                mask.FeatherRadius *= avgScale;
            }
            switch (node)
            {
                case RasterLayer r:
                {
                    int rw = Math.Max(1, (int)MathF.Round(r.Width * sx));
                    int rh = Math.Max(1, (int)MathF.Round(r.Height * sy));
                    RgbaImage resized = ImageResizer.Resize(r.ToRgbaImage(), rw, rh, samp);
                    r.Width = resized.Width;
                    r.Height = resized.Height;
                    r.Pixels = resized.RgbaPixels;
                    r.Offset = new PointI((int)MathF.Round(r.Offset.X * sx), (int)MathF.Round(r.Offset.Y * sy));
                    break;
                }
                case VectorLayer v:
                    v.Transform = Transform2D.Multiply(v.Transform, Transform2D.CreateScale(sx, sy));
                    v.Bounds = new RectF(v.Bounds.X * sx, v.Bounds.Y * sy, v.Bounds.Width * sx, v.Bounds.Height * sy);
                    break;
                case TextLayer t:
                    t.Bounds = new RectF(t.Bounds.X * sx, t.Bounds.Y * sy, t.Bounds.Width * sx, t.Bounds.Height * sy);
                    t.Style = t.Style with { Size = Math.Max(1f, t.Style.Size * avgScale) };
                    break;
                case FillLayer f:
                    if (f.Shader is not null || f.Gradient is not null || !f.Transform.IsIdentity)
                        f.Transform = Transform2D.Multiply(f.Transform, Transform2D.CreateScale(sx, sy));
                    break;
                case GroupLayer g:
                    ResizeNodes(g.Children, nw, nh, sx, sy, samp);
                    break;
            }
        }
    }

    private static (int OffsetX, int OffsetY) ComputeAnchorOffset(int oldW, int oldH, int newW, int newH, CanvasAnchor anchor)
    {
        int dx = newW - oldW;
        int dy = newH - oldH;
        return anchor switch
        {
            CanvasAnchor.TopLeft => (0, 0),
            CanvasAnchor.TopCenter => (dx / 2, 0),
            CanvasAnchor.TopRight => (dx, 0),
            CanvasAnchor.MiddleLeft => (0, dy / 2),
            CanvasAnchor.Center => (dx / 2, dy / 2),
            CanvasAnchor.MiddleRight => (dx, dy / 2),
            CanvasAnchor.BottomLeft => (0, dy),
            CanvasAnchor.BottomCenter => (dx / 2, dy),
            CanvasAnchor.BottomRight => (dx, dy),
            _ => throw new ArgumentOutOfRangeException(nameof(anchor), anchor, $"Unsupported CanvasAnchor: {anchor}")
        };
    }

    private static int FindIndex(IReadOnlyList<LayerNode> list, LayerNode target)
    {
        for (int i = 0; i < list.Count; i++)
            if (ReferenceEquals(list[i], target)) return i;
        return -1;
    }

    private static LayerNode? FindLayerRecursive(GroupLayer group, Guid id)
    {
        for (int i = 0; i < group.Children.Count; i++)
        {
            LayerNode c = group.Children[i];
            if (c.Id == id) return c;
            if (c is GroupLayer g)
            {
                LayerNode? found = FindLayerRecursive(g, id);
                if (found is not null) return found;
            }
        }
        return null;
    }

    private static LayerNode? FindLayerByNameRecursive(GroupLayer group, string name)
    {
        for (int i = 0; i < group.Children.Count; i++)
        {
            LayerNode c = group.Children[i];
            if (string.Equals(c.Name, name, StringComparison.Ordinal)) return c;
            if (c is GroupLayer g)
            {
                LayerNode? found = FindLayerByNameRecursive(g, name);
                if (found is not null) return found;
            }
        }
        return null;
    }
}
