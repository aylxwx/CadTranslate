using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace CadTranslate;

internal static class UiTheme
{
    public static readonly FontFamily Font = new("Microsoft YaHei UI");
    public static readonly Brush WindowBackground = FrozenBrush("#F3F6FA");
    public static readonly Brush Surface = FrozenBrush("#FFFFFF");
    public static readonly Brush SurfaceMuted = FrozenBrush("#F8FAFC");
    public static readonly Brush Border = FrozenBrush("#DCE3EE");
    public static readonly Brush BorderStrong = FrozenBrush("#CBD5E1");
    public static readonly Brush TextPrimary = FrozenBrush("#0F172A");
    public static readonly Brush TextSecondary = FrozenBrush("#475569");
    public static readonly Brush TextMuted = FrozenBrush("#64748B");
    public static readonly Brush Accent = FrozenBrush("#1677FF");
    public static readonly Brush AccentHover = FrozenBrush("#0E62DB");
    public static readonly Brush AccentSoft = FrozenBrush("#EAF3FF");
    public static readonly Brush AccentText = FrozenBrush("#1D4ED8");
    public static readonly Brush Danger = FrozenBrush("#DC2626");
    public static readonly Brush DangerSoft = FrozenBrush("#FEF2F2");
    public static readonly Brush DangerBorder = FrozenBrush("#FECACA");
    public static readonly Brush Success = FrozenBrush("#059669");
    public static readonly Brush SuccessSoft = FrozenBrush("#ECFDF5");
    public static readonly Brush Warning = FrozenBrush("#B45309");
    public static readonly Brush WarningSoft = FrozenBrush("#FFFBEB");
    public static readonly Brush WarningBorder = FrozenBrush("#FDE68A");

