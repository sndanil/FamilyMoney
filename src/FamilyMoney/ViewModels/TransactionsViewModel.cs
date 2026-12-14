using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FamilyMoney.Configuration;
using FamilyMoney.DataAccess;
using FamilyMoney.Messages;
using FamilyMoney.Models;
using FamilyMoney.State;
using FamilyMoney.Utils;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FamilyMoney.ViewModels;

public enum NewTransactionKind
{
    Debet,
    Credit,
    Transfer,
}

public partial class TransactionsViewModel : ViewModelBase
{
    private readonly IRepository _repository;
    private readonly IStateManager _stateManager;
    private readonly IGlobalConfiguration _configuration;
    private readonly ILogger<TransactionsViewModel>? _logger;

    private DateTime _lastTransactionDate = DateTime.Today;

    private readonly HashSet<Guid> _openedNodes = [];

    private int _refreshVersion;
    private int _recentRefreshVersion;
    private bool _isRecentActionsVisible;
    private Guid? _selectionAnchorTransactionId;

    private readonly Dictionary<Guid, BaseCategoryViewModel> _categoriesCache = [];
    private readonly Dictionary<Guid, BaseSubCategoryViewModel> _subCategoriesCache = [];

    // Ссылки на удалённые/несинхронизированные категории не кэшируем как объекты,
    // но запоминаем, чтобы не ходить в базу на каждой транзакции.
    private readonly HashSet<Guid> _missingCategoryIds = [];
    private readonly HashSet<Guid> _missingSubCategoryIds = [];

    // Кэш готовых списков для страницы/окна редактирования транзакции: их построение
    // требует нескольких проходов по базе и выполняется заметно долго на Android.
    // Доступ под блокировкой — списки строятся в фоновом потоке (Task.Run).
    private readonly object _listsCacheLock = new();
    private readonly Dictionary<Type, List<BaseCategoryViewModel>> _categoryListsCache = [];
    private readonly Dictionary<Type, List<BaseSubCategoryViewModel>> _subCategoryListsCache = [];
    private Task? _warmUpTask;
    private int _subCategoryListsRequestedVersion;
    private int _subCategoryListsCompletedVersion;
    private bool _subCategoryListsRefreshRunning;

    private readonly ObservableCollection<BaseTransactionsGroupViewModel> _selectedTransactionGroups = [];

    [ObservableProperty]
    public partial SummaryTransactionsGroup DebetTransactions { get; set; } = new SummaryTransactionsGroup();

    [ObservableProperty]
    public partial SummaryTransactionsGroup CreditTransactions { get; set; } = new SummaryTransactionsGroup();

    [ObservableProperty]
    public partial SummaryTransactionsGroup TransferTransactions { get; set; } = new SummaryTransactionsGroup();

    [ObservableProperty]
    public partial ObservableCollection<TransactionsByDatesGroup> TransactionsDyDates { get; set; } = [];

    public ObservableCollection<TransactionRowViewModel> RecentTransactions { get; } = [];

    public bool HasRecentTransactions => RecentTransactions.Count > 0;

    public ObservableCollection<string> RecentAppliedTags { get; } = [];

    public bool HasRecentAppliedTags => RecentAppliedTags.Count > 0;

    public void SetRecentActionsVisible(bool visible)
    {
        _isRecentActionsVisible = visible;
        if (visible)
        {
            _ = RefreshRecentTransactionsAsync();
        }
        else
        {
            Interlocked.Increment(ref _recentRefreshVersion);
        }
    }

    [ObservableProperty]
    public partial decimal Total { get; set; }

    [ObservableProperty]
    public partial bool EnableMultiSelect { get; set; }

    [ObservableProperty]
    public partial decimal MultiSelectTotal { get; set; }

    /// <summary>
    /// Можно ставить тег выделенным транзакциям: достаточно одной выделенной строки.
    /// Группы категорий из дерева не считаются — тег ставится конкретным операциям.
    /// </summary>
    public bool CanAddTagToSelectedTransactions
        => SelectedTransactionGroups.OfType<TransactionRowViewModel>().Any();

    [ObservableProperty]
    public partial BaseTransactionsGroupViewModel? SelectedTransactionGroup { get; set; }

    /// <summary>
    /// Категория, открытая на мобильной странице категории. Новая транзакция,
    /// созданная с этой страницы, сразу получает категорию.
    /// </summary>
    public CategoryTransactionsGroupViewModel? AddCategoryContext { get; set; }

    [ObservableProperty]
    public partial string FilterCommentText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsFilterActive { get; set; }

    public ObservableCollection<FilterTagViewModel> FilterTags { get; } = [];

    // Применённый фильтр хранится отдельно от полей ввода, чтобы набор текста
    // и клики по тегам не перефильтровывали список до нажатия «Применить».
    private string[] _appliedCommentParts = [];
    private readonly HashSet<string> _appliedTags = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<BaseTransactionsGroupViewModel> SelectedTransactionGroups
    {
        get => _selectedTransactionGroups;
    }

