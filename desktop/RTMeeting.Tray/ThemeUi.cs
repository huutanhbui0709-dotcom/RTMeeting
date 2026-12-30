using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using Control = System.Windows.Controls.Control;
using FontFamily = System.Windows.Media.FontFamily;
using Orientation = System.Windows.Controls.Orientation;
using Panel = System.Windows.Controls.Panel;
using PasswordBox = System.Windows.Controls.PasswordBox;
using Point = System.Windows.Point;
using ProgressBar = System.Windows.Controls.ProgressBar;

namespace RTMeeting.Tray;

/// <summary>
/// Shared dark-navy 3D glass &amp; gradient design tokens matching the Sổ Họp web app.
/// Pure WPF vector brushes (zero extra NuGet packages, negligible RAM overhead).
/// </summary>
internal static class ThemeUi
{
    public static readonly FontFamily AppFont = new("Be Vietnam Pro, Segoe UI Variable Display, Segoe UI");

    public static readonly Color BgDeep = Color.FromRgb(8, 12, 24);
    public static readonly Color BgMid = Color.FromRgb(18, 25, 52);
    public static readonly Color TextPrimary = Color.FromRgb(238, 242, 255);
    public static readonly Color TextMuted = Color.FromRgb(152, 166, 199);
    public static readonly Color AccentCyan = Color.FromRgb(56, 189, 248);
    public static readonly Color AccentGreen = Color.FromRgb(74, 222, 128);
    public static readonly Color AccentRose = Color.FromRgb(251, 113, 133);
    public static readonly Color AccentAmber = Color.FromRgb(251, 191, 36);

    public static Brush MakeWindowBg() => new LinearGradientBrush(
        Color.FromRgb(15, 22, 46),
        Color.FromRgb(7, 10, 21),
        new Point(0, 0),
        new Point(1, 1));

