using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Odradek.App;

/// <summary>
/// Visualizador das capturas das candidaturas: abre ajustada à janela, com zoom (Ctrl + roda do mouse, botões ou teclas + e −) e arrastar para
/// mover. As capturas são da página inteira, então numa miniatura o texto fica ilegível.
/// </summary>
internal sealed class ImageViewerWindow : Window
{
    private const double MinZoom = 0.1, MaxZoom = 4, Step = 1.25;

    private readonly Bitmap _bitmap;
    private readonly string _path;
    private readonly Image _image;
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _zoomText = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 48, TextAlignment = TextAlignment.Center };
    private double _zoom = 1;
    private Point? _dragFrom;
    private Vector _dragOffset;

    private ImageViewerWindow(string path, string title)
    {
        _path = path;
        using (var stream = File.OpenRead(path)) _bitmap = new Bitmap(stream);
        Title = $"Odradek: {title}";
        Width = 1100;
        Height = 820;
        MinWidth = 480;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _image = new Image { Source = _bitmap, Stretch = Stretch.Fill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
        RenderOptions.SetBitmapInterpolationMode(_image, Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);
        _scroll = new ScrollViewer
        {
            Content = _image, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Cursor = new Cursor(StandardCursorType.Hand),
        };
        // Ctrl + roda = zoom em volta do ponteiro; a roda sozinha rola como sempre.
        _scroll.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            ZoomAt(e.Delta.Y > 0 ? _zoom * Step : _zoom / Step, e.GetPosition(_scroll));
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        // Arrastar com o botão esquerdo move a imagem.
        _scroll.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_scroll).Properties.IsLeftButtonPressed) return;
            _dragFrom = e.GetPosition(_scroll);
            _dragOffset = _scroll.Offset;
            _scroll.Cursor = new Cursor(StandardCursorType.SizeAll);
            e.Pointer.Capture(_scroll);
        };
        _scroll.PointerMoved += (_, e) =>
        {
            if (_dragFrom is not { } from) return;
            var now = e.GetPosition(_scroll);
            _scroll.Offset = new Vector(_dragOffset.X - (now.X - from.X), _dragOffset.Y - (now.Y - from.Y));
        };
        _scroll.PointerReleased += (_, e) =>
        {
            _dragFrom = null;
            _scroll.Cursor = new Cursor(StandardCursorType.Hand);
            e.Pointer.Capture(null);
        };

        Button Tool(string text, string tip, Action click)
        {
            var button = new Button { Content = text, MinWidth = 36, HorizontalContentAlignment = HorizontalAlignment.Center };
            ToolTip.SetTip(button, tip);
            button.Click += (_, _) => click();
            return button;
        }
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(12, 8),
            Children =
            {
                Tool("−", "Diminuir (Ctrl + roda ou −)", () => ZoomAt(_zoom / Step, Center())),
                _zoomText,
                Tool("+", "Aumentar (Ctrl + roda ou +)", () => ZoomAt(_zoom * Step, Center())),
                Tool("100%", "Tamanho real (1)", () => ZoomAt(1, Center())),
                Tool("Ajustar à janela", "Mostrar a página inteira na largura da janela (0)", Fit),
                Tool("Abrir no Windows", "Abrir no visualizador de imagens do Windows", OpenExternally),
                new TextBlock { Text = "Arraste para mover · Ctrl + roda para zoom", VerticalAlignment = VerticalAlignment.Center, Classes = { "muted" }, Margin = new Thickness(10, 0, 0, 0) },
            },
        };
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(_scroll);
        Content = root;

        KeyDown += (_, e) =>
        {
            switch (e.Key)
            {
                case Key.Add or Key.OemPlus: ZoomAt(_zoom * Step, Center()); break;
                case Key.Subtract or Key.OemMinus: ZoomAt(_zoom / Step, Center()); break;
                case Key.D0 or Key.NumPad0: Fit(); break;
                case Key.D1 or Key.NumPad1: ZoomAt(1, Center()); break;
                case Key.Escape: Close(); break;
            }
        };
        Opened += (_, _) => Fit();
        Closed += (_, _) => _bitmap.Dispose();
    }

    public static ImageViewerWindow? Show(Window? owner, string path, string title)
    {
        if (!File.Exists(path)) return null;
        var viewer = new ImageViewerWindow(path, title);
        if (owner is null) viewer.Show();
        else viewer.Show(owner);
        return viewer;
    }

    /// <summary>Zoom e posição para as capturas de tela de teste.</summary>
    internal void ShowAt(double zoom, Vector offset)
    {
        SetZoom(zoom);
        _scroll.UpdateLayout();
        _scroll.Offset = offset;
    }

    private Point Center() => new(_scroll.Bounds.Width / 2, _scroll.Bounds.Height / 2);

    /// <summary>Página inteira na largura da janela (as capturas são altas: a largura é o que importa para ler).</summary>
    private void Fit()
    {
        var width = Math.Max(100, _scroll.Bounds.Width - 24);
        SetZoom(Math.Clamp(width / _bitmap.Size.Width, MinZoom, 1));
        _scroll.Offset = default;
    }

    /// <summary>Troca o zoom mantendo parado o ponto da imagem que está sob <paramref name="anchor"/> (coordenadas do visor).</summary>
    private void ZoomAt(double zoom, Point anchor)
    {
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        if (Math.Abs(zoom - _zoom) < 0.0001) return;
        var ratio = zoom / _zoom;
        var offset = _scroll.Offset;
        var contentPoint = new Point(offset.X + anchor.X, offset.Y + anchor.Y);
        SetZoom(zoom);
        _scroll.UpdateLayout();
        _scroll.Offset = new Vector(Math.Max(0, contentPoint.X * ratio - anchor.X), Math.Max(0, contentPoint.Y * ratio - anchor.Y));
    }

    private void SetZoom(double zoom)
    {
        _zoom = zoom;
        _image.Width = _bitmap.Size.Width * zoom;
        _image.Height = _bitmap.Size.Height * zoom;
        _zoomText.Text = $"{zoom * 100:0}%";
    }

    private void OpenExternally()
    {
        try { Process.Start(new ProcessStartInfo(_path) { UseShellExecute = true }); }
        catch (Exception ex) { Program.Log("Não foi possível abrir a captura: " + ex.Message); }
    }
}
