using System;
using System.Collections.Generic;
using System.ComponentModel;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using XrayUI.Helpers;
using XrayUI.Models;

namespace XrayUI.Views
{
    public sealed partial class TrayPanelControl
    {
        // A node list row; the list's ItemContainerStyle sets the same height.
        private const double NodeRowHeight = 56;

        // The node list sits to the right of the overview: each view slides in from its own side
        // and leaves by it.
        private const float OverviewSide = -20f;
        private const float NodePickerSide = 20f;

        // The connection glyph on its 24-unit grid, one point for each corner of the square.
        // The triangle's tip counts twice, so the morph opens it into the square's right edge
        // and the shape stays symmetric top to bottom the whole way. The square sits inset by half
        // its stroke: the round-joined stroke draws the outer edge at 1..23 (13.75 DIP once the
        // Viewbox scales it) and makes the corner radius half its thickness, 4 units (2.5 DIP).
        private static readonly Point[] PlayGlyph = [new(6, 4.5), new(20, 12), new(20, 12), new(6, 19.5)];
        private static readonly Point[] StopGlyph = [new(5, 5), new(19, 5), new(19, 19), new(5, 19)];
        private static readonly TimeSpan GlyphMorphDuration = TimeSpan.FromMilliseconds(300);
        private const double PlayStrokeThickness = 1.4;
        private const double StopStrokeThickness = 8;

        private ImageSource? _idleIcon;
        private ImageSource? _runningIcon;
        private readonly UISettings _uiSettings = new();
        private bool _isLoaded;
        private bool _glyphShowsConnected;
        private Storyboard? _glyphMorph;
        private long _enabledToken;
        private readonly Dictionary<SelectorItem, TrayNodeItem> _realizedNodes = [];

        public TrayPanelViewModel ViewModel { get; }

        public TrayPanelControl(TrayPanelViewModel viewModel)
        {
            // Assigned before InitializeComponent so the TwoWay bindings on the switches start
            // from the VM's values instead of pushing control defaults into it.
            ViewModel = viewModel;
            InitializeComponent();

            ConnectionGlyph.Stroke = LocalBrush("ConnectionStroke");
            ConnectionGlyph.Fill = LocalBrush("ConnectionFill");
            UpdateConnectionAppearance();
            SnapConnectionGlyph();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            SetLabel(OpenMainButton, L.TrayPanel_OpenMain);
            SetLabel(ExitButton, L.Tray_Exit);
            SetLabel(NodeButton, L.TrayPanel_SwitchNode);
        }

        /// <summary>The view switched or the open list needs a different number of rows.</summary>
        public event EventHandler? ResizeRequested;

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (_isLoaded) return;
            _isLoaded = true;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ActualThemeChanged += OnActualThemeChanged;
            _enabledToken = ConnectionButton.RegisterPropertyChangedCallback(
                IsEnabledProperty, (_, _) => UpdateGlyphOpacity());
            UpdateConnectionAppearance();
            SnapConnectionGlyph();
            if (_uiSettings.AnimationsEnabled)
                WindowModeTransition.SetSlideOut(OverviewPanel, OverviewSide);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            if (!_isLoaded) return;
            _isLoaded = false;
            ReleaseNodeContainers();
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ActualThemeChanged -= OnActualThemeChanged;
            ConnectionButton.UnregisterPropertyChangedCallback(IsEnabledProperty, _enabledToken);
            _glyphMorph?.Stop();
        }