    public static Brush MakeRimBorder() => new LinearGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromArgb(165, 99, 145, 255), 0.0),
            new(Color.FromArgb(95, 139, 92, 246), 0.5),
            new(Color.FromArgb(150, 34, 211, 238), 1.0)
        },
        new Point(0, 0),
        new Point(1, 1));

    public static Brush MakeCardBg() => new LinearGradientBrush(
        Color.FromArgb(205, 26, 37, 70),
        Color.FromArgb(210, 13, 19, 40),
        new Point(0, 0),
        new Point(1, 1));

    public static Brush MakeCardBorder() => new SolidColorBrush(Color.FromArgb(72, 148, 169, 255));

    public static Brush MakePrimaryGradient() => new LinearGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromRgb(59, 92, 246), 0.0),
            new(Color.FromRgb(109, 40, 217), 0.55),
            new(Color.FromRgb(14, 116, 144), 1.0)
        },
        new Point(0, 0),
        new Point(1, 1));

    public static Brush MakePrimaryHoverGradient() => new LinearGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromRgb(79, 114, 255), 0.0),
            new(Color.FromRgb(129, 60, 237), 0.55),
            new(Color.FromRgb(22, 142, 174), 1.0)
        },
        new Point(0, 0),
        new Point(1, 1));

    public static Brush MakeDangerGradient() => new LinearGradientBrush(
        Color.FromRgb(190, 24, 93),
        Color.FromRgb(159, 18, 57),
        new Point(0, 0),
        new Point(1, 1));

    public static Brush MakeSecondaryBg() => new LinearGradientBrush(
        Color.FromArgb(215, 34, 46, 84),
        Color.FromArgb(225, 20, 28, 54),
        new Point(0, 0),
        new Point(0, 1));

    public static Border MakeOrbLogo(double size = 24)
    {
        var radial = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.3, 0.28),
            Center = new Point(0.35, 0.35),
            RadiusX = 0.72,
            RadiusY = 0.72,
            GradientStops =
            [
                new GradientStop(Color.FromRgb(224, 242, 254), 0.0),
                new GradientStop(Color.FromRgb(56, 189, 248), 0.28),
                new GradientStop(Color.FromRgb(99, 102, 241), 0.68),
                new GradientStop(Color.FromRgb(76, 29, 149), 1.0)
            ]
        };
        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = radial,
            Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(56, 189, 248),
                BlurRadius = 14,
                ShadowDepth = 0,
                Opacity = 0.65
            }
        };
    }

    public static Border MakeWindowShell(Window win, UIElement content, string titleText, bool showMinimize = true)
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Decorative ambient glow orbs behind dialog content
        var orb1 = new Ellipse
        {
            Width = 220,
            Height = 220,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = System.Windows.VerticalAlignment.Top,
            Margin = new Thickness(-80, -90, 0, 0),
            IsHitTestVisible = false,
            Fill = new RadialGradientBrush(Color.FromArgb(72, 79, 124, 255), Color.FromArgb(0, 79, 124, 255))
        };
        var orb2 = new Ellipse
        {
            Width = 240,
            Height = 240,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = System.Windows.VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -90, -100),
            IsHitTestVisible = false,
            Fill = new RadialGradientBrush(Color.FromArgb(62, 139, 92, 246), Color.FromArgb(0, 139, 92, 246))
        };
        Grid.SetRowSpan(orb1, 2);
        Grid.SetRowSpan(orb2, 2);
        root.Children.Add(orb1);
        root.Children.Add(orb2);

        // Custom draggable titlebar
        var titleBar = new Grid
        {
            Margin = new Thickness(18, 14, 14, 6),
            Background = Brushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Arrow
        };
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed) win.DragMove();
        };

        var brandRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        brandRow.Children.Add(MakeOrbLogo(22));
        brandRow.Children.Add(new TextBlock
        {
            Text = titleText,
            FontFamily = AppFont,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(TextPrimary),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        titleBar.Children.Add(brandRow);

        var winBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (showMinimize)
        {
            var minBtn = MakeChromeButton("—", (_, _) => win.WindowState = WindowState.Minimized);
            winBtns.Children.Add(minBtn);
        }
        var closeBtn = MakeChromeButton("✕", (_, _) => win.Close(), isClose: true);
        winBtns.Children.Add(closeBtn);
        Grid.SetColumn(winBtns, 1);
        titleBar.Children.Add(winBtns);
        root.Children.Add(titleBar);

        if (content is FrameworkElement fe) Grid.SetRow(fe, 1);
        root.Children.Add(content);

        return new Border
        {
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(20),
            BorderThickness = new Thickness(1.2),
            BorderBrush = MakeRimBorder(),
            Background = MakeWindowBg(),
            ClipToBounds = true,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 26,
                ShadowDepth = 6,
                Opacity = 0.62
            },
            Child = root
        };
    }

    private static Button MakeChromeButton(string glyph, RoutedEventHandler onClick, bool isClose = false)
    {
        var btn = new Button
        {
            Content = glyph,
            Width = 28,
            Height = 28,
            Margin = new Thickness(4, 0, 0, 0),
            FontFamily = AppFont,
            FontSize = isClose ? 11 : 12,
            Foreground = new SolidColorBrush(TextMuted),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Template = BuildRoundedButtonTemplate(
                new CornerRadius(8),
                Brushes.Transparent,
                isClose ? new SolidColorBrush(Color.FromArgb(180, 225, 29, 72)) : new SolidColorBrush(Color.FromArgb(75, 148, 169, 255)),
                new SolidColorBrush(Color.FromArgb(120, 148, 169, 255)))
        };
        btn.Click += onClick;
        return btn;
    }

    public static Border MakeCard(UIElement child, Thickness? padding = null, Thickness? margin = null) => new()
    {
        Background = MakeCardBg(),
        BorderBrush = MakeCardBorder(),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(14),
        Padding = padding ?? new Thickness(14),
        Margin = margin ?? new Thickness(0, 0, 0, 10),
        Child = child
    };

    public static Button MakePrimaryButton(string text, double height = 40)
    {
        var btn = new Button
        {
            Content = text,
            Height = height,
            FontFamily = AppFont,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(75, 255, 255, 255)),
            Cursor = System.Windows.Input.Cursors.Hand,
            Padding = new Thickness(14, 0, 14, 0),
            Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(79, 124, 255),
                BlurRadius = 18,
                ShadowDepth = 3,
                Opacity = 0.5
            },
            Template = BuildRoundedButtonTemplate(
                new CornerRadius(11),
                MakePrimaryGradient(),
                MakePrimaryHoverGradient(),
                new SolidColorBrush(Color.FromRgb(59, 92, 246)))
        };
        return btn;
    }

    public static Button MakeSecondaryButton(string text, double height = 34)
    {
        return new Button
        {
            Content = text,
            Height = height,
            FontFamily = AppFont,
            FontSize = 12.2,
            FontWeight = FontWeights.Medium,
            Foreground = new SolidColorBrush(TextPrimary),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 148, 169, 255)),
            Cursor = System.Windows.Input.Cursors.Hand,
            Padding = new Thickness(10, 0, 10, 0),
            Template = BuildRoundedButtonTemplate(
                new CornerRadius(10),
                MakeSecondaryBg(),
                new SolidColorBrush(Color.FromArgb(230, 48, 64, 114)),
                new SolidColorBrush(Color.FromArgb(220, 26, 36, 70)))
        };
    }

    public static Button MakeGhostButton(string text, double height = 30)
    {
        return new Button
        {
            Content = text,
            Height = height,
            FontFamily = AppFont,
            FontSize = 11.8,
            FontWeight = FontWeights.Medium,
            Foreground = new SolidColorBrush(TextMuted),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(45, 148, 169, 255)),
            Cursor = System.Windows.Input.Cursors.Hand,
            Padding = new Thickness(10, 0, 10, 0),
            Template = BuildRoundedButtonTemplate(
                new CornerRadius(9),
                Brushes.Transparent,
                new SolidColorBrush(Color.FromArgb(48, 148, 169, 255)),
                new SolidColorBrush(Color.FromArgb(72, 148, 169, 255)))
        };
    }

    public static void ApplyPrimaryOrDanger(Button btn, bool isDanger)
    {
        btn.Template = BuildRoundedButtonTemplate(
            new CornerRadius(11),
            isDanger ? MakeDangerGradient() : MakePrimaryGradient(),
            isDanger ? MakeDangerGradient() : MakePrimaryHoverGradient(),
            isDanger ? MakeDangerGradient() : new SolidColorBrush(Color.FromRgb(59, 92, 246)));
    }

    public static PasswordBox MakePasswordBox()
    {
        return new PasswordBox
        {
            Height = 34,
            FontFamily = AppFont,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(TextPrimary),
            CaretBrush = new SolidColorBrush(AccentCyan),
            Background = new SolidColorBrush(Color.FromRgb(7, 11, 24)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 148, 169, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 4),
            VerticalContentAlignment = VerticalAlignment.Center
        };
    }

    public static CheckBox MakeDarkCheckBox(string label)
    {
        var template = new ControlTemplate(typeof(CheckBox));
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        panel.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

        var box = new FrameworkElementFactory(typeof(Border), "chkBox");
        box.SetValue(Border.WidthProperty, 17.0);
        box.SetValue(Border.HeightProperty, 17.0);
        box.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        box.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(10, 15, 32)));
        box.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(120, 148, 169, 255)));
        box.SetValue(Border.BorderThicknessProperty, new Thickness(1.2));
        box.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

        var mark = new FrameworkElementFactory(typeof(TextBlock), "chkMark");
        mark.SetValue(TextBlock.TextProperty, "✓");
        mark.SetValue(TextBlock.FontSizeProperty, 11.0);
        mark.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
        mark.SetValue(TextBlock.ForegroundProperty, Brushes.White);
        mark.SetValue(FrameworkElement.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        mark.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        mark.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        box.AppendChild(mark);

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 0, 0, 0));
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

        panel.AppendChild(box);
        panel.AppendChild(content);
        template.VisualTree = panel;

        var checkedTrig = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        checkedTrig.Setters.Add(new Setter(Border.BackgroundProperty, MakePrimaryGradient(), "chkBox"));
        checkedTrig.Setters.Add(new Setter(Border.BorderBrushProperty, new SolidColorBrush(AccentCyan), "chkBox"));
        checkedTrig.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "chkMark"));
        template.Triggers.Add(checkedTrig);

        return new CheckBox
        {
            Content = label,
            FontFamily = AppFont,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(TextPrimary),
            Cursor = System.Windows.Input.Cursors.Hand,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 2),
            Template = template
        };
    }

    public static Style MakeDarkScrollBarStyle()
    {
        const string xaml = """
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                   xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                   TargetType="ScrollBar">
              <Setter Property="Width" Value="6"/>
              <Setter Property="MinWidth" Value="6"/>
              <Setter Property="MaxWidth" Value="6"/>
              <Setter Property="HorizontalAlignment" Value="Right"/>
              <Setter Property="Margin" Value="0,10,6,10"/>
              <Setter Property="Background" Value="Transparent"/>
              <Setter Property="Template">
                <Setter.Value>
                  <ControlTemplate TargetType="ScrollBar">
                    <Grid Width="6" Background="Transparent">
                      <Track x:Name="PART_Track" IsDirectionReversed="true" Width="6">
                        <Track.DecreaseRepeatButton>
                          <RepeatButton Opacity="0" Focusable="False" Command="ScrollBar.PageUpCommand"/>
                        </Track.DecreaseRepeatButton>
                        <Track.Thumb>
                          <Thumb Width="6">
                            <Thumb.Template>
                              <ControlTemplate TargetType="Thumb">
                                <Border x:Name="thumbBd" Width="6" CornerRadius="3" Background="#88708AE0"/>
                                <ControlTemplate.Triggers>
                                  <Trigger Property="IsMouseOver" Value="True">
                                    <Setter TargetName="thumbBd" Property="Background" Value="#DD60A5FA"/>
                                  </Trigger>
                                </ControlTemplate.Triggers>
                              </ControlTemplate>
                            </Thumb.Template>
                          </Thumb>
                        </Track.Thumb>
                        <Track.IncreaseRepeatButton>
                          <RepeatButton Opacity="0" Focusable="False" Command="ScrollBar.PageDownCommand"/>
                        </Track.IncreaseRepeatButton>
                      </Track>
                    </Grid>
                  </ControlTemplate>
                </Setter.Value>
              </Setter>
            </Style>
            """;
        return (Style)System.Windows.Markup.XamlReader.Parse(xaml);
    }

    public static System.Windows.Controls.ComboBox MakeDarkComboBox()
    {
        const string xaml = """
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                   xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                   TargetType="ComboBox">
              <Setter Property="Foreground" Value="#EEF2FF"/>
              <Setter Property="Background" Value="#070B18"/>
              <Setter Property="BorderBrush" Value="#5594A9FF"/>
              <Setter Property="BorderThickness" Value="1"/>
              <Setter Property="Height" Value="34"/>
              <Setter Property="Padding" Value="10,0,28,0"/>
              <Setter Property="Template">
                <Setter.Value>
                  <ControlTemplate TargetType="ComboBox">
                    <Grid>
                      <ToggleButton x:Name="toggle" Focusable="False" ClickMode="Press"
                                    IsChecked="{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}">
                        <ToggleButton.Template>
                          <ControlTemplate TargetType="ToggleButton">
                            <Border x:Name="bd" Background="#070B18" BorderBrush="#5594A9FF" BorderThickness="1" CornerRadius="9">
                              <Grid>
                                <Grid.ColumnDefinitions>
                                  <ColumnDefinition Width="*"/>
                                  <ColumnDefinition Width="26"/>
                                </Grid.ColumnDefinitions>
                                <TextBlock Grid.Column="1" Text="▾" Foreground="#98A6C7" FontSize="11"
                                           HorizontalAlignment="Center" VerticalAlignment="Center"/>
                              </Grid>
                            </Border>
                            <ControlTemplate.Triggers>
                              <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="bd" Property="BorderBrush" Value="#997FA2FF"/>
                              </Trigger>
                            </ControlTemplate.Triggers>
                          </ControlTemplate>
                        </ToggleButton.Template>
                      </ToggleButton>
                      <ContentPresenter IsHitTestVisible="False" Content="{TemplateBinding SelectionBoxItem}"
                                        ContentTemplate="{TemplateBinding SelectionBoxItemTemplate}"
                                        ContentStringFormat="{TemplateBinding SelectionBoxItemStringFormat}"
                                        Margin="10,0,26,0" VerticalAlignment="Center" HorizontalAlignment="Left"/>
                      <Popup x:Name="Popup" Placement="Bottom" IsOpen="{TemplateBinding IsDropDownOpen}"
                             AllowsTransparency="True" Focusable="False" PopupAnimation="Fade">
                        <Border Margin="0,4,0,0" CornerRadius="10" Background="#121A34"
                                BorderBrush="#7794A9FF" BorderThickness="1"
                                MinWidth="{TemplateBinding ActualWidth}" MaxHeight="220">
                          <ScrollViewer SnapsToDevicePixels="True">
                            <StackPanel IsItemsHost="True"/>
                          </ScrollViewer>
                        </Border>
                      </Popup>
                    </Grid>
                  </ControlTemplate>
                </Setter.Value>
              </Setter>
              <Setter Property="ItemContainerStyle">
                <Setter.Value>
                  <Style TargetType="ComboBoxItem">
                    <Setter Property="Foreground" Value="#EEF2FF"/>
                    <Setter Property="Padding" Value="10,7"/>
                    <Setter Property="Cursor" Value="Hand"/>
                    <Setter Property="Template">
                      <Setter.Value>
                        <ControlTemplate TargetType="ComboBoxItem">
                          <Border x:Name="itemBd" Background="Transparent" Padding="{TemplateBinding Padding}" CornerRadius="6" Margin="4,1">
                            <ContentPresenter/>
                          </Border>
                          <ControlTemplate.Triggers>
                            <Trigger Property="IsHighlighted" Value="True">
                              <Setter TargetName="itemBd" Property="Background" Value="#444F7CFF"/>
                            </Trigger>
                            <Trigger Property="IsSelected" Value="True">
                              <Setter TargetName="itemBd" Property="Background" Value="#664F7CFF"/>
                            </Trigger>
                          </ControlTemplate.Triggers>
                        </ControlTemplate>
                      </Setter.Value>
                    </Setter>
                  </Style>
                </Setter.Value>
              </Setter>
            </Style>
            """;
        var cb = new System.Windows.Controls.ComboBox
        {
            FontFamily = AppFont,
            FontSize = 12.2,
            DisplayMemberPath = "Label",
            SelectedValuePath = "Id",
            Style = (Style)System.Windows.Markup.XamlReader.Parse(xaml)
        };
        return cb;
    }

    public static Border MakeMeter(out Border fillBar, Color startColor, Color endColor)
    {
        fillBar = new Border
        {
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Height = 6,
            Width = 0,
            CornerRadius = new CornerRadius(3),
            Background = new LinearGradientBrush(startColor, endColor, new Point(0, 0), new Point(1, 0))
        };
        return new Border
        {
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromRgb(6, 10, 22)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(52, 148, 169, 255)),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = fillBar
        };
    }

    private static ControlTemplate BuildRoundedButtonTemplate(
        CornerRadius radius,
        Brush normalBg,
        Brush hoverBg,
        Brush pressedBg)
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border), "bd");
        border.SetValue(Border.CornerRadiusProperty, radius);
        border.SetValue(Border.BackgroundProperty, normalBg);
        border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        template.VisualTree = border;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, hoverBg, "bd"));
        template.Triggers.Add(hover);

        var pressed = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, pressedBg, "bd"));
        template.Triggers.Add(pressed);

        return template;
    }
}
