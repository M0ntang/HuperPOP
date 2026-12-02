using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace HuperPOP.App.Views;

/// <summary>
/// Lightweight ContentControl host exposing the interactive Strip/Canvas Minimap to Windows UI Automation.
/// </summary>
public sealed class MinimapHostControl : ContentControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new MinimapHostAutomationPeer(this);

    private sealed class MinimapHostAutomationPeer : FrameworkElementAutomationPeer
    {
        public MinimapHostAutomationPeer(MinimapHostControl owner) : base(owner) { }
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
        protected override string GetClassNameCore() => nameof(MinimapHostControl);
        protected override bool IsControlElementCore() => true;
    }
}