        private void OnActualThemeChanged(FrameworkElement sender, object args) => UpdateConnectionAppearance();

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(TrayPanelViewModel.IsConnected):
                    UpdateConnectionAppearance();
                    MorphConnectionGlyph();
                    break;
                case nameof(TrayPanelViewModel.IsNodePickerOpen):
                    OnViewSwitched();
                    break;
                case nameof(TrayPanelViewModel.PickerVisibleRows) when ViewModel.IsNodePickerOpen:
                    ResizeRequested?.Invoke(this, EventArgs.Empty);
                    break;
                // However it opened (the button, or typing at the list), the search takes the keys.
                case nameof(TrayPanelViewModel.IsNodeSearchOpen) when ViewModel.IsNodeSearchOpen:
                    FocusSearchBox();
                    break;
            }
        }

        // ── Node list ─────────────────────────────────────────────────────────

        public static double NodeListHeight(double rows) => rows * NodeRowHeight;

        /// <summary>Fixes the panel at the height its current view needs, up to
        /// <paramref name="maxHeight"/>, and returns that size. The window follows a few frames
        /// later; laid out at its final height from the start, the view is ready when it does.</summary>
        internal Size FitHeight(double maxHeight)
        {
            Height = double.NaN;
            Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = DesiredSize;
            // Reserve all rows even if the current query matches none. Keep MaxHeight on the
            // list so it can still scroll in a window constrained by a short work area.
            if (ViewModel.IsNodePickerOpen)
                size.Height += NodeList.MaxHeight - NodeListArea.DesiredSize.Height;

            size.Height = Math.Min(size.Height, maxHeight);
            Height = size.Height;
            return size;
        }

        /// <summary>Esc steps back one level at a time: out of the search, then out of the node
        /// list; only from the overview does it close the panel.</summary>
        public bool HandleEscape()
        {
            if (ViewModel.IsNodeSearchOpen)
            {
                ViewModel.CloseNodeSearch();
                FocusNodeList();
                return true;
            }
            if (!ViewModel.IsNodePickerOpen) return false;
            ViewModel.CloseNodePickerCommand.Execute(null);
            return true;
        }

        // x:Bind subscribed to the view model before OnLoaded did, so both views have already been
        // swapped by the time this runs and the new one can be measured right away. The old one is
        // out of the layout and stays on screen only for its slide out.
        private void OnViewSwitched()
        {
            var pickerOpen = ViewModel.IsNodePickerOpen;
            if (pickerOpen)
            {
                // Built fresh by x:Load on every opening.
                var searchLabel = L.TrayPanel_SearchNodes;
                SetLabel(BackButton, L.TrayPanel_Back);
                SetLabel(SearchButton, searchLabel);
                NodeSearchBox.PlaceholderText = searchLabel;
                AutomationProperties.SetName(NodeSearchBox, searchLabel);
                AutomationProperties.SetLabeledBy(NodeList, PickerTitle);
                if (_uiSettings.AnimationsEnabled)
                    WindowModeTransition.SetSlideOut(NodePickerPanel, NodePickerSide);
            }
            else
            {
                ReleaseNodeContainers();
            }

            ResizeRequested?.Invoke(this, EventArgs.Empty);
            if (_uiSettings.AnimationsEnabled)
            {
                WindowModeTransition.SlideIn(pickerOpen ? NodePickerPanel : OverviewPanel,
                    pickerOpen ? NodePickerSide : OverviewSide);
            }

            // The control that had focus has just been collapsed or unloaded, which would leave Esc
            // and Tab with nowhere to start. Programmatic: a focus rectangle only after keyboard input.
            if (pickerOpen)
                FocusNodeList();
            else
                NodeButton.Focus(FocusState.Programmatic);
        }

        // On the list, the selected row takes focus; typing from there starts a search.
        private void FocusNodeList()
        {
            if (NodeList?.Focus(FocusState.Programmatic) != true)
                BackButton?.Focus(FocusState.Programmatic);
        }

        // After a first character typed at the list, the caret goes after it, not over it.
        private void FocusSearchBox()
        {
            if (NodeSearchBox is null) return;
            NodeSearchBox.Focus(FocusState.Programmatic);
            NodeSearchBox.Select(NodeSearchBox.Text.Length, 0);
        }

        // Typing at the list, or at either header button, goes into the search: it opens with what
        // was typed, or, already open with a query, carries on from it. Space and Enter stay the
        // list's own keys, and the search box takes its own keys directly.
        private void OnPickerCharacterReceived(UIElement sender, CharacterReceivedRoutedEventArgs args)
        {
            var c = args.Character;
            if (char.IsControl(c) || char.IsWhiteSpace(c) || char.IsSurrogate(c)) return;
            if (NodeSearchBox.FocusState != FocusState.Unfocused) return;
            var wasOpen = ViewModel.IsNodeSearchOpen;
            if (!ViewModel.StartNodeSearch(c.ToString())) return;

            // Opening the box already focuses it via IsNodeSearchOpen.
            if (wasOpen) FocusSearchBox();
            args.Handled = true;
        }

        // Left empty, the search folds back into the title. With text in it, it stays open to show
        // what the list is filtered by.
        private void OnNodeSearchLostFocus(object sender, RoutedEventArgs e)
        {
            if (ViewModel.NodeSearchQuery.Length == 0)
                ViewModel.CloseNodeSearch();
        }

        // Picking a node unloads the list, so wait until the list has finished raising the click.
        private void OnNodeItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is TrayNodeItem item)
                DispatcherQueue.TryEnqueue(() => ViewModel.SelectNode(item));
        }

        private void OnNodeSearchKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            DispatcherQueue.TryEnqueue(ViewModel.SelectFirstMatch);
        }

        // A row that can't be picked is disabled outright: no hover, no click, skipped by the
        // keyboard. And every row gets a name for Narrator, which would otherwise read the type.
        private void OnNodeContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            var container = args.ItemContainer;
            if (_realizedNodes.Remove(container, out var previous))
                previous.Server.PropertyChanged -= OnNodeLatencyChanged;

            if (args.InRecycleQueue || args.Item is not TrayNodeItem item) return;
            container.IsEnabled = item.CanRun;
            AutomationProperties.SetName(container, item.AccessibleName);
            if (!item.CanRun) return;

            _realizedNodes.Add(container, item);
            item.Server.PropertyChanged += OnNodeLatencyChanged;
        }

        // A sweep can touch thousands of nodes. Only realized containers need notifications;
        // a row scrolled into view reads the latest value when its template binds.
        private void OnNodeLatencyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(ServerEntry.LatencyMs)) return;
            foreach (var (container, item) in _realizedNodes)
            {
                if (!ReferenceEquals(item.Server, sender)) continue;
                item.NotifyLatencyChanged();
                AutomationProperties.SetName(container, item.AccessibleName);
                break;
            }
        }

        // Unloading the list via x:Load need not recycle each container individually.
        private void ReleaseNodeContainers()
        {
            foreach (var item in _realizedNodes.Values)
                item.Server.PropertyChanged -= OnNodeLatencyChanged;
            _realizedNodes.Clear();
        }

        private void UpdateConnectionAppearance()
        {
            var running = ViewModel.IsConnected;
            LocalBrush("ConnectionStroke").Color = StrokeColor(running);
            LocalBrush("ConnectionFill").Color = FillColor(running);
            ConnectionGlyph.StrokeThickness = running ? StopStrokeThickness : PlayStrokeThickness;
            SetLabel(ConnectionButton, running ? L.ControlPanel_Stop : L.ControlPanel_Start);
            UpdateGlyphOpacity();
        }

        private SolidColorBrush LocalBrush(string key) => (SolidColorBrush)ConnectionButton.Resources[key];

        // Read from the button's own resources, so it follows the panel's actual theme.
        private Color StopColor => LocalBrush("StopForeground").Color;

        private Color StrokeColor(bool running) => running ? StopColor : LocalBrush("IdleForeground").Color;

        // Idle, the fill is the stop red at zero alpha, so fading it in never passes through black.
        private Color FillColor(bool running) => running ? StopColor : StopColor with { A = 0 };

        private void UpdateGlyphOpacity() => ConnectionGlyph.Opacity = ConnectionButton.IsEnabled ? 1 : 0.4;

        private void SnapConnectionGlyph()
        {
            _glyphMorph?.Stop();
            _glyphShowsConnected = ViewModel.IsConnected;
            SetGlyphPoints(_glyphShowsConnected ? StopGlyph : PlayGlyph);
        }

        private void MorphConnectionGlyph()
        {
            var connected = ViewModel.IsConnected;
            if (connected == _glyphShowsConnected) return;

            // The new shape is set as the points' own values first. The storyboard only covers
            // the way there, and FillBehavior.Stop hands the points back to those values.
            var from = connected ? PlayGlyph : StopGlyph;
            SnapConnectionGlyph();
            if (!_uiSettings.AnimationsEnabled) return;

            // Plays on confirmed state, including changes made outside this panel. Both
            // directions ease out over the same 300 ms, so stopping is as quick as starting.
            var to = connected ? StopGlyph : PlayGlyph;
            DependencyObject[] targets = [GlyphFigure, GlyphSegment1, GlyphSegment2, GlyphSegment3];
            _glyphMorph = new Storyboard();
            for (var i = 0; i < to.Length; i++)
            {
                var point = new PointAnimationUsingKeyFrames
                {
                    EnableDependentAnimation = true,
                    FillBehavior = FillBehavior.Stop,
                };
                point.KeyFrames.Add(new DiscretePointKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                    Value = from[i],
                });
                point.KeyFrames.Add(new SplinePointKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(GlyphMorphDuration),
                    Value = to[i],
                    KeySpline = new KeySpline { ControlPoint1 = new(0.2, 0.75), ControlPoint2 = new(0.34, 0.94) },
                });
                Storyboard.SetTarget(point, targets[i]);
                Storyboard.SetTargetProperty(point, i == 0 ? "StartPoint" : "Point");
                _glyphMorph.Children.Add(point);
            }
            AddMorph(new ColorAnimation { From = StrokeColor(!connected), To = StrokeColor(connected) },
                LocalBrush("ConnectionStroke"), "Color");
            AddMorph(new ColorAnimation { From = FillColor(!connected), To = FillColor(connected) },
                LocalBrush("ConnectionFill"), "Color");
            AddMorph(new DoubleAnimation
            {
                From = connected ? PlayStrokeThickness : StopStrokeThickness,
                To = connected ? StopStrokeThickness : PlayStrokeThickness,
            }, ConnectionGlyph, "StrokeThickness");
            _glyphMorph.Begin();
        }

        // Same timing as the points, ending on the values UpdateConnectionAppearance already set.
        private void AddMorph(Timeline animation, DependencyObject target, string property)
        {
            animation.Duration = GlyphMorphDuration;
            animation.FillBehavior = FillBehavior.Stop;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            switch (animation)
            {
                case ColorAnimation color: color.EnableDependentAnimation = true; color.EasingFunction = ease; break;
                case DoubleAnimation number: number.EnableDependentAnimation = true; number.EasingFunction = ease; break;
            }
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            _glyphMorph!.Children.Add(animation);
        }

        // Point 0 starts the figure; the others end its three line segments. Reached through
        // the x:Name fields, not Segments[i]: under AOT that indexer hands back a plain
        // PathSegment wrapper, and a C# cast to LineSegment throws InvalidCastException.
        private void SetGlyphPoints(Point[] points)
        {
            GlyphFigure.StartPoint = points[0];
            GlyphSegment1.Point = points[1];
            GlyphSegment2.Point = points[2];
            GlyphSegment3.Point = points[3];
        }

        /// <summary>The tray icon pictures, decoded by the host window once it knows the DPI.</summary>
        public void SetAppIcons(ImageSource? idle, ImageSource? running)
        {
            _idleIcon = idle;
            _runningIcon = running;
            Bindings.Update();
        }

        public ImageSource? AppIconFor(bool running) => running ? _runningIcon : _idleIcon;

        /// <summary>Moves keyboard focus into the panel, so Esc and Tab work as soon as it opens.
        /// Opened by a click, it starts at the first control as pointer focus: no focus rectangle
        /// until Tab. Opened by the hotkey, it starts at the node with the rectangle showing: a stray
        /// Space or Enter there only opens the node list, where on the first control it would stop
        /// the proxy.</summary>
        public void FocusInitialControl(bool byKeyboard)
        {
            var state = byKeyboard ? FocusState.Keyboard : FocusState.Pointer;
            var start = byKeyboard ? NodeButton : ConnectionButton;
            if (!start.Focus(state))
                OpenMainButton.Focus(state);
        }

        private static void SetLabel(Button button, string text)
        {
            ToolTipService.SetToolTip(button, text);
            AutomationProperties.SetName(button, text);
        }
    }
}
