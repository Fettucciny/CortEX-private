using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace CortEX.Services.AppShell;

/// Mica that follows the app's own theme (`appTheme`) instead of Windows' light/dark setting. The stock
/// MicaBackdrop stays light when Windows is light, which put the dark theme's white text on a light grey.
public sealed partial class ThemedMicaBackdrop : SystemBackdrop
{
    private static readonly List<ThemedMicaBackdrop> Live = [];
    private MicaController? _controller;
    private SystemBackdropConfiguration? _config;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        if (!MicaController.IsSupported()) return;
        _config = new SystemBackdropConfiguration { IsInputActive = true, Theme = CurrentTheme() };
        _controller = new MicaController();
        _controller.SetSystemBackdropConfiguration(_config);
        _controller.AddSystemBackdropTarget(connectedTarget);
        Live.Add(this);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        Live.Remove(this);
        _controller?.RemoveSystemBackdropTarget(disconnectedTarget);
        _controller?.Dispose();
        _controller = null;
        _config = null;
        base.OnTargetDisconnected(disconnectedTarget);
    }

    private static SystemBackdropTheme CurrentTheme() => ThemeManager.Requested switch
    {
        ElementTheme.Dark => SystemBackdropTheme.Dark,
        ElementTheme.Light => SystemBackdropTheme.Light,
        _ => SystemBackdropTheme.Default,
    };

    /// Called when `appTheme` changes.
    public static void UpdateAll()
    {
        foreach (var b in Live)
            if (b._config is { } c) c.Theme = CurrentTheme();
    }
}
