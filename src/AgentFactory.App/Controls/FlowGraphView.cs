using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using AgentFactory.App.ViewModels;
using AgentFactory.Core.Flow;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;

namespace AgentFactory.App.Controls;

/// <summary>
/// Draws the flow as a layered graph: each layer holds the nodes whose longest dependency chain has the same
/// length, so nodes side by side can run at the same time. Solid arrows are dependencies; dashed arrows on the
/// right are review/approval loops back to the node that fixes. Clicking a node selects it; dragging from one node onto
/// another asks for an arrow between them (<see cref="LinkRequested"/>, 2026-11-22). Layout and drawing only; the view
/// model owns the data.
/// </summary>
public sealed class FlowGraphView : Control
{
    public static readonly StyledProperty<IEnumerable<FlowNodeViewModel>?> NodesProperty =
        AvaloniaProperty.Register<FlowGraphView, IEnumerable<FlowNodeViewModel>?>(nameof(Nodes));

    public static readonly StyledProperty<FlowNodeViewModel?> SelectedNodeProperty =
        AvaloniaProperty.Register<FlowGraphView, FlowNodeViewModel?>(nameof(SelectedNode), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    private const double NodeHeight = 78;
    private const double MinNodeWidth = 100;
    private const double MaxNodeWidth = 270;
    private const double LayerGap = 50;
    private const double SideGap = 20;
    private const double Pad = 28;
    private const double LoopLane = 16;
    /// <summary>How far the pointer must move before a press on a node becomes a drag.</summary>
    private const double DragThreshold = 8;

    public static readonly StyledProperty<bool> CanLinkProperty =
        AvaloniaProperty.Register<FlowGraphView, bool>(nameof(CanLink), true);

    /// <summary>Whether dragging between nodes may change the graph (not while a flow runs).</summary>
    public bool CanLink
    {
        get => GetValue(CanLinkProperty);
        set => SetValue(CanLinkProperty, value);
    }

    /// <summary>The user dragged from the first node onto the second: the second should wait for the first (or no longer).</summary>
    public event Action<FlowNodeViewModel, FlowNodeViewModel>? LinkRequested;

    private FlowNodeViewModel? _dragFrom;
    private Point _dragStart;
    private Point? _dragAt;

    private readonly Dictionary<FlowNodeViewModel, Rect> _boxes = [];
    private readonly List<FlowNodeViewModel> _subscribed = [];

    static FlowGraphView()
    {
        AffectsMeasure<FlowGraphView>(NodesProperty);
        AffectsRender<FlowGraphView>(SelectedNodeProperty);
    }

    public IEnumerable<FlowNodeViewModel>? Nodes
    {
        get => GetValue(NodesProperty);
        set => SetValue(NodesProperty, value);
    }

    public FlowNodeViewModel? SelectedNode
    {
        get => GetValue(SelectedNodeProperty);
        set => SetValue(SelectedNodeProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == NodesProperty)
        {
            if (change.OldValue is INotifyCollectionChanged oldList) oldList.CollectionChanged -= OnNodesChanged;
            if (change.NewValue is INotifyCollectionChanged newList) newList.CollectionChanged += OnNodesChanged;
            Resubscribe();
        }
    }

    /// <summary>Lets go of the nodes when the view leaves the window, and takes them again when it comes back (agy review L-19).</summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Nodes is INotifyCollectionChanged list) list.CollectionChanged -= OnNodesChanged;
        foreach (var node in _subscribed) node.PropertyChanged -= OnNodeChanged;
        _subscribed.Clear();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Nodes is INotifyCollectionChanged list)
        {
            list.CollectionChanged -= OnNodesChanged; // never twice
            list.CollectionChanged += OnNodesChanged;
        }
        Resubscribe();
    }

    private void OnNodesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Resubscribe();
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void Resubscribe()
    {
        foreach (var node in _subscribed) node.PropertyChanged -= OnNodeChanged;
        _subscribed.Clear();
        foreach (var node in Nodes ?? [])
        {
            node.PropertyChanged += OnNodeChanged;
            _subscribed.Add(node);
        }
    }

    private void OnNodeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FlowNodeViewModel.DependsOn) or nameof(FlowNodeViewModel.LoopTo))
            InvalidateMeasure();
        InvalidateVisual();
    }

    private List<List<FlowNodeViewModel>> Layers()
    {
        var nodes = (Nodes ?? []).ToList();
        var depth = new Dictionary<string, int>();
        foreach (var node in nodes) // dependencies only point to earlier nodes
            depth[node.Id] = node.DependsOn.Where(depth.ContainsKey).Select(d => depth[d] + 1).DefaultIfEmpty(0).Max();
        return nodes.GroupBy(n => depth[n.Id]).OrderBy(g => g.Key).Select(g => g.ToList()).ToList();
    }

    private double LoopSpace()
    {
        var loops = (Nodes ?? []).Count(n => n.HasLoop && n.LoopTo is not null);
        return loops > 0 ? 14 + loops * LoopLane : 0;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var layers = Layers();
        var maxPerLayer = layers.Count == 0 ? 0 : layers.Max(l => l.Count);
        var minWidth = maxPerLayer == 0
            ? 240
            : Pad * 2 + maxPerLayer * MinNodeWidth + (maxPerLayer - 1) * SideGap + LoopSpace();
        var width = double.IsInfinity(availableSize.Width) ? minWidth : Math.Max(availableSize.Width, minWidth);
        var height = layers.Count == 0 ? 120 : Pad * 2 + layers.Count * NodeHeight + (layers.Count - 1) * LayerGap;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width);
        return finalSize;
    }

    private void Layout(double width)
    {
        _boxes.Clear();
        var layers = Layers();
        var usable = Math.Max(160, width - Pad * 2 - LoopSpace());
        var y = Pad;
        foreach (var layer in layers)
        {
            var nodeWidth = Math.Clamp((usable - (layer.Count - 1) * SideGap) / layer.Count, MinNodeWidth, MaxNodeWidth);
            var rowWidth = layer.Count * nodeWidth + (layer.Count - 1) * SideGap;
            var x = Pad + Math.Max(0, (usable - rowWidth) / 2);
            foreach (var node in layer)
            {
                _boxes[node] = new Rect(x, y, nodeWidth, NodeHeight);
                x += nodeWidth + SideGap;
            }
            y += NodeHeight + LayerGap;
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var text = dark ? Color.Parse("#E8EAEF") : Color.Parse("#14161B");
        var muted = dark ? Color.Parse("#8D95A3") : Color.Parse("#667085");
        var card = dark ? Color.Parse("#1D2027") : Color.Parse("#FFFFFF");
        var canvas = dark ? Color.Parse("#121419") : Color.Parse("#F7F8FA");
        var hairline = new Pen(new SolidColorBrush(dark ? Color.Parse("#2C313A") : Color.Parse("#E2E5EA")), 1);
        var edge = new Pen(new SolidColorBrush(dark ? Color.Parse("#465060") : Color.Parse("#B9C0CB")), 1.6);
        var loop = new Pen(new SolidColorBrush(Color.Parse("#D99A1E")), 1.5, new DashStyle([4, 3], 0));
        var accent = dark ? Color.Parse("#8587FF") : Color.Parse("#5457E8");

        // The canvas: a soft surface with a dot grid, like a design tool's board. Also what hit-testing needs.
        context.FillRectangle(new SolidColorBrush(canvas), new Rect(Bounds.Size));
        var dot = new SolidColorBrush(dark ? Color.Parse("#262B33") : Color.Parse("#DDE1E7"));
        for (var gx = 12.0; gx < Bounds.Width; gx += 22)
            for (var gy = 12.0; gy < Bounds.Height; gy += 22)
                context.FillRectangle(dot, new Rect(gx, gy, 1.6, 1.6));
        if (_boxes.Count == 0)
        {
            var empty = Text("Zatím žádné flow. Napiš zadání a nech výchozí nástroj navrhnout plány, nebo začni základním flow.",
                muted, 13, Bounds.Width - Pad * 2, FontWeight.Normal, 1, maxLines: 4);
            context.DrawText(empty, new Point(Pad, Pad));
            return;
        }

        var byId = _boxes.Keys.ToDictionary(n => n.Id);

        // Dependency edges: bottom of the dependency to the top of the node.
        foreach (var (node, box) in _boxes)
        {
            foreach (var dep in node.DependsOn)
            {
                if (!byId.TryGetValue(dep, out var from)) continue;
                var start = new Point(_boxes[from].Center.X, _boxes[from].Bottom);
                var end = new Point(box.Center.X, box.Top - 2);
                var bend = (end.Y - start.Y) / 2;
                var geometry = new StreamGeometry();
                using (var g = geometry.Open())
                {
                    g.BeginFigure(start, false);
                    g.CubicBezierTo(new Point(start.X, start.Y + bend), new Point(end.X, end.Y - bend), end);
                    g.EndFigure(false);
                }
                context.DrawGeometry(null, edge, geometry);
                Arrow(context, edge.Brush!, end, up: false);
                // The handoff that travels along this edge: a small document at the curve's midpoint.
                Document(context, new Point((start.X + end.X) / 2, (start.Y + end.Y) / 2), new SolidColorBrush(card), new Pen(edge.Brush, 1.2));
            }
        }

        // Loop edges: from a review/approval out to a lane on the right, up into the gap under the node that fixes,
        // and into its bottom edge, so the line never crosses a sibling in the target's layer.
        var lane = 0;
        var right = _boxes.Values.Max(b => b.Right);
        foreach (var (node, box) in _boxes)
        {
            if (!node.HasLoop || node.LoopTo is null || !_boxes.TryGetValue(node.LoopTo, out var target)) continue;
            var x = right + 14 + lane * LoopLane;
            var gapY = target.Bottom + 8 + lane * 5;
            var entryX = Math.Max(target.Left + 12, target.Right - 18 - lane * 8); // many loops stay inside the box
            lane++;
            var start = new Point(box.Right, box.Center.Y);
            var end = new Point(entryX, target.Bottom + 2);
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                g.BeginFigure(start, false);
                g.LineTo(new Point(x, start.Y));
                g.LineTo(new Point(x, gapY));
                g.LineTo(new Point(entryX, gapY));
                g.LineTo(end);
                g.EndFigure(false);
            }
            context.DrawGeometry(null, loop, geometry);
            Arrow(context, loop.Brush!, end, up: true);
        }

        // Nodes: a card with the tool's colour as an icon tile, title and tool/model, and a status pill.
        foreach (var (node, box) in _boxes)
        {
            var selected = node == SelectedNode;
            var state = StateColor(node.State);
            if (selected)
                context.DrawRectangle(new SolidColorBrush(accent, 0.18), null, box.Inflate(4), 15, 15);
            else if (node.State == StepState.Running)
                context.DrawRectangle(new SolidColorBrush(Color.Parse("#4A86E8"), 0.16), null, box.Inflate(4), 15, 15);
            else if (node.State is StepState.Waiting or StepState.WaitingForLimit)
                context.DrawRectangle(new SolidColorBrush(Color.Parse("#D99A1E"), 0.18), null, box.Inflate(4), 15, 15);
            // Fog of war (step-by-step runs): a node only sketched so far is a faded card with a dashed edge.
            var fog = node.Sketch && node.State == StepState.Pending;
            using var faded = context.PushOpacity(fog && !selected ? 0.55 : 1);
            // A soft drop shadow, then the card.
            if (!fog) context.DrawRectangle(new SolidColorBrush(Colors.Black, dark ? 0.35 : 0.05), null, box.Translate(new Vector(0, 2)), 12, 12);
            var cardEdge = hairline;
            if (selected) cardEdge = new Pen(new SolidColorBrush(accent), 1.6);
            else if (fog) cardEdge = new Pen(new SolidColorBrush(muted), 1.2, new DashStyle([4, 3], 0));
            context.DrawRectangle(new SolidColorBrush(card), cardEdge, box, 12, 12);

            var tile = new Rect(box.X + 12, box.Y + 12, 28, 28);
            context.DrawRectangle(node.Badge, null, tile, 8, 8);
            context.DrawImage(KindIcon(node.Icon, Colors.White), new Rect(tile.X + 7, tile.Y + 7, 14, 14));

            var inner = box.Width - 62;
            context.DrawText(Text(node.Header, text, 13, inner, FontWeight.SemiBold, 1), new Point(box.X + 50, box.Y + 11));
            context.DrawText(Text(node.Subtitle, muted, 11.5, inner, FontWeight.Normal, 1), new Point(box.X + 50, box.Y + 28));

            // Status pill: the state's colour (or neutral before the run) on a soft tint of it.
            var pillColor = state ?? muted;
            var label = fog ? "náčrt" : node.KindLabel.ToLowerInvariant();
            if (node.StateLabel.Length > 0) label = node.StateLabel;
            var pillText = Text(label, pillColor, 10.5, box.Width - 40, FontWeight.SemiBold, 1);
            var pill = new Rect(box.X + 12, box.Y + 50, pillText.Width + 24, 18);
            context.DrawRectangle(new SolidColorBrush(pillColor, dark ? 0.18 : 0.12), null, pill, 9, 9);
            context.DrawEllipse(new SolidColorBrush(pillColor), null, new Point(pill.X + 9, pill.Center.Y), 3, 3);
            context.DrawText(pillText, new Point(pill.X + 16, pill.Y + (pill.Height - pillText.Height) / 2));

            if (node.CardSpend.Length > 0) // what the node's tool reported spending, or before the run the estimate
            {
                var usage = Text(node.CardSpend, muted, 10.5, box.Width - pill.Width - 36, FontWeight.Normal, 1);
                context.DrawText(usage, new Point(box.Right - 12 - usage.Width, pill.Y + (pill.Height - usage.Height) / 2));
            }
        }
        DrawDrag(context, accent);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetPosition(this);
        var hit = HitTest(point);
        if (hit is not null)
        {
            SelectedNode = hit;
            if (CanLink && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _dragFrom = hit;
                _dragStart = point;
                e.Pointer.Capture(this);
            }
            e.Handled = true;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragFrom is null) return;
        var point = e.GetPosition(this);
        if (_dragAt is null && Math.Abs(point.X - _dragStart.X) + Math.Abs(point.Y - _dragStart.Y) < DragThreshold) return;
        _dragAt = point;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var from = _dragFrom;
        var dragged = _dragAt is not null;
        _dragFrom = null;
        _dragAt = null;
        e.Pointer.Capture(null);
        if (from is null) return;
        InvalidateVisual();
        if (dragged && HitTest(e.GetPosition(this)) is { } to && to != from) LinkRequested?.Invoke(from, to);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_dragFrom is null && _dragAt is null) return;
        _dragFrom = null;
        _dragAt = null;
        InvalidateVisual();
    }

    private FlowNodeViewModel? HitTest(Point point) => _boxes.FirstOrDefault(p => p.Value.Contains(point)).Key;

    /// <summary>The arrow being dragged: a dashed accent line from the node to the pointer, the target node outlined.</summary>
    private void DrawDrag(DrawingContext context, Color accent)
    {
        if (_dragFrom is null || _dragAt is not { } at || !_boxes.TryGetValue(_dragFrom, out var from)) return;
        var pen = new Pen(new SolidColorBrush(accent), 2, new DashStyle([4, 3], 0));
        var start = new Point(from.Center.X, from.Bottom);
        context.DrawLine(pen, start, at);
        context.DrawEllipse(new SolidColorBrush(accent), null, at, 4, 4);
        if (HitTest(at) is { } target && target != _dragFrom && _boxes.TryGetValue(target, out var box))
            context.DrawRectangle(null, new Pen(new SolidColorBrush(accent), 2), box.Inflate(3), 14, 14);
    }

    private static Color? StateColor(StepState state) => state switch
    {
        StepState.Running => Color.Parse("#4A86E8"),
        StepState.Waiting or StepState.WaitingForLimit => Color.Parse("#D99A1E"),
        StepState.Done => Color.Parse("#2E9E6B"),
        StepState.Failed => Color.Parse("#E5534B"),
        StepState.Skipped => Color.Parse("#8A8F98"),
        _ => null,
    };

    /// <summary>A 10×12 page with a folded corner, centred on <paramref name="c"/>: a markdown handoff.</summary>
    private static void Document(DrawingContext context, Point c, IBrush fill, Pen pen)
    {
        double l = c.X - 5, t = c.Y - 6, r = c.X + 5, b = c.Y + 6, fold = 3.5;
        var page = new StreamGeometry();
        using (var g = page.Open())
        {
            g.BeginFigure(new Point(l, t), true);
            g.LineTo(new Point(r - fold, t));
            g.LineTo(new Point(r, t + fold));
            g.LineTo(new Point(r, b));
            g.LineTo(new Point(l, b));
            g.EndFigure(true);
        }
        context.DrawGeometry(fill, pen, page);
        context.DrawLine(pen, new Point(l + 2.5, c.Y - 0.5), new Point(r - 2.5, c.Y - 0.5));
        context.DrawLine(pen, new Point(l + 2.5, c.Y + 2.5), new Point(r - 2.5, c.Y + 2.5));
    }

    private readonly Dictionary<(FluentIcons.Common.Symbol, Color), FluentIcons.Avalonia.SymbolImage> _icons = [];

    /// <summary>One cached image per icon and colour (the colour follows the light/dark theme).</summary>
    private FluentIcons.Avalonia.SymbolImage KindIcon(FluentIcons.Common.Symbol symbol, Color color)
    {
        if (!_icons.TryGetValue((symbol, color), out var image))
            _icons[(symbol, color)] = image = new FluentIcons.Avalonia.SymbolImage
            {
                Symbol = symbol,
                IconVariant = FluentIcons.Common.IconVariant.Regular,
                Foreground = new SolidColorBrush(color),
                // Size follows FontSize; without it the image is 0×0 and DrawImage draws nothing.
                FontSize = 14,
            };
        return image;
    }

    private static void Arrow(DrawingContext context, IBrush brush, Point tip, bool up)
    {
        var back = up ? 8 : -8;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(tip, true);
            g.LineTo(new Point(tip.X - 5, tip.Y + back));
            g.LineTo(new Point(tip.X + 5, tip.Y + back));
            g.EndFigure(true);
        }
        context.DrawGeometry(brush, null, geometry);
    }

    private static FormattedText Text(string value, Color color, double size, double maxWidth, FontWeight weight, double opacity, int maxLines = 1)
    {
        var brush = new SolidColorBrush(color, opacity);
        var formatted = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, weight), size, brush)
        {
            MaxTextWidth = Math.Max(10, maxWidth),
            MaxLineCount = maxLines,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        return formatted;
    }
}
