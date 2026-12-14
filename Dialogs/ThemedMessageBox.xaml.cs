using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FluentIcons.Common;
using SeewoInkBoard.Services;

namespace SeewoInkBoard.Dialogs;

public partial class ThemedMessageBox : Window
{
    public MessageBoxResult Result { get; private set; } = MessageBoxResult.None;
    private readonly MessageBoxButton _buttons;

    private ThemedMessageBox(string message, string title, MessageBoxButton buttons, MessageBoxImage icon)
    {
        InitializeComponent();
        _buttons = buttons;
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;

        ConfigureIcon(icon);
        ConfigureButtons(buttons);
        WindowMotionHelper.AttachEntranceAnimation(this, useScale: true, slideY: 12.0, durationMs: 195);

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                AcceptPrimary();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                CancelAction();
                e.Handled = true;
            }
        };
    }

    public static MessageBoxResult Show(
        Window? owner,
        string message,
        string title = "提示",
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.Information)
    {
        var dlg = new ThemedMessageBox(message, title, buttons, icon);
        if (owner != null && owner.IsLoaded && owner.IsVisible)
        {
            dlg.Owner = owner;
        }
        else
        {
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        dlg.ShowDialog();
        return dlg.Result;
    }

    private void ConfigureIcon(MessageBoxImage icon)
    {
        if (icon == MessageBoxImage.Error)
        {
            StatusIcon.Symbol = ParseSymbol("ErrorCircle", Symbol.DismissCircle);
            var c = Color.FromRgb(239, 68, 68);
            StatusIcon.Foreground = new SolidColorBrush(c);
            IconBadge.Background = new SolidColorBrush(Color.FromArgb(34, c.R, c.G, c.B));
        }
        else if (icon == MessageBoxImage.Warning)
        {
            StatusIcon.Symbol = ParseSymbol("Warning", Symbol.Info);
            var c = Color.FromRgb(245, 158, 11);
            StatusIcon.Foreground = new SolidColorBrush(c);
            IconBadge.Background = new SolidColorBrush(Color.FromArgb(34, c.R, c.G, c.B));
        }
        else if (icon == MessageBoxImage.Question)
        {
            StatusIcon.Symbol = ParseSymbol("QuestionCircle", Symbol.Info);
            StatusIcon.SetResourceReference(ForegroundProperty, "AccentBrush");
            IconBadge.SetResourceReference(Border.BackgroundProperty, "IcaActiveBgBrush");
        }
        else
        {
            StatusIcon.Symbol = Symbol.Info;
            StatusIcon.SetResourceReference(ForegroundProperty, "AccentBrush");
            IconBadge.SetResourceReference(Border.BackgroundProperty, "IcaActiveBgBrush");
        }
    }

    private static Symbol ParseSymbol(string name, Symbol fallback)
        => Enum.TryParse<Symbol>(name, out var s) ? s : fallback;

    private void ConfigureButtons(MessageBoxButton buttons)
    {
        switch (buttons)
        {
            case MessageBoxButton.OKCancel:
                BtnCancel.Visibility = Visibility.Visible;
                BtnPrimary.Content = "确定";
                break;

            case MessageBoxButton.YesNo:
                BtnNo.Visibility = Visibility.Visible;
                BtnPrimary.Content = "是";
                break;

            case MessageBoxButton.YesNoCancel:
                BtnCancel.Visibility = Visibility.Visible;
                BtnNo.Visibility = Visibility.Visible;
                BtnPrimary.Content = "是";
                break;

            default:
                BtnPrimary.Content = "知道了";
                break;
        }
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void AcceptPrimary()
    {
        Result = _buttons is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel
            ? MessageBoxResult.Yes
            : MessageBoxResult.OK;
        Close();
    }

    private void CancelAction()
    {
        Result = _buttons switch
        {
            MessageBoxButton.YesNo => MessageBoxResult.No,
            MessageBoxButton.YesNoCancel or MessageBoxButton.OKCancel => MessageBoxResult.Cancel,
            _ => MessageBoxResult.OK
        };
        Close();
    }

    private void BtnPrimary_Click(object sender, RoutedEventArgs e) => AcceptPrimary();

    private void BtnNo_Click(object sender, RoutedEventArgs e)
    {
        Result = MessageBoxResult.No;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        Result = MessageBoxResult.Cancel;
        Close();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => CancelAction();
}
