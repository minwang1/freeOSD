using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using MonitorControl.App.Diagnostics;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
// TKCode.Arc also declares a Button type; the help icon is a plain Avalonia button.
using Button = Avalonia.Controls.Button;

namespace MonitorControl.App.Controls;

/// <summary>
/// 悬停说明控件（<c>HoverHelp</c>）：一个“问号在圆圈内”的小型图标按钮，只有鼠标悬停该图标（或键盘聚焦到该图标）
/// 时才显示一句简短说明。
///
/// 实现方式：使用 Avalonia 原生 <see cref="ToolTip"/> 附加属性，由框架管理悬停/键盘焦点的显示与隐藏生命周期。
/// 不要改为手动 <see cref="Flyout"/> + 指针命中判断：弹层是独立顶级窗口，打开瞬间就会让 owner 收到一次
/// “合成”的 <c>PointerExited</c>（指针并没有真的移动），而指针又不会落在偏移出来的弹层上，于是
/// “图标与弹层都不在指针下”永远成立 → 关闭 → 指针仍在图标上 → 再次 <c>PointerEntered</c> → 重开，
/// 形成周期闪烁；加关闭延迟只会改变闪烁周期，不能消除这个环。
///
/// 可见内边距：本控件把一个显式 <see cref="ToolTip"/> 实例交给 Avalonia 原生 ToolTip 服务，
/// 在创建时将其主题 chrome 的 `Padding`/`Margin`/`BorderThickness` 清零，因此 Fluent 模板不会再叠加
/// 外层留白；文字到可见弹窗外框只由内容 <see cref="Border"/> 的四边 6 DIP 决定。
///
/// 约定：
/// <list type="bullet">
/// <item>控件本身就是图标，紧跟标题右侧（约 4 DIP 间距）；悬停标题或开关不会显示；</item>
/// <item>说明文字走 <see cref="Text"/>，可访问名称走 <see cref="Label"/>（读屏用），两者都应来自语言包；</item>
/// <item>图标与内容用 Arc 主题 token（图标使用 <c>Surface</c>；悬浮窗使用当前设置的 <c>AccentSubtle</c> 浅色底、
/// <c>AccentStrong</c> 文字），浅色/深色主题自动适配，调用方不需要传颜色；</item>
/// <item>键盘可达：Tab 聚焦到图标即显示，<c>Esc</c> 关闭；说明同时写入
/// <see cref="AutomationProperties.HelpTextProperty"/>，辅助技术无需触发悬浮窗即可读取；</item>
/// <item>文本保持简短（建议一句、不超过两行）；不要在图标旁再常驻一份说明文字。</item>
/// </list>
///
/// 不要用它替代错误提示：错误必须常驻可见，悬停说明只补充“这个设置是做什么的”。
/// </summary>
public sealed class HoverHelp : Button
{
    /// <summary>说明文字；同时作为辅助技术的帮助文本。</summary>
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<HoverHelp, string?>(nameof(Text));

    /// <summary>可访问名称（例如“说明”）；为空时退回 <see cref="Text"/>。</summary>
    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<HoverHelp, string?>(nameof(Label));

    private readonly Border _icon;
    private readonly TextBlock _glyph;
    private readonly Border _popup;
    private readonly TextBlock _textBlock;
    private readonly ToolTip _toolTip;
    private bool _tokensApplied;

    /// <summary>
    /// Last configured tooltip style, for the opt-in diagnostic probe.
    /// </summary>
    internal static string? LastTooltipReport { get; private set; }

    static HoverHelp()
    {
        TextProperty.Changed.AddClassHandler<HoverHelp>((help, _) => help.UpdateText());
        LabelProperty.Changed.AddClassHandler<HoverHelp>((help, _) => help.UpdateLabel());
    }

    public HoverHelp()
    {
        // 图标：圆形边框 + '?' 文本。Arc 的 arc|Button 样式只作用于 TKCode.Arc.Button，
        // 这里直接画一个 18 DIP 的圆形图标，并清掉按钮自身的外观，只保留主题的焦点框。
        _icon = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
        };

        _glyph = new TextBlock
        {
            Text = "?",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _icon.Child = _glyph;

        Content = _icon;
        Background = Brushes.Transparent;
        BorderBrush = Brushes.Transparent;
        BorderThickness = new Thickness(0);
        CornerRadius = new CornerRadius(9);
        Padding = new Thickness(0);
        MinWidth = 0;
        MinHeight = 0;
        Width = 18;
        Height = 18;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Help);

        _textBlock = new TextBlock
        {
            MaxWidth = 320,
            TextWrapping = TextWrapping.Wrap,
        };

