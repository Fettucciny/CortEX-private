using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Views.Settings;

/// Gaussian blur of whatever is behind the element (lock-screen cover wall). Amount is animatable.
public sealed partial class BackdropBlurBrush : XamlCompositionBrushBase
{
    private CompositionEffectBrush? _brush;
    private float _amount = 30;

    public float Amount
    {
        get => _amount;
        set
        {
            _amount = value;
            try { _brush?.Properties.InsertScalar("Blur.BlurAmount", value); } catch { }
        }
    }

    protected override void OnConnected()
    {
        if (CompositionBrush is not null) return;
        try
        {
            var compositor = CompositionTarget.GetCompositorForCurrentThread();
            var effect = new GaussianBlurEffect
            {
                Name = "Blur",
                BlurAmount = _amount,
                BorderMode = EffectBorderMode.Hard,
                Optimization = EffectOptimization.Balanced,
                Source = new CompositionEffectSourceParameter("backdrop"),
            };
            var factory = compositor.CreateEffectFactory(effect, ["Blur.BlurAmount"]);
            _brush = factory.CreateBrush();
            _brush.SetSourceParameter("backdrop", compositor.CreateBackdropBrush());
            CompositionBrush = _brush;
        }
        catch
        {
            CompositionBrush = null; // falls back to FallbackColor
        }
    }

    protected override void OnDisconnected()
    {
        _brush?.Dispose();
        _brush = null;
        CompositionBrush = null;
    }

    /// Animate the blur to `to` over `duration` (ease-out).
    public void AnimateTo(float to, TimeSpan duration)
    {
        _amount = to;
        if (_brush is null) return;
        try
        {
            var c = _brush.Compositor;
            var anim = c.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(1f, to, c.CreateCubicBezierEasingFunction(new(0.0f, 0.0f), new(0.58f, 1.0f)));
            anim.Duration = duration;
            _brush.StartAnimation("Blur.BlurAmount", anim);
        }
        catch { }
    }
}
