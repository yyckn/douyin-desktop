using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace MyDouyin;

// Each player surface owns its controller. Never override the window's shared
// activation state, which still controls the navigation and title bar material.
internal sealed class PlayerMicaBackdrop : SystemBackdrop
{
    private MicaController? controller;
    private SystemBackdropConfiguration? configuration;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        base.OnTargetConnected(target, root);
        if (!MicaController.IsSupported()) return;

        configuration = new SystemBackdropConfiguration
        {
            IsInputActive = true,
            Theme = GetDefaultSystemBackdropConfiguration(target, root).Theme
        };
        controller = new MicaController { Kind = MicaKind.BaseAlt };
        controller.SetSystemBackdropConfiguration(configuration);
        controller.AddSystemBackdropTarget(target);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        base.OnDefaultSystemBackdropConfigurationChanged(target, root);
        if (configuration != null)
            configuration.Theme = GetDefaultSystemBackdropConfiguration(target, root).Theme;
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        controller?.RemoveSystemBackdropTarget(target);
        controller?.Dispose();
        controller = null;
        configuration = null;
        base.OnTargetDisconnected(target);
    }
}
