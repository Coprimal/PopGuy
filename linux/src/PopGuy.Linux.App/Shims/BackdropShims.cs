// Linux shims: system backdrops. Uno's desktop targets have no acrylic or mica material (and the shared App draws a solid
// theme brush behind every window that has none), so the backdrop types resolve to inert ones here: the controller
// reports "not supported" (the App then keeps the window's solid theme brush) and the backdrops add nothing over it.
// LINUX-PERMANENT: this is the Linux look, not a gap to close.
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Microsoft.UI.Composition.SystemBackdrops
{
    /// <summary>The configuration a controller reads (input active, theme). Held, never applied.</summary>
    internal sealed class SystemBackdropConfiguration
    {
        public bool IsInputActive { get; set; }

        public SystemBackdropTheme Theme { get; set; }

        public bool IsHighContrast { get; set; }
    }

    /// <summary>DesktopAcrylicController: not supported on Linux, so the shared App keeps the solid theme brush.</summary>
    internal sealed class DesktopAcrylicController : IDisposable
    {
        public static bool IsSupported() => false;

        public void SetSystemBackdropConfiguration(SystemBackdropConfiguration configuration)
        {
        }

        public bool AddSystemBackdropTarget(ICompositionSupportsSystemBackdrop target) => false;

        public void RemoveSystemBackdropTarget(ICompositionSupportsSystemBackdrop target)
        {
        }

        public void Dispose()
        {
        }
    }
}

namespace Microsoft.UI.Xaml.Media
{
    /// <summary>DesktopAcrylicBackdrop: no material on Linux; the window keeps its solid theme brush.</summary>
    internal sealed partial class DesktopAcrylicBackdrop : SystemBackdrop
    {
        protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
        {
        }

        protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
        {
        }
    }

    /// <summary>MicaBackdrop: no material on Linux; the window keeps its solid theme brush.</summary>
    internal sealed partial class MicaBackdrop : SystemBackdrop
    {
        // Uno's generated binding metadata names this property on the type, so the shadow declares it.
        public static readonly DependencyProperty KindProperty =
            DependencyProperty.Register(nameof(Kind), typeof(MicaKind), typeof(MicaBackdrop), new PropertyMetadata(MicaKind.Base));

        public MicaKind Kind
        {
            get => (MicaKind)GetValue(KindProperty);
            set => SetValue(KindProperty, value);
        }

        protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
        {
        }

        protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
        {
        }
    }
}
