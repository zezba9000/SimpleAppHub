using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace SimpleAppHub;

// ListBox recycles templates. Clear the old bitmap immediately and only publish an
// asynchronous result if the control still represents the same row.
internal sealed class AppRowIcon : Panel
{
    private readonly PathIcon _placeholder = new()
    {
        Data = Geometry.Parse("M2,3 H22 V21 H2 Z M4,8 V19 H20 V8 Z M4,5 V6 H20 V5 Z"),
        Width = 24, Height = 24, Opacity = 0.45
    };
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private MainWindow? _window;
    private CancellationTokenSource? _pending;
    private Bitmap? _bitmap;

    public AppRowIcon()
    {
        IsHitTestVisible = false;
        Children.Add(_placeholder);
        Children.Add(_image);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as MainWindow;
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _window = null;
        Refresh();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Refresh();
    }

    private async void Refresh()
    {
        _pending?.Cancel();
        _pending = null;
        _image.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
        _placeholder.IsVisible = true;
        if (_window == null || DataContext == null) return;

        using var request = new CancellationTokenSource();
        _pending = request;
        try
        {
            var png = await _window.Icons.GetAsync(DataContext, request.Token);
            if (request.IsCancellationRequested || png == null) return;
            using var stream = new MemoryStream(png, writable: false);
            _image.Source = _bitmap = new Bitmap(stream);
            _placeholder.IsVisible = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Trace.TraceInformation($"App icon unavailable: {ex.Message}"); }
        finally { if (_pending == request) _pending = null; }
    }
}
