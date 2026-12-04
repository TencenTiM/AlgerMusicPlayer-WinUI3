using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace AlgerMusicPlayer.WinUI.Views;

/// <summary>
/// 侧边栏当前项玻璃胶囊：切换时滑向新位置，移动中沿方向拉长，到位弹性回弹
/// </summary>
public sealed partial class MainWindow
{
    private Visual? _capsuleVisual;
    private Compositor? _capsuleCompositor;
    private Rect _capsuleTarget = Rect.Empty;
    private bool _capsuleShown;
    private NavigationViewItem? _capsuleItem;
    private ScrollViewer? _navMenuScroller;

    private void InitializeNavCapsule()
    {
        ElementCompositionPreview.SetIsTranslationEnabled(NavSelectionCapsule, true);
        _capsuleVisual = ElementCompositionPreview.GetElementVisual(NavSelectionCapsule);
        _capsuleCompositor = _capsuleVisual.Compositor;

        // 选中项变化的判断在 UpdateNavCapsule 内部完成：NavigationView 会先更新 SelectedItem 并触发布局，之后才发出 SelectionChanged
        MainNavView.SelectionChanged += (_, _) =>
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, UpdateNavCapsule);
        MainNavView.LayoutUpdated += (_, _) => UpdateNavCapsule();
        MainNavView.Loaded += (_, _) =>
        {
            HookNavMenuScroller();
            UpdateNavCapsule();
        };
        HookNavMenuScroller();
    }

    private void HookNavMenuScroller()
    {
        if (_navMenuScroller != null) return;
        _navMenuScroller = FindNamedDescendant<ScrollViewer>(MainNavView, "MenuItemsScrollViewer");
        if (_navMenuScroller != null)
        {
            // 菜单滚动不触发布局更新，需单独跟随
            _navMenuScroller.ViewChanging += (_, _) => UpdateNavCapsule();
            _navMenuScroller.ViewChanged += (_, _) => UpdateNavCapsule();
        }
    }

    private static T? FindNamedDescendant<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T fe && fe.Name == name) return fe;
            var found = FindNamedDescendant<T>(child, name);
            if (found != null) return found;
        }
        return null;
    }

    private void UpdateNavCapsule()
    {
        if (_capsuleVisual == null || _capsuleCompositor == null) return;

        if (MainNavView.SelectedItem is not NavigationViewItem item ||
            item.Visibility != Visibility.Visible ||
            item.ActualWidth <= 0 || item.ActualHeight <= 0 ||
            item.XamlRoot == null)
        {
            HideNavCapsule();
            return;
        }

        // 选中项换了才播放切换动画；同一项位置变化（滚动/展开收起/缩放）直接跟随
        bool itemChanged = !ReferenceEquals(item, _capsuleItem);
        _capsuleItem = item;
        bool animate = itemChanged && _capsuleShown;

        Point origin;
        try
        {
            origin = item.TransformToVisual(NavCapsuleHost).TransformPoint(new Point(0, 0));
        }
        catch
        {
            return;
        }

        var target = new Rect(
            origin.X + 6,
            origin.Y + 2,
            Math.Max(0, item.ActualWidth - 12),
            Math.Max(0, item.ActualHeight - 4));

        if (!animate && _capsuleShown && IsSameRect(target, _capsuleTarget)) return;

        // 尺寸与圆角按目标项实时同步（展开/收起窗格时宽度会变化）
        if (Math.Abs(NavSelectionCapsule.Width - target.Width) > 0.5) NavSelectionCapsule.Width = target.Width;
        if (Math.Abs(NavSelectionCapsule.Height - target.Height) > 0.5) NavSelectionCapsule.Height = target.Height;
        double radius = Math.Min(target.Height / 2, 12);
        NavSelectionCapsule.CornerRadius = new CornerRadius(radius);
        NavSelectionCapsuleSheen.CornerRadius = new CornerRadius(Math.Max(0, radius - 1));

        var dest = new Vector3((float)target.X, (float)target.Y, 0);
        var from = _capsuleTarget;
        _capsuleTarget = target;

        if (!_capsuleShown || !animate || from.IsEmpty || Math.Abs(target.Y - from.Y) < 1)
        {
            _capsuleVisual.StopAnimation("Translation");
            _capsuleVisual.StopAnimation("Scale");
            _capsuleVisual.StopAnimation("CenterPoint");
            _capsuleVisual.Properties.InsertVector3("Translation", dest);
            _capsuleVisual.Scale = Vector3.One;
            if (!_capsuleShown)
            {
                _capsuleShown = true;
                FadeNavCapsule(1f);
            }
            return;
        }

        PlayCapsuleMove(from, target, dest);
    }

    private void PlayCapsuleMove(Rect from, Rect target, Vector3 dest)
    {
        var c = _capsuleCompositor!;
        var v = _capsuleVisual!;
        float dy = (float)(target.Y - from.Y);
        float h = (float)target.Height;
        float w = (float)target.Width;
        float dist = Math.Abs(dy);

        // 位移：弹簧动画，到位自然过冲后回弹
        var spring = c.CreateSpringVector3Animation();
        spring.FinalValue = dest;
        spring.DampingRatio = 0.6f;
        spring.Period = TimeSpan.FromMilliseconds(58);
        v.StartAnimation("Translation", spring);

        // 拉伸：前半程以尾端为锚点沿移动方向拉长，到位时以中心压扁再回弹
        float stretch = 1f + Math.Min(0.85f, dist / (h * 3.2f));
        float squeezeX = 1f - (stretch - 1f) * 0.14f;
        var easeOut = c.CreateCubicBezierEasingFunction(new Vector2(0.22f, 0.9f), new Vector2(0.32f, 1f));
        var easeInOut = c.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0f), new Vector2(0.25f, 1f));

        var scale = c.CreateVector3KeyFrameAnimation();
        scale.Duration = TimeSpan.FromMilliseconds(520);
        scale.InsertKeyFrame(0f, Vector3.One);
        scale.InsertKeyFrame(0.32f, new Vector3(squeezeX, stretch, 1f), easeOut);
        scale.InsertKeyFrame(0.6f, new Vector3(1.04f, 0.9f, 1f), easeInOut);
        scale.InsertKeyFrame(0.8f, new Vector3(0.99f, 1.035f, 1f), easeInOut);
        scale.InsertKeyFrame(1f, Vector3.One, easeInOut);

        var trailing = new Vector3(w / 2, dy > 0 ? 0 : h, 0);
        var center = new Vector3(w / 2, h / 2, 0);
        var centerAnim = c.CreateVector3KeyFrameAnimation();
        centerAnim.Duration = scale.Duration;
        centerAnim.InsertKeyFrame(0f, trailing);
        centerAnim.InsertKeyFrame(0.36f, trailing);
        centerAnim.InsertKeyFrame(0.5f, center, easeInOut);
        centerAnim.InsertKeyFrame(1f, center);

        v.StartAnimation("CenterPoint", centerAnim);
        v.StartAnimation("Scale", scale);
    }

    private void HideNavCapsule()
    {
        if (!_capsuleShown) return;
        _capsuleShown = false;
        _capsuleItem = null;
        _capsuleTarget = Rect.Empty;
        FadeNavCapsule(0f);
    }

    private void FadeNavCapsule(float to)
    {
        if (_capsuleCompositor == null || _capsuleVisual == null) return;
        // 先同步 XAML 不透明度，再用合成层做淡入淡出
        NavSelectionCapsule.Opacity = 1;
        var fade = _capsuleCompositor.CreateScalarKeyFrameAnimation();
        fade.Duration = TimeSpan.FromMilliseconds(180);
        fade.InsertKeyFrame(0f, to > 0.5f ? 0f : 1f);
        fade.InsertKeyFrame(1f, to);
        _capsuleVisual.StartAnimation("Opacity", fade);
    }

    private static bool IsSameRect(Rect a, Rect b) =>
        !a.IsEmpty && !b.IsEmpty &&
        Math.Abs(a.X - b.X) < 0.5 && Math.Abs(a.Y - b.Y) < 0.5 &&
        Math.Abs(a.Width - b.Width) < 0.5 && Math.Abs(a.Height - b.Height) < 0.5;
}