    private const string SharedStylesXaml = """
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <Style TargetType="Button">
    <Setter Property="FocusVisualStyle" Value="{x:Null}" />
    <Setter Property="FontFamily" Value="Microsoft YaHei UI" />
    <Setter Property="FontSize" Value="13" />
    <Setter Property="Cursor" Value="Hand" />
    <Setter Property="SnapsToDevicePixels" Value="True" />
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="Button">
          <Border x:Name="Bd"
                  Background="{TemplateBinding Background}"
                  BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}"
                  CornerRadius="6"
                  Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="Center"
                              VerticalAlignment="Center"
                              RecognizesAccessKey="True" />
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="Bd" Property="Opacity" Value="0.88" />
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Setter TargetName="Bd" Property="Opacity" Value="0.76" />
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="Bd" Property="Opacity" Value="0.45" />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType="TextBox">
    <Setter Property="FontFamily" Value="Microsoft YaHei UI" />
    <Setter Property="FontSize" Value="13" />
    <Setter Property="Foreground" Value="#0F172A" />
    <Setter Property="Background" Value="#FFFFFF" />
    <Setter Property="BorderBrush" Value="#CBD5E1" />
    <Setter Property="BorderThickness" Value="1" />
    <Setter Property="VerticalContentAlignment" Value="Center" />
    <Setter Property="Padding" Value="9,5,9,5" />
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="TextBox">
          <Border x:Name="Bd"
                  Background="{TemplateBinding Background}"
                  BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}"
                  CornerRadius="6"
                  SnapsToDevicePixels="True">
            <ScrollViewer x:Name="PART_ContentHost"
                          Margin="0"
                          VerticalAlignment="{TemplateBinding VerticalContentAlignment}" />
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsKeyboardFocused" Value="True">
              <Setter TargetName="Bd" Property="BorderBrush" Value="#1677FF" />
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="Bd" Property="Background" Value="#F1F5F9" />
              <Setter Property="Foreground" Value="#94A3B8" />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType="PasswordBox">
    <Setter Property="FontFamily" Value="Microsoft YaHei UI" />
    <Setter Property="FontSize" Value="13" />
    <Setter Property="Foreground" Value="#0F172A" />
    <Setter Property="Background" Value="#FFFFFF" />
    <Setter Property="BorderBrush" Value="#CBD5E1" />
    <Setter Property="BorderThickness" Value="1" />
    <Setter Property="VerticalContentAlignment" Value="Center" />
    <Setter Property="Padding" Value="9,5,9,5" />
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="PasswordBox">
          <Border x:Name="Bd"
                  Background="{TemplateBinding Background}"
                  BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}"
                  CornerRadius="6"
                  SnapsToDevicePixels="True">
            <ScrollViewer x:Name="PART_ContentHost"
                          Margin="0"
                          VerticalAlignment="{TemplateBinding VerticalContentAlignment}" />
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsKeyboardFocused" Value="True">
              <Setter TargetName="Bd" Property="BorderBrush" Value="#1677FF" />
            </Trigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="Bd" Property="Background" Value="#F1F5F9" />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType="CheckBox">
    <Setter Property="FontFamily" Value="Microsoft YaHei UI" />
    <Setter Property="FontSize" Value="13" />
    <Setter Property="Foreground" Value="#0F172A" />
    <Setter Property="VerticalContentAlignment" Value="Center" />
    <Setter Property="Cursor" Value="Hand" />
  </Style>

  <Style TargetType="TabControl">
    <Setter Property="Background" Value="Transparent" />
    <Setter Property="BorderThickness" Value="0" />
    <Setter Property="Padding" Value="0" />
  </Style>

  <Style TargetType="TabItem">
    <Setter Property="FocusVisualStyle" Value="{x:Null}" />
    <Setter Property="Foreground" Value="#475569" />
    <Setter Property="FontSize" Value="13.5" />
    <Setter Property="FontWeight" Value="Medium" />
    <Setter Property="Cursor" Value="Hand" />
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="TabItem">
          <Border x:Name="TabBd"
                  Background="Transparent"
                  BorderBrush="Transparent"
                  BorderThickness="0,0,0,2.5"
                  Padding="16,10,16,10"
                  Margin="0,0,6,0">
            <ContentPresenter ContentSource="Header" HorizontalAlignment="Center" VerticalAlignment="Center" />
          </Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="TabBd" Property="Background" Value="#EEF2F7" />
              <Setter Property="Foreground" Value="#0F172A" />
            </Trigger>
            <Trigger Property="IsSelected" Value="True">
              <Setter TargetName="TabBd" Property="BorderBrush" Value="#1677FF" />
              <Setter TargetName="TabBd" Property="Background" Value="Transparent" />
              <Setter Property="Foreground" Value="#1677FF" />
              <Setter Property="FontWeight" Value="SemiBold" />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType="ProgressBar">
    <Setter Property="Height" Value="8" />
    <Setter Property="Foreground" Value="#1677FF" />
    <Setter Property="Background" Value="#E2E8F0" />
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="ProgressBar">
          <Grid>
            <Border x:Name="PART_Track" Background="{TemplateBinding Background}" CornerRadius="4" />
            <Border x:Name="PART_Indicator"
                    HorizontalAlignment="Left"
                    Background="{TemplateBinding Foreground}"
                    CornerRadius="4" />
          </Grid>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
  </Style>

  <Style TargetType="DataGridColumnHeader">
    <Setter Property="Background" Value="#F8FAFC" />
    <Setter Property="Foreground" Value="#334155" />
    <Setter Property="FontWeight" Value="SemiBold" />
    <Setter Property="FontSize" Value="12.5" />
    <Setter Property="Padding" Value="10,8,10,8" />
    <Setter Property="BorderBrush" Value="#E2E8F0" />
    <Setter Property="BorderThickness" Value="0,0,0,1" />
    <Setter Property="HorizontalContentAlignment" Value="Left" />
  </Style>

  <Style TargetType="DataGridRow">
    <Setter Property="Background" Value="#FFFFFF" />
    <Setter Property="BorderThickness" Value="0" />
    <Style.Triggers>
      <Trigger Property="IsMouseOver" Value="True">
        <Setter Property="Background" Value="#F1F5F9" />
      </Trigger>
      <Trigger Property="IsSelected" Value="True">
        <Setter Property="Background" Value="#EAF3FF" />
        <Setter Property="Foreground" Value="#0F172A" />
      </Trigger>
    </Style.Triggers>
  </Style>

  <Style TargetType="DataGridCell">
    <Setter Property="Padding" Value="8,4,8,4" />
    <Setter Property="BorderThickness" Value="0" />
    <Setter Property="FocusVisualStyle" Value="{x:Null}" />
    <Setter Property="Template">
      <Setter.Value>
        <ControlTemplate TargetType="DataGridCell">
          <Border Background="{TemplateBinding Background}" Padding="{TemplateBinding Padding}">
            <ContentPresenter VerticalAlignment="Center" />
          </Border>
        </ControlTemplate>
      </Setter.Value>
    </Setter>
    <Style.Triggers>
      <Trigger Property="IsSelected" Value="True">
        <Setter Property="Background" Value="Transparent" />
        <Setter Property="Foreground" Value="#0F172A" />
      </Trigger>
    </Style.Triggers>
  </Style>
</ResourceDictionary>
""";

