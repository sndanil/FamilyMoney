using CommunityToolkit.Mvvm.Messaging;
using FamilyMoney.Configuration;
using FamilyMoney.DataAccess;
using FamilyMoney.Messages;
using FamilyMoney.Models;
using FamilyMoney.State;
using FamilyMoney.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FamilyMoney.Tests;

/// <summary>
/// Построение дерева транзакций не должно падать из-за ссылок на удалённые
/// или несинхронизированные категории и подкатегории.
/// </summary>
public sealed class TransactionsTreeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "FamilyMoneyTreeTests",
        Guid.NewGuid().ToString("N"));

    public TransactionsTreeTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task MissingSubCategory_DoesNotThrow_AndFallsBackToNoSubCategory()
    {
        var (repository, configuration) = CreateRepository();
        var category = new CreditCategory { Id = Guid.NewGuid(), Name = "Продукты" };
        repository.UpdateCategroty(category);

        repository.UpdateTransaction(new CreditTransaction
        {
            Id = Guid.NewGuid(),
            CategoryId = category.Id,
            SubCategoryId = Guid.NewGuid(),
            Sum = 120m,
            Date = DateTime.Today,
            LastChange = DateTime.UtcNow,
        });

        var viewModel = await BuildAsync(repository, configuration);

        var categoryGroup = Assert.Single(viewModel.CreditTransactions.Categories);
        Assert.Equal("Продукты", categoryGroup.DisplayName);

        var subCategoryGroup = Assert.Single(categoryGroup.SubCategories);
        Assert.Null(subCategoryGroup.SubCategory);
        Assert.Single(subCategoryGroup.Transactions);

        WeakReferenceMessenger.Default.UnregisterAll(viewModel);
    }

    [Fact]
    public async Task MissingCategory_DoesNotThrow_AndFallsBackToNoCategory()
    {
        var (repository, configuration) = CreateRepository();

        repository.UpdateTransaction(new CreditTransaction
        {
            Id = Guid.NewGuid(),
            CategoryId = Guid.NewGuid(),
            SubCategoryId = null,
            Sum = 50m,
            Date = DateTime.Today,
            LastChange = DateTime.UtcNow,
        });

        var viewModel = await BuildAsync(repository, configuration);

        var categoryGroup = Assert.Single(viewModel.CreditTransactions.Categories);
        Assert.Equal("Без категории", categoryGroup.DisplayName);
        Assert.Null(categoryGroup.Category);

        WeakReferenceMessenger.Default.UnregisterAll(viewModel);
    }

    [Fact]
    public async Task AddTagToSelectedTransactions_HandlesSelectedGroupsAndRowsWithoutDuplicates()
    {
        var (repository, configuration) = CreateRepository();
        var category = new CreditCategory { Id = Guid.NewGuid(), Name = "Продукты" };
        var otherCategory = new CreditCategory { Id = Guid.NewGuid(), Name = "Транспорт" };
        repository.UpdateCategroty(category);
        repository.UpdateCategroty(otherCategory);

        var taggedId = Guid.NewGuid();
        var untaggedId = Guid.NewGuid();
        var selectedRowId = Guid.NewGuid();
        var untouchedId = Guid.NewGuid();
        repository.UpdateTransaction(new CreditTransaction
        {
            Id = taggedId,
            CategoryId = category.Id,
            Sum = 100m,
            Date = DateTime.Today,
            LastChange = DateTime.UtcNow,
            Tags = ["Trip"],
        });
        repository.UpdateTransaction(new CreditTransaction
        {
            Id = untaggedId,
            CategoryId = category.Id,
            Sum = 200m,
            Date = DateTime.Today,
            LastChange = DateTime.UtcNow,
        });
        repository.UpdateTransaction(new CreditTransaction
        {
            Id = selectedRowId,
            CategoryId = otherCategory.Id,
            Sum = 300m,
            Date = DateTime.Today,
            LastChange = DateTime.UtcNow,
        });
        repository.UpdateTransaction(new CreditTransaction
        {
            Id = untouchedId,
            CategoryId = otherCategory.Id,
            Sum = 400m,
            Date = DateTime.Today,
            LastChange = DateTime.UtcNow,
        });

        var viewModel = await BuildAsync(repository, configuration);
        viewModel.EnableMultiSelect = true;

        var categoryGroup = Assert.Single(
            viewModel.CreditTransactions.Categories,
            group => group.Category?.Id == category.Id);
        var selectedRow = Assert.Single(
            viewModel.TransactionsDyDates.SelectMany(group => group.Transactions),
            row => row.Id == selectedRowId);
        await viewModel.SelectAsync(categoryGroup);
        await viewModel.SelectAsync(selectedRow);

        await viewModel.AddTagToSelectedTransactionsAsync(" trip ");

        Assert.Equal("Trip", Assert.Single(repository.GetTransaction(taggedId)?.Tags ?? []));
        Assert.Equal("trip", Assert.Single(repository.GetTransaction(untaggedId)?.Tags ?? []));
        Assert.Equal("trip", Assert.Single(repository.GetTransaction(selectedRowId)?.Tags ?? []));
        Assert.Null(repository.GetTransaction(untouchedId)?.Tags);
        Assert.Equal(["trip"], configuration.Get().RecentAppliedTransactionTags);

        WeakReferenceMessenger.Default.UnregisterAll(viewModel);
    }

    [Fact]
    public async Task AddTagToSelectedTransactions_RemembersThreeMostRecentTags()
    {
        var (repository, configuration) = CreateRepository();
        var transactionId = Guid.NewGuid();
        repository.UpdateTransaction(new CreditTransaction
        {
            Id = transactionId,
            Sum = 100m,
            Date = DateTime.Today,
            LastChange = DateTime.Today,
        });

        var viewModel = await BuildAsync(repository, configuration);
        viewModel.EnableMultiSelect = true;
        var row = Assert.Single(viewModel.TransactionsDyDates.SelectMany(group => group.Transactions));
        await viewModel.SelectWithModifiersAsync(row, false, false, [row]);

        foreach (var tag in new[] { "Дом", "Еда", "Поездка", "Подарок", "еда" })
        {
            await viewModel.AddTagToSelectedTransactionsAsync(tag);
        }

        Assert.Equal(new[] { "еда", "Подарок", "Поездка" }, viewModel.RecentAppliedTags);
        Assert.Equal(viewModel.RecentAppliedTags, configuration.Get().RecentAppliedTransactionTags);
        Assert.True(viewModel.HasRecentAppliedTags);

        WeakReferenceMessenger.Default.UnregisterAll(viewModel);
    }

    [Fact]
    public async Task RefreshTransactions_SeedsRecentTagChoicesFromExistingTaggedTransactions()
    {
        var (repository, configuration) = CreateRepository();
        repository.UpdateTransaction(new CreditTransaction
        {
            Id = Guid.NewGuid(),
            Sum = 100m,
            Date = DateTime.Today,
            LastChange = DateTime.Today.AddDays(-2),
            Tags = ["Старый"],
        });
        repository.UpdateTransaction(new CreditTransaction
        {
            Id = Guid.NewGuid(),
            Sum = 200m,
            Date = DateTime.Today,
            LastChange = DateTime.Today.AddDays(-1),
            Tags = ["Средний", "Старый"],
        });
        repository.UpdateTransaction(new CreditTransaction
        {
            Id = Guid.NewGuid(),
            Sum = 300m,
            Date = DateTime.Today,
            LastChange = DateTime.Today,
            Tags = ["Новый", "Средний"],
        });

        var viewModel = await BuildAsync(repository, configuration);

        Assert.Equal(new[] { "Новый", "Средний", "Старый" }, viewModel.RecentAppliedTags);
        Assert.True(viewModel.HasRecentAppliedTags);

        WeakReferenceMessenger.Default.UnregisterAll(viewModel);
    }

    [Fact]
    public async Task RefreshRecentTransactions_IncludesOlderTransactionsAndSortsByLastChange()
    {
        var (repository, configuration) = CreateRepository();
        var olderId = Guid.NewGuid();
        var latestId = Guid.NewGuid();
        repository.UpdateTransaction(new CreditTransaction
        {
            Id = olderId,
            Sum = 100m,
            Date = DateTime.Today.AddYears(-2),
            LastChange = DateTime.Today.AddHours(-1),
        });
        repository.UpdateTransaction(new CreditTransaction
        {
            Id = latestId,
            Sum = 200m,
            Date = DateTime.Today,
            LastChange = DateTime.Today,
        });

        var viewModel = await BuildAsync(repository, configuration);
        await viewModel.RefreshRecentTransactionsAsync();

        Assert.Equal([latestId, olderId], viewModel.RecentTransactions.Select(row => row.Id));
        Assert.All(viewModel.RecentTransactions, row => Assert.Same(viewModel, row.Parent));

        WeakReferenceMessenger.Default.UnregisterAll(viewModel);
    }

    [Fact]
    public async Task SelectWithModifiers_SupportsCtrlToggleAndShiftRange()
    {
        var (repository, configuration) = CreateRepository();
        for (var index = 0; index < 3; index++)
        {
            repository.UpdateTransaction(new CreditTransaction
            {
                Id = Guid.NewGuid(),
                Sum = 100m + index,
                Date = DateTime.Today,
                LastChange = DateTime.Today.AddMinutes(index + 1),
            });
        }

        var viewModel = await BuildAsync(repository, configuration);
        var visibleRows = viewModel.TransactionsDyDates
            .Where(group => group.IsExpanded)
            .SelectMany(group => group.Transactions)
            .ToArray();
        Assert.Equal(3, visibleRows.Length);

        await viewModel.SelectWithModifiersAsync(visibleRows[0], false, false, visibleRows);
        Assert.True(viewModel.CanAddTagToSelectedTransactions);
        await viewModel.SelectWithModifiersAsync(visibleRows[2], true, false, visibleRows);
        Assert.Equal(
            new[] { visibleRows[0].Id, visibleRows[2].Id },
            viewModel.SelectedTransactionGroups.OfType<TransactionRowViewModel>().Select(row => row.Id));

        await viewModel.SelectWithModifiersAsync(visibleRows[2], true, false, visibleRows);
        Assert.Equal(
            new[] { visibleRows[0].Id },
            viewModel.SelectedTransactionGroups.OfType<TransactionRowViewModel>().Select(row => row.Id));

        await viewModel.SelectWithModifiersAsync(visibleRows[0], false, true, visibleRows);
        Assert.Equal(
            visibleRows.Select(row => row.Id),
            viewModel.SelectedTransactionGroups.OfType<TransactionRowViewModel>().Select(row => row.Id));

        await viewModel.SelectWithModifiersAsync(visibleRows[1], true, false, visibleRows);
        Assert.Equal(
            new[] { visibleRows[0].Id, visibleRows[2].Id },
            viewModel.SelectedTransactionGroups.OfType<TransactionRowViewModel>().Select(row => row.Id));
        Assert.True(viewModel.CanAddTagToSelectedTransactions);

        WeakReferenceMessenger.Default.UnregisterAll(viewModel);
    }

    [Fact]
    public async Task SelectWithModifiers_PlainClickReplacesSelectionEvenWhenMultiSelectIsEnabled()
    {
        var (repository, configuration) = CreateRepository();
        for (var index = 0; index < 3; index++)
        {
            repository.UpdateTransaction(new CreditTransaction
            {
                Id = Guid.NewGuid(),
                Sum = 100m + index,
                Date = DateTime.Today,
                LastChange = DateTime.Today.AddMinutes(index + 1),
            });
        }

        var viewModel = await BuildAsync(repository, configuration);
        viewModel.EnableMultiSelect = true;
        var visibleRows = viewModel.TransactionsDyDates
            .Where(group => group.IsExpanded)
            .SelectMany(group => group.Transactions)
            .ToArray();

        await viewModel.SelectWithModifiersAsync(visibleRows[0], false, false, visibleRows);
        await viewModel.SelectWithModifiersAsync(visibleRows[1], false, false, visibleRows);
        Assert.Equal([visibleRows[1].Id], viewModel.SelectedTransactionGroups
            .OfType<TransactionRowViewModel>()
            .Select(row => row.Id));

        await viewModel.SelectWithModifiersAsync(visibleRows[2], true, false, visibleRows);
        Assert.Equal(
            new[] { visibleRows[1].Id, visibleRows[2].Id },
            viewModel.SelectedTransactionGroups.OfType<TransactionRowViewModel>().Select(row => row.Id));

        await viewModel.SelectWithModifiersAsync(visibleRows[0], false, false, visibleRows);
        Assert.Equal([visibleRows[0].Id], viewModel.SelectedTransactionGroups
            .OfType<TransactionRowViewModel>()
            .Select(row => row.Id));

        WeakReferenceMessenger.Default.UnregisterAll(viewModel);
    }

    [Fact]
    public async Task SelectingCategory_SelectsOnlyThatRowWithoutTouchingDescendants()
    {
        var (repository, configuration) = CreateRepository();
        var category = new CreditCategory { Id = Guid.NewGuid(), Name = "Дом" };
        var food = new CreditSubCategory { Id = Guid.NewGuid(), CategoryId = category.Id, Name = "Еда" };
        var bills = new CreditSubCategory { Id = Guid.NewGuid(), CategoryId = category.Id, Name = "Счета" };
        repository.UpdateCategroty(category);
        repository.UpdateSubCategory(food);
        repository.UpdateSubCategory(bills);
        repository.UpdateTransaction(CreateCreditTransaction(category.Id, food.Id));
        repository.UpdateTransaction(CreateCreditTransaction(category.Id, bills.Id));

        var viewModel = await BuildAsync(repository, configuration);
        viewModel.EnableMultiSelect = true;

        var categoryGroup = Assert.Single(
            viewModel.CreditTransactions.Categories,
            group => group.Category?.Id == category.Id);
        await viewModel.SelectAsync(categoryGroup);

        Assert.True(categoryGroup.IsSelected);
        Assert.All(categoryGroup.SubCategories, subCategory =>
        {
            Assert.False(subCategory.IsSelected);
            Assert.All(subCategory.Transactions, transaction => Assert.False(transaction.IsSelected));
        });
        Assert.Equal([categoryGroup], viewModel.SelectedTransactionGroups);

        WeakReferenceMessenger.Default.UnregisterAll(viewModel);
    }

    [Fact]
    public async Task SelectingAllTransactions_DoesNotSelectTheirGroups()
    {
        var (repository, configuration) = CreateRepository();
        var category = new CreditCategory { Id = Guid.NewGuid(), Name = "Дом" };
        var food = new CreditSubCategory { Id = Guid.NewGuid(), CategoryId = category.Id, Name = "Еда" };
        var bills = new CreditSubCategory { Id = Guid.NewGuid(), CategoryId = category.Id, Name = "Счета" };
        repository.UpdateCategroty(category);
        repository.UpdateSubCategory(food);
        repository.UpdateSubCategory(bills);
        repository.UpdateTransaction(CreateCreditTransaction(category.Id, food.Id));
        repository.UpdateTransaction(CreateCreditTransaction(category.Id, food.Id));
        repository.UpdateTransaction(CreateCreditTransaction(category.Id, bills.Id));

        var viewModel = await BuildAsync(repository, configuration);
        var categoryGroup = Assert.Single(
            viewModel.CreditTransactions.Categories,
            group => group.Category?.Id == category.Id);
        var foodGroup = Assert.Single(categoryGroup.SubCategories, group => group.SubCategory?.Id == food.Id);
        var billsGroup = Assert.Single(categoryGroup.SubCategories, group => group.SubCategory?.Id == bills.Id);
        var visibleRows = viewModel.TransactionsDyDates
            .Where(group => group.IsExpanded)
            .SelectMany(group => group.Transactions)
            .ToArray();
        var foodRows = visibleRows
            .Where(row => row.SubCategory?.Id == food.Id)
            .ToArray();
        var billsRow = Assert.Single(visibleRows, row => row.SubCategory?.Id == bills.Id);

        await viewModel.SelectWithModifiersAsync(foodRows[0], false, false, visibleRows);
        Assert.False(foodGroup.IsSelected);
        Assert.False(categoryGroup.IsSelected);
        Assert.True(viewModel.CanAddTagToSelectedTransactions);

        await viewModel.SelectWithModifiersAsync(foodRows[1], true, false, visibleRows);
        await viewModel.SelectWithModifiersAsync(billsRow, true, false, visibleRows);

        Assert.Equal(3, viewModel.SelectedTransactionGroups.Count);
        Assert.All(visibleRows, row => Assert.True(row.IsSelected));
        Assert.False(foodGroup.IsSelected);
        Assert.False(billsGroup.IsSelected);
        Assert.False(categoryGroup.IsSelected);

        WeakReferenceMessenger.Default.UnregisterAll(viewModel);
    }

    [Fact]
    public async Task DayTotals_CountTransfersAsExpenseOrIncomeOfSelectedAccount()
    {
        var (repository, configuration) = CreateRepository();
        var cash = TestData.Account(Guid.NewGuid(), "Наличные");
        var card = TestData.Account(Guid.NewGuid(), "Карта");
        repository.UpdateAccount(cash);
        repository.UpdateAccount(card);

        var today = DateTime.Today;
        repository.UpdateTransaction(TestData.Income(cash.Id, today, 1000m));
        repository.UpdateTransaction(TestData.Expense(cash.Id, today, 100m));
        // Ушло с наличных — это расход дня.
        repository.UpdateTransaction(TestData.Transfer(cash.Id, card.Id, 400m, 400m, today));
        // Пришло на наличные — это приход дня.
        repository.UpdateTransaction(TestData.Transfer(card.Id, cash.Id, 50m, 50m, today));

        var state = new MainState([], cash.Id, today, today);
        var viewModel = new TransactionsViewModel(repository, new FakeStateManager(state), configuration);
        await viewModel.RefreshAsync(state);

        var day = Assert.Single(viewModel.TransactionsDyDates);
        Assert.Equal(1050m, day.DebetSum);
        Assert.Equal(500m, day.CreditSum);
        Assert.Equal(550m, day.Sum);
        Assert.Equal(day.DebetSum - day.CreditSum, day.Sum);

        WeakReferenceMessenger.Default.UnregisterAll(viewModel);
    }

    private static CreditTransaction CreateCreditTransaction(Guid categoryId, Guid subCategoryId)
    {
        return new CreditTransaction
        {
            Id = Guid.NewGuid(),
            CategoryId = categoryId,
            SubCategoryId = subCategoryId,
            Sum = 100m,
            Date = DateTime.Today,
            LastChange = DateTime.Now,
        };
    }

    private async Task<TransactionsViewModel> BuildAsync(IRepository repository, IGlobalConfiguration configuration)
    {
        var state = new MainState([], null, DateTime.Today, DateTime.Today);
        var viewModel = new TransactionsViewModel(repository, new FakeStateManager(state), configuration);
        await viewModel.RefreshAsync(state);
        return viewModel;
    }

    private (LiteDbRepository Repository, IGlobalConfiguration Configuration) CreateRepository()
    {
        var database = new DatabaseConfiguration
        {
            SyncId = Guid.NewGuid(),
            Name = "Tree",
            Path = Path.Combine(_root, "tree.db"),
            BackupsFolder = "Backups",
            MaxBackups = 10,
        };

        var configuration = new FakeConfiguration(database);
        var repository = new LiteDbRepository(
            configuration,
            new AccountLocalSettingsStore(configuration),
            NullLogger<LiteDbRepository>.Instance);

        repository.UpdateDbSchema();
        return (repository, configuration);
    }

    private sealed class FakeStateManager : IStateManager
    {
        private MainState _state;

        public FakeStateManager(MainState state)
        {
            _state = state;
        }

        public MainState GetMainState() => _state;

        public void SetMainState(MainState state) => _state = state;
    }

    private sealed class FakeConfiguration : IGlobalConfiguration
    {
        private readonly RootConfiguration _root;

        public FakeConfiguration(DatabaseConfiguration database)
        {
            _root = new RootConfiguration
            {
                Databases = [database],
                SelectedDatabaseIndex = 0,
            };
        }

        public RootConfiguration Get() => _root;

        public DatabaseConfiguration GetSelectedDatabase() => _root.Databases[0];

        public void Save(RootConfiguration configuration)
        {
        }
    }
}
