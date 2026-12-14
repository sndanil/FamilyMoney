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

public sealed class SubCategoryCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "FamilyMoneySubCategoryCacheTests",
        Guid.NewGuid().ToString("N"));

    public SubCategoryCacheTests()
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
    public void GetLastSumsBySubCategories_UsesLatestActiveTransactionInRange()
    {
        var (repository, _) = CreateRepository();
        var category = new CreditCategory { Id = Guid.NewGuid(), Name = "Еда" };
        repository.UpdateCategroty(category);

        var cafe = new CreditSubCategory { Id = Guid.NewGuid(), Name = "Кафе", CategoryId = category.Id };
        var food = new CreditSubCategory { Id = Guid.NewGuid(), Name = "Продукты", CategoryId = category.Id };
        var empty = new CreditSubCategory { Id = Guid.NewGuid(), Name = "Пусто", CategoryId = category.Id };
        repository.UpdateSubCategory(cafe);
        repository.UpdateSubCategory(food);
        repository.UpdateSubCategory(empty);

        var from = DateTime.Today.AddDays(-10);
        repository.UpdateTransaction(Credit(category, cafe, from.AddDays(-1), 777m, DateTime.UtcNow));
        repository.UpdateTransaction(Credit(category, cafe, from.AddDays(1), 100m, DateTime.UtcNow.AddMinutes(1)));
        repository.UpdateTransaction(Credit(category, cafe, from.AddDays(2), 250m, DateTime.UtcNow.AddMinutes(2)));

        var deleted = Credit(category, cafe, from.AddDays(3), 999m, DateTime.UtcNow.AddMinutes(3));
        repository.UpdateTransaction(deleted);
        repository.DeleteTransaction(deleted.Id);

        repository.UpdateTransaction(Credit(category, food, from.AddDays(4), 50m, DateTime.UtcNow.AddMinutes(4)));

        var sums = repository.GetLastSumsBySubCategories(from, [cafe.Id, food.Id, empty.Id])
            .ToDictionary(sum => sum.SubCategoryId, sum => sum.Sum);

        Assert.Equal(2, sums.Count);
        Assert.Equal(250m, sums[cafe.Id]);
        Assert.Equal(50m, sums[food.Id]);
        Assert.False(sums.ContainsKey(empty.Id));
    }

    [Fact]
    public async Task TransactionChanged_RefreshesSubCategoryListsInBackground()
    {
        var (repository, configuration) = CreateRepository();
        var category = new CreditCategory { Id = Guid.NewGuid(), Name = "Еда" };
        repository.UpdateCategroty(category);
        var existing = new CreditSubCategory { Id = Guid.NewGuid(), Name = "Кафе", CategoryId = category.Id };
        repository.UpdateSubCategory(existing);

        var state = new MainState([], null, DateTime.Today, DateTime.Today);
        var viewModel = new TransactionsViewModel(
            repository,
            new FakeStateManager(state),
            configuration);

        try
        {
            var (_, initial) = await viewModel.PrepareNewAsync(NewTransactionKind.Credit);
            Assert.NotNull(initial);
            Assert.NotNull(initial!.SubCategories);
            Assert.Contains(initial.SubCategories!, subCategory => subCategory.Id == existing.Id);

            var added = new CreditSubCategory { Id = Guid.NewGuid(), Name = "Продукты", CategoryId = category.Id };
            repository.UpdateSubCategory(added);
            WeakReferenceMessenger.Default.Send(new TransactionChangedMessage(null, null));

            var appeared = false;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var (_, refreshed) = await viewModel.PrepareNewAsync(NewTransactionKind.Credit);
                if (refreshed?.SubCategories?.Any(subCategory => subCategory.Id == added.Id) == true)
                {
                    appeared = true;
                    break;
                }

                await Task.Delay(25);
            }

            Assert.True(appeared, "Фоновое обновление списка подкатегорий не подхватило новую подкатегорию.");
        }
        finally
        {
            WeakReferenceMessenger.Default.UnregisterAll(viewModel);
        }
    }

    private static CreditTransaction Credit(
        Category category,
        SubCategory subCategory,
        DateTime date,
        decimal sum,
        DateTime lastChange)
    {
        return new CreditTransaction
        {
            Id = Guid.NewGuid(),
            CategoryId = category.Id,
            SubCategoryId = subCategory.Id,
            Date = date,
            Sum = sum,
            LastChange = lastChange,
        };
    }

    private (LiteDbRepository Repository, IGlobalConfiguration Configuration) CreateRepository()
    {
        var database = new DatabaseConfiguration
        {
            SyncId = Guid.NewGuid(),
            Name = "SubCategoryCache",
            Path = Path.Combine(_root, "cache.db"),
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
