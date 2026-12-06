using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace SweetFtp.App.Views;

/// <summary>A thin draggable bar used to resize the panes. Raises <see cref="DragDelta"/> with the pointer movement in pixels.</summary>
public sealed partial class Splitter : Grid
{
    private readonly Rectangle _grip;
    private bool _dragging;
    private double _last;

    public Splitter()
    {
        Background = new SolidColorBrush(Colors.Transparent);
        _grip = new Rectangle
        {
            RadiusX = 2,
            RadiusY = 2,
            Opacity = 0,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Children.Add(_grip);
        Loaded += (_, _) => ApplyOrientation();

        PointerEntered += (_, _) => _grip.Opacity = 0.8;
        PointerExited += (_, _) =>
        {
            if (!_dragging)
            {
                _grip.Opacity = 0;
            }
        };
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += (_, _) => EndDrag();
    }

    public Orientation Orientation { get; set; } = Orientation.Vertical;

    public event EventHandler<double>? DragDelta;

    public event EventHandler? DragCompleted;

    private void ApplyOrientation()
    {
        var vertical = Orientation == Orientation.Vertical;
        _grip.Width = vertical ? 4 : 48;
        _grip.Height = vertical ? 48 : 4;
        _grip.Fill = Application.Current.Resources["SweetAccentBrush"] as Brush;
        ProtectedCursor = InputSystemCursor.Create(vertical ? InputSystemCursorShape.SizeWestEast : InputSystemCursorShape.SizeNorthSouth);
    }

    private double Position(PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(XamlRoot?.Content).Position;
        return Orientation == Orientation.Vertical ? point.X : point.Y;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _dragging = CapturePointer(e.Pointer);
        _last = Position(e);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        var position = Position(e);
        var delta = position - _last;
        if (Math.Abs(delta) >= 1)
        {
            _last = position;
            DragDelta?.Invoke(this, delta);
        }

        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        ReleasePointerCapture(e.Pointer);
        EndDrag();
        e.Handled = true;
    }

    private void EndDrag()
    {
        if (_dragging)
        {
            _dragging = false;
            _grip.Opacity = 0;
            DragCompleted?.Invoke(this, EventArgs.Empty);
        }
    }
}