    public TransactionsViewModel(
        IRepository repository,
        IStateManager stateManager,
        IGlobalConfiguration configuration,
        ILogger<TransactionsViewModel>? logger = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _stateManager = stateManager ?? throw new ArgumentNullException(nameof(stateManager));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger;

        RecentAppliedTags.CollectionChanged += RecentAppliedTags_CollectionChanged;
        foreach (var tag in _configuration.Get().RecentAppliedTransactionTags ?? [])
        {
            var normalizedTag = tag?.Trim();
            if (string.IsNullOrEmpty(normalizedTag)
                || RecentAppliedTags.Contains(normalizedTag, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            RecentAppliedTags.Add(normalizedTag);
            if (RecentAppliedTags.Count == 3)
            {
                break;
            }
        }

        SubscribeMessages();

        var transactionsFilter = new Func<BaseTransactionsGroupViewModel, bool>((t) => 
        {
            if (t is TransactionRowViewModel row)
            {
                return !(SelectedTransactionGroups.OfType<CategoryTransactionsGroupViewModel>().Any(ct => ct.Category?.Id == row.Category?.Id)
                    || SelectedTransactionGroups.OfType<SubCategoryTransactionsGroupViewModel>().Any(ct => ct.SubCategory?.Id == row.SubCategory?.Id));
            }

            if (t is SubCategoryTransactionsGroupViewModel subCategory)
            {
                return !SelectedTransactionGroups.OfType<CategoryTransactionsGroupViewModel>()
                    .Any(ct => ct.SubCategories.Any(s => s.SubCategory?.Id == subCategory.SubCategory?.Id));
            }

            return true;
        });
        SelectedTransactionGroups.CollectionChanged += (sender, e) =>
        {
            MultiSelectTotal = SelectedTransactionGroups
                .Where(transactionsFilter)
                .Sum(g => g.IsDebet ? g.Sum : -g.Sum);
            OnPropertyChanged(nameof(CanAddTagToSelectedTransactions));
        };
    }

    partial void OnEnableMultiSelectChanged(bool value)
    {
        OnPropertyChanged(nameof(CanAddTagToSelectedTransactions));
    }

    [RelayCommand]
    public async Task ToggleExpandAsync(BaseTransactionsGroupViewModel child)
    {
        SetExpanded(child, !child.IsExpanded);
        await Task.CompletedTask;
    }

    /// <summary>Раскрывает или сворачивает узел, запоминая состояние между обновлениями.</summary>
    public void SetExpanded(BaseTransactionsGroupViewModel child, bool expanded)
    {
        if (child.IsExpanded == expanded)
        {
            return;
        }

        child.IsExpanded = expanded;
        var id = ((child as CategoryTransactionsGroupViewModel)?.Category?.Id
                ?? (child as SubCategoryTransactionsGroupViewModel)?.SubCategory?.Id)
                ?? Guid.Empty;
        if (expanded)
        {
            _openedNodes.Add(id);
        }
        else
        {
            _openedNodes.Remove(id);
        }
    }

    [RelayCommand]
    public async Task SelectAsync(BaseTransactionsGroupViewModel child)
    {
        if (!EnableMultiSelect && (SelectedTransactionGroups.Count > 1 || child != SelectedTransactionGroup))
            await ClearSelectionAsync();

        child.IsSelected = !child.IsSelected;
        if (child.IsSelected)
        {
            SelectedTransactionGroups.Add(child);
        }
        else
        {
            SelectedTransactionGroups.Remove(child);
        }

        SelectedTransactionGroup = SelectedTransactionGroups.LastOrDefault();
        _selectionAnchorTransactionId = (child as TransactionRowViewModel)?.Id;
    }

    /// <summary>
    /// Selects one item, toggles it with Ctrl, or selects a visible row range with Shift.
    /// Ctrl+Shift extends the current selection with the range.
    /// </summary>
    public async Task SelectWithModifiersAsync(
        BaseTransactionsGroupViewModel child,
        bool controlPressed,
        bool shiftPressed,
        IReadOnlyList<TransactionRowViewModel>? visibleRows = null)
    {
        if (child is not TransactionRowViewModel row)
        {
            _selectionAnchorTransactionId = null;
            if (controlPressed)
            {
                EnableMultiSelect = true;
                ToggleSelection(child);
            }
            else
            {
                await ClearSelectionAsync();
                AddSelection(child);
            }

            return;
        }

        if (controlPressed || shiftPressed)
        {
            EnableMultiSelect = true;
        }

        if (shiftPressed)
        {
            SelectTransactionRange(row, visibleRows ?? [], controlPressed);
            return;
        }

        if (controlPressed)
        {
            ToggleSelection(row);
            _selectionAnchorTransactionId = row.Id;
            return;
        }

        await ClearSelectionAsync();
        AddSelection(row);
        _selectionAnchorTransactionId = row.Id;
    }

    private void SelectTransactionRange(
        TransactionRowViewModel target,
        IReadOnlyList<TransactionRowViewModel> visibleRows,
        bool extendSelection)
    {
        var anchorId = _selectionAnchorTransactionId ?? target.Id;
        var anchorIndex = IndexOfTransaction(visibleRows, anchorId);
        var targetIndex = IndexOfTransaction(visibleRows, target.Id);

        if (anchorIndex < 0 || targetIndex < 0)
        {
            if (!extendSelection)
            {
                ClearSelectionCore();
            }

            AddSelection(target);
            _selectionAnchorTransactionId = target.Id;
            return;
        }

        if (!extendSelection)
        {
            ClearSelectionCore();
        }

        var firstIndex = Math.Min(anchorIndex, targetIndex);
        var lastIndex = Math.Max(anchorIndex, targetIndex);
        for (var index = firstIndex; index <= lastIndex; index++)
        {
            AddSelection(visibleRows[index]);
        }

        SelectedTransactionGroup = target;
        _selectionAnchorTransactionId = anchorId;
    }

    private static int IndexOfTransaction(IReadOnlyList<TransactionRowViewModel> rows, Guid id)
    {
        for (var index = 0; index < rows.Count; index++)
        {
            if (rows[index].Id == id)
            {
                return index;
            }
        }

        return -1;
    }

    private void ToggleSelection(BaseTransactionsGroupViewModel child)
    {
        if (SelectedTransactionGroups.Contains(child))
        {
            child.IsSelected = false;
            SelectedTransactionGroups.Remove(child);
        }
        else
        {
            AddSelection(child);
        }

        SelectedTransactionGroup = SelectedTransactionGroups.LastOrDefault();
    }

    private void AddSelection(BaseTransactionsGroupViewModel child)
    {
        if (SelectedTransactionGroups.Contains(child))
        {
            return;
        }

        child.IsSelected = true;
        SelectedTransactionGroups.Add(child);
        SelectedTransactionGroup = child;
    }

    [RelayCommand]
    public async Task EditAsync(TransactionRowViewModel child)
    {
        await EditTransaction(child);
    }

    [RelayCommand]
    public async Task CopyAsync(TransactionRowViewModel child)
    {
        await CopyTransaction(child);
    }

    [RelayCommand]
    public async Task AddTagToSelectedTransactionsAsync(string? tag)
    {
        var normalizedTag = tag?.Trim();
        if (string.IsNullOrEmpty(normalizedTag) || !CanAddTagToSelectedTransactions)
        {
            return;
        }

        RememberAppliedTag(normalizedTag);

        var rows = SelectedTransactionGroups
            .SelectMany(group => group switch
            {
                TransactionRowViewModel row => Enumerable.Repeat(row, 1),
                SubCategoryTransactionsGroupViewModel subCategory => subCategory.Transactions,
                CategoryTransactionsGroupViewModel category => category.SubCategories.SelectMany(sub => sub.Transactions),
                _ => Enumerable.Empty<TransactionRowViewModel>(),
            })
            .DistinctBy(row => row.Id)
            .ToArray();

        var changed = false;
        foreach (var row in rows)
        {
            var transaction = _repository.GetTransaction(row.Id);
            if (transaction == null)
            {
                continue;
            }

            var tags = transaction.Tags?.Where(existing => !string.IsNullOrWhiteSpace(existing)).ToList() ?? [];
            if (tags.Any(existing => string.Equals(existing.Trim(), normalizedTag, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            tags.Add(normalizedTag);
            transaction.Tags = tags.ToArray();
            transaction.LastChange = DateTime.Now;
            _repository.UpdateTransaction(transaction);
            changed = true;
        }

        if (!changed)
        {
            return;
        }

        await SendTransactionChanged(null, null);
        await RefreshTransactions(_stateManager.GetMainState());
    }

    private void RememberAppliedTag(string tag)
    {
        var existing = RecentAppliedTags.FirstOrDefault(
            recentTag => string.Equals(recentTag, tag, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            RecentAppliedTags.Remove(existing);
        }

        RecentAppliedTags.Insert(0, tag);
        while (RecentAppliedTags.Count > 3)
        {
            RecentAppliedTags.RemoveAt(RecentAppliedTags.Count - 1);
        }

        var root = _configuration.Get();
        root.RecentAppliedTransactionTags = RecentAppliedTags.ToArray();
        _configuration.Save(root);
    }

    private void RecentAppliedTags_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasRecentAppliedTags));
    }

    private void SubscribeMessages()
    {
        // Список операций пересобирается только когда меняется сама выборка:
        // счёт, период или база. Правка дерева счетов проходит под причиной
        // Accounts — иначе каждая правка счёта поднимала бы полную пересборку
        // в фоне и сталкивалась бы с записью в базу на UI-потоке.
        WeakReferenceMessenger.Default.Register<TransactionsViewModel, MainStateChangedMessage>(this, static (t, m) =>
        {
            if (m?.State == null || m.Reason == MainStateChangeReason.Accounts)
            {
                return;
            }

            t.RunSafely(() => t.RefreshTransactions(m.State), "refresh after state change");
        });

        WeakReferenceMessenger.Default.Register<TransactionsViewModel, CategoryUpdateMessage>(this, static (t, m) =>
        {
            if (m?.CategoryId != null)
            {
                lock (t._listsCacheLock)
                {
                    t._categoriesCache.Remove(m.CategoryId.GetValueOrDefault());
                    t._missingCategoryIds.Remove(m.CategoryId.GetValueOrDefault());
                }
            }

            t.InvalidateListsCache(categories: true, subCategories: true);
        });

        WeakReferenceMessenger.Default.Register<TransactionsViewModel, SubCategoryRenamedMessage>(this, static (t, m) =>
        {
            lock (t._listsCacheLock)
            {
                if (t._subCategoriesCache.TryGetValue(m.Id, out var cached))
                {
                    cached.Name = m.Name;
                }

                foreach (var list in t._subCategoryListsCache.Values)
                {
                    foreach (var subCategory in list.Where(s => s.Id == m.Id))
                    {
                        subCategory.Name = m.Name;
                    }
                }
            }
        });

        WeakReferenceMessenger.Default.Register<TransactionsViewModel, SubCategoriesMergedMessage>(this, static (t, m) =>
        {
            lock (t._listsCacheLock)
            {
                foreach (var id in m.RemovedIds)
                {
                    t._subCategoriesCache.Remove(id);
                    t._missingSubCategoryIds.Remove(id);
                }
            }

            t.InvalidateListsCache(categories: false, subCategories: true);
            t.RunSafely(() => t.RefreshTransactions(t._stateManager.GetMainState()), "refresh after merge");
        });

        WeakReferenceMessenger.Default.Register<TransactionsViewModel, TransactionChangedMessage>(this, static (t, _) =>
        {
            // Теги подкатегорий и список недавних действий выводятся из транзакций.
            // Списки подкатегорий пересобираем в фоне, не мешая открытию формы
            // следующей операции: до готовности используется прежний снимок.
            t.RefreshSubCategoryListsInBackground();
            if (t._isRecentActionsVisible)
            {
                t.RunSafely(t.RefreshRecentTransactionsAsync, "refresh recent transactions");
            }
        });

        WeakReferenceMessenger.Default.Register<TransactionsViewModel, DatabaseChangedMessage>(this, static (t, _) =>
        {
            lock (t._listsCacheLock)
            {
                t._categoriesCache.Clear();
                t._subCategoriesCache.Clear();
                t._missingCategoryIds.Clear();
                t._missingSubCategoryIds.Clear();
            }

            t.InvalidateListsCache(categories: true, subCategories: true);
            t._openedNodes.Clear();
            Interlocked.Increment(ref t._recentRefreshVersion);
            t.RecentTransactions.Clear();
            t.OnPropertyChanged(nameof(t.HasRecentTransactions));
            if (t._isRecentActionsVisible)
            {
                t.RunSafely(t.RefreshRecentTransactionsAsync, "refresh recent transactions");
            }
        });
    }

    /// <summary>
    /// Выполняет фоновую операцию из обработчика сообщения. Раньше здесь были
    /// async void-лямбды: любое исключение из них валило приложение или молча
    /// терялось, поэтому теперь ошибка пишется в журнал.
    /// </summary>
    private async void RunSafely(Func<Task> operation, string operationName)
    {
        try
        {
            await operation();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Transactions: {Operation} failed", operationName);
        }
    }

    /// <summary>Обновляет список недавно изменённых транзакций для вкладки действий.</summary>
    public async Task RefreshRecentTransactionsAsync()
    {
        var version = Interlocked.Increment(ref _recentRefreshVersion);
        var rows = await Task.Run(BuildRecentTransactions);
        if (version != Volatile.Read(ref _recentRefreshVersion))
        {
            return;
        }

        RecentTransactions.Clear();
        RecentTransactions.AddRange(rows);
        OnPropertyChanged(nameof(HasRecentTransactions));
    }

    private List<TransactionRowViewModel> BuildRecentTransactions()
    {
        const int limit = 50;
        var transactions = _repository.GetTransactions(new TransactionsFilter
            {
                PeriodFrom = DateTime.MinValue,
                PeriodTo = DateTime.MaxValue,
            })
            .OrderByDescending(transaction => transaction.LastChange)
            .ThenByDescending(transaction => transaction.Date)
            .Take(limit);

        return transactions.Select(CreateRecentTransactionRow).ToList();
    }

    private TransactionRowViewModel CreateRecentTransactionRow(Transaction transaction)
    {
        BaseCategoryViewModel? category = null;
        BaseSubCategoryViewModel? subCategory = null;

        switch (transaction)
        {
            case DebetTransaction:
                category = transaction.CategoryId is Guid debetCategoryId
                    ? GetCategory<DebetCategoryViewModel>(debetCategoryId)
                    : null;
                subCategory = transaction.SubCategoryId is Guid debetSubCategoryId
                    ? GetSubCategory<DebetSubCategoryViewModel>(debetSubCategoryId)
                    : null;
                break;
            case CreditTransaction:
                category = transaction.CategoryId is Guid creditCategoryId
                    ? GetCategory<CreditCategoryViewModel>(creditCategoryId)
                    : null;
                subCategory = transaction.SubCategoryId is Guid creditSubCategoryId
                    ? GetSubCategory<CreditSubCategoryViewModel>(creditSubCategoryId)
                    : null;
                break;
            case TransferTransaction:
                category = transaction.CategoryId is Guid transferCategoryId
                    ? GetCategory<TransferCategoryViewModel>(transferCategoryId)
                    : null;
                subCategory = transaction.SubCategoryId is Guid transferSubCategoryId
                    ? GetSubCategory<TransferSubCategoryViewModel>(transferSubCategoryId)
                    : null;
                break;
        }

        return new TransactionRowViewModel
        {
            Id = transaction.Id,
            Date = transaction.Date,
            LastChange = transaction.LastChange,
            Comment = transaction.Comment,
            Tags = transaction.Tags?
                .Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Select(tag => tag.Trim())
                .ToArray() ?? [],
            Sum = transaction.Sum,
            Category = category,
            SubCategory = subCategory,
            Parent = this,
            IsDebet = transaction is DebetTransaction,
        };
    }

    [RelayCommand]
    public Task AddTransferAsync() => AddPreparedAsync(NewTransactionKind.Transfer);

    [RelayCommand]
    public Task AddCreditAsync() => AddPreparedAsync(NewTransactionKind.Credit);

    [RelayCommand]
    public Task AddDebetAsync() => AddPreparedAsync(NewTransactionKind.Debet);

    private async Task AddPreparedAsync(NewTransactionKind kind)
    {
        var (transaction, transactionViewModel) = await PrepareNewAsync(kind);
        if (transaction == null || transactionViewModel == null)
        {
            return;
        }

        var result = await WeakReferenceMessenger.Default.Send(new ModelEditMessage<BaseTransactionViewModel>(transactionViewModel));
        if (result != null)
        {
            // Результат приходит из обработчика закрытия окна: сохранение и
            // пересборка списка выполняются следующим тиком диспетчера, а не
            // внутри закрытия диалога.
            await Task.Yield();
            await SaveTransaction(transaction, result);
        }
    }

    /// <summary>
    /// Готовит новую транзакцию для формы после того, как страница уже открыта
    /// с заблокированной заглушкой.
    /// </summary>
    public Task<(Transaction? Transaction, BaseTransactionViewModel? ViewModel)> PrepareNewAsync(NewTransactionKind kind)
    {
        return Task.Run<(Transaction?, BaseTransactionViewModel?)>(() =>
        {
            switch (kind)
            {
                case NewTransactionKind.Transfer:
                {
                    var byGroup = GetAddContext<TransferCategoryViewModel>();
                    var viewModel = CreateNewTransaction<TransferTransactionViewModel>(
                        GetCategories<TransferCategory, TransferCategoryViewModel>(),
                        GetSubCategories<TransferSubCategory, TransferSubCategoryViewModel, TransferCategoryViewModel>(),
                        byGroup);
                    viewModel.IsTransfer = true;
                    return (new TransferTransaction { Id = Guid.NewGuid() }, viewModel);
                }
                case NewTransactionKind.Debet:
                {
                    var byGroup = GetAddContext<DebetCategoryViewModel>();
                    var viewModel = CreateNewTransaction<DebetTransactionViewModel>(
                        GetCategories<DebetCategory, DebetCategoryViewModel>(),
                        GetSubCategories<DebetSubCategory, DebetSubCategoryViewModel, DebetCategoryViewModel>(),
                        byGroup);
                    return (new DebetTransaction { Id = Guid.NewGuid() }, viewModel);
                }
                case NewTransactionKind.Credit:
                default:
                {
                    var byGroup = GetAddContext<CreditCategoryViewModel>();
                    var viewModel = CreateNewTransaction<CreditTransactionViewModel>(
                        GetCategories<CreditCategory, CreditCategoryViewModel>(),
                        GetSubCategories<CreditSubCategory, CreditSubCategoryViewModel, CreditCategoryViewModel>(),
                        byGroup);
                    return (new CreditTransaction { Id = Guid.NewGuid() }, viewModel);
                }
            }
        });
    }

    [RelayCommand]
    public async Task DeleteAsync(TransactionRowViewModel transactionGroupViewModel)
    {
        var transaction = _repository.GetTransaction(transactionGroupViewModel.Id);
        _repository.DeleteTransaction(transactionGroupViewModel.Id);
        await SendTransactionChanged(transaction, null);
        await RefreshTransactions(_stateManager.GetMainState());
    }

    private async Task CopyTransaction(TransactionRowViewModel transactionGroupViewModel)
    {
        // Сбор данных для формы — тяжёлая работа с базой, выполняем вне UI-потока.
        var (transaction, transactionViewModel) = await Task.Run<(Transaction?, BaseTransactionViewModel?)>(() =>
        {
            var entity = _repository.GetTransaction(transactionGroupViewModel.Id);

            BaseTransactionViewModel? viewModel;
            if (entity is DebetTransaction)
            {
                viewModel = CreateNewTransaction<DebetTransactionViewModel>(
                    GetCategories<DebetCategory, DebetCategoryViewModel>(),
                    GetSubCategories<DebetSubCategory, DebetSubCategoryViewModel, DebetCategoryViewModel>(),
                    transactionGroupViewModel
                    );
            }
            else if (entity is CreditTransaction)
            {
                viewModel = CreateNewTransaction<CreditTransactionViewModel>(
                    GetCategories<CreditCategory, CreditCategoryViewModel>(),
                    GetSubCategories<CreditSubCategory, CreditSubCategoryViewModel, CreditCategoryViewModel>(),
                    transactionGroupViewModel
                    );
            }
            else if (entity is TransferTransaction transferSource)
            {
                var transferCopy = CreateNewTransaction<TransferTransactionViewModel>(
                    GetCategories<TransferCategory, TransferCategoryViewModel>(),
                    GetSubCategories<TransferSubCategory, TransferSubCategoryViewModel, TransferCategoryViewModel>(),
                    transactionGroupViewModel
                    );
                transferCopy.ToAccount = _stateManager.GetMainState().FlatAccounts.FirstOrDefault(a => a.Id == transferSource.ToAccountId);
                viewModel = transferCopy;
                viewModel.IsTransfer = true;
            }
            else
            {
                return (null, null);
            }

            foreach (var tag in entity.Tags?.ToArray() ?? [])
            {
                viewModel.Tags.Add(tag);
            }
            viewModel.RefreshSuggestedTags();
            viewModel.Account = viewModel.FlatAccounts?.FirstOrDefault(a => !a.IsGroup && a.Id == entity!.AccountId)
                ?? viewModel.Account;
            viewModel.Sum = entity!.Sum;
            viewModel.Comment = entity.Comment;
            viewModel.ToSum = entity is TransferTransaction transferEntity ? transferEntity.ToSum : viewModel.ToSum;
            // Дату не трогаем: CreateNewTransaction уже ставит последнюю сохранённую в этом запуске
            // (или сегодня, если сохранений ещё не было; для периода в один день — дату этого дня).
            viewModel.IsCopy = true;

            return (entity, viewModel);
        });

        if (transaction == null || transactionViewModel == null)
        {
            return;
        }

        var result = await WeakReferenceMessenger.Default.Send(new ModelEditMessage<BaseTransactionViewModel>(transactionViewModel));
        if (result != null)
        {
            transaction.Id = Guid.NewGuid();
            await Task.Yield();
            await SaveTransaction(transaction, result);
        }
    }

    private static async Task SendTransactionChanged(Transaction? before, Transaction? after)
    {
        WeakReferenceMessenger.Default.Send(new TransactionChangedMessage(before, after));
    }

    private BaseTransactionsGroupViewModel? GetAddContext<T>() where T : BaseCategoryViewModel
    {
        return AddCategoryContext?.Category is T ? AddCategoryContext : null;
    }

    private BaseTransactionViewModel CreateNewTransaction<T>(IList<BaseCategoryViewModel> categories, 
                                                            IList<BaseSubCategoryViewModel> subCategories,
                                                            BaseTransactionsGroupViewModel? byGroup) 
        where T : BaseTransactionViewModel, new()    {
        var state = _stateManager.GetMainState();
        var flatAccounts = state.FlatAccounts.Where(a => !a.IsHidden && a.Parent?.IsHidden == false).ToList();
        var account = state.SelectedAccountId.HasValue ?
                            flatAccounts.FirstOrDefault(a => !a.IsGroup && (a.Id == state.SelectedAccountId || a.Parent?.Id == state.SelectedAccountId))
                            : flatAccounts.FirstOrDefault(a => !a.IsGroup);

        var transactionViewModel = new T()
        {
            FlatAccounts = flatAccounts.Where(a => !a.IsHidden).ToList(),
            Account = account,
            Categories = categories.Where(c => !c.IsHidden).ToList(),
            SubCategories = subCategories.Where(c => c.Category?.IsHidden == false).ToList(),
        };

        if (byGroup is CategoryTransactionsGroupViewModel categoryGroupViewModel)
        {
            transactionViewModel.Category = categories.FirstOrDefault(c => c.Id == categoryGroupViewModel.Category?.Id);
        }

        if (byGroup is SubCategoryTransactionsGroupViewModel subCategoryGroupViewModel)
        {
            transactionViewModel.Category = categories.FirstOrDefault(c => c.Id == subCategoryGroupViewModel.SubCategory?.CategoryId);
            transactionViewModel.SubCategory = transactionViewModel.SubCategories.FirstOrDefault(s => s.Id == subCategoryGroupViewModel?.SubCategory?.Id);
        }

        if (byGroup is TransactionRowViewModel transactionGroupViewModel)
        {
            var transaction = _repository.GetTransaction(transactionGroupViewModel.Id);

            transactionViewModel.Category = categories.FirstOrDefault(c => c.Id == transaction?.CategoryId);
            transactionViewModel.SubCategory = transactionViewModel.SubCategories.FirstOrDefault(s => s.Id == transaction?.SubCategoryId);
        }

        if (transactionViewModel.Category == null && categories.Count == 1)
        {
            transactionViewModel.Category = categories.FirstOrDefault();
        }

        if (transactionViewModel.SubCategory == null && subCategories.Count(s => s.CategoryId == transactionViewModel.Category?.Id) == 1)
        {
            transactionViewModel.SubCategory = subCategories.FirstOrDefault(s => s.CategoryId == transactionViewModel.Category?.Id);
        }

        transactionViewModel.SubCategoryText = transactionViewModel.SubCategory?.Name;

        if (transactionViewModel.SubCategory != null)
        {
            transactionViewModel.Sum = transactionViewModel.SubCategory.LastSum;
            transactionViewModel.ToSum = transactionViewModel.SubCategory.LastSum;
        }

        if (state.PeriodFrom == state.PeriodTo)
        {
            transactionViewModel.Date = state.PeriodFrom.Date;
        }
        else
        {
            transactionViewModel.Date = _lastTransactionDate;
        }

        transactionViewModel.RefreshSuggestedTags();

        return transactionViewModel;
    }

    /// <summary>
    /// Прогревает тяжёлые списки категорий и подкатегорий, чтобы первое открытие
    /// формы транзакции после запуска приложения не упиралось в запросы к базе.
    /// Выполняется в фоне и безопасен для повторного вызова.
    /// </summary>
    public Task WarmUpAsync()
    {
        lock (_listsCacheLock)
        {
            return _warmUpTask ??= Task.Run(WarmUpCaches);
        }
    }

    private void WarmUpCaches()
    {
        try
        {
            GetCategories<DebetCategory, DebetCategoryViewModel>();
            GetCategories<CreditCategory, CreditCategoryViewModel>();
            GetCategories<TransferCategory, TransferCategoryViewModel>();

            GetSubCategories<DebetSubCategory, DebetSubCategoryViewModel, DebetCategoryViewModel>();
            GetSubCategories<CreditSubCategory, CreditSubCategoryViewModel, CreditCategoryViewModel>();
            GetSubCategories<TransferSubCategory, TransferSubCategoryViewModel, TransferCategoryViewModel>();
        }
        catch
        {
            // Прогрев не должен ломать открытие формы: при ошибке данные
            // будут загружены обычным путём при первом редактировании.
        }
    }

    /// <summary>
    /// Загружает данные транзакции для формы. Вызывается после того, как страница
    /// уже открыта с заглушкой, поэтому UI не ждёт чтения базы.
    /// </summary>
    public Task<(Transaction? Transaction, BaseTransactionViewModel? ViewModel)> PrepareEditAsync(TransactionRowViewModel row)
    {
        return Task.Run<(Transaction?, BaseTransactionViewModel?)>(() =>
        {
            var entity = _repository.GetTransaction(row.Id);
            if (entity == null)
            {
                return (null, null);
            }

            var flatAccounts = _stateManager.GetMainState().FlatAccounts;

            BaseTransactionViewModel viewModel;
            switch (entity)
            {
                case DebetTransaction:
                    viewModel = new DebetTransactionViewModel
                    {
                        Categories = GetCategories<DebetCategory, DebetCategoryViewModel>(),
                        SubCategories = GetSubCategories<DebetSubCategory, DebetSubCategoryViewModel, DebetCategoryViewModel>(),
                    };
                    break;
                case CreditTransaction:
                    viewModel = new CreditTransactionViewModel
                    {
                        Categories = GetCategories<CreditCategory, CreditCategoryViewModel>(),
                        SubCategories = GetSubCategories<CreditSubCategory, CreditSubCategoryViewModel, CreditCategoryViewModel>(),
                    };
                    break;
                case TransferTransaction transfer:
                    viewModel = new TransferTransactionViewModel
                    {
                        Categories = GetCategories<TransferCategory, TransferCategoryViewModel>(),
                        SubCategories = GetSubCategories<TransferSubCategory, TransferSubCategoryViewModel, TransferCategoryViewModel>(),
                        ToAccount = flatAccounts?.FirstOrDefault(a => a.Id == transfer.ToAccountId),
                        ToSum = transfer.ToSum,
                        IsTransfer = true,
                    };
                    break;
                default:
                    throw new ApplicationException("Unknown type of transaction " + entity);
            }

            viewModel.FillFrom(entity, _repository);
            viewModel.FlatAccounts = flatAccounts?.Where(c => !c.IsHidden).ToList();
            viewModel.Account = flatAccounts?.FirstOrDefault(a => a.Id == entity.AccountId);
            viewModel.Category = viewModel.Categories.FirstOrDefault(c => c.Id == entity.CategoryId);
            viewModel.SubCategory = viewModel.SubCategories.FirstOrDefault(c => c.Id == entity.SubCategoryId);
            viewModel.SubCategoryText = viewModel.SubCategory?.Name;
            viewModel.RefreshSuggestedTags();

            viewModel.Categories = viewModel.Categories.Where(c => !c.IsHidden).ToList();
            viewModel.SubCategories = viewModel.SubCategories.Where(c => c.Category?.IsHidden == false).ToList();

            return (entity, viewModel);
        });
    }

    public Task SavePreparedAsync(Transaction transaction, BaseTransactionViewModel transactionViewModel)
    {
        return SaveTransaction(transaction, transactionViewModel);
    }

    private async Task EditTransaction(TransactionRowViewModel row)
    {
        var (transaction, transactionViewModel) = await PrepareEditAsync(row);

        if (transaction == null || transactionViewModel == null)
        {
            return;
        }

        var result = await WeakReferenceMessenger.Default.Send(new ModelEditMessage<BaseTransactionViewModel>(transactionViewModel));
        if (result != null)
        {
            await Task.Yield();
            await SaveTransaction(transaction, result);
        }
    }

    private async Task SaveTransaction(Transaction transaction, BaseTransactionViewModel transactionViewModel)
    {
        transaction.AccountId = transactionViewModel.Account?.Id;
        transaction.CategoryId = transactionViewModel.Category?.Id;
        transaction.Sum = transactionViewModel.Sum;
        transaction.Comment = transactionViewModel.Comment;
        transaction.Tags = transactionViewModel.GetTagsForSave();
        transaction.Date = transactionViewModel.Date!.Value.Date;
        transaction.LastChange = DateTime.Now;

        _lastTransactionDate = transaction.Date;

        Func<SubCategory> subCategoryFactory;
        switch (transaction)
        {
            case DebetTransaction:
                subCategoryFactory = () => new DebetSubCategory
                {
                    Id = Guid.NewGuid(),
                    Name = transactionViewModel.SubCategoryText!,
                    CategoryId = transaction.CategoryId
                };
                break;
            case CreditTransaction:
                subCategoryFactory = () => new CreditSubCategory
                {
                    Id = Guid.NewGuid(),
                    Name = transactionViewModel.SubCategoryText!,
                    CategoryId = transaction.CategoryId
                };
                break;
            case TransferTransaction transferTransaction:
                subCategoryFactory = () => new TransferSubCategory
                {
                    Id = Guid.NewGuid(),
                    Name = transactionViewModel.SubCategoryText!,
                    CategoryId = transaction.CategoryId
                };

                transferTransaction.ToAccountId = transactionViewModel.ToAccount?.Id;
                transferTransaction.ToSum = transactionViewModel.ToSum;
                break;
            default:
                throw new ApplicationException("Unknown type of transaction " + transaction);
        }

        transaction.SubCategoryId = null;
        if (!string.IsNullOrEmpty(transactionViewModel.SubCategoryText))
        {
            transaction.SubCategoryId = _repository.GetOrCreateSubCategory(transaction.CategoryId, transactionViewModel.SubCategoryText!, subCategoryFactory).Id;
        }

        var before = _repository.GetTransaction(transaction.Id);
        _repository.UpdateTransaction(transaction);
        await SendTransactionChanged(before, transaction);
        await RefreshTransactions(_stateManager.GetMainState());

        // Новая транзакция: если она попала в текущий период, переносим на неё выделение.
        if (before == null)
        {
            await SelectTransactionAsync(transaction.Id);
        }
    }

    private async Task SelectTransactionAsync(Guid id)
    {
        var row = TransactionsDyDates
            .SelectMany(group => group.Transactions)
            .FirstOrDefault(transaction => transaction.Id == id);

        if (row == null)
        {
            return;
        }

        await ClearSelectionAsync();

        row.IsSelected = true;
        SelectedTransactionGroup = row;
        SelectedTransactionGroups.Add(row);
        _selectionAnchorTransactionId = row.Id;
    }

    [RelayCommand]
    public async Task ApplyFilterAsync()
    {
        _appliedCommentParts = (FilterCommentText ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        _appliedTags.Clear();
        foreach (var tag in FilterTags.Where(t => t.IsChecked))
        {
            _appliedTags.Add(tag.Name);
        }

        IsFilterActive = _appliedCommentParts.Length > 0 || _appliedTags.Count > 0;
        await RefreshTransactions(_stateManager.GetMainState());
    }

    [RelayCommand]
    public async Task ResetFilterAsync()
    {
        FilterCommentText = string.Empty;
        _appliedCommentParts = [];
        _appliedTags.Clear();
        foreach (var tag in FilterTags)
        {
            tag.IsChecked = false;
        }

        IsFilterActive = false;
        await RefreshTransactions(_stateManager.GetMainState());
    }

    private bool MatchesFilter(Transaction transaction)
    {
        if (_appliedCommentParts.Length > 0)
        {
            var comment = transaction.Comment ?? string.Empty;
            foreach (var part in _appliedCommentParts)
            {
                if (!comment.Contains(part, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        if (_appliedTags.Count > 0)
        {
            if (transaction.Tags == null || !transaction.Tags.Any(t => _appliedTags.Contains(t.Trim())))
            {
                return false;
            }
        }

        return true;
    }

    private void UpdateAvailableFilterTags(IReadOnlyCollection<Transaction> transactions)
    {
        var tags = transactions
            .SelectMany(t => t.Tags ?? [])
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .Union(_appliedTags, StringComparer.OrdinalIgnoreCase)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var checkedTags = FilterTags
            .Where(t => t.IsChecked)
            .Select(t => t.Name)
            .Union(_appliedTags, StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        FilterTags.Clear();
        foreach (var tag in tags)
        {
            FilterTags.Add(new FilterTagViewModel { Name = tag, IsChecked = checkedTags.Contains(tag) });
        }
    }

    [RelayCommand]
    public async Task ClearSelectionAsync()
    {
        ClearSelectionCore();
        _selectionAnchorTransactionId = null;
        await Task.CompletedTask;
    }

    private void ClearSelectionCore()
    {
        if (SelectedTransactionGroup != null)
        {
            SelectedTransactionGroup.IsSelected = false;
            SelectedTransactionGroup = null;
        }

        foreach (var item in SelectedTransactionGroups)
        {
            item.IsSelected = false;
        }
        SelectedTransactionGroups.Clear();
    }

    /// <summary>Перестраивает список транзакций; полезно тестам и внешним сценариям.</summary>
    public Task RefreshAsync(MainState state)
    {
        return RefreshTransactions(state);
    }

    private async Task RefreshTransactions(MainState state)
    {
        // Пересборок может быть несколько подряд (например, переход из отчёта меняет
        // период, счёт и фильтр). Применяем только результат последней, иначе более
        // ранняя сборка перетрёт свежую.
        var version = ++_refreshVersion;

        var selected = SelectedTransactionGroup;
        await ClearSelectionAsync();

        var openedNodes = new HashSet<Guid>(_openedNodes);
        var snapshot = await Task.Run(() => BuildTransactions(state, selected, openedNodes));

        if (version != _refreshVersion)
        {
            return;
        }

        AddExistingTransactionTags(snapshot.AllTransactions);
        UpdateAvailableFilterTags(snapshot.AllTransactions);

        Total = snapshot.Debet.Sum - snapshot.Credit.Sum;
        DebetTransactions = snapshot.Debet;
        CreditTransactions = snapshot.Credit;
        TransferTransactions = snapshot.Transfer;

        TransactionsDyDates.Clear();
        TransactionsDyDates.AddRange(snapshot.DateGroups.Take(_configuration.Get().Transactions.MaxTransactionsByDate));

        if (snapshot.SelectedGroup is { } selectedGroup)
        {
            selectedGroup.IsSelected = true;
            SelectedTransactionGroup = selectedGroup;
            SelectedTransactionGroups.Add(selectedGroup);
            _selectionAnchorTransactionId = (selectedGroup as TransactionRowViewModel)?.Id;
        }

    }

    private void AddExistingTransactionTags(IEnumerable<Transaction> transactions)
    {
        if (RecentAppliedTags.Count >= 3)
        {
            return;
        }

        foreach (var tag in transactions
                     .OrderByDescending(transaction => transaction.LastChange)
                     .SelectMany(transaction => transaction.Tags ?? [])
                     .Where(tag => !string.IsNullOrWhiteSpace(tag))
                     .Select(tag => tag.Trim()))
        {
            if (!RecentAppliedTags.Contains(tag, StringComparer.OrdinalIgnoreCase))
            {
                RecentAppliedTags.Add(tag);
                if (RecentAppliedTags.Count == 3)
                {
                    break;
                }
            }
        }
    }

    private TransactionsBuildResult BuildTransactions(
        MainState state,
        BaseTransactionsGroupViewModel? selected,
        ISet<Guid> openedNodes)
    {
        var allTransactions = _repository.GetTransactions(new TransactionsFilter
        {
            AccountId = state.SelectedAccountId,
            PeriodFrom = state.PeriodFrom,
            PeriodTo = state.PeriodTo
        }).ToList();

        var transactions = IsFilterActive
            ? allTransactions.Where(MatchesFilter)
            : allTransactions;

        var debet = new SummaryTransactionsGroup { IsDebet = true };
        var credit = new SummaryTransactionsGroup { IsDebet = false };
        var transfer = new SummaryTransactionsGroup { };

        var transactionsDyDates = new List<TransactionsByDatesGroup>();

        var lastDate = DateTime.MinValue;
        TransactionsByDatesGroup? lastDateGroup = null;

        foreach (var transaction in transactions)
        {
            if (transaction.Date != lastDate || lastDateGroup == null)
            {
                lastDateGroup?.SortByLastChange();
                lastDateGroup = new TransactionsByDatesGroup { Date = transaction.Date, Parent = this };
                lastDate = transaction.Date;
                transactionsDyDates.Add(lastDateGroup);
            }

            TransactionRowViewModel? transactionView = null;
            if (transaction is DebetTransaction)
            {
                transactionView = FillTransactions<DebetCategoryViewModel, DebetSubCategoryViewModel>(
                    debet, transaction, selected, openedNodes, (_, _) => true);
                lastDateGroup.Sum += transaction.Sum;
                lastDateGroup.DebetSum += transaction.Sum;
            }
            else if (transaction is CreditTransaction)
            {
                transactionView = FillTransactions<CreditCategoryViewModel, CreditSubCategoryViewModel>(
                    credit, transaction, selected, openedNodes, (_, _) => false);
                lastDateGroup.Sum -= transaction.Sum;
                lastDateGroup.CreditSum += transaction.Sum;
            }
            else if (transaction is TransferTransaction transferTransaction)
            {
                transactionView = FillTransactions<TransferCategoryViewModel, TransferSubCategoryViewModel>(
                    transfer, transaction, selected, openedNodes,
                    (t, g) => g is TransactionRowViewModel && transaction is TransferTransaction transfer && transfer.ToAccountId == state.SelectedAccountId);

                // Перевод перекладывает деньги внутри семьи, поэтому без выбранного счёта
                // он не меняет ни приход, ни расход. С выбранным счётом он попадает в ту
                // графу, куда двигает баланс: ушло — расход, пришло — приход. Иначе
                // «Приход − Расход» не сходится с итогом дня.
                if (state.SelectedAccountId == transferTransaction.AccountId)
                {
                    lastDateGroup.Sum -= transferTransaction.Sum;
                    lastDateGroup.CreditSum += transferTransaction.Sum;
                }
                else if (state.SelectedAccountId.HasValue)
                {
                    lastDateGroup.Sum += transferTransaction.ToSum;
                    lastDateGroup.DebetSum += transferTransaction.ToSum;
                }
            }

            if (transactionView != null && lastDateGroup != null)
            {
                lastDateGroup.Transactions.Add(transactionView);
            }
        }

        lastDateGroup?.SortByLastChange();

        debet.CalcPercentsAndSort();
        credit.CalcPercentsAndSort();
        transfer.CalcPercentsAndSort();

        var selectedGroup = FindSelectedGroup(transactionsDyDates, debet, credit, transfer);

        return new TransactionsBuildResult(allTransactions, debet, credit, transfer, transactionsDyDates, selectedGroup);
    }

    private static BaseTransactionsGroupViewModel? FindSelectedGroup(
        IEnumerable<TransactionsByDatesGroup> dateGroups,
        SummaryTransactionsGroup debet,
        SummaryTransactionsGroup credit,
        SummaryTransactionsGroup transfer)
    {
        foreach (var transaction in dateGroups.SelectMany(g => g.Transactions))
        {
            if (transaction.IsSelected)
            {
                return transaction;
            }
        }

        foreach (var summary in new[] { debet, credit, transfer })
        {
            foreach (var category in summary.Categories)
            {
                if (category.IsSelected)
                {
                    return category;
                }

                foreach (var subCategory in category.SubCategories)
                {
                    if (subCategory.IsSelected)
                    {
                        return subCategory;
                    }

                    var transaction = subCategory.Transactions.FirstOrDefault(t => t.IsSelected);
                    if (transaction != null)
                    {
                        return transaction;
                    }
                }
            }
        }

        return null;
    }

    private sealed record TransactionsBuildResult(
        List<Transaction> AllTransactions,
        SummaryTransactionsGroup Debet,
        SummaryTransactionsGroup Credit,
        SummaryTransactionsGroup Transfer,
        List<TransactionsByDatesGroup> DateGroups,
        BaseTransactionsGroupViewModel? SelectedGroup);

    private TransactionRowViewModel FillTransactions<C, S>(SummaryTransactionsGroup summary, 
            Transaction transaction,
            BaseTransactionsGroupViewModel? selected,
            ISet<Guid> openedNodes,
            Func<Transaction, BaseTransactionsGroupViewModel?, bool> isDebet)
        where C : BaseCategoryViewModel, new() where S : BaseSubCategoryViewModel, new() 
    {
        summary.Sum += transaction.Sum;

        // Если категория или подкатегория не найдена (например, ссылка осталась
        // после удаления или неполной синхронизации), транзакция попадает в группы
        // «Без категории» / «Без подкатегории» вместо падения построения дерева.
        var categoryViewModel = transaction.CategoryId == null
            ? null
            : GetCategory<C>(transaction.CategoryId.Value);
        var categoryKey = categoryViewModel?.Id ?? Guid.Empty;

        var category = summary.TryAddCategory(categoryKey, () =>
        {
            return new CategoryTransactionsGroupViewModel
            {
                Category = categoryViewModel,
                Parent = this,
                IsExpanded = categoryKey != Guid.Empty && openedNodes.Contains(categoryKey),
                IsSelected = categoryKey != Guid.Empty
                    && selected is CategoryTransactionsGroupViewModel selectedCategory
                    && selectedCategory.Category?.Id == categoryKey,
                IsDebet = isDebet(transaction, null),
            };
        });
        category.Sum += transaction.Sum;

        var subCategoryViewModel = transaction.SubCategoryId == null
            ? null
            : GetSubCategory<S>(transaction.SubCategoryId.Value);
        var subCategoryKey = subCategoryViewModel?.Id ?? Guid.Empty;

        var subCategory = category.TryAddSubCategory(subCategoryKey, () =>
        {
            return new SubCategoryTransactionsGroupViewModel
            {
                Parent = this,
                SubCategory = subCategoryViewModel,
                IsExpanded = subCategoryKey != Guid.Empty && openedNodes.Contains(subCategoryKey),
                IsSelected = subCategoryKey != Guid.Empty
                    && selected is SubCategoryTransactionsGroupViewModel selectedSubCategory
                    && selectedSubCategory.SubCategory?.Id == subCategoryKey,
                IsDebet = isDebet(transaction, null),
            };
        });
        subCategory.Sum += transaction.Sum;

        var viewTransaction = new TransactionRowViewModel
        {
            Id = transaction.Id,
            Date = transaction.Date,
            LastChange = transaction.LastChange,
            Comment = transaction.Comment,
            Tags = transaction.Tags?
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .ToArray() ?? [],
            Sum = transaction.Sum,
            Category = category.Category,
            SubCategory = subCategory.SubCategory,
            Parent = this,
        };
        viewTransaction.IsDebet = isDebet(transaction, viewTransaction);

        viewTransaction.IsSelected = selected is TransactionRowViewModel selectedTransaction && selectedTransaction.Id == transaction.Id;

        subCategory.Transactions.Add(viewTransaction);

        return viewTransaction;
    }

    private BaseCategoryViewModel? GetCategory<C>(Guid id) where C: BaseCategoryViewModel, new()
    {
        lock (_listsCacheLock)
        {
            if (_categoriesCache.TryGetValue(id, out var cached))
            {
                return cached;
            }

            if (_missingCategoryIds.Contains(id))
            {
                return null;
            }
        }

        var entity = _repository.GetCategory(id);
        if (entity == null)
        {
            lock (_listsCacheLock)
            {
                _missingCategoryIds.Add(id);
            }

            return null;
        }

        var category = new C();
        category.FillFrom(entity, _repository);

        lock (_listsCacheLock)
        {
            _categoriesCache[id] = category;
        }

        return category;
    }

    private BaseSubCategoryViewModel? GetSubCategory<C>(Guid id) where C : BaseSubCategoryViewModel, new()
    {
        lock (_listsCacheLock)
        {
            if (_subCategoriesCache.TryGetValue(id, out var cached))
            {
                return cached;
            }

            if (_missingSubCategoryIds.Contains(id))
            {
                return null;
            }
        }

        var entity = _repository.GetSubCategory(id);
        if (entity == null)
        {
            lock (_listsCacheLock)
            {
                _missingSubCategoryIds.Add(id);
            }

            return null;
        }

        var subCategory = new C();
        subCategory.FillFrom(entity, _repository);

        lock (_listsCacheLock)
        {
            _subCategoriesCache[id] = subCategory;
        }

        return subCategory;
    }

    private List<BaseCategoryViewModel> GetCategories<T, N>() where T : Category where N : BaseCategoryViewModel, new()
    {
        lock (_listsCacheLock)
        {
            if (_categoryListsCache.TryGetValue(typeof(T), out var cached))
            {
                return cached;
            }
        }

        var categories = _repository.GetCategories().OfType<T>().OrderBy(c => c.Name).Select(c =>
        {
            var category = new N();
            category.FillFrom(c, _repository);
            return category;
        });

        var result = categories.Select(c => (BaseCategoryViewModel)c).ToList();

        lock (_listsCacheLock)
        {
            _categoryListsCache[typeof(T)] = result;
        }

        return result;
    }

    private List<BaseSubCategoryViewModel> GetSubCategories<T, N, C>()
        where T : SubCategory
        where N : BaseSubCategoryViewModel, new()
        where C: BaseCategoryViewModel, new()
    {
        lock (_listsCacheLock)
        {
            if (_subCategoryListsCache.TryGetValue(typeof(T), out var cached))
            {
                return cached;
            }
        }

        var result = BuildSubCategories<T, N, C>();

        lock (_listsCacheLock)
        {
            _subCategoryListsCache[typeof(T)] = result;
        }

        return result;
    }

    private List<BaseSubCategoryViewModel> BuildSubCategories<T, N, C>()
        where T : SubCategory
        where N : BaseSubCategoryViewModel, new()
        where C: BaseCategoryViewModel, new()
    {
        var typedSubCategories = _repository.GetSubCategories().OfType<T>().ToList();
        var from = DateTime.Today.AddYears(-1);
        var subCategoriesBySums = _repository.GetLastSumsBySubCategories(from, typedSubCategories.Select(c => c.Id))
            .ToDictionary(s => s.SubCategoryId);
        var commentSuggestions = _repository.GetCommentSuggestionsBySubCategories(from)
            .ToDictionary(s => (s.SubCategoryId, s.CategoryId));
        var subCategoriesByTags = _repository.GetTagsBySubCategories(from)
            .ToDictionary(s => (s.SubCategoryId, s.CategoryId));

        var subCategories = typedSubCategories.OrderBy(c => c.Name).Select(c => new N
        {
            Id = c.Id,
            Name = c.Name,
            CategoryId = c.CategoryId,
            Category = GetCategory<C>(c.CategoryId.GetValueOrDefault()),
            LastSum = subCategoriesBySums.TryGetValue(c.Id, out var sum) ? sum.Sum : 0m,
            Comments = commentSuggestions.TryGetValue((c.Id, c.CategoryId.GetValueOrDefault()), out var comments) ? comments.Comments : [],
            Tags = subCategoriesByTags.TryGetValue((c.Id, c.CategoryId.GetValueOrDefault()), out var tags) ? tags.Tags : [],
        });

        var result = subCategories.Select(c => (BaseSubCategoryViewModel)c).ToList();

        return result;
    }

    /// <summary>
    /// Пересобирает кэш списков подкатегорий в фоне. Прежний снимок остаётся
    /// доступен, пока новый не готов, поэтому открытие формы операции не ждёт
    /// запросов к базе. Задачи не накапливаются: новый запрос во время сборки
    /// приводит к одному повторному проходу после её окончания.
    /// </summary>
    private void RefreshSubCategoryListsInBackground()
    {
        lock (_listsCacheLock)
        {
            _subCategoryListsRequestedVersion++;
            if (_subCategoryListsRefreshRunning)
            {
                return;
            }

            _subCategoryListsRefreshRunning = true;
        }

        _ = Task.Run(RunSubCategoryListsRefreshLoop);
    }

    private void RunSubCategoryListsRefreshLoop()
    {
        try
        {
            while (true)
            {
                int version;
                bool refreshDebet;
                bool refreshCredit;
                bool refreshTransfer;
                lock (_listsCacheLock)
                {
                    if (_subCategoryListsCompletedVersion == _subCategoryListsRequestedVersion)
                    {
                        return;
                    }

                    version = _subCategoryListsCompletedVersion = _subCategoryListsRequestedVersion;
                    refreshDebet = _subCategoryListsCache.ContainsKey(typeof(DebetSubCategory));
                    refreshCredit = _subCategoryListsCache.ContainsKey(typeof(CreditSubCategory));
                    refreshTransfer = _subCategoryListsCache.ContainsKey(typeof(TransferSubCategory));
                }

                try
                {
                    var debet = refreshDebet
                        ? BuildSubCategories<DebetSubCategory, DebetSubCategoryViewModel, DebetCategoryViewModel>()
                        : null;
                    var credit = refreshCredit
                        ? BuildSubCategories<CreditSubCategory, CreditSubCategoryViewModel, CreditCategoryViewModel>()
                        : null;
                    var transfer = refreshTransfer
                        ? BuildSubCategories<TransferSubCategory, TransferSubCategoryViewModel, TransferCategoryViewModel>()
                        : null;

                    lock (_listsCacheLock)
                    {
                        if (version != _subCategoryListsRequestedVersion)
                        {
                            // Пока шла сборка, кэш уже успели сбросить или запросить заново.
                            continue;
                        }

                        if (debet != null)
                        {
                            _subCategoryListsCache[typeof(DebetSubCategory)] = debet;
                        }

                        if (credit != null)
                        {
                            _subCategoryListsCache[typeof(CreditSubCategory)] = credit;
                        }

                        if (transfer != null)
                        {
                            _subCategoryListsCache[typeof(TransferSubCategory)] = transfer;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Transactions: subcategory cache refresh failed");
                    lock (_listsCacheLock)
                    {
                        if (version == _subCategoryListsRequestedVersion)
                        {
                            // Иначе цикл бесконечно повторял бы одну и ту же ошибку.
                            _subCategoryListsCompletedVersion = _subCategoryListsRequestedVersion;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Transactions: subcategory cache refresh failed");
            lock (_listsCacheLock)
            {
                _subCategoryListsRefreshRunning = false;
                _subCategoryListsCompletedVersion = _subCategoryListsRequestedVersion;
            }
        }
    }

    private void InvalidateListsCache(bool categories, bool subCategories)
    {
        lock (_listsCacheLock)
        {
            if (categories)
            {
                _categoryListsCache.Clear();
            }

            if (subCategories)
            {
                _subCategoryListsCache.Clear();
                _subCategoryListsRequestedVersion++;
            }
        }
    }
}
