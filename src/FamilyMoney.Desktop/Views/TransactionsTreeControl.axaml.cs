using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FamilyMoney.ViewModels;

namespace FamilyMoney.Views
{
    public partial class TransactionsTreeControl : UserControl
    {
        public TransactionsTreeControl()
        {
            InitializeComponent();
        }

        private async void OnSelectionPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (sender is not Border border
                || border.DataContext is not BaseTransactionsGroupViewModel child
                || child.Parent is not { } transactions
                || !e.GetCurrentPoint(border).Properties.IsLeftButtonPressed
                || IsInsideButton(e.Source as Control))
            {
                return;
            }

            var visibleRows = child is TransactionRowViewModel
                ? this.FindAncestorOfType<TransactionsView>()?.GetVisibleTransactionRows() ?? []
                : [];

            await transactions.SelectWithModifiersAsync(
                child,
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
}
