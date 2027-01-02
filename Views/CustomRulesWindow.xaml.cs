using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;
using WinUIEx;
using XrayUI.Helpers;
using XrayUI.Models;

namespace XrayUI.Views
{
    public sealed partial class CustomRulesWindow
    {
        private readonly Window _owner;

        public CustomRulesViewModel ViewModel { get; }

        public CustomRulesWindow(Window owner, CustomRulesViewModel viewModel)
        {
            ViewModel = viewModel;
            this.InitializeComponent();
            _owner = owner;

            this.SetWindowSize(620, 520);
            AppWindow.Title = L.CustomRules_Title;
            AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "icons", "output.ico"));
            ThemeHelper.FollowAppTheme(this, WindowRoot);
            SystemBackdrop = new MicaBackdrop();

            ToolTipService.SetToolTip(OpenAdvancedEditorButton, L.CustomRules_AdvancedEditorTooltip);
            ToolTipService.SetToolTip(TunQuicRow, L.CustomRules_TunQuicTooltip);
            AutomationProperties.SetName(TunQuicSwitch, L.CustomRules_TunQuicAutomationName);

            this.ShowAsOwnedModal(owner);

            ViewModel.GetXamlRoot         = () => Content?.XamlRoot;
            ViewModel.ShowRuleDialogAsync = ShowRuleDialogAsync;
            ViewModel.CloseRequested     += OnCloseRequested;

            _ = ViewModel.LoadAsync();

            this.Closed    += OnClosed;
            this.Activated += OnWindowActivated;
        }

        private void OnClosed(object sender, WindowEventArgs args)
        {
            this.Activated           -= OnWindowActivated;
            ViewModel.CloseRequested -= OnCloseRequested;
            _owner.Activate();
        }

        /// <summary>Picks up edits made to settings.json outside the app, such as in the advanced
        /// editor.</summary>
        private async void OnWindowActivated(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) return;

            try
            {
                await ViewModel.LoadAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CustomRulesWindow] Refresh on activation failed: {ex.Message}");
            }
        }

        private void OnCloseRequested(object? sender, EventArgs e) => Close();

        // A rule that is switched off shows dimmed and struck out.
        public static double RuleOpacity(bool isOn) => isOn ? 1 : 0.5;

        public static TextDecorations RuleDecorations(bool isOn) =>
            isOn ? TextDecorations.None : TextDecorations.Strikethrough;

        private async Task<CustomRoutingRule?> ShowRuleDialogAsync(CustomRoutingRule? existing)
        {
            var dialog = new AddRuleDialog(AppWindow.Id, existing) { XamlRoot = Content.XamlRoot };
            return await dialog.ShowAsync() == ContentDialogResult.Primary ? dialog.Result : null;
        }

        private void EditRuleButton_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement element)
                ToolTipService.SetToolTip(element, L.CustomRules_EditRowTooltip);
        }

        private void DeleteRuleButton_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement element)
                ToolTipService.SetToolTip(element, L.CustomRules_DeleteRowTooltip);
        }

        private void EditRuleButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: CustomRoutingRule rule })
                ViewModel.EditRuleCommand.Execute(rule);
        }

        private void DeleteRuleButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: CustomRoutingRule rule })
                ViewModel.DeleteRuleCommand.Execute(rule);
        }

    }
}
