using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FamilyMoney.ViewModels;

namespace FamilyMoney.Views;
public partial class TransactionsByDatesView : UserControl
{
    /// <summary>
    /// Ширина панели операций, ниже которой дата дня прижимается к левому краю:
    /// по центру она не успевает показать дату целиком.
    /// </summary>
    private const double NarrowPanelWidth = 600;

    public TransactionsByDatesView()
    {
        InitializeComponent();

        SizeChanged += OnSizeChanged;
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        DaysPanel.Classes.Set("NarrowDays", e.NewSize.Width < NarrowPanelWidth);
    }

    private async void OnTransactionPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border border
            || border.DataContext is not TransactionRowViewModel row
            || row.Parent is not { } transactions
            || !e.GetCurrentPoint(border).Properties.IsLeftButtonPressed
            || IsInsideButton(e.Source as Control))
        {
            return;
        }

        var visibleRows = transactions.TransactionsDyDates
            .Where(group => group.IsExpanded)
            .SelectMany(group => group.Transactions)
            .ToArray();

        await transactions.SelectWithModifiersAsync(
            row,
            e.KeyModifiers.HasFlag(KeyModifiers.Control),
            e.KeyModifiers.HasFlag(KeyModifiers.Shift),
            visibleRows);
    }

    private async void OnAddTagFromContextMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: TransactionRowViewModel row } menuItem)
        {
            return;
        }

        var mainWindow = this.FindAncestorOfType<MainWindow>();
        if (mainWindow != null)
        {
            await mainWindow.OpenAddTagFlyoutForContextAsync(row, GetContextMenuAnchor(menuItem));
        }
    }

    private static Control? GetContextMenuAnchor(MenuItem menuItem)
    {
        return (menuItem.Parent as ContextMenu)?.PlacementTarget;
    }

    private static bool IsInsideButton(Control? control)
    {
        while (control != null)
        {
            if (control is Button)
            {
                return true;
            }

            control = control.Parent as Control;
        }

        return false;
    }
}
