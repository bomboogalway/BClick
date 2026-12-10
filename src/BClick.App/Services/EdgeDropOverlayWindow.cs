using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BClick.Core.Models;

namespace BClick.App.Services;

/// <summary>
/// A thin, translucent topmost edge drop-zone overlay that appears along a screen edge
/// when the user drags files toward a neighboring connected PC, enabling seamless
/// drag-and-drop file transfer over the LAN.
/// </summary>
public sealed class EdgeDropOverlayWindow : Window
{
    private readonly TextBlock _label;
    private string? _targetPeerId;
    private string? _targetPeerName;

    public event Action<string, string[]>? FilesDroppedForPeer;

    public EdgeDropOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(230, 30, 32, 34));
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        AllowDrop = true;
        ResizeMode = ResizeMode.NoResize;

        var appFont = System.Windows.Application.Current?.TryFindResource("AppFont") as System.Windows.Media.FontFamily;
        _label = new TextBlock
        {
            FontFamily = appFont ?? new System.Windows.Media.FontFamily("Segoe UI"),
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 87, 51)),
            FontWeight = FontWeights.Bold,
            FontSize = 12,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(6)
        };

        var border = new Border
        {
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 87, 51)),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(12),
            Child = _label
        };

        Content = border;

        DragEnter += OnDragOverOrEnter;
        DragOver += OnDragOverOrEnter;
        DragLeave += (_, _) => HideOverlay();
        Drop += OnFilesDrop;
    }

    public void ShowAtEdge(ScreenEdge edge, string peerId, string peerName)
    {
        _targetPeerId = peerId;
        _targetPeerName = peerName;

        double screenW = SystemParameters.PrimaryScreenWidth;
        double screenH = SystemParameters.PrimaryScreenHeight;
        const double stripThickness = 44;

        switch (edge)
        {
            case ScreenEdge.Left:
                Left = 0;
                Top = screenH * 0.2;
                Width = stripThickness;
                Height = screenH * 0.6;
                _label.Text = $"Drop\n→\n{peerName}";
                break;
            case ScreenEdge.Right:
                Left = screenW - stripThickness;
                Top = screenH * 0.2;
                Width = stripThickness;
                Height = screenH * 0.6;
                _label.Text = $"Drop\n→\n{peerName}";
                break;
            case ScreenEdge.Top:
                Left = screenW * 0.25;
                Top = 0;
                Width = screenW * 0.5;
                Height = stripThickness;
                _label.Text = $"Drop files to send to {peerName}";
                break;
            case ScreenEdge.Bottom:
                Left = screenW * 0.25;
                Top = screenH - stripThickness;
                Width = screenW * 0.5;
                Height = stripThickness;
                _label.Text = $"Drop files to send to {peerName}";
                break;
            default:
                return;
        }

        if (!IsVisible)
            Show();
    }

    public void HideOverlay()
    {
        if (IsVisible)
            Hide();
    }

    private void OnDragOverOrEnter(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
            e.Handled = true;
        }
    }

    private void OnFilesDrop(object sender, System.Windows.DragEventArgs e)
    {
        HideOverlay();
        if (_targetPeerId is null) return;

        if (e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop))
        {
            if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                FilesDroppedForPeer?.Invoke(_targetPeerId, files);
            }
        }
        e.Handled = true;
    }
}
