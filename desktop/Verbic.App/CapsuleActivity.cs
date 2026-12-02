using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Verbic;

// Decorative activity marks on the obsidian glass capsule. A fixed phase gives reduced-motion
// users and offscreen previews a crisp static mark without moving or blinking the status text.
internal sealed class CapsuleActivity : Control
{
    static readonly IBrush JadeDotBrush = new SolidColorBrush(Color.Parse("#2DD4BF"));
    public bool Dots { get; set; }
    double phase = .35;
    internal void SetPhase(double value) { phase = value; InvalidateVisual(); }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Dots)
        {
            for (int i = 0; i < 3; i++)
                using (context.PushOpacity(.45 + .45 * Math.Sin(phase * Math.PI * 2 - i * .55)))
                    context.DrawEllipse(JadeDotBrush, null, new Point(4 + i * 6, Bounds.Height / 2), 1.8, 1.8);
            return;
        }
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, .5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, .5, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.Parse("#00FFFFFF"), 0),
                new GradientStop(Colors.White, .28),
                new GradientStop(Color.Parse("#2DD4BF"), .72),
                new GradientStop(Color.Parse("#002DD4BF"), 1),
            ],
        };
        for (int strand = 0; strand < 2; strand++)
        {
            var geometry = new StreamGeometry();
            using (var path = geometry.Open())
            {
                for (int i = 0; i <= 32; i++)
                {
                    double t = i / 32.0;
                    var point = new Point(t * Bounds.Width, Bounds.Height / 2 + Math.Sin(t * Math.PI) * Math.Sin(t * Math.PI * 2 - phase * Math.PI * 2 + strand * .8) * (3 - strand));
                    if (i == 0) path.BeginFigure(point, false); else path.LineTo(point);
                }
                path.EndFigure(false);
            }
            using (context.PushOpacity(strand == 0 ? .24 : .14)) context.DrawGeometry(null, new Pen(brush, 5), geometry);
            using (context.PushOpacity(strand == 0 ? .95 : .55)) context.DrawGeometry(null, new Pen(brush, 1.35), geometry);
        }
    }
}
