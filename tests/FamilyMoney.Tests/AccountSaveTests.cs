using CommunityToolkit.Mvvm.Messaging;
using FamilyMoney.Configuration;
using FamilyMoney.DataAccess;
using FamilyMoney.Messages;
using FamilyMoney.State;
using FamilyMoney.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace FamilyMoney.Tests;

/// <summary>
/// Сохранение счёта идёт после закрытия диалога, и ошибка в этом месте раньше
/// оставляла «фантомный» счёт в дереве либо уходила в никуда вместе с командой.
/// </summary>
public sealed class AccountSaveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fm-account-save-{Guid.NewGuid():N}");

    public AccountSaveTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Временная папка — не повод валить тест.
        }
    }

    [Fact]
    public async Task AddGroup_SavesGroupAndAddsItToTree()
    {
        var (repository, configuration) = CreateRepository();
        var viewModel = CreateViewModel(repository, configuration);

        var recipient = new object();
        WeakReferenceMessenger.Default.Register<ModelEditMessage<AccountViewModel>>(
            recipient,
            (_, message) =>
            {
                message.From!.Name = "Банк";
                message.Reply(message.From);
            });

        try
        {
            await viewModel.AddGroupCommand.ExecuteAsync(null);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<ModelEditMessage<AccountViewModel>>(recipient);
        }

        var group = Assert.Single(viewModel.Total.Children);
        Assert.Equal("Банк", group.Name);
        Assert.True(group.IsGroup);
        Assert.NotNull(group.Id);
        Assert.Same(viewModel.Total, group.Parent);

        var saved = Assert.Single(repository.GetAccounts());
        Assert.Equal(group.Id, saved.Id);
        Assert.Equal("Банк", saved.Name);
        Assert.True(saved.IsGroup);
        Assert.Null(saved.ParentId);
    }

    [Fact]
    public async Task AddGroup_WhenDatabaseIsUnavailable_DoesNotLeavePhantomAccount()
    {
        var database = new DatabaseConfiguration
        {
            SyncId = Guid.NewGuid(),
            Name = "Broken",
            Path = Path.Combine(_root, "missing-folder", "nested", "database.db"),
            BackupsFolder = "Backups",
        };
        var configuration = new FakeConfiguration(database);
        var repository = new LiteDbRepository(
            configuration,
            new AccountLocalSettingsStore(configuration),
            NullLogger<LiteDbRepository>.Instance);

        // Папку для базы не создаём: сохранение обязано упасть, но не выбросить
        // исключение наружу и не оставить счёт в дереве.
        var viewModel = CreateViewModel(repository, configuration);
        var recipient = new object();
        WeakReferenceMessenger.Default.Register<ModelEditMessage<AccountViewModel>>(
            recipient,
            (_, message) =>
            {
                message.From!.Name = "Банк";
                message.Reply(message.From);
            });

        try
        {
            await viewModel.AddGroupCommand.ExecuteAsync(null);
        }
        finally
        {
            WeakReferenceMessenger.Default.Unregister<ModelEditMessage<AccountViewModel>>(recipient);
        }

        Assert.Empty(viewModel.Total.Children);
    }

    private static AccountsViewModel CreateViewModel(
        LiteDbRepository repository,
        IGlobalConfiguration configuration)
    {
        var state = new MainState([], null, DateTime.Today, DateTime.Today);
        return new AccountsViewModel(
            repository,
            new NoopStateManager(state),
            new UnusedAccountSettings(),
            configuration);
    }

    private (LiteDbRepository Repository, IGlobalConfiguration Configuration) CreateRepository()
    {
        var database = new DatabaseConfiguration
        {
            SyncId = Guid.NewGuid(),
            Name = "Accounts",
            Path = Path.Combine(_root, "accounts.db"),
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

    private sealed class NoopStateManager : IStateManager
    {
        private MainState _state;

        public NoopStateManager(MainState state) => _state = state;

        public MainState GetMainState() => _state;

        public void SetMainState(MainState state) => _state = state;
    }

    private sealed class UnusedAccountSettings : IAccountLocalSettingsStore
    {
        public bool IsHidden(Guid accountId) => false;

        public bool IsExpanded(Guid accountId) => false;

        public void SetHidden(Guid accountId, bool value)
        {
        }

        public void SetExpanded(Guid accountId, bool value)
        {
        }

        public System.Collections.Generic.IReadOnlyCollection<Guid> GetHiddenAccountIds() => [];

        public void ApplyPeerHidden(System.Collections.Generic.IEnumerable<Guid> accountIds)
        {
        }

        public bool IsSeeded => true;

        public void Seed(System.Collections.Generic.IEnumerable<AccountLocalFlags> flags)
        {
        }
    }
}