    public static void ApplyWindow(Window window)
    {
        window.FontFamily = Font;
        window.FontSize = 13;
        window.Foreground = TextPrimary;
        window.Background = WindowBackground;
        window.SnapsToDevicePixels = true;
        window.UseLayoutRounding = true;
        try
        {
            if (XamlReader.Parse(SharedStylesXaml) is ResourceDictionary dict)
            {
                window.Resources.MergedDictionaries.Add(dict);
            }
        }
        catch
        {
            // Fallback gracefully to default WPF styling if XAML parsing fails.
        }
    }

    public static Border Card(UIElement child, Thickness? padding = null)
    {
        return new Border
        {
            Background = Surface,
            BorderBrush = Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = padding ?? new Thickness(16),
            Child = child
        };
    }

    public static Button Button(string text, RoutedEventHandler handler, ButtonKind kind = ButtonKind.Secondary, double minWidth = 84)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = minWidth,
            Height = 34,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(8, 0, 0, 0),
            FontWeight = FontWeights.Medium
        };
        button.Click += handler;
        ApplyButtonKind(button, kind);
        return button;
    }

    public static Button ChipButton(string text, RoutedEventHandler handler, bool active = false)
    {
        var button = new Button
        {
            Content = text,
            Height = 28,
            Padding = new Thickness(11, 0, 11, 0),
            Margin = new Thickness(0, 0, 6, 6),
            FontSize = 12,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal
        };
        button.Click += handler;
        SetChipState(button, active);
        return button;
    }

    public static void SetChipState(Button button, bool active)
    {
        button.Background = active ? AccentSoft : Surface;
        button.Foreground = active ? AccentText : TextSecondary;
        button.BorderBrush = active ? Accent : BorderStrong;
        button.BorderThickness = new Thickness(1);
        button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    public static void ApplyButtonKind(Button button, ButtonKind kind)
    {
        switch (kind)
        {
            case ButtonKind.Primary:
                button.Background = Accent;
                button.Foreground = Brushes.White;
                button.BorderBrush = Accent;
                button.IsDefault = true;
                break;
            case ButtonKind.Danger:
                button.Background = DangerSoft;
                button.Foreground = Danger;
                button.BorderBrush = DangerBorder;
                break;
            case ButtonKind.Ghost:
                button.Background = Brushes.Transparent;
                button.Foreground = TextSecondary;
                button.BorderBrush = Brushes.Transparent;
                break;
            default:
                button.Background = Surface;
                button.Foreground = TextPrimary;
                button.BorderBrush = BorderStrong;
                break;
        }
        button.BorderThickness = new Thickness(1);
    }

    public static Border Badge(string text, StatusKind kind = StatusKind.Info)
    {
        var (fg, bg) = ResolveStatusColors(kind);
        return new Border
        {
            Background = bg,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(9, 3, 9, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = fg
            }
        };
    }

    public static Border MetricTile(string label, out TextBlock valueText, StatusKind kind = StatusKind.Neutral)
    {
        var (fg, bg) = ResolveStatusColors(kind);
        valueText = new TextBlock
        {
            Text = "0",
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Foreground = fg,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        panel.Children.Add(valueText);
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = TextMuted,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0)
        });
        return new Border
        {
            Background = bg,
            BorderBrush = Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 7),
            Child = panel
        };
    }

    public static TextBlock Heading(string text, double size = 18) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = FontWeights.SemiBold,
        Foreground = TextPrimary
    };

    public static TextBlock Caption(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = TextSecondary,
        TextWrapping = TextWrapping.Wrap
    };

    public static (Brush Foreground, Brush Background) ResolveStatusColors(StatusKind kind) => kind switch
    {
        StatusKind.Success => (Success, SuccessSoft),
        StatusKind.Warning => (Warning, WarningSoft),
        StatusKind.Error => (Danger, DangerSoft),
        StatusKind.Info => (AccentText, AccentSoft),
        _ => (TextPrimary, SurfaceMuted)
    };

    private static SolidColorBrush FrozenBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

internal enum ButtonKind { Primary, Secondary, Danger, Ghost }
internal enum StatusKind { Neutral, Info, Success, Warning, Error }
