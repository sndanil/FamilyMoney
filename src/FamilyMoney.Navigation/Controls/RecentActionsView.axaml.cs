using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using FamilyMoney.ViewModels;

namespace FamilyMoney.Navigation.Controls;

public partial class RecentActionsView : UserControl
{
    public static readonly StyledProperty<bool?> IsActiveProperty =
        AvaloniaProperty.Register<RecentActionsView, bool?>(nameof(IsActive));

    private TransactionsViewModel? _transactions;
    private bool _isAttached;

    public bool? IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public RecentActionsView()
    {
        InitializeComponent();

        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        DataContextChanged += (_, _) => UpdateVisibility();
        PropertyChanged += (_, e) =>
        {
            if (e.Property.Name == nameof(IsVisible) || e.Property == IsActiveProperty)
            {
                UpdateVisibility();
            }
        };
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _isAttached = true;
        UpdateVisibility();
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        var current = (DataContext as MainViewModel)?.Transactions;
        if (!ReferenceEquals(current, _transactions))
        {
            _transactions?.SetRecentActionsVisible(false);
            _transactions = current;
        }

        _transactions?.SetRecentActionsVisible(_isAttached && (IsActive ?? IsVisible));
    }
}