        _popup = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            // 内容到可见弹窗外框的总内边距：四边 6 DIP。
            Padding = new Thickness(6),
            Child = _textBlock,
        };

        // Give Avalonia's tooltip service an explicit ToolTip instance. The Fluent theme template
        // binds its outer Border chrome to these properties, so local zero values remove the theme's
        // extra padding before first layout. The content Border above is then the only padding layer.
        _toolTip = new ToolTip
        {
            Content = _popup,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            BorderThickness = new Thickness(0),
            BorderBrush = Brushes.Transparent,
        };
        LastTooltipReport =
            $"tooltip={_toolTip.GetType().Name}; padding={_toolTip.Padding}; margin={_toolTip.Margin}; border={_toolTip.BorderThickness}";

        // 交给 Avalonia 的 ToolTip 服务管理生命周期：它在指针真正离开图标时隐藏、在图标获得
        // 键盘焦点时显示，并提供 Esc 关闭，不需要（也不能）由调用方跨顶级窗口重建命中判断。
        ToolTip.SetTip(this, _toolTip);
        ToolTip.SetPlacement(this, PlacementMode.BottomEdgeAlignedRight);
        ToolTip.SetShowDelay(this, 250);

        // Arc design tokens are application resources that only exist once ArcTheme has been
        // applied, which happens after the main window is constructed. Binding them in the
        // constructor therefore runs too early and can fail while the window is still loading,
        // so the tokens are applied on attach and never block startup.
        AttachedToVisualTree += (_, _) => ApplyTokens();

        // Esc 主动关闭；之后再次悬停/聚焦仍会由 ToolTip 服务重新显示。
        KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            ToolTip.SetIsOpen(this, false);
            args.Handled = true;
        };

        UpdateText();
        UpdateLabel();
    }

    /// <summary>说明文字。为空时不显示，也不写帮助文本。</summary>
    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    /// <summary>可访问名称；为空时使用 <see cref="Text"/>。</summary>
    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    /// <summary>
    /// Binds the Arc design tokens once the control is in the visual tree and ArcTheme is applied.
    /// A token that cannot be resolved must never stop the window from loading, so the icon falls
    /// back to theme-neutral brushes and the failure is written to the diagnostic log.
    /// </summary>
    private void ApplyTokens()
    {
        if (_tokensApplied) return;
        _tokensApplied = true;

        try
        {
            // Keep an opaque theme surface behind the accent tint so content beneath the popup
            // cannot show through. In light appearance SurfaceRaised resolves to the solid white surface.
            ArcTokens.Bind(_toolTip, ToolTip.BackgroundProperty, ArcDesignTokenKind.SurfaceRaised);
            ArcTokens.Bind(_popup, Border.BackgroundProperty, ArcDesignTokenKind.AccentSubtle);
            ArcTokens.Bind(_textBlock, TextBlock.ForegroundProperty, ArcDesignTokenKind.AccentStrong);
            ArcTokens.Bind(_icon, Border.BackgroundProperty, ArcDesignTokenKind.Surface);
            ArcTokens.Bind(_icon, Border.BorderBrushProperty, ArcDesignTokenKind.BorderSubtle);
            ArcTokens.Bind(_glyph, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextSecondary);
            ArcTokens.Bind(_popup, Border.BorderBrushProperty, ArcDesignTokenKind.BorderSubtle);
        }
        catch (Exception exception)
        {
            _icon.Background = Brushes.Transparent;
            _icon.BorderBrush = Brushes.Gray;
            _glyph.Foreground = Brushes.Gray;
            _popup.BorderBrush = Brushes.Gray;
            _textBlock.Foreground = Brushes.Black;
            DiagnosticLog.Write(
                "WARN",
                "hoverhelp.tokens.failed",
                $"type={exception.GetType().Name}; error={exception.Message}");
        }
    }

    private void UpdateText()
    {
        var text = Text;
        _textBlock.Text = text;
        AutomationProperties.SetHelpText(this, text ?? string.Empty);
        UpdateLabel();

        // A null tip removes the tooltip entirely, so an empty description cannot show an empty box.
        // The service accepts a ToolTip instance directly; reusing it preserves its per-instance
        // zero-chrome values instead of wrapping the content in a newly themed ToolTip.
        ToolTip.SetTip(this, string.IsNullOrWhiteSpace(text) ? null : _toolTip);
    }

    private void UpdateLabel()
    {
        var label = string.IsNullOrWhiteSpace(Label) ? Text : Label;
        AutomationProperties.SetName(this, label ?? string.Empty);
    }
}
