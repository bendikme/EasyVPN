using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace EasyVPN.GatewayApp;

public partial class MainWindow : Window
{
    private bool _exiting;

    // The activity log keeps its newest line in view, unless someone has scrolled up to read.
    private bool _following = true;
    private bool _scrollPending;

    public MainWindow(GatewayViewModel model)
    {
        InitializeComponent();
        DataContext = model;
        model.ConfirmRestart = () => MessageBox.Show(this,
            model.IsBusy ? "Restarting disconnects the facility for every workstation. Restart the gateway now?" : "Restart the gateway now?",
            "EasyVPN Gateway", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;
        SourceInitialized += (_, _) => ThemeService.TitleBar(this);
        InputBindings.Add(new KeyBinding(new RelayCommand(() => SearchBox.Focus()), Key.F, ModifierKeys.Control));

        // The flyout hangs from its button's right edge, under the title strip: the visible edge of
        // its border, inside the room its shadow takes.
        WorkstationsPopup.CustomPopupPlacementCallback = (popup, target, _) =>
        {
            var room = (Thickness)FindResource("PopupShadowRoom");
            var scale = VisualTreeHelper.GetDpi(this);
            return [new CustomPopupPlacement(
                new Point(target.Width - popup.Width + room.Right * scale.DpiScaleX, target.Height + (6 - room.Top) * scale.DpiScaleY),
                PopupPrimaryAxis.Horizontal)];
        };

        // Scrolled once the list has taken the new lines in, and once for all of them: scrolling from
        // inside the change itself makes the list measure itself before it has heard of the line.
        model.Activity.CollectionChanged += (_, e) =>
        {
            if (e.Action != NotifyCollectionChangedAction.Add || !_following || _scrollPending) return;
            _scrollPending = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                _scrollPending = false;
                if (model.Activity.Count > 0) ActivityList.ScrollIntoView(model.Activity[^1]);
            });
        };
        ActivityList.Loaded += (_, _) =>
        {
            if (Find<ScrollViewer>(ActivityList) is { } scroll)
                scroll.ScrollChanged += (_, e) =>
                {
                    // Lines being added move the end, not the reader.
                    if (e.ExtentHeightChange == 0) _following = scroll.VerticalOffset >= scroll.ScrollableHeight - 2;
                };
            if (model.Activity.Count > 0) ActivityList.ScrollIntoView(model.Activity[^1]);
        };
    }

    // ---------------------------------------------------------------- the window's own title strip

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaximizeClick(object sender, RoutedEventArgs e) => WindowFrame.ToggleMaximized(this);

    private void OnCloseClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowFrame.FitMaximized(this, Root);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        WindowFrame.FitMaximized(this, Root);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        WindowFrame.FitMaximized(this, Root);
    }

    private static T? Find<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as T ?? Find<T>(child)) is { } found) return found;
        }
        return null;
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        ((GatewayViewModel)DataContext).SearchText = "";
        SearchBox.Focus();
    }

    private void OnCopyActivityClick(object sender, RoutedEventArgs e) => CopyActivity();

    private void OnCopyActivity(object sender, ExecutedRoutedEventArgs e) => CopyActivity();

    /// <summary>The lines selected, or else all of them, with their dates, ready to paste into a message.</summary>
    private void CopyActivity()
    {
        var model = (GatewayViewModel)DataContext;
        var lines = ActivityList.SelectedItems.Count > 0 ? ActivityList.SelectedItems.Cast<LogLine>().OrderBy(l => l.Time) : model.Activity.AsEnumerable();
        var text = string.Join(Environment.NewLine, lines.Select(l => $"{l.Time.LocalDateTime:yyyy-MM-dd HH:mm:ss}  {l.Text}"));
        if (text.Length == 0) return;
        try
        {
            Clipboard.SetText(text);
        }
        catch (COMException)
        {
            // Another program has the clipboard open; a second click will do.
        }
    }

    /// <summary>Closing the window keeps the app in the notification area; this is the real close.</summary>
    public void CloseForGood()
    {
        _exiting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    private void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        var model = (GatewayViewModel)DataContext;
        if (model.CanInstallUpdate && model.IsBusy && MessageBox.Show(this,
                "Installing the update disconnects the facility for every workstation, and the gateway restarts. Install it now?",
                "EasyVPN Gateway", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        model.UpdateCommand.Execute(null);
    }
}
