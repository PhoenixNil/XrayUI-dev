using System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;

namespace XrayUI.Helpers
{
    public static class ThemeHelper
    {
        public static FrameworkElement? RootElement { get; set; }
        public static Window? MainWindow { get; set; }

        private static ElementTheme _currentTheme = ElementTheme.Default;
        public static ElementTheme CurrentTheme => _currentTheme;

        private static event Action<ElementTheme>? ThemeChanged;

        private static string _currentBackdrop = "Mica";
        public static string CurrentBackdrop => _currentBackdrop;

        // Cache controller instances so switching backdrop in Personalize doesn't
        // allocate a fresh DComp controller each time.
        private static MicaBackdrop? _micaBackdrop;
        private static DesktopAcrylicBackdrop? _acrylicBackdrop;

        /// <summary>Actual resolved theme (Light or Dark) based on current setting.</summary>
        public static ElementTheme ActualTheme
            => RootElement?.ActualTheme ?? ElementTheme.Default;

        public static void ApplyTheme(ElementTheme theme)
        {
            _currentTheme = theme;
            RootElement?.RequestedTheme = theme;

            ThemeChanged?.Invoke(theme);
        }

        public static void ApplyTitleBarTheme(Window window, ElementTheme theme)
        {
            window.AppWindow.TitleBar.PreferredTheme = theme switch
            {
                ElementTheme.Light => TitleBarTheme.Light,
                ElementTheme.Dark  => TitleBarTheme.Dark,
                _                  => TitleBarTheme.UseDefaultAppMode,
            };
        }

        /// <summary>
        /// Makes a secondary window follow the app's light/dark theme: seeds the
        /// initial theme on <paramref name="root"/> and the title bar, then keeps
        /// both in sync until the window closes (self-unsubscribes on Closed).
        /// Backdrop is intentionally left to each window and should be assigned
        /// after this call when it needs to respect the seeded app theme.
        /// </summary>
        public static void FollowAppTheme(Window window, FrameworkElement root)
        {
            root.RequestedTheme = _currentTheme;
            ApplyTitleBarTheme(window, _currentTheme);

            void OnChanged(ElementTheme theme)
            {
                root.RequestedTheme = theme;
                ApplyTitleBarTheme(window, theme);
            }

            ThemeChanged += OnChanged;
            window.Closed += (_, _) => ThemeChanged -= OnChanged;
        }

        public static void ApplyBackdrop(string backdrop)
        {
            if (MainWindow is null) return;
            if (_currentBackdrop == backdrop && MainWindow.SystemBackdrop is not null) return;

            MainWindow.SystemBackdrop = backdrop switch
            {
                "Acrylic" => _acrylicBackdrop ??= new DesktopAcrylicBackdrop(),
                _         => _micaBackdrop ??= new MicaBackdrop(),
            };
            _currentBackdrop = backdrop;
        }
    }
}
