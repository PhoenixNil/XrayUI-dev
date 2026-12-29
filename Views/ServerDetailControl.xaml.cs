using System;
using Microsoft.UI.Xaml.Automation;
using Windows.System;
using XrayUI.Helpers;

namespace XrayUI.Views
{
    public sealed partial class ServerDetailControl
    {
        public ServerDetailViewModel ViewModel { get; set; } = null!;

        // The three AI service Borders share one Loaded handler. Without the guard each would add
        // AIShadowCastGrid to all three shadows again, which is wasted compositor work.
        private bool _shadowsWired;

        public ServerDetailControl()
        {
            this.InitializeComponent();
            ApplyLocalizedAttachedProperties();
        }

        private void ApplyLocalizedAttachedProperties()
        {
            static void SetTooltipAndName(FrameworkElement element, string text)
            {
                ToolTipService.SetToolTip(element, text);
                AutomationProperties.SetName(element, text);
            }

            SetTooltipAndName(OpenAiLinkButton,    Loc.Format("ServerDetail_OpenInBrowser", "OpenAI"));
            SetTooltipAndName(ClaudeLinkButton,    Loc.Format("ServerDetail_OpenInBrowser", "Claude"));
            SetTooltipAndName(GeminiLinkButton,    Loc.Format("ServerDetail_OpenInBrowser", "Gemini"));
            ToolTipService.SetToolTip(RetestLatencyButton,  L.ServerDetail_RetestLatency);
            SetTooltipAndName(CopyShareLinkButton, L.ServerDetail_CopyShareLink);
        }

        // The group subtitle is ~19px tall; hidden, it would leave that much dead space at the bottom
        // of the pane, so the gap above the AI section absorbs it. The 16px is hand-tuned on purpose.
        public static Thickness AiSectionMargin(Visibility groupVisibility)
            => groupVisibility == Visibility.Visible
                ? new Thickness(0)
                : new Thickness(0, 16, 0, 0);

        private void ShadowRect_Loaded(object sender, RoutedEventArgs e)
        {
            if (_shadowsWired) return;
            _shadowsWired = true;
            Shadow1.Receivers.Add(AIShadowCastGrid);
            Shadow2.Receivers.Add(AIShadowCastGrid);
            Shadow3.Receivers.Add(AIShadowCastGrid);
        }

        private async void AiLinkButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string url } || string.IsNullOrWhiteSpace(url))
                return;

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return;

            await Launcher.LaunchUriAsync(uri);
        }
    }
}
