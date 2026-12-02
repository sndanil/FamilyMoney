using Avalonia.Controls;
using FamilyMoney.ViewModels;

namespace FamilyMoney.Views;

public partial class TransactionsView : UserControl
{
    public TransactionsView()
    {
        InitializeComponent();
    }

    public IReadOnlyList<TransactionRowViewModel> GetVisibleTransactionRows()
    {
        if (DataContext is not TransactionsViewModel transactions)
        {
            return [];
        }

        return new[]
            {
                transactions.DebetTransactions,
                transactions.CreditTransactions,
                transactions.TransferTransactions,
            }
            .SelectMany(summary => summary.Categories
                .Where(category => category.IsExpanded)
                .SelectMany(category => category.SubCategories
                    .Where(subCategory => subCategory.IsExpanded)
                    .SelectMany(subCategory => subCategory.Transactions)))
            .ToArray();
    }
}
