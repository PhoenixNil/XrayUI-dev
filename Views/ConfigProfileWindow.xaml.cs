using System;
using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using WinUIEx;
using XrayUI.Helpers;

namespace XrayUI.Views
{
    public sealed partial class ConfigProfileWindow
    {
        private readonly Window _owner;

        // Set while the VM's own Close command is closing us, so the Closing handler does not
        // ask about unsaved changes a second time.
        private bool _closeConfirmed;
        private bool _isInitialized;
        private bool _syncingSlot;

        public ConfigProfileViewModel ViewModel { get; }

        public ConfigProfileWindow(Window owner, ConfigProfileViewModel viewModel, bool tunSlot)
        {
            ViewModel = viewModel;
            // The view model owns the initial slot. The picker only requests changes once loaded.
            ViewModel.SetInitialSlot(tunSlot);
            this.InitializeComponent();
            _owner = owner;

            this.SetWindowSize(760, 620);
            AppWindow.Title = L.ConfigProfile_Title;
            AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "icons", "output.ico"));
            ThemeHelper.FollowAppTheme(this, WindowRoot);
            SystemBackdrop = new MicaBackdrop();

            // Set here rather than through x:Uid: the attached-property resw form
            // ("[Using:...]Foo.Bar") does not survive startup in this project.
            ToolTipService.SetToolTip(OpenFolderButton, L.ConfigProfile_OpenFolderTooltip);
            ToolTipService.SetToolTip(PreviewButton, L.ConfigProfile_PreviewTooltip);
            AutomationProperties.SetName(OpenFolderButton, L.ConfigProfile_OpenFolderTooltip);
            AutomationProperties.SetName(PreviewButton, L.ConfigProfile_PreviewTooltip);
            AutomationProperties.SetName(EditorTextBox, L.ConfigProfile_EditorAutomationName);

            ViewModel.GetXamlRoot = () => Content?.XamlRoot;
            ViewModel.CloseRequested += OnCloseRequested;
            ViewModel.FolderOpened += OnFolderOpened;

            WindowRoot.Loaded += OnWindowLoaded;

            this.Closed += OnClosed;
            this.Activated += OnWindowActivated;
            AppWindow.Closing += OnAppWindowClosing;
            this.ShowAsOwnedModal(owner);
        }

        private async void OnWindowLoaded(object sender, RoutedEventArgs args)
        {
            if (_isInitialized) return;
            _isInitialized = true;
            await ViewModel.LoadAsync();
            SyncSlotPicker();
        }

        private async void OnSlotSelectionChanged(object sender, SelectionChangedEventArgs args)
        {
            if (!_isInitialized || _syncingSlot || ViewModel.IsBusy) return;
            await ViewModel.SwitchSlotAsync(SlotPicker.SelectedIndex);
            // Also restores the old selection when the user cancels discarding their edits.
            SyncSlotPicker();
        }

        private void SyncSlotPicker()
        {
            _syncingSlot = true;
            try { SlotPicker.SelectedIndex = ViewModel.SelectedSlotIndex; }
            finally { _syncingSlot = false; }
        }

        /// <summary>
        /// Title-bar close. The prompt about unsaved edits is async, so this cancels the close and
        /// closes for real once the user has answered.
        /// </summary>
        private async void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            if (_closeConfirmed) return;

            args.Cancel = true;

            if (!await ViewModel.ConfirmCloseAsync()) return;

            ForceClose();
        }

        /// <summary>
        /// Closes without asking about unsaved edits. For hide-to-tray, which can't wait on a dialog
        /// or leave a modal window owned by a hidden parent.
        /// </summary>
        public void ForceClose()
        {
            _closeConfirmed = true;
            Close();
        }

        private bool _reloadAfterFolderOpen;

        private void OnFolderOpened(object? sender, EventArgs e)
        {
            _reloadAfterFolderOpen = true;
        }

        /// <summary>
        /// Re-reads the file when the window comes back after the profiles folder was opened, or the
        /// next Save would write the stale editor text over an external edit. Once per folder open,
        /// so ordinary alt-tabbing does nothing.
        /// </summary>
        private async void OnWindowActivated(object sender, WindowActivatedEventArgs args)
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) return;
            if (!_reloadAfterFolderOpen) return;
            _reloadAfterFolderOpen = false;

            try
            {
                await ViewModel.ReloadFromDiskAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ConfigProfile] ReloadFromDiskAsync failed: {ex.Message}");
            }
        }

        private void OnCloseRequested(object? sender, EventArgs e)
        {
            // The VM already confirmed; skip the Closing prompt.
            ForceClose();
        }

        private void OnClosed(object sender, WindowEventArgs args)
        {
            WindowRoot.Loaded -= OnWindowLoaded;
            AppWindow.Closing -= OnAppWindowClosing;
            this.Activated -= OnWindowActivated;
            ViewModel.CloseRequested -= OnCloseRequested;
            ViewModel.FolderOpened -= OnFolderOpened;
            _owner.Activate();
        }
    }
}
